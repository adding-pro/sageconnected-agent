using System.Buffers;
using System.Net.WebSockets;

namespace Tunnel.Protocol.Transport;

/// <summary>
/// Canal de tramas sobre un WebSocket: cada trama es exactamente un mensaje binario.
/// Rechaza mensajes de texto y mensajes mayores que <see cref="ProtocolConstants.MaxFrameSize"/>.
/// </summary>
public sealed class WebSocketFrameChannel : IFrameChannel
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly WebSocket _webSocket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _receiveBuffer = new byte[ProtocolConstants.MaxFrameSize];

    public WebSocketFrameChannel(WebSocket webSocket)
    {
        _webSocket = webSocket;
    }

    public async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        int length = FrameCodec.GetEncodedLength(frame);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            FrameCodec.Encode(frame, buffer);
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _webSocket.SendAsync(
                    buffer.AsMemory(0, length),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        int count = 0;
        while (true)
        {
            if (count == _receiveBuffer.Length)
            {
                throw new ProtocolException(
                    ErrorCodes.InvalidFrame,
                    $"Mensaje WebSocket mayor que el máximo permitido ({ProtocolConstants.MaxFrameSize} bytes).");
            }

            ValueWebSocketReceiveResult result = await _webSocket
                .ReceiveAsync(_receiveBuffer.AsMemory(count), cancellationToken)
                .ConfigureAwait(false);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (result.MessageType != WebSocketMessageType.Binary)
            {
                throw new ProtocolException(ErrorCodes.InvalidFrame, "Solo se admiten mensajes WebSocket binarios.");
            }

            count += result.Count;
            if (result.EndOfMessage)
            {
                break;
            }
        }

        // Copia propia: la trama puede quedar en una cola mientras se reutiliza el buffer de recepción.
        byte[] message = _receiveBuffer.AsSpan(0, count).ToArray();
        return FrameCodec.Decode(message);
    }

    public async Task CloseAsync(string reason, CancellationToken cancellationToken)
    {
        if (_webSocket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CloseTimeout);
        try
        {
            await _sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                // Solo se envía el cierre: no se espera la respuesta para no bloquear al lector.
                string description = reason.Length > 100 ? reason[..100] : reason;
                await _webSocket
                    .CloseOutputAsync(WebSocketCloseStatus.NormalClosure, description, timeout.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            _webSocket.Abort();
        }
    }

    public ValueTask DisposeAsync()
    {
        _webSocket.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
