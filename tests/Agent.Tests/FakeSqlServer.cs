using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SageConnected.Agent.Tests;

/// <summary>
/// Servidor TCP de prueba en 127.0.0.1. Si lo primero que recibe una conexión es un PRELOGIN, responde
/// como un SQL Server 2019; con cualquier otro dato hace eco, precedido de su nombre si <c>tagResponses</c>
/// está activo (para saber a qué servidor llegó cada byte).
/// </summary>
internal sealed class FakeSqlServer : IAsyncDisposable
{
    /// <summary>Respuesta PRELOGIN de un SQL Server 2019 (15.0.2000.0, cifrado OFF).</summary>
    public static readonly byte[] PreloginResponse2019 = Convert.FromHexString(
        "0401002500000100" + "0000150006" + "01001B0001" + "02001C0001" + "03001D0000" + "FF" + "0F0007D00000" + "00" + "00");

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly byte[] _prefix;
    private readonly bool _tagResponses;
    private int _connections;

    public FakeSqlServer(string name, bool tagResponses = true)
    {
        Name = name;
        _tagResponses = tagResponses;
        _prefix = Encoding.ASCII.GetBytes(name + ":");
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public string Name { get; }

    public int Port { get; }

    /// <summary>Conexiones aceptadas hasta ahora.</summary>
    public int Connections => Volatile.Read(ref _connections);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(_cts.Token);
                Interlocked.Increment(ref _connections);
                _ = ServeAsync(socket);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Parada del servidor.
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        using (socket)
        {
            byte[] buffer = new byte[64 * 1024];
            bool first = true;
            try
            {
                while (true)
                {
                    int read = await socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token);
                    if (read == 0)
                    {
                        socket.Shutdown(SocketShutdown.Send);
                        return;
                    }

                    if (first && buffer[0] == 0x12 && read >= 8)
                    {
                        first = false;
                        await socket.SendAsync(PreloginResponse2019, SocketFlags.None, _cts.Token);
                        continue;
                    }

                    first = false;
                    if (_tagResponses)
                    {
                        await socket.SendAsync(_prefix, SocketFlags.None, _cts.Token);
                    }

                    await socket.SendAsync(buffer.AsMemory(0, read), SocketFlags.None, _cts.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Conexión cerrada.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _acceptLoop;
        _cts.Dispose();
    }
}
