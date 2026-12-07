using System.Diagnostics;
using System.Net.Sockets;
using Tunnel.Protocol;

namespace SageConnected.Agent.Sql;

/// <summary>Resultado de comprobar el destino SQL.</summary>
public sealed record SqlProbeResult(bool Ok, string Detail, PreloginResponse? Server, TimeSpan Elapsed)
{
    public SqlCheckResult ToCheckResult(DateTimeOffset at) => new(Ok, at, Detail);
}

/// <summary>
/// Comprueba el destino SQL: conexión TCP + PRELOGIN, sin iniciar sesión. Solo lee la versión y la
/// política de cifrado del servidor; después cierra la conexión.
/// </summary>
public static class SqlServerProbe
{
    public static async Task<SqlProbeResult> CheckAsync(SqlTarget target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(target.Host, target.Port, cts.Token).ConfigureAwait(false);

            await socket.SendAsync(TdsPrelogin.BuildRequest(), SocketFlags.None, cts.Token).ConfigureAwait(false);
            byte[] response = await ReadPacketAsync(socket, cts.Token).ConfigureAwait(false);
            PreloginResponse server = TdsPrelogin.ParseResponse(response);
            return new SqlProbeResult(true, server.ToString(), server, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail($"Sin respuesta de {target.HostPort} en {timeout.TotalSeconds:F0} s.", stopwatch);
        }
        catch (SocketException ex)
        {
            return Fail($"No se pudo conectar a {target.HostPort}: {Describe(ex)}", stopwatch);
        }
        catch (FormatException ex)
        {
            return Fail($"{target.HostPort} respondió, pero no como un SQL Server: {ex.Message}", stopwatch);
        }
        catch (IOException ex)
        {
            return Fail($"Error de comunicación con {target.HostPort}: {ex.Message}", stopwatch);
        }
    }

    private static async Task<byte[]> ReadPacketAsync(Socket socket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        int received = 0;
        int expected = 8;
        while (received < expected)
        {
            int read = await socket.ReceiveAsync(buffer.AsMemory(received, expected - received), SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new FormatException("El servidor cerró la conexión sin responder.");
            }

            received += read;
            if (received >= 4 && expected == 8)
            {
                expected = TdsPrelogin.ReadPacketLength(buffer);
                if (expected < 8 || expected > buffer.Length)
                {
                    throw new FormatException("Longitud de paquete no válida.");
                }
            }
        }

        return buffer[..received];
    }

    private static string Describe(SocketException ex) => ex.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => "conexión rechazada (¿está el puerto TCP habilitado y el servicio SQL en marcha?)",
        SocketError.HostNotFound or SocketError.NoData => "no se encuentra el servidor (revise el nombre)",
        SocketError.TimedOut => "tiempo de espera agotado (¿cortafuegos?)",
        _ => ex.Message,
    };

    private static SqlProbeResult Fail(string detail, Stopwatch stopwatch) => new(false, detail, null, stopwatch.Elapsed);
}

/// <summary>Conexión al único destino SQL configurado. No acepta ningún otro destino.</summary>
public sealed class TargetConnector
{
    private readonly TimeSpan _timeout;

    public TargetConnector(SqlTarget target, TimeSpan timeout)
    {
        Target = target;
        _timeout = timeout;
    }

    public SqlTarget Target { get; }

    /// <summary>Abre una conexión TCP con el destino configurado (con timeout).</summary>
    public async Task<Socket> ConnectAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(Target.Host, Target.Port, cts.Token).ConfigureAwait(false);
            return socket;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"Sin respuesta del servidor SQL {Target.HostPort} en {_timeout.TotalSeconds:F0} s.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Motivo breve (para OPEN_FAIL y el registro de auditoría) de un fallo de conexión.</summary>
    internal static string DescribeFailure(Exception ex) => ex switch
    {
        SocketException se => $"no se pudo conectar con el servidor SQL ({se.SocketErrorCode})",
        TimeoutException => "tiempo de espera agotado al conectar con el servidor SQL",
        _ => "error al conectar con el servidor SQL",
    };
}
