using System.Net;
using System.Net.WebSockets;
using SageConnected.Relay.Data;
using SageConnected.Relay.Security;
using SageConnected.Relay.Updates;
using Tunnel.Protocol;
using Tunnel.Protocol.Transport;

namespace SageConnected.Relay.Tunnels;

/// <summary>
/// Atiende <c>wss://relay/agent/v1/connect</c>: autentica al agente, hace el saludo HELLO/HELLO_ACK,
/// registra la sesión (sustituyendo una anterior del mismo agente) y la mantiene hasta que se cierra.
/// </summary>
public sealed class AgentConnectionHandler
{
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    private readonly RelayStore _store;
    private readonly AgentSessionRegistry _sessions;
    private readonly RelayOptions _options;
    private readonly UpdateManifestProvider _updates;
    private readonly TimeProvider _time;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AgentConnectionHandler> _logger;
    private readonly ILogger _tunnelLogger;

    public AgentConnectionHandler(
        RelayStore store,
        AgentSessionRegistry sessions,
        RelayOptions options,
        UpdateManifestProvider updates,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILoggerFactory loggerFactory)
    {
        _store = store;
        _sessions = sessions;
        _options = options;
        _updates = updates;
        _time = time;
        _lifetime = lifetime;
        _logger = loggerFactory.CreateLogger<AgentConnectionHandler>();
        _tunnelLogger = loggerFactory.CreateLogger("SageConnected.Relay.Tunnel");
    }

    public async Task HandleAsync(HttpContext context)
    {
        string clientIp = ClientAddress.Get(context, _options);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string agentId = context.Request.Headers[ProtocolConstants.AgentIdHeader].ToString();
        string versionText = context.Request.Headers[ProtocolConstants.AgentVersionHeader].ToString();
        string? secret = BearerToken(context);

        AgentRecord? agent = string.IsNullOrEmpty(agentId) ? null : await _store.GetAgentAsync(agentId).ConfigureAwait(false);
        if (agent?.SecretHash is null || agent.SecretSalt is null || secret is null ||
            !Credentials.VerifySecret(secret, agent.SecretHash, agent.SecretSalt))
        {
            _logger.LogWarning("Autenticación de agente rechazada (agente '{AgentId}', origen {Client}).", Truncate(agentId), clientIp);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!agent.Enabled)
        {
            _logger.LogWarning("Conexión del agente desactivado {AgentId} rechazada (origen {Client}).", agentId, clientIp);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!Version.TryParse(versionText, out Version? version) || version < _options.MinimumAgentVersion)
        {
            _logger.LogWarning(
                "Agente {AgentId} con versión '{Version}' rechazado: la mínima es {MinVersion}.",
                agentId, Truncate(versionText), _options.MinimumAgentVersion);
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }

        using WebSocket webSocket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = TimeSpan.Zero, // El protocolo tiene su propio PING/PONG.
        }).ConfigureAwait(false);

        var channel = new WebSocketFrameChannel(webSocket);
        HelloMessage hello;
        try
        {
            hello = await Handshake.ReceiveAsync<HelloMessage>(channel, FrameType.Hello, HelloTimeout, context.RequestAborted)
                .ConfigureAwait(false);
            ValidateHello(hello, agentId);
        }
        catch (ProtocolException ex)
        {
            _logger.LogWarning("Saludo del agente {AgentId} rechazado ({Code}): {Message}", agentId, ex.Code, ex.Message);
            await TrySendErrorAndCloseAsync(channel, ex.Code, ex.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            _logger.LogInformation("El agente {AgentId} se desconectó durante el saludo: {Error}", agentId, ex.Message);
            return;
        }

        await RunSessionAsync(context, channel, agent, hello, clientIp).ConfigureAwait(false);
    }

    private async Task RunSessionAsync(HttpContext context, WebSocketFrameChannel channel, AgentRecord agent, HelloMessage hello, string clientIp)
    {
        UpdateManifest? manifest = _updates.GetCurrent();
        await channel.SendAsync(
            Frame.HelloAck(new HelloAckMessage(
                ProtocolConstants.ProtocolMajor,
                ProtocolConstants.ProtocolMinor,
                agent.DisplayName,
                manifest?.Version,
                _time.GetUtcNow())),
            context.RequestAborted).ConfigureAwait(false);

        var mux = new TunnelMultiplexer(channel, TunnelRole.Relay, new TunnelOptions
        {
            MaxStreams = _options.MaxStreamsPerAgent,
            OpenTimeout = TimeSpan.FromSeconds(_options.OpenTimeoutSeconds),
            StreamIdleTimeout = TimeSpan.FromMinutes(_options.StreamIdleTimeoutMinutes),
            TimeProvider = _time,
            Log = (level, message) => _tunnelLogger.Log(Map(level), "[agente {AgentId}] {Message}", agent.AgentId, message),
        });

        // IP real del agente (X-Real-IP si llega por un proxy de confianza): solo informativa.
        IPAddress? remoteAddress = IPAddress.TryParse(clientIp, out IPAddress? parsed) ? parsed : context.Connection.RemoteIpAddress;
        var session = new AgentSession(agent.AgentId, agent.DisplayName, hello, mux, remoteAddress, _time.GetUtcNow());
        AgentSession? replaced = _sessions.Register(session);
        if (replaced is not null)
        {
            _logger.LogWarning(
                "El agente {AgentId} abrió una conexión nueva desde {Client}: se cierra la anterior (conectada desde {Since:O}).",
                agent.AgentId, clientIp, replaced.ConnectedAt);
            _ = replaced.Mux.CloseAsync(ErrorCodes.Replaced, "Sustituida por una conexión nueva del mismo agente.");
        }

        _logger.LogInformation(
            "Agente {AgentId} ({DisplayName}) conectado desde {Client}: versión {Version}, equipo {Machine}, destino {Target}, última comprobación SQL: {SqlCheck}.",
            agent.AgentId, agent.DisplayName, clientIp, hello.Version, hello.MachineName, hello.Target,
            hello.LastSqlCheck is null ? "sin datos" : $"{(hello.LastSqlCheck.Ok ? "correcta" : "fallida")} ({hello.LastSqlCheck.Detail})");
        await _store.TouchAsync(agent.AgentId, _time.GetUtcNow(), hello.Version).ConfigureAwait(false);

        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.ApplicationStopping);
            await mux.RunAsync(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _sessions.Unregister(session);
            await _store.TouchAsync(agent.AgentId, _time.GetUtcNow(), null).ConfigureAwait(false);
            _logger.LogInformation("Agente {AgentId} desconectado: {Reason}.", agent.AgentId, mux.CloseReason);
        }
    }

    private static void ValidateHello(HelloMessage hello, string agentId)
    {
        if (hello.ProtocolMajor != ProtocolConstants.ProtocolMajor)
        {
            throw new ProtocolException(
                ErrorCodes.UnsupportedProtocol,
                $"Versión de protocolo {hello.ProtocolMajor}.{hello.ProtocolMinor} no soportada; el relay usa la {ProtocolConstants.ProtocolMajor}.x. Actualice el agente.");
        }

        if (!string.Equals(hello.AgentId, agentId, StringComparison.Ordinal))
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, "El agentId del HELLO no coincide con el de la cabecera.");
        }
    }

    private static async Task TrySendErrorAndCloseAsync(WebSocketFrameChannel channel, string code, string message)
    {
        try
        {
            await channel.SendAsync(Frame.Error(code, message), CancellationToken.None).ConfigureAwait(false);
            await channel.CloseAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // El agente ya se había desconectado.
        }
    }

    private static string? BearerToken(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }

    private static string Truncate(string value) => value.Length > 64 ? value[..64] : value;

    private static LogLevel Map(TunnelLogLevel level) => level switch
    {
        TunnelLogLevel.Warning => LogLevel.Warning,
        TunnelLogLevel.Information => LogLevel.Information,
        _ => LogLevel.Debug,
    };
}
