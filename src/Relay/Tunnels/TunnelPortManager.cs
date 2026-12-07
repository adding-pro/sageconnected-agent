using System.Net;
using System.Net.Sockets;
using SageConnected.Relay.Data;
using Tunnel.Protocol;

namespace SageConnected.Relay.Tunnels;

/// <summary>
/// Abre un puerto TCP por agente habilitado, solo en la IP interna configurada. Cada conexión entrante
/// se comprueba contra la lista de orígenes del agente y, si es válida, se convierte en un stream del túnel.
/// </summary>
public sealed class TunnelPortManager : IHostedService, IDisposable
{
    private readonly RelayStore _store;
    private readonly AgentSessionRegistry _sessions;
    private readonly RelayOptions _options;
    private readonly ILogger<TunnelPortManager> _logger;
    private readonly Dictionary<string, PortListener> _listeners = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stopping = new();

    public TunnelPortManager(RelayStore store, AgentSessionRegistry sessions, RelayOptions options, ILogger<TunnelPortManager> logger)
    {
        _store = store;
        _sessions = sessions;
        _options = options;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (AgentRecord agent in await _store.ListAgentsAsync().ConfigureAwait(false))
        {
            Apply(agent);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        lock (_lock)
        {
            foreach (PortListener listener in _listeners.Values)
            {
                listener.Dispose();
            }

            _listeners.Clear();
        }

        return Task.CompletedTask;
    }

    public void Dispose() => _stopping.Dispose();

    /// <summary>Abre, actualiza o cierra el puerto del agente según su estado actual.</summary>
    public void Apply(AgentRecord agent)
    {
        lock (_lock)
        {
            if (_listeners.TryGetValue(agent.AgentId, out PortListener? existing))
            {
                if (agent.Enabled && existing.Port == agent.Port)
                {
                    existing.UpdateAllowList(agent.AllowedSources);
                    return;
                }

                existing.Dispose();
                _listeners.Remove(agent.AgentId);
            }

            if (!agent.Enabled)
            {
                return;
            }

            if (!SourceAllowList.TryParse(agent.AllowedSources, out SourceAllowList? allowList, out string? error))
            {
                _logger.LogError("No se abre el puerto del agente {AgentId}: lista de orígenes no válida ({Error}).", agent.AgentId, error);
                return;
            }

            var listener = new PortListener(this, agent.AgentId, agent.Port, allowList);
            try
            {
                listener.Start(_options.TunnelAddress);
                _listeners[agent.AgentId] = listener;
                _logger.LogInformation(
                    "Puerto de túnel {Address}:{Port} abierto para el agente {AgentId} (orígenes permitidos: {Sources}).",
                    _options.TunnelAddress, agent.Port, agent.AgentId, string.Join(", ", allowList.Entries));
            }
            catch (SocketException ex)
            {
                _logger.LogError(
                    "No se pudo abrir el puerto {Address}:{Port} del agente {AgentId}: {Error}",
                    _options.TunnelAddress, agent.Port, agent.AgentId, ex.Message);
            }
        }
    }

    /// <summary>Cierra el puerto del agente (baja o desactivación).</summary>
    public void Remove(string agentId)
    {
        lock (_lock)
        {
            if (_listeners.Remove(agentId, out PortListener? listener))
            {
                listener.Dispose();
                _logger.LogInformation("Puerto de túnel {Port} del agente {AgentId} cerrado.", listener.Port, agentId);
            }
        }
    }

    /// <summary>Indica si el puerto del agente está abierto.</summary>
    public bool IsListening(string agentId)
    {
        lock (_lock)
        {
            return _listeners.ContainsKey(agentId);
        }
    }

    private async Task HandleConnectionAsync(PortListener listener, Socket socket)
    {
        IPAddress remote = SourceAllowList.Normalize(((IPEndPoint)socket.RemoteEndPoint!).Address);
        if (!listener.AllowList.Contains(remote))
        {
            _logger.LogWarning(
                "Conexión rechazada en el puerto {Port} (agente {AgentId}) desde {Remote}: origen no autorizado.",
                listener.Port, listener.AgentId, remote);
            StreamPump.CloseWithReset(socket);
            return;
        }

        AgentSession? session = _sessions.Get(listener.AgentId);
        if (session is null)
        {
            _logger.LogInformation(
                "Conexión al puerto {Port} desde {Remote} cerrada: el agente {AgentId} está desconectado.",
                listener.Port, remote, listener.AgentId);
            StreamPump.CloseWithReset(socket);
            return;
        }

        socket.NoDelay = true;
        TunnelStream stream;
        try
        {
            stream = await session.Mux.OpenStreamAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TunnelOpenException or OperationCanceledException)
        {
            _logger.LogWarning(
                "No se pudo abrir un stream hacia el agente {AgentId} para {Remote}: {Error}", listener.AgentId, remote, ex.Message);
            StreamPump.CloseWithReset(socket);
            return;
        }

        _logger.LogDebug("Stream {StreamId} abierto: {Remote} → agente {AgentId}.", stream.Id, remote, listener.AgentId);
        PumpResult result = await StreamPump.RunAsync(socket, stream, _stopping.Token).ConfigureAwait(false);
        _logger.LogInformation(
            "Stream {StreamId} del agente {AgentId} cerrado: {Duration} ms, {BytesToAgent} bytes hacia el agente, {BytesFromAgent} bytes desde el agente, resultado: {Result}.",
            stream.Id, listener.AgentId, (long)(DateTimeOffset.UtcNow - stream.OpenedAt).TotalMilliseconds,
            result.BytesToTunnel, result.BytesFromTunnel, result.AbortReason ?? "ok");
    }

    private sealed class PortListener : IDisposable
    {
        private readonly TunnelPortManager _owner;
        private readonly CancellationTokenSource _cts = new();
        private TcpListener? _listener;
        private volatile SourceAllowList _allowList;

        public PortListener(TunnelPortManager owner, string agentId, int port, SourceAllowList allowList)
        {
            _owner = owner;
            AgentId = agentId;
            Port = port;
            _allowList = allowList;
        }

        public string AgentId { get; }

        public int Port { get; }

        public SourceAllowList AllowList => _allowList;

        public void Start(IPAddress address)
        {
            _listener = new TcpListener(address, Port);
            _listener.Start();
            _ = AcceptLoopAsync(_listener, _cts.Token);
        }

        public void UpdateAllowList(IReadOnlyList<string> entries)
        {
            if (SourceAllowList.TryParse(entries, out SourceAllowList? list, out _))
            {
                _allowList = list;
            }
        }

        public void Stop()
        {
            _cts.Cancel();
            _listener?.Stop();
        }

        public void Dispose()
        {
            Stop();
            _listener?.Dispose();
            _cts.Dispose();
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = Task.Run(() => HandleSafelyAsync(socket), CancellationToken.None);
            }
        }

        private async Task HandleSafelyAsync(Socket socket)
        {
            try
            {
                await _owner.HandleConnectionAsync(this, socket).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                _owner._logger.LogWarning("Error en una conexión del puerto {Port}: {Error}", Port, ex.Message);
                socket.Dispose();
            }
        }
    }
}
