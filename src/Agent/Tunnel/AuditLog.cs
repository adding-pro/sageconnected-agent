using System.Globalization;
using Serilog;

namespace SageConnected.Agent.Tunnel;

/// <summary>
/// Registro de auditoría local: una línea por cada conexión que atraviesa el túnel. Nunca contiene
/// datos de la conexión, solo horas, duración, bytes y resultado.
/// </summary>
public interface IAuditLog
{
    /// <param name="streamId">Identificador del stream en la conexión con el relay.</param>
    /// <param name="openedAt">Apertura.</param>
    /// <param name="closedAt">Cierre.</param>
    /// <param name="bytesIn">Bytes recibidos del relay y entregados al servidor SQL.</param>
    /// <param name="bytesOut">Bytes recibidos del servidor SQL y enviados al relay.</param>
    /// <param name="result">Resultado (ok, rechazado: motivo, cerrado: motivo).</param>
    void RecordStream(uint streamId, DateTimeOffset openedAt, DateTimeOffset closedAt, long bytesIn, long bytesOut, string result);
}

/// <summary>Auditoría en ficheros diarios audit-AAAAMMDD.log (se conservan 365 días).</summary>
public sealed class FileAuditLog : IAuditLog, IDisposable
{
    private readonly Serilog.Core.Logger _logger;

    public FileAuditLog(string logDirectory)
    {
        _logger = new LoggerConfiguration()
            .WriteTo.File(
                Path.Combine(logDirectory, "audit-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 365,
                outputTemplate: "{Message:l}{NewLine}",
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();
    }

    public void RecordStream(uint streamId, DateTimeOffset openedAt, DateTimeOffset closedAt, long bytesIn, long bytesOut, string result)
    {
        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"apertura={openedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff zzz} cierre={closedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff zzz} " +
            $"duracion_ms={(long)(closedAt - openedAt).TotalMilliseconds} stream={streamId} bytes_entrada={bytesIn} bytes_salida={bytesOut} " +
            $"resultado=\"{result.Replace('"', '\'')}\"");
        _logger.Information(line);
    }

    public void Dispose() => _logger.Dispose();
}
