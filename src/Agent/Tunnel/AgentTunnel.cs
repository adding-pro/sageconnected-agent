using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using SageConnected.Agent.Sql;
using Tunnel.Protocol;

namespace SageConnected.Agent.Tunnel;

/// <summary>
/// Núcleo del agente: mantiene una conexión saliente con el relay y, por cada OPEN, conecta con el
/// único destino SQL configurado y copia bytes en ambos sentidos. No interpreta ni guarda los datos.
/// </summary>
public sealed class AgentTunnel
{
    private readonly AgentRuntimeSettings _settings;
    private readonly AgentStateTracker _state;
    private readonly IAuditLog _audit;
    private readonly ILogger<AgentTunnel> _logger;
    private readonly TimeProvider _time;
    private readonly TargetConnector _connector;

    public AgentTunnel(AgentRuntimeSettings settings, AgentStateTracker state, IAuditLog audit, ILogger<AgentTunnel> logger, TimeProvider time)
    {
        _settings = settings;
        _state = state;
        _audit = audit;
        _logger = logger;
        _time = time;
        _connector = new TargetConnector(settings.Target, settings.ConnectTimeout);
    }

    /// <summary>Se dispara tras cada saludo correcto con el relay (lo usa la confirmación de actualizaciones).</summary>
    public event Action<HelloAckMessage>? Connected;

    /// <summary>Conecta y reconecta con el relay hasta que se cancela.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_settings.InsecureDev)
        {
            _logger.LogWarning(
                "*** ATENCIÓN: modo --insecure-dev activo. Se admite http y NO se valida el certificado TLS del relay. " +
                "Úselo solo para pruebas locales, nunca en un cliente. ***");
        }

        _logger.LogInformation("SageConnected Agent {Version} iniciado: {Settings}.", AgentInfo.VersionText, _settings);
        var backoff = new ReconnectBackoff();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan delay = await ConnectOnceAsync(backoff, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Nuevo intento de conexión con el relay en {Seconds:F0} s.", delay.TotalSeconds);
                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Parada ordenada del servicio.
        }
        finally
        {
            _state.SetStopped();
            _logger.LogInformation("Túnel detenido.");
        }
    }

    /// <summary>Un ciclo: comprobación SQL, conexión, sesión y cálculo de la próxima espera.</summary>
    private async Task<TimeSpan> ConnectOnceAsync(ReconnectBackoff backoff, CancellationToken cancellationToken)
    {
        _state.SetConnecting();
        SqlProbeResult probe = await SqlServerProbe.CheckAsync(_settings.Target, _settings.ConnectTimeout, cancellationToken).ConfigureAwait(false);
        SqlCheckResult check = probe.ToCheckResult(_time.GetUtcNow());
        _state.SetSqlCheck(check);
        if (!probe.Ok)
        {
            _logger.LogWarning("Comprobación del servidor SQL fallida: {Detail}", probe.Detail);
        }

        var hello = new HelloMessage(
            ProtocolConstants.ProtocolMajor,
            ProtocolConstants.ProtocolMinor,
            _settings.AgentId,
            AgentInfo.VersionText,
            Environment.MachineName,
            AgentInfo.OsDescription,
            _settings.Target.HostPort,
            check);

        RelayConnection connection;
        try
        {
            connection = await RelayConnector.ConnectAsync(_settings, hello, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayRejectedException ex)
        {
            return HandleRejection(ex, backoff);
        }
        catch (ProtocolException ex) when (ex.Code == ErrorCodes.UnsupportedProtocol)
        {
            _logger.LogError("El relay no admite este protocolo: {Message} Hay que actualizar el agente.", ex.Message);
            _state.SetError("actualización necesaria", ex.Message);
            return ReconnectBackoff.UpgradeRequired;
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or SocketException or ProtocolException)
        {
            string message = ex.InnerException is null ? ex.Message : $"{ex.Message} ({ex.InnerException.Message})";
            _logger.LogWarning("No se pudo conectar con el relay {Relay}: {Error}", _settings.RelayUrl, message);
            _state.SetError("desconectado", message);
            return backoff.Next();
        }

        await using (connection.ConfigureAwait(false))
        {
            backoff.Reset();
            _state.SetConnected(connection.Ack);
            _logger.LogInformation(
                "Conectado al relay {Relay} como «{DisplayName}». Destino SQL: {Target}.",
                _settings.RelayUrl, connection.Ack.DisplayName, _settings.Target);
            if (Version.TryParse(connection.Ack.LatestAgentVersion, out Version? latest) && latest > AgentInfo.Version)
            {
                _logger.LogInformation("Hay una versión nueva del agente disponible: {Latest} (instalada: {Current}).", latest, AgentInfo.VersionText);
            }

            Connected?.Invoke(connection.Ack);

            var mux = new TunnelMultiplexer(
                connection.Channel,
                TunnelRole.Agent,
                new TunnelOptions
                {
                    MaxStreams = _settings.MaxStreams,
                    StreamIdleTimeout = _settings.StreamIdleTimeout,
                    TimeProvider = _time,
                    Log = (level, message) => _logger.Log(Map(level), "{Message}", message),
                },
                stream => HandleOpenAsync(stream, cancellationToken));

            await mux.RunAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _state.SetDisconnected(mux.CloseReason);
            _logger.LogWarning("Conexión con el relay cerrada: {Reason}.", mux.CloseReason);
        }

        return backoff.Next();
    }

    private TimeSpan HandleRejection(RelayRejectedException ex, ReconnectBackoff backoff)
    {
        TimeSpan? special = ReconnectBackoff.ForRejection(ex.StatusCode);
        if (special == ReconnectBackoff.AuthenticationFailure)
        {
            _logger.LogError(
                "El relay rechazó las credenciales de este agente (HTTP {Status}). Puede que el agente se haya desactivado " +
                "o dado de alta en otro equipo. Si es un error, ejecute de nuevo el asistente con un código nuevo. Reintento en 5 minutos.",
                (int)ex.StatusCode);
            _state.SetError("credenciales rechazadas", $"HTTP {(int)ex.StatusCode}: credenciales rechazadas o agente desactivado");
            return special.Value;
        }

        if (special == ReconnectBackoff.UpgradeRequired)
        {
            _logger.LogError(
                "El relay exige una versión más nueva del agente (HTTP 426). Instale la última versión. Reintento en 1 hora.");
            _state.SetError("actualización necesaria", "HTTP 426: hay que actualizar el agente");
            return special.Value;
        }

        _logger.LogWarning("El relay respondió HTTP {Status} al conectar.", (int)ex.StatusCode);
        _state.SetError("desconectado", $"HTTP {(int)ex.StatusCode}");
        return backoff.Next();
    }

    /// <summary>
    /// Atiende un OPEN. El destino es siempre el configurado: el OPEN no transporta ninguno.
    /// </summary>
    internal async Task HandleOpenAsync(TunnelStream stream, CancellationToken cancellationToken)
    {
        DateTimeOffset openedAt = _time.GetUtcNow();
        _state.StreamOpened();
        try
        {
            Socket socket;
            try
            {
                socket = await _connector.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException)
            {
                string reason = TargetConnector.DescribeFailure(ex);
                _logger.LogWarning("Stream {StreamId}: {Reason} ({Target}).", stream.Id, reason, _settings.Target.HostPort);
                await stream.RejectAsync(reason, cancellationToken).ConfigureAwait(false);
                _audit.RecordStream(stream.Id, openedAt, _time.GetUtcNow(), 0, 0, $"rechazado: {reason}");
                return;
            }

            try
            {
                await stream.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            _logger.LogDebug("Stream {StreamId} abierto hacia {Target}.", stream.Id, _settings.Target.HostPort);
            PumpResult result = await StreamPump.RunAsync(socket, stream, cancellationToken).ConfigureAwait(false);
            _audit.RecordStream(
                stream.Id, openedAt, _time.GetUtcNow(), result.BytesFromTunnel, result.BytesToTunnel,
                result.AbortReason is null ? "ok" : $"cerrado: {result.AbortReason}");
        }
        finally
        {
            _state.StreamClosed();
        }
    }

    private static LogLevel Map(TunnelLogLevel level) => level switch
    {
        TunnelLogLevel.Warning => LogLevel.Warning,
        TunnelLogLevel.Information => LogLevel.Information,
        _ => LogLevel.Debug,
    };
}
