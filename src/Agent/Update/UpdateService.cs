using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SageConnected.Agent.Config;
using SageConnected.Agent.Tunnel;
using Tunnel.Protocol;

namespace SageConnected.Agent.Update;

/// <summary>
/// Actualización automática (solo como servicio): cada 6 horas consulta /agent/v1/update y, si hay una
/// versión más nueva, la descarga, verifica SHA-256 y firma Ed25519, la instala y reinicia el servicio.
/// Al arrancar una versión recién instalada, la confirma al conectar o la revierte a los 2 minutos.
/// </summary>
public sealed class UpdateService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(5);

    private readonly AgentRuntimeSettings _settings;
    private readonly AgentPaths _paths;
    private readonly UpdateInstaller _installer;
    private readonly IHttpClientFactory _httpClients;
    private readonly ServiceRestarter _restarter;
    private readonly ILogger<UpdateService> _logger;
    private readonly TimeProvider _time;
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public UpdateService(
        AgentRuntimeSettings settings,
        AgentPaths paths,
        UpdateInstaller installer,
        IHttpClientFactory httpClients,
        ServiceRestarter restarter,
        AgentTunnel tunnel,
        ILogger<UpdateService> logger,
        TimeProvider time)
    {
        _settings = settings;
        _paths = paths;
        _installer = installer;
        _httpClients = httpClients;
        _restarter = restarter;
        _logger = logger;
        _time = time;
        tunnel.Connected += _ => _connected.TrySetResult();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await HandlePendingUpdateAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        if (string.IsNullOrEmpty(AgentInfo.UpdatePublicKey))
        {
            _logger.LogWarning("Actualización automática desactivada: esta compilación no incluye la clave pública de firma.");
            return;
        }

        if (!_settings.AutoUpdate)
        {
            _logger.LogInformation("Actualización automática desactivada en config.json (AutoUpdate = false).");
            return;
        }

        TimeSpan delay = FirstCheckDelay + TimeSpan.FromSeconds(Random.Shared.Next(0, 300));
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
            delay = CheckInterval;
            try
            {
                if (await CheckAndInstallAsync(stoppingToken).ConfigureAwait(false))
                {
                    _restarter.RequestRestart("instalada una versión nueva del agente");
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException
                                           or TaskCanceledException && !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("No se pudo comprobar o descargar la actualización: {Error}", ex.Message);
            }
        }
    }

    /// <returns><c>false</c> si el servicio se va a reiniciar y no hay que seguir.</returns>
    private async Task<bool> HandlePendingUpdateAsync(CancellationToken stoppingToken)
    {
        switch (_installer.OnStartup(AgentInfo.Version))
        {
            case UpdateStartupDecision.RolledBack:
                _restarter.RequestRestart("revertida una actualización fallida");
                return false;

            case UpdateStartupDecision.AwaitingConfirmation:
                TimeSpan remaining = (_installer.ConfirmationDeadline ?? _time.GetUtcNow()) - _time.GetUtcNow();
                try
                {
                    await _connected.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _time, stoppingToken)
                        .ConfigureAwait(false);
                    _installer.Confirm();
                    return true;
                }
                catch (System.TimeoutException)
                {
                    _installer.Rollback("la versión nueva no conectó con el relay en 2 minutos");
                    _restarter.RequestRestart("revertida una actualización fallida");
                    return false;
                }

            default:
                return true;
        }
    }

    /// <returns><c>true</c> si se ha instalado una versión nueva y hay que reiniciar.</returns>
    private async Task<bool> CheckAndInstallAsync(CancellationToken cancellationToken)
    {
        HttpClient http = _httpClients.CreateClient(RelayHttp.HttpClientName);
        using HttpResponseMessage response = await http
            .GetAsync(RelayHttp.EndpointUri(_settings.RelayUrl, ProtocolConstants.UpdatePath), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();
        UpdateManifest? manifest = await response.Content.ReadFromJsonAsync<UpdateManifest>(cancellationToken).ConfigureAwait(false);
        if (manifest is null || !Version.TryParse(manifest.Version, out Version? version) ||
            !Uri.TryCreate(manifest.Url, UriKind.Absolute, out Uri? url))
        {
            _logger.LogWarning("El manifiesto de actualización del relay no es válido.");
            return false;
        }

        version = AgentInfo.Normalize(version);
        if (version <= AgentInfo.Version)
        {
            return false;
        }

        if (_installer.IsBlocked(version))
        {
            _logger.LogWarning("La versión {Version} falló al instalarse antes: no se reintenta automáticamente.", version);
            return false;
        }

        // Primero la firma (barato); el fichero solo se descarga si el manifiesto es auténtico.
        if (!UpdateVerifier.VerifySignature(manifest, AgentInfo.UpdatePublicKey))
        {
            _logger.LogError("Firma del manifiesto de la versión {Version} NO válida: no se instala.", version);
            return false;
        }

        if (url.Scheme != Uri.UriSchemeHttps && !_settings.InsecureDev)
        {
            _logger.LogError("La URL de descarga de la versión {Version} no es https: no se instala.", version);
            return false;
        }

        Directory.CreateDirectory(_paths.UpdateDirectory);
        string download = Path.Combine(_paths.UpdateDirectory, $"SageConnectedAgent-{version.ToString(3)}.exe.download");
        string staged = Path.ChangeExtension(download, null);
        _logger.LogInformation("Descargando la versión {Version} del agente.", version);
        await using (Stream source = await http.GetStreamAsync(url, cancellationToken).ConfigureAwait(false))
        await using (FileStream target = File.Create(download))
        {
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
        }

        string actual = await UpdateVerifier.ComputeSha256Async(download, cancellationToken).ConfigureAwait(false);
        if (!UpdateVerifier.HashesEqual(actual, manifest.Sha256))
        {
            File.Delete(download);
            _logger.LogError("El SHA-256 del fichero descargado no coincide con el manifiesto firmado: no se instala.");
            return false;
        }

        File.Move(download, staged, overwrite: true);
        _logger.LogInformation("Versión {Version} verificada (SHA-256 y firma Ed25519). Se instala y se reinicia el servicio.", version);
        _installer.ApplyStaged(staged, version, AgentInfo.Version);
        return true;
    }
}

/// <summary>
/// Reinicia el servicio deteniéndolo con un código de salida de error: el Administrador de servicios
/// lo vuelve a arrancar gracias a las acciones de recuperación configuradas en la instalación.
/// </summary>
public sealed class ServiceRestarter
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IHostLifetime _hostLifetime;
    private readonly ILogger<ServiceRestarter> _logger;

    public ServiceRestarter(IHostApplicationLifetime lifetime, IHostLifetime hostLifetime, ILogger<ServiceRestarter> logger)
    {
        _lifetime = lifetime;
        _hostLifetime = hostLifetime;
        _logger = logger;
    }

    public void RequestRestart(string reason)
    {
        _logger.LogWarning("Reiniciando el servicio: {Reason}.", reason);
        if (OperatingSystem.IsWindows() && _hostLifetime is ServiceBase service)
        {
            // ERROR_SERVICE_SPECIFIC_ERROR: con "failureflag" activo, el SCM aplica la recuperación (reinicio).
            service.ExitCode = 1066;
        }

        Environment.ExitCode = 1;
        _lifetime.StopApplication();
    }
}
