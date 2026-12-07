using System.Buffers;
using System.Net.Sockets;

namespace Tunnel.Protocol;

/// <summary>Resultado de bombear un stream: bytes en cada sentido y motivo de cierre abrupto, si lo hubo.</summary>
/// <param name="BytesFromTunnel">Bytes recibidos del túnel y escritos en el socket local.</param>
/// <param name="BytesToTunnel">Bytes leídos del socket local y enviados por el túnel.</param>
/// <param name="AbortReason"><c>null</c> si ambos sentidos terminaron con un cierre ordenado.</param>
public sealed record PumpResult(long BytesFromTunnel, long BytesToTunnel, string? AbortReason)
{
    public bool Clean => AbortReason is null;
}

/// <summary>
/// Copia bytes en ambos sentidos entre un socket TCP local y un <see cref="TunnelStream"/>,
/// sin interpretarlos. Respeta el semicierre (FIN) en ambos sentidos y convierte un cierre
/// abrupto del túnel en un RST del socket, y viceversa.
/// </summary>
public static class StreamPump
{
    public static async Task<PumpResult> RunAsync(Socket socket, TunnelStream tunnel, CancellationToken cancellationToken)
    {
        await using var network = new NetworkStream(socket, ownsSocket: false);
        await using CancellationTokenRegistration registration =
            cancellationToken.Register(() => tunnel.Abort("cierre del servicio"));

        Task<long> toTunnel = CopySocketToTunnelAsync(network, tunnel);
        Task<long> fromTunnel = CopyTunnelToSocketAsync(tunnel, network, socket);
        await Task.WhenAll(toTunnel, fromTunnel).ConfigureAwait(false);

        socket.Dispose();
        return new PumpResult(await fromTunnel.ConfigureAwait(false), await toTunnel.ConfigureAwait(false), tunnel.AbortReason);
    }

    private static async Task<long> CopySocketToTunnelAsync(NetworkStream network, TunnelStream tunnel)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ProtocolConstants.MaxDataPayload);
        long total = 0;
        try
        {
            while (true)
            {
                int read = await network.ReadAsync(buffer.AsMemory(0, ProtocolConstants.MaxDataPayload)).ConfigureAwait(false);
                if (read == 0)
                {
                    // El extremo TCP local cerró su envío: se propaga como FIN.
                    await tunnel.CompleteWritesAsync().ConfigureAwait(false);
                    return total;
                }

                await tunnel.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            tunnel.Abort("conexión TCP local cerrada de forma abrupta");
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<long> CopyTunnelToSocketAsync(TunnelStream tunnel, NetworkStream network, Socket socket)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ProtocolConstants.MaxDataPayload);
        long total = 0;
        try
        {
            while (true)
            {
                int read = await tunnel.ReadAsync(buffer.AsMemory(0, ProtocolConstants.MaxDataPayload)).ConfigureAwait(false);
                if (read == 0)
                {
                    // El otro extremo del túnel envió FIN: se cierra el envío del socket local.
                    TryShutdownSend(socket);
                    return total;
                }

                await network.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                total += read;
            }
        }
        catch (TunnelStreamAbortedException)
        {
            CloseWithReset(socket);
            return total;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            tunnel.Abort("error al escribir en la conexión TCP local");
            CloseWithReset(socket);
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void TryShutdownSend(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // El socket ya estaba cerrado.
        }
    }

    /// <summary>Cierra el socket con RST (linger 0) para que el otro extremo vea un cierre abrupto.</summary>
    public static void CloseWithReset(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Ya cerrado.
        }

        socket.Dispose();
    }
}
