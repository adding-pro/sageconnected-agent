using SageConnected.Relay.Data;
using SageConnected.Relay.Security;
using SageConnected.Relay.Tunnels;
using Tunnel.Protocol;

namespace SageConnected.Relay.Agents;

/// <summary>Código de alta recién emitido. Solo se muestra una vez: en la base de datos se guarda su hash.</summary>
public sealed record EnrollmentIssued(string EnrollmentCode, string EnrollmentCodeWithHost, DateTimeOffset ExpiresAt);

/// <summary>Resultado de un alta correcta.</summary>
public sealed record EnrollmentResult(string AgentId, string AgentSecret, string RelayHost);

/// <summary>Vista de un agente para la API de administración (sin secretos).</summary>
public sealed record AgentView(
    string AgentId,
    string DisplayName,
    int Port,
    IReadOnlyList<string> AllowedSources,
    bool Enabled,
    bool Enrolled,
    bool Online,
    int ActiveStreams,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeen,
    string? Version,
    DateTimeOffset? ConnectedSince,
    string? RemoteAddress,
    string? MachineName,
    string? Os,
    string? Target,
    SqlCheckResult? LastSqlCheck);

/// <summary>Error de validación que se devuelve como 400 al administrador.</summary>
public sealed class AdminValidationException : Exception
{
    public AdminValidationException(string message)
        : base(message)
    {
    }
}

/// <summary>Lógica de alta, baja y configuración de agentes.</summary>
public sealed class AgentAdminService : IDisposable
{
    private readonly RelayStore _store;
    private readonly AgentSessionRegistry _sessions;
    private readonly TunnelPortManager _ports;
    private readonly RelayOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentAdminService> _logger;
    private readonly SemaphoreSlim _createLock = new(1, 1);

    public AgentAdminService(
        RelayStore store,
        AgentSessionRegistry sessions,
        TunnelPortManager ports,
        RelayOptions options,
        TimeProvider time,
        ILogger<AgentAdminService> logger)
    {
        _store = store;
        _sessions = sessions;
        _ports = ports;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public async Task<(AgentView Agent, EnrollmentIssued Enrollment)> CreateAsync(string? displayName, int? port, IReadOnlyList<string>? allowedSources)
    {
        string name = ValidateDisplayName(displayName);
        IReadOnlyList<string> sources = ValidateSources(allowedSources);

        await _createLock.WaitAsync().ConfigureAwait(false);
        try
        {
            HashSet<int> used = await _store.GetUsedPortsAsync().ConfigureAwait(false);
            int assigned;
            if (port is { } requested)
            {
                if (requested < _options.PortRangeStart || requested > _options.PortRangeEnd)
                {
                    throw new AdminValidationException($"El puerto debe estar entre {_options.PortRangeStart} y {_options.PortRangeEnd}.");
                }

                if (used.Contains(requested))
                {
                    throw new AdminValidationException($"El puerto {requested} ya está asignado a otro agente.");
                }

                assigned = requested;
            }
            else
            {
                assigned = Enumerable.Range(_options.PortRangeStart, _options.PortRangeEnd - _options.PortRangeStart + 1)
                    .FirstOrDefault(p => !used.Contains(p));
                if (assigned == 0)
                {
                    throw new AdminValidationException("No quedan puertos libres en el rango configurado.");
                }
            }

            var agent = new AgentRecord(
                Credentials.GenerateAgentId(), name, assigned, sources, Enabled: true, _time.GetUtcNow(),
                LastSeen: null, LastVersion: null, SecretHash: null, SecretSalt: null);
            if (!await _store.CreateAgentAsync(agent).ConfigureAwait(false))
            {
                throw new AdminValidationException("No se pudo crear el agente (identificador o puerto duplicado).");
            }

            EnrollmentIssued enrollment = await IssueEnrollmentAsync(agent.AgentId).ConfigureAwait(false);
            _ports.Apply(agent);
            _logger.LogInformation("Agente {AgentId} ({DisplayName}) creado en el puerto {Port}.", agent.AgentId, name, assigned);
            return (ToView(agent), enrollment);
        }
        finally
        {
            _createLock.Release();
        }
    }

    public async Task<IReadOnlyList<AgentView>> ListAsync() =>
        (await _store.ListAgentsAsync().ConfigureAwait(false)).Select(ToView).ToList();

    public async Task<AgentView?> GetAsync(string agentId) =>
        await _store.GetAgentAsync(agentId).ConfigureAwait(false) is { } agent ? ToView(agent) : null;

    public async Task<AgentView?> UpdateAsync(string agentId, string? displayName, IReadOnlyList<string>? allowedSources)
    {
        AgentRecord? agent = await _store.GetAgentAsync(agentId).ConfigureAwait(false);
        if (agent is null)
        {
            return null;
        }

        string name = displayName is null ? agent.DisplayName : ValidateDisplayName(displayName);
        IReadOnlyList<string> sources = allowedSources is null ? agent.AllowedSources : ValidateSources(allowedSources);
        await _store.UpdateAgentAsync(agentId, name, sources).ConfigureAwait(false);
        AgentRecord updated = agent with { DisplayName = name, AllowedSources = sources };
        _ports.Apply(updated);
        _logger.LogInformation("Agente {AgentId} actualizado (orígenes permitidos: {Sources}).", agentId, string.Join(", ", sources));
        return ToView(updated);
    }

    public async Task<AgentView?> SetEnabledAsync(string agentId, bool enabled)
    {
        if (!await _store.SetEnabledAsync(agentId, enabled).ConfigureAwait(false))
        {
            return null;
        }

        AgentRecord agent = (await _store.GetAgentAsync(agentId).ConfigureAwait(false))!;
        _ports.Apply(agent);
        if (!enabled)
        {
            await _sessions.DisconnectAsync(agentId, ErrorCodes.Disabled, "El agente ha sido desactivado en el relay.").ConfigureAwait(false);
        }

        _logger.LogInformation("Agente {AgentId} {State}.", agentId, enabled ? "activado" : "desactivado");
        return ToView(agent);
    }

    public async Task<EnrollmentIssued?> RotateEnrollmentAsync(string agentId)
    {
        if (await _store.GetAgentAsync(agentId).ConfigureAwait(false) is null)
        {
            return null;
        }

        EnrollmentIssued issued = await IssueEnrollmentAsync(agentId).ConfigureAwait(false);
        _logger.LogInformation("Nuevo código de alta emitido para el agente {AgentId} (los anteriores quedan anulados).", agentId);
        return issued;
    }

    public async Task<bool> DeleteAsync(string agentId)
    {
        _ports.Remove(agentId);
        await _sessions.DisconnectAsync(agentId, ErrorCodes.Disabled, "El agente ha sido eliminado del relay.").ConfigureAwait(false);
        bool deleted = await _store.DeleteAgentAsync(agentId).ConfigureAwait(false);
        if (deleted)
        {
            _logger.LogInformation("Agente {AgentId} eliminado.", agentId);
        }

        return deleted;
    }

    /// <summary>
    /// Canjea un código de alta y emite un secreto nuevo para el agente. El secreto anterior (si
    /// lo había) deja de valer y su conexión activa se cierra.
    /// </summary>
    public async Task<EnrollmentResult?> EnrollAsync(string? enrollmentCode, string? machineName, string clientIp)
    {
        string? normalized = Credentials.NormalizeEnrollmentCode(enrollmentCode);
        string? agentId = normalized is null
            ? null
            : await _store.RedeemEnrollmentCodeAsync(Credentials.HashEnrollmentCode(normalized), _time.GetUtcNow()).ConfigureAwait(false);
        if (agentId is null)
        {
            _logger.LogWarning("Intento de alta con un código no válido, caducado o ya usado (origen {Client}).", clientIp);
            return null;
        }

        AgentRecord? agent = await _store.GetAgentAsync(agentId).ConfigureAwait(false);
        if (agent is null || !agent.Enabled)
        {
            _logger.LogWarning("Intento de alta del agente {AgentId}, que no existe o está desactivado (origen {Client}).", agentId, clientIp);
            return null;
        }

        string secret = Credentials.GenerateAgentSecret();
        (byte[] hash, byte[] salt) = Credentials.HashSecret(secret);
        await _store.SetSecretAsync(agentId, hash, salt).ConfigureAwait(false);
        await _sessions.DisconnectAsync(agentId, ErrorCodes.Replaced, "El agente se ha dado de alta de nuevo en otro equipo.").ConfigureAwait(false);

        string machine = string.IsNullOrWhiteSpace(machineName) ? "desconocido" : machineName.Trim();
        _logger.LogInformation("Alta completada del agente {AgentId} en el equipo {Machine} (origen {Client}).",
            agentId, machine.Length > 64 ? machine[..64] : machine, clientIp);
        return new EnrollmentResult(agentId, secret, _options.PublicBaseUrl);
    }

    public AgentView ToView(AgentRecord agent)
    {
        AgentSession? session = _sessions.Get(agent.AgentId);
        return new AgentView(
            agent.AgentId,
            agent.DisplayName,
            agent.Port,
            agent.AllowedSources,
            agent.Enabled,
            agent.Enrolled,
            Online: session is not null,
            ActiveStreams: session?.Mux.ActiveStreams ?? 0,
            agent.CreatedAt,
            LastSeen: session is not null ? _time.GetUtcNow() : agent.LastSeen,
            Version: session?.Hello.Version ?? agent.LastVersion,
            ConnectedSince: session?.ConnectedAt,
            RemoteAddress: session?.RemoteAddress?.ToString(),
            MachineName: session?.Hello.MachineName,
            Os: session?.Hello.Os,
            Target: session?.Hello.Target,
            LastSqlCheck: session?.Hello.LastSqlCheck);
    }

    private async Task<EnrollmentIssued> IssueEnrollmentAsync(string agentId)
    {
        string code = Credentials.GenerateEnrollmentCode();
        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset expires = now.AddDays(_options.EnrollmentCodeValidityDays);
        await _store.ReplaceEnrollmentCodeAsync(agentId, Credentials.HashEnrollmentCode(code), now, expires).ConfigureAwait(false);
        return new EnrollmentIssued(code, $"{code}@{RelayHostForCode()}", expires);
    }

    /// <summary>Servidor que acompaña al código: sin esquema si es https (el caso normal).</summary>
    public void Dispose() => _createLock.Dispose();

    private string RelayHostForCode()
    {
        var url = new Uri(_options.PublicBaseUrl);
        return url.Scheme == Uri.UriSchemeHttps ? url.Authority : url.GetLeftPart(UriPartial.Authority);
    }

    private static string ValidateDisplayName(string? displayName)
    {
        string name = displayName?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 100)
        {
            throw new AdminValidationException("displayName es obligatorio (máximo 100 caracteres).");
        }

        return name;
    }

    private static IReadOnlyList<string> ValidateSources(IReadOnlyList<string>? sources)
    {
        if (sources is null || sources.Count == 0)
        {
            throw new AdminValidationException("allowedSources debe contener al menos la IP del contenedor SageConnected del cliente.");
        }

        if (!SourceAllowList.TryParse(sources, out SourceAllowList? list, out string? error))
        {
            throw new AdminValidationException(error);
        }

        return list.Entries;
    }
}
