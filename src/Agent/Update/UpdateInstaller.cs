using System.Text.Json;
using Microsoft.Extensions.Logging;
using SageConnected.Agent.Config;

namespace SageConnected.Agent.Update;

/// <summary>Estado de una actualización en curso (updates\update-state.json).</summary>
public sealed class UpdateState
{
    /// <summary>"pendiente" (esperando confirmación) o "revertida".</summary>
    public string Status { get; set; } = string.Empty;

    public string PreviousVersion { get; set; } = string.Empty;

    public string NewVersion { get; set; } = string.Empty;

    public DateTimeOffset SwappedAt { get; set; }

    /// <summary>Versión que falló y no se volverá a instalar automáticamente.</summary>
    public string? BlockedVersion { get; set; }
}

/// <summary>Qué hacer al arrancar según el estado de la última actualización.</summary>
public enum UpdateStartupDecision
{
    /// <summary>Nada pendiente.</summary>
    None,

    /// <summary>Esta versión acaba de instalarse: debe conectar con el relay antes del plazo.</summary>
    AwaitingConfirmation,

    /// <summary>La versión nueva no se confirmó a tiempo y se ha restaurado la anterior: hay que reiniciar.</summary>
    RolledBack,
}

/// <summary>
/// Sustituye el ejecutable por una versión ya verificada y la revierte si no arranca y conecta en
/// 2 minutos. En Windows un ejecutable en uso no se puede sobrescribir, pero sí renombrar: el actual
/// pasa a .old, el nuevo ocupa su lugar y el servicio se reinicia.
/// </summary>
public sealed class UpdateInstaller
{
    public static readonly TimeSpan ConfirmationWindow = TimeSpan.FromMinutes(2);

    private const string Pending = "pendiente";
    private const string RolledBack = "revertida";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly AgentPaths _paths;
    private readonly string _executable;
    private readonly ILogger<UpdateInstaller> _logger;
    private readonly TimeProvider _time;

    public UpdateInstaller(AgentPaths paths, ILogger<UpdateInstaller> logger, TimeProvider time, string? executablePath = null)
    {
        _paths = paths;
        _logger = logger;
        _time = time;
        _executable = executablePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("No se conoce la ruta del ejecutable.");
    }

    private string OldExecutable => _executable + ".old";

    private string FailedExecutable => _executable + ".failed";

    /// <summary>Plazo para confirmar la versión recién instalada.</summary>
    public DateTimeOffset? ConfirmationDeadline => ReadState() is { Status: Pending } state ? state.SwappedAt + ConfirmationWindow : null;

    /// <summary>Indica si una versión falló antes y no debe reintentarse automáticamente.</summary>
    public bool IsBlocked(Version version) =>
        ReadState()?.BlockedVersion is { } blocked && Version.TryParse(blocked, out Version? v) &&
        AgentInfo.Normalize(v) == AgentInfo.Normalize(version);

    /// <summary>Instala un ejecutable ya verificado (SHA-256 y firma). Después hay que reiniciar el servicio.</summary>
    public void ApplyStaged(string stagedExecutable, Version newVersion, Version currentVersion)
    {
        if (File.Exists(OldExecutable))
        {
            File.Delete(OldExecutable);
        }

        File.Move(_executable, OldExecutable);
        try
        {
            File.Copy(stagedExecutable, _executable, overwrite: false);
        }
        catch
        {
            File.Move(OldExecutable, _executable);
            throw;
        }

        File.Delete(stagedExecutable);
        WriteState(new UpdateState
        {
            Status = Pending,
            PreviousVersion = currentVersion.ToString(3),
            NewVersion = newVersion.ToString(3),
            SwappedAt = _time.GetUtcNow(),
        });
        _logger.LogInformation("Ejecutable sustituido por la versión {Version}; la anterior se conserva para poder revertir.", newVersion.ToString(3));
    }

    /// <summary>Se llama al arrancar el servicio.</summary>
    public UpdateStartupDecision OnStartup(Version currentVersion)
    {
        UpdateState? state = ReadState();
        if (state?.Status != Pending)
        {
            return UpdateStartupDecision.None;
        }

        if (!Version.TryParse(state.NewVersion, out Version? newVersion) || AgentInfo.Normalize(newVersion) != AgentInfo.Normalize(currentVersion))
        {
            // Arranca otra versión (por ejemplo la anterior tras una reversión manual): nada que confirmar.
            ClearPending(state);
            return UpdateStartupDecision.None;
        }

        if (_time.GetUtcNow() - state.SwappedAt > ConfirmationWindow)
        {
            Rollback("la versión nueva no conectó con el relay a tiempo (varios intentos de arranque)");
            return UpdateStartupDecision.RolledBack;
        }

        _logger.LogInformation(
            "Versión {Version} recién instalada: debe conectar con el relay antes de {Deadline:HH:mm:ss} o se revertirá.",
            state.NewVersion, (state.SwappedAt + ConfirmationWindow).ToLocalTime());
        return UpdateStartupDecision.AwaitingConfirmation;
    }

    /// <summary>La versión nueva ha conectado: se da por buena y se borra la anterior.</summary>
    public void Confirm()
    {
        UpdateState? state = ReadState();
        if (state?.Status != Pending)
        {
            return;
        }

        TryDelete(OldExecutable);
        ClearPending(state);
        _logger.LogInformation("Actualización a la versión {Version} confirmada.", state.NewVersion);
    }

    /// <summary>Restaura el ejecutable anterior y bloquea la versión que ha fallado.</summary>
    public void Rollback(string reason)
    {
        UpdateState? state = ReadState();
        if (!File.Exists(OldExecutable))
        {
            _logger.LogError("No se puede revertir la actualización: falta {Old}.", OldExecutable);
            return;
        }

        TryDelete(FailedExecutable);
        File.Move(_executable, FailedExecutable);
        File.Move(OldExecutable, _executable);
        WriteState(new UpdateState
        {
            Status = RolledBack,
            PreviousVersion = state?.PreviousVersion ?? string.Empty,
            NewVersion = state?.NewVersion ?? string.Empty,
            SwappedAt = state?.SwappedAt ?? _time.GetUtcNow(),
            BlockedVersion = state?.NewVersion,
        });
        _logger.LogError(
            "Actualización a {NewVersion} revertida ({Reason}). Se vuelve a la versión {PreviousVersion} y no se reintentará esa versión.",
            state?.NewVersion, reason, state?.PreviousVersion);
    }

    public UpdateState? ReadState()
    {
        try
        {
            return File.Exists(_paths.UpdateStateFile)
                ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(_paths.UpdateStateFile), JsonOptions)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void ClearPending(UpdateState state) =>
        WriteState(new UpdateState { Status = string.Empty, BlockedVersion = state.BlockedVersion });

    private void WriteState(UpdateState state)
    {
        Directory.CreateDirectory(_paths.UpdateDirectory);
        File.WriteAllText(_paths.UpdateStateFile, JsonSerializer.Serialize(state, JsonOptions));
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Se reintentará en la próxima actualización.
        }
    }
}
