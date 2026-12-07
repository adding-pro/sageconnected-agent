using System.Net;
using System.Runtime.Versioning;
using System.ServiceProcess;
using SageConnected.Agent.Config;
using SageConnected.Agent.Enrollment;
using SageConnected.Agent.Service;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tunnel;
using Tunnel.Protocol;

namespace SageConnected.Agent.Cli;

/// <summary>
/// Asistente de instalación: código de alta, servidor SQL, comprobación, alta, prueba del túnel,
/// instalación del servicio y resumen. Se puede automatizar con --code, --relay, --target y --yes.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SetupWizard
{
    private const int TotalSteps = 7;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private readonly CommandLine _args;
    private readonly AgentPaths _paths;
    private readonly ConfigStore _store;
    private readonly bool _insecureDev;
    private readonly bool _unattended;

    public SetupWizard(CommandLine args, AgentPaths paths)
    {
        _args = args;
        _paths = paths;
        _store = new ConfigStore(paths, new DpapiSecretProtector());
        _insecureDev = args.Has("--insecure-dev");
        _unattended = args.Has("--yes");
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        ConsoleUi.Title($"Asistente de instalación de SageConnected Agent {AgentInfo.VersionText}");
        ConsoleUi.Info("Este programa conecta SageConnected Online con el SQL Server de su empresa mediante");
        ConsoleUi.Info("una conexión SALIENTE cifrada (puerto 443). No abre puertos, no guarda datos ni");
        ConsoleUi.Info("credenciales SQL y solo puede conectar con el servidor SQL que usted elija ahora.");
        if (_insecureDev)
        {
            ConsoleUi.Warning("MODO --insecure-dev: sin validación TLS. Solo para pruebas locales, nunca en un cliente.");
        }

        Uri? explicitProxy = null;
        if (_args.Get("--proxy") is { Length: > 0 } proxyText &&
            (!Uri.TryCreate(proxyText, UriKind.Absolute, out explicitProxy) || explicitProxy.Scheme is not ("http" or "https")))
        {
            ConsoleUi.Error($"--proxy '{proxyText}' no es válido. Ejemplo: --proxy http://proxy.empresa.local:8080");
            return ExitCodes.Usage;
        }

        if (!PrepareExistingInstallation())
        {
            return 0;
        }

        // 1. Código de alta
        ConsoleUi.Step(1, TotalSteps, "Código de alta");
        (EnrollmentCode code, Uri relayUrl) = AskEnrollmentCode();
        Uri? proxy = explicitProxy ?? DetectSystemProxy(relayUrl);

        // 2 y 3. Servidor SQL y comprobación
        SqlTarget target = await ChooseAndCheckTargetAsync(cancellationToken);

        // 4. Alta en el relay
        ConsoleUi.Step(4, TotalSteps, "Alta en SageConnected Online");
        EnrollmentResponse enrollment = await EnrollmentClient.Create(proxy, _insecureDev)
            .EnrollAsync(relayUrl, code, Environment.MachineName, cancellationToken);
        Uri finalRelay = TryNormalize(enrollment.RelayHost) ?? relayUrl;
        var config = new AgentConfig
        {
            AgentId = enrollment.AgentId,
            RelayUrl = finalRelay.ToString().TrimEnd('/'),
            ProtectedSecret = _store.ProtectSecret(enrollment.AgentSecret),
            Target = new SqlTargetConfig { Host = target.Host, Port = target.Port, Display = target.Display },
            ProxyUrl = proxy?.ToString(),
            EnrolledAt = DateTimeOffset.UtcNow,
        };
        _store.Save(config);
        ConsoleUi.Success($"Agente dado de alta con el identificador {config.AgentId}.");
        ConsoleUi.Info($"Configuración guardada en {_paths.ConfigFile} (secreto cifrado con DPAPI).");

        // 5. Prueba del túnel
        ConsoleUi.Step(5, TotalSteps, "Prueba de conexión con SageConnected Online");
        AgentRuntimeSettings settings = AgentRuntimeSettings.FromConfig(config, enrollment.AgentSecret, _insecureDev);
        HelloAckMessage ack = await TestRelayAsync(settings, target, cancellationToken);
        config.DisplayName = ack.DisplayName;
        _store.Save(config);
        ConsoleUi.Success($"Conectado. Este agente está vinculado a: «{ack.DisplayName}»");
        if (!_unattended && !ConsoleUi.Confirm("¿Es el nombre de su empresa?", defaultYes: true))
        {
            ConsoleUi.Error("El código de alta no corresponde a su empresa. No se instala el servicio.");
            ConsoleUi.Info("Contacte con SageConnected para obtener el código correcto y ejecute de nuevo el asistente.");
            return 1;
        }

        // 6. Servicio de Windows
        ConsoleUi.Step(6, TotalSteps, "Servicio de Windows");
        string serviceState = "no instalado (--no-service)";
        if (!_args.Has("--no-service"))
        {
            serviceState = InstallAndStartService();
        }
        else
        {
            ConsoleUi.Info("Se omite la instalación del servicio. Para probar en consola: SageConnectedAgent.exe run");
        }

        // 7. Resumen
        ConsoleUi.Step(7, TotalSteps, "Resumen");
        ConsoleUi.Field("Empresa:", ack.DisplayName);
        ConsoleUi.Field("Identificador del agente:", config.AgentId);
        ConsoleUi.Field("Relay:", config.RelayUrl);
        ConsoleUi.Field("Servidor SQL (único destino):", target.ToString());
        ConsoleUi.Field("Servicio:", serviceState);
        ConsoleUi.Field("Logs:", Path.Combine(_paths.LogDirectory, "agent-*.log"));
        ConsoleUi.Field("Auditoría de conexiones:", Path.Combine(_paths.LogDirectory, "audit-*.log"));
        Console.WriteLine();
        ConsoleUi.Info("Comandos útiles (en una consola como administrador):");
        ConsoleUi.Info("  SageConnectedAgent.exe status      estado del agente");
        ConsoleUi.Info("  SageConnectedAgent.exe stop        detener el agente (SageConnected Online dejará de ver los datos)");
        ConsoleUi.Info("  SageConnectedAgent.exe uninstall   desinstalar el servicio");
        ConsoleUi.Info("También puede detenerlo desde services.msc (servicio \"SageConnected Agent\").");
        return 0;
    }

    /// <summary>Si ya hay configuración, pide confirmación para reconfigurar y detiene el servicio.</summary>
    private bool PrepareExistingInstallation()
    {
        if (!_store.Exists)
        {
            return true;
        }

        try
        {
            AgentConfig existing = _store.Load();
            ConsoleUi.Warning($"Ya hay un agente configurado ({existing.AgentId}, destino {existing.GetTarget()}).");
        }
        catch (ConfigException)
        {
            ConsoleUi.Warning("Hay una configuración anterior que no se puede leer.");
        }

        if (!_unattended && !ConsoleUi.Confirm("¿Quiere configurarlo de nuevo con un código de alta nuevo?", defaultYes: false))
        {
            ConsoleUi.Info("No se ha cambiado nada.");
            return false;
        }

        if (ServiceManager.GetStatus() is { } status && status != ServiceControllerStatus.Stopped)
        {
            ConsoleUi.Info("Deteniendo el servicio actual...");
            ServiceManager.Stop();
        }

        return true;
    }

    /// <summary>
    /// Proxy que usa Windows para llegar al relay con la cuenta de quien ejecuta el asistente. El servicio
    /// corre con otra cuenta y no hereda esa configuración, así que se guarda de forma explícita.
    /// </summary>
    private static Uri? DetectSystemProxy(Uri relayUrl)
    {
        try
        {
            IWebProxy systemProxy = HttpClient.DefaultProxy;
            if (systemProxy.IsBypassed(relayUrl) || systemProxy.GetProxy(relayUrl) is not { } detected || detected == relayUrl)
            {
                return null;
            }

            // Sin usuario ni contraseña: el servicio se autentica con su propia cuenta (NTLM/Kerberos).
            var proxy = new UriBuilder(detected.Scheme, detected.Host, detected.Port).Uri;
            ConsoleUi.Info($"Este equipo sale a Internet por el proxy {proxy.Authority}: se guardará en la configuración,");
            ConsoleUi.Info("porque el servicio de Windows no hereda la configuración de proxy de su usuario.");
            return proxy;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private (EnrollmentCode Code, Uri RelayUrl) AskEnrollmentCode()
    {
        ConsoleUi.Info("Introduzca el código que le ha facilitado SageConnected (formato SCON-XXXX-XXXX-XXXX).");
        string? provided = _args.Get("--code");
        while (true)
        {
            string input = provided ?? ConsoleUi.Ask("Código de alta");
            provided = null;
            if (!EnrollmentCode.TryParse(input, out EnrollmentCode? code))
            {
                ConsoleUi.Error("El formato no es correcto. Ejemplo: SCON-7K2M-Q9XT-4HDP");
                if (_unattended)
                {
                    throw new EnrollmentException("Código de alta no válido.");
                }

                continue;
            }

            string? host = code!.RelayHost ?? _args.Get("--relay");
            while (true)
            {
                host ??= ConsoleUi.Ask("Servidor de SageConnected Online (por ejemplo relay.example.com)");
                try
                {
                    Uri relay = RelayHttp.NormalizeRelayUrl(host, _insecureDev);
                    ConsoleUi.Success($"Código aceptado. Servidor: {relay.Authority}");
                    return (code, relay);
                }
                catch (ArgumentException ex)
                {
                    ConsoleUi.Error(ex.Message);
                    if (_unattended)
                    {
                        throw new EnrollmentException(ex.Message);
                    }

                    host = null;
                }
            }
        }
    }

    private async Task<SqlTarget> ChooseAndCheckTargetAsync(CancellationToken cancellationToken)
    {
        string? provided = _args.Get("--target");
        while (true)
        {
            ConsoleUi.Step(2, TotalSteps, "Servidor SQL de Sage");
            SqlTarget? target = await ChooseTargetAsync(provided, cancellationToken);
            provided = null;
            if (target is null)
            {
                continue;
            }

            ConsoleUi.Step(3, TotalSteps, "Comprobación del servidor SQL");
            ConsoleUi.Info($"Conectando con {target.HostPort} (sin iniciar sesión, solo PRELOGIN)...");
            SqlProbeResult probe = await SqlServerProbe.CheckAsync(target, ProbeTimeout, cancellationToken);
            if (probe.Ok)
            {
                ConsoleUi.Success($"{probe.Detail} — respuesta en {probe.Elapsed.TotalMilliseconds:F0} ms.");
                return target;
            }

            ConsoleUi.Error(probe.Detail);
            if (_unattended)
            {
                throw new InvalidOperationException($"El servidor SQL {target} no responde.");
            }

            string choice = ConsoleUi.Ask("¿(R)eintentar, (C)ambiar de servidor o (S)eguir de todos modos?", "R").ToUpperInvariant();
            if (choice.StartsWith('S'))
            {
                ConsoleUi.Warning("Se continúa con un servidor que no ha respondido. Revise el destino si SageConnected no ve datos.");
                return target;
            }

            if (choice.StartsWith('R'))
            {
                provided = target.Display;
            }
        }
    }

    private static async Task<SqlTarget?> ChooseTargetAsync(string? provided, CancellationToken cancellationToken)
    {
        string input;
        if (provided is not null)
        {
            input = provided;
        }
        else
        {
            ConsoleUi.Info("Buscando instancias de SQL Server (registro de este equipo y SQL Browser en la red)...");
            List<SqlInstanceInfo> instances = await DetectInstancesAsync(cancellationToken);
            if (instances.Count > 0)
            {
                for (int i = 0; i < instances.Count; i++)
                {
                    SqlInstanceInfo instance = instances[i];
                    string port = instance.TcpPort is { } p ? $"puerto {p}" : "puerto desconocido";
                    ConsoleUi.Info($"  {i + 1}) {instance.Display}  ({port}; {instance.Version ?? "versión desconocida"}; {instance.Source})");
                }

                ConsoleUi.Info("  M) Escribirlo manualmente");
                string choice = ConsoleUi.Ask("Elija una opción", "1");
                if (int.TryParse(choice, out int index) && index >= 1 && index <= instances.Count)
                {
                    SqlInstanceInfo chosen = instances[index - 1];
                    if (chosen.TcpPort is { } port)
                    {
                        return new SqlTarget(chosen.Host, port, chosen.Display);
                    }

                    input = chosen.Display;
                }
                else
                {
                    input = ConsoleUi.Ask("Servidor SQL (SERVIDOR\\INSTANCIA o SERVIDOR,PUERTO)");
                }
            }
            else
            {
                ConsoleUi.Info("No se han encontrado instancias automáticamente.");
                input = ConsoleUi.Ask("Servidor SQL (SERVIDOR\\INSTANCIA o SERVIDOR,PUERTO)");
            }
        }

        if (!SqlTargetSpec.TryParse(input, out SqlTargetSpec? spec, out string? error))
        {
            ConsoleUi.Error(error!);
            return null;
        }

        if (spec!.Port is { } explicitPort)
        {
            return new SqlTarget(spec.Host, explicitPort, spec.Display);
        }

        if (spec.Instance is null)
        {
            return new SqlTarget(spec.Host, SqlTargetSpec.DefaultPort, spec.Display);
        }

        ConsoleUi.Info($"Preguntando a SQL Browser de {spec.Host} el puerto de la instancia {spec.Instance}...");
        int? resolved = await SqlBrowser.ResolveInstancePortAsync(spec.Host, spec.Instance, TimeSpan.FromSeconds(3), cancellationToken);
        if (resolved is null)
        {
            ConsoleUi.Error("No se pudo averiguar el puerto (¿servicio SQL Browser detenido o UDP 1434 bloqueado?).");
            ConsoleUi.Info("Indique el puerto TCP directamente, por ejemplo SERVIDOR,1433.");
            return null;
        }

        ConsoleUi.Success($"La instancia {spec.Instance} usa el puerto TCP {resolved}.");
        return new SqlTarget(spec.Host, resolved.Value, spec.Display);
    }

    private static async Task<List<SqlInstanceInfo>> DetectInstancesAsync(CancellationToken cancellationToken)
    {
        var result = new List<SqlInstanceInfo>(LocalSqlInstances.Detect());
        IReadOnlyList<SqlInstanceInfo> network = await SqlBrowser.DiscoverAsync(TimeSpan.FromSeconds(2), cancellationToken);
        foreach (SqlInstanceInfo instance in network)
        {
            bool duplicate = result.Any(r =>
                string.Equals(r.Instance, instance.Instance, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(r.Host, instance.Host, StringComparison.OrdinalIgnoreCase) || instance.Host == "localhost"));
            if (!duplicate)
            {
                result.Add(instance);
            }
        }

        return result;
    }

    private static async Task<HelloAckMessage> TestRelayAsync(AgentRuntimeSettings settings, SqlTarget target, CancellationToken cancellationToken)
    {
        SqlProbeResult probe = await SqlServerProbe.CheckAsync(target, ProbeTimeout, cancellationToken);
        var hello = new HelloMessage(
            ProtocolConstants.ProtocolMajor, ProtocolConstants.ProtocolMinor, settings.AgentId, AgentInfo.VersionText,
            Environment.MachineName, AgentInfo.OsDescription, target.HostPort, probe.ToCheckResult(DateTimeOffset.UtcNow));
        await using RelayConnection connection = await RelayConnector.ConnectAsync(settings, hello, cancellationToken);
        await connection.Channel.CloseAsync("prueba del asistente completada", cancellationToken);
        return connection.Ack;
    }

    private string InstallAndStartService()
    {
        string executable = PrepareExecutable();
        if (ServiceManager.IsInstalled)
        {
            ConsoleUi.Info("Reinstalando el servicio existente...");
            ServiceManager.Uninstall();
            WaitUntilDeleted();
        }

        ServiceManager.Install(executable, _insecureDev);
        ConsoleUi.Success($"Servicio \"{AgentInfo.ServiceDisplayName}\" instalado (inicio automático, cuenta {AgentInfo.ServiceAccount}).");

        // La cuenta virtual del servicio ya existe: se le dan permisos sobre datos y configuración.
        FileSystemAcl.SecureDataDirectory(_paths.DataDirectory);
        FileSystemAcl.SecureConfigFile(_paths.ConfigFile);
        if (AgentInfo.IsSingleFile)
        {
            FileSystemAcl.SecureInstallDirectory(_paths.InstallDirectory);
        }

        ServiceManager.Start();
        ConsoleUi.Success("Servicio iniciado.");
        return WaitForConnection();
    }

    /// <summary>Copia el ejecutable a Archivos de programa (salvo en compilaciones de desarrollo).</summary>
    private string PrepareExecutable()
    {
        string current = Environment.ProcessPath!;
        if (!AgentInfo.IsSingleFile)
        {
            ConsoleUi.Warning("Compilación de desarrollo: el servicio usará el ejecutable en su ubicación actual.");
            return current;
        }

        string target = _paths.InstalledExecutable;
        if (!string.Equals(Path.GetFullPath(current), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(_paths.InstallDirectory);
            File.Copy(current, target, overwrite: true);
            ConsoleUi.Success($"Programa copiado a {target}.");
        }

        return target;
    }

    private string WaitForConnection()
    {
        ConsoleUi.Info("Esperando a que el servicio conecte con SageConnected Online...");
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            AgentRuntimeState? state = AgentStateTracker.Read(_paths.StateFile);
            if (state?.Connection == "conectado")
            {
                ConsoleUi.Success("El servicio está conectado.");
                return "en ejecución y conectado";
            }

            Thread.Sleep(1000);
        }

        ConsoleUi.Warning("El servicio está en marcha pero aún no ha conectado. Revise 'SageConnectedAgent.exe status' y los logs.");
        return "en ejecución (sin conexión todavía)";
    }

    private static void WaitUntilDeleted()
    {
        for (int i = 0; i < 20 && ServiceManager.IsInstalled; i++)
        {
            Thread.Sleep(500);
        }
    }

    private Uri? TryNormalize(string relayHost)
    {
        try
        {
            return string.IsNullOrWhiteSpace(relayHost) ? null : RelayHttp.NormalizeRelayUrl(relayHost, _insecureDev);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
