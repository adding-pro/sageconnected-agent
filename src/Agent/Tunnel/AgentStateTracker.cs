using System.Text.Json;
using Tunnel.Protocol;

namespace SageConnected.Agent.Tunnel;

/// <summary>Estado en tiempo de ejecución que muestra "SageConnectedAgent.exe status". Sin secretos.</summary>
public sealed class AgentRuntimeState
{
    public string Version { get; set; } = AgentInfo.VersionText;

    public int ProcessId { get; set; } = Environment.ProcessId;

    public string RelayUrl { get; set; } = string.Empty;

    public string Target { get; set; } = string.Empty;

    /// <summary>conectando, conectado, desconectado, credenciales rechazadas, actualización necesaria o detenido.</summary>
    public string Connection { get; set; } = "iniciando";

    public DateTimeOffset? ConnectedSince { get; set; }

    public string? DisplayName { get; set; }

    public string? LatestAgentVersion { get; set; }

    public SqlCheckResult? LastSqlCheck { get; set; }

    public int ActiveStreams { get; set; }

    public long TotalStreams { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset? LastErrorAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Mantiene el estado y lo vuelca a state.json (como mucho cada 2 s, o al momento en los cambios de conexión).
/// </summary>
public sealed class AgentStateTracker : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly AgentRuntimeState _state = new();
    private readonly ITimer? _flushTimer;
    private bool _dirty;

    public AgentStateTracker(string? stateFilePath, TimeProvider time, AgentRuntimeSettings settings)
    {
        _path = stateFilePath;
        _time = time;
        _state.RelayUrl = settings.RelayUrl.ToString();
        _state.Target = settings.Target.ToString();
        if (_path is not null)
        {
            _flushTimer = time.CreateTimer(_ => Flush(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    public AgentRuntimeState Snapshot()
    {
        lock (_lock)
        {
            return JsonSerializer.Deserialize<AgentRuntimeState>(JsonSerializer.Serialize(_state, JsonOptions), JsonOptions)!;
        }
    }

    public void SetConnecting() => Update(s => s.Connection = "conectando", immediate: true);

    public void SetConnected(HelloAckMessage ack) => Update(
        s =>
        {
            s.Connection = "conectado";
            s.ConnectedSince = _time.GetUtcNow();
            s.DisplayName = ack.DisplayName;
            s.LatestAgentVersion = ack.LatestAgentVersion;
        },
        immediate: true);

    public void SetDisconnected(string? reason) => Update(
        s =>
        {
            s.Connection = "desconectado";
            s.ConnectedSince = null;
            SetErrorCore(s, reason ?? "conexión cerrada");
        },
        immediate: true);

    public void SetError(string connection, string message) => Update(
        s =>
        {
            s.Connection = connection;
            s.ConnectedSince = null;
            SetErrorCore(s, message);
        },
        immediate: true);

    public void SetSqlCheck(SqlCheckResult check) => Update(s => s.LastSqlCheck = check, immediate: false);

    public void StreamOpened() => Update(
        s =>
        {
            s.ActiveStreams++;
            s.TotalStreams++;
        },
        immediate: false);

    public void StreamClosed() => Update(s => s.ActiveStreams = Math.Max(0, s.ActiveStreams - 1), immediate: false);

    public void SetStopped() => Update(
        s =>
        {
            s.Connection = "detenido";
            s.ConnectedSince = null;
            s.ActiveStreams = 0;
        },
        immediate: true);

    /// <summary>Lee el estado escrito por el servicio (para el comando status).</summary>
    public static AgentRuntimeState? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AgentRuntimeState>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        Flush();
    }

    private void Update(Action<AgentRuntimeState> change, bool immediate)
    {
        lock (_lock)
        {
            change(_state);
            _state.UpdatedAt = _time.GetUtcNow();
            _dirty = true;
        }

        if (immediate)
        {
            Flush();
        }
    }

    private void SetErrorCore(AgentRuntimeState state, string message)
    {
        state.LastError = message;
        state.LastErrorAt = _time.GetUtcNow();
    }

    private void Flush()
    {
        if (_path is null)
        {
            return;
        }

        string json;
        lock (_lock)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            json = JsonSerializer.Serialize(_state, JsonOptions);
        }

        try
        {
            string temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // El estado es informativo: un fallo al escribirlo no debe afectar al túnel.
        }
    }
}
