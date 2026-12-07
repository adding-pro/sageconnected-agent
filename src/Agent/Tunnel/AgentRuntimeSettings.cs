using SageConnected.Agent.Config;
using SageConnected.Agent.Sql;

namespace SageConnected.Agent.Tunnel;

/// <summary>
/// Ajustes efectivos del túnel, ya con el secreto descifrado. <see cref="ToString"/> nunca incluye el secreto.
/// </summary>
public sealed class AgentRuntimeSettings
{
    public required Uri RelayUrl { get; init; }

    public required string AgentId { get; init; }

    public required string AgentSecret { get; init; }

    /// <summary>Único destino SQL. No hay forma de que el relay indique otro.</summary>
    public required SqlTarget Target { get; init; }

    public Uri? ProxyUrl { get; init; }

    /// <summary>Solo para pruebas locales: permite http/ws y desactiva la validación TLS.</summary>
    public bool InsecureDev { get; init; }

    public int MaxStreams { get; init; } = 32;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    public bool AutoUpdate { get; init; } = true;

    public static AgentRuntimeSettings FromConfig(AgentConfig config, string secret, bool insecureDev) => new()
    {
        RelayUrl = RelayHttp.NormalizeRelayUrl(config.RelayUrl, insecureDev),
        AgentId = config.AgentId,
        AgentSecret = secret,
        Target = config.GetTarget(),
        ProxyUrl = string.IsNullOrWhiteSpace(config.ProxyUrl) ? null : new Uri(config.ProxyUrl),
        InsecureDev = insecureDev,
        MaxStreams = config.MaxStreams,
        ConnectTimeout = TimeSpan.FromSeconds(config.ConnectTimeoutSeconds),
        StreamIdleTimeout = TimeSpan.FromMinutes(config.StreamIdleTimeoutMinutes),
        AutoUpdate = config.AutoUpdate,
    };

    public override string ToString() => $"agente {AgentId}, relay {RelayUrl}, destino {Target}";
}
