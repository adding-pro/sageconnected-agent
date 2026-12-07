using System.Net;
using Tunnel.Protocol;

namespace SageConnected.Relay.Tunnels;

/// <summary>Conexión activa de un agente.</summary>
public sealed class AgentSession
{
    public AgentSession(string agentId, string displayName, HelloMessage hello, TunnelMultiplexer mux, IPAddress? remoteAddress, DateTimeOffset connectedAt)
    {
        AgentId = agentId;
        DisplayName = displayName;
        Hello = hello;
        Mux = mux;
        RemoteAddress = remoteAddress;
        ConnectedAt = connectedAt;
    }

    public string AgentId { get; }

    public string DisplayName { get; }

    public HelloMessage Hello { get; }

    public TunnelMultiplexer Mux { get; }

    public IPAddress? RemoteAddress { get; }

    public DateTimeOffset ConnectedAt { get; }
}

/// <summary>Sesiones activas: como máximo una por agente (una nueva sustituye a la anterior).</summary>
public sealed class AgentSessionRegistry
{
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>Registra la sesión y devuelve la que sustituye, si había una.</summary>
    public AgentSession? Register(AgentSession session)
    {
        lock (_lock)
        {
            _sessions.TryGetValue(session.AgentId, out AgentSession? previous);
            _sessions[session.AgentId] = session;
            return previous;
        }
    }

    /// <summary>Elimina la sesión solo si sigue siendo la actual (no borra a su sustituta).</summary>
    public void Unregister(AgentSession session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(session.AgentId, out AgentSession? current) && ReferenceEquals(current, session))
            {
                _sessions.Remove(session.AgentId);
            }
        }
    }

    public AgentSession? Get(string agentId)
    {
        lock (_lock)
        {
            return _sessions.GetValueOrDefault(agentId);
        }
    }

    /// <summary>Cierra la sesión del agente, si la hay, enviándole un ERROR con el motivo.</summary>
    public async Task DisconnectAsync(string agentId, string code, string message)
    {
        AgentSession? session = Get(agentId);
        if (session is not null)
        {
            await session.Mux.CloseAsync(code, message).ConfigureAwait(false);
        }
    }
}
