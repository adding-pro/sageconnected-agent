namespace Tunnel.Protocol.Transport;

/// <summary>
/// Canal bidireccional de tramas. La implementación real usa un WebSocket; las pruebas usan
/// <see cref="InMemoryFrameChannel"/>. <see cref="SendAsync"/> es seguro entre hilos;
/// <see cref="ReceiveAsync"/> solo lo usa un lector a la vez.
/// </summary>
public interface IFrameChannel : IAsyncDisposable
{
    /// <summary>Envía una trama. Al volver, la carga útil ya se ha copiado o enviado.</summary>
    ValueTask SendAsync(Frame frame, CancellationToken cancellationToken);

    /// <summary>Recibe la siguiente trama, o <c>null</c> si el otro extremo cerró el canal.</summary>
    ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken);

    /// <summary>Cierra el canal de forma ordenada (sin esperar indefinidamente al otro extremo).</summary>
    Task CloseAsync(string reason, CancellationToken cancellationToken);
}
