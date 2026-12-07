using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol;

/// <summary>Ayudas para el saludo inicial HELLO / HELLO_ACK.</summary>
public static class Handshake
{
    /// <summary>
    /// Espera la primera trama del canal. Si es ERROR, se lanza <see cref="ProtocolException"/> con su código;
    /// si es de otro tipo distinto del esperado, también.
    /// </summary>
    public static async Task<T> ReceiveAsync<T>(IFrameChannel channel, FrameType expected, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        Frame? received;
        try
        {
            received = await channel.ReceiveAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProtocolException(ErrorCodes.Timeout, $"No se recibió {expected} a tiempo.");
        }

        if (received is not { } frame)
        {
            throw new ProtocolException(ErrorCodes.UnexpectedFrame, $"La conexión se cerró antes de recibir {expected}.");
        }

        if (frame.Type == FrameType.Error)
        {
            ErrorMessage error = ControlMessages.Deserialize<ErrorMessage>(frame.Payload);
            throw new ProtocolException(error.Code, error.Message);
        }

        if (frame.Type != expected)
        {
            throw new ProtocolException(ErrorCodes.UnexpectedFrame, $"Se esperaba {expected} y se recibió {frame.Type}.");
        }

        return ControlMessages.Deserialize<T>(frame.Payload);
    }
}
