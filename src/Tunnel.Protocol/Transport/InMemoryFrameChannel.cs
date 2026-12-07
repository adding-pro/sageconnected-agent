using System.Threading.Channels;

namespace Tunnel.Protocol.Transport;

/// <summary>
/// Par de canales en memoria conectados entre sí. Se usa en pruebas y diagnósticos para ejercitar
/// el protocolo sin red. Cada trama se codifica y decodifica igual que en el WebSocket real.
/// </summary>
public sealed class InMemoryFrameChannel : IFrameChannel
{
    private readonly Channel<byte[]> _incoming;
    private readonly Channel<byte[]> _outgoing;

    private InMemoryFrameChannel(Channel<byte[]> incoming, Channel<byte[]> outgoing)
    {
        _incoming = incoming;
        _outgoing = outgoing;
    }

    /// <summary>Crea dos extremos conectados. La capacidad limita las tramas en tránsito.</summary>
    public static (InMemoryFrameChannel A, InMemoryFrameChannel B) CreatePair(int capacity = 64)
    {
        var options = new BoundedChannelOptions(capacity) { SingleReader = true };
        var aToB = Channel.CreateBounded<byte[]>(options);
        var bToA = Channel.CreateBounded<byte[]>(options);
        return (new InMemoryFrameChannel(bToA, aToB), new InMemoryFrameChannel(aToB, bToA));
    }

    /// <summary>Envía bytes arbitrarios (para probar tramas no válidas).</summary>
    public ValueTask SendRawAsync(byte[] message, CancellationToken cancellationToken) =>
        _outgoing.Writer.WriteAsync(message, cancellationToken);

    public async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        try
        {
            await _outgoing.Writer.WriteAsync(FrameCodec.Encode(frame), cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException("Canal en memoria cerrado.", ex);
        }
    }

    public async ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_incoming.Reader.TryRead(out byte[]? message))
            {
                return FrameCodec.Decode(message);
            }
        }

        return null;
    }

    public Task CloseAsync(string reason, CancellationToken cancellationToken)
    {
        _outgoing.Writer.TryComplete();
        return Task.CompletedTask;
    }

    /// <summary>Simula una caída de la conexión: ambos sentidos se cierran a la vez.</summary>
    public void Abort()
    {
        _outgoing.Writer.TryComplete();
        _incoming.Writer.TryComplete();
    }

    public ValueTask DisposeAsync()
    {
        Abort();
        return ValueTask.CompletedTask;
    }
}
