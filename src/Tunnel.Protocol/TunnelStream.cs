using System.Threading.Channels;

namespace Tunnel.Protocol;

/// <summary>
/// Un stream lógico dentro de la conexión de túnel, expuesto como <see cref="Stream"/>.
/// Implementa control de flujo por créditos: nunca se envían más bytes de los que el otro
/// extremo ha autorizado, y el otro extremo nunca puede obligarnos a almacenar más de la ventana.
/// Admite semicierre (<see cref="CompleteWritesAsync"/>) y cierre abrupto (<see cref="Abort"/>).
/// </summary>
public sealed class TunnelStream : Stream
{
    // Se envía WINDOW_UPDATE cuando se ha consumido una cuarta parte de la ventana.
    private const int WindowUpdateThreshold = ProtocolConstants.InitialWindow / 4;

    private readonly TunnelMultiplexer _mux;
    private readonly Channel<ReadOnlyMemory<byte>> _incoming =
        Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly object _lock = new();
    private readonly TaskCompletionSource<string?> _openResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ReadOnlyMemory<byte> _current;
    private int _receiveWindow = ProtocolConstants.InitialWindow;
    private int _buffered;
    private int _pendingWindowUpdate;
    private long _sendWindow = ProtocolConstants.InitialWindow;
    private TaskCompletionSource? _sendWindowWaiter;
    private bool _localFin;
    private bool _remoteFin;
    private bool _aborted;
    private bool _finished;
    private long _bytesSent;
    private long _bytesReceived;
    private long _lastActivity;

    internal TunnelStream(TunnelMultiplexer mux, uint id)
    {
        _mux = mux;
        Id = id;
        OpenedAt = mux.TimeProvider.GetUtcNow();
        _lastActivity = mux.TimeProvider.GetTimestamp();
    }

    /// <summary>Identificador del stream en la conexión.</summary>
    public uint Id { get; }

    /// <summary>Momento de apertura.</summary>
    public DateTimeOffset OpenedAt { get; }

    /// <summary>Bytes enviados al otro extremo del túnel.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>Bytes recibidos del otro extremo del túnel.</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>Motivo del cierre abrupto, o <c>null</c> si el stream terminó (o terminará) limpiamente.</summary>
    public string? AbortReason { get; private set; }

    /// <summary>Se completa cuando el stream deja de existir (cierre en ambos sentidos o cierre abrupto).</summary>
    public Task Completion => _completion.Task;

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal Task<string?> OpenResult => _openResult.Task;

    internal long LastActivity => Interlocked.Read(ref _lastActivity);

    /// <summary>(Agente) Confirma la apertura enviando OPEN_OK.</summary>
    public async Task AcceptAsync(CancellationToken cancellationToken)
    {
        ThrowIfAborted();
        await _mux.SendAsync(Frame.OpenOk(Id), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>(Agente) Rechaza la apertura enviando OPEN_FAIL con el motivo.</summary>
    public async Task RejectAsync(string reason, CancellationToken cancellationToken)
    {
        AbortCore(reason, notifyPeer: false);
        await _mux.TrySendAsync(Frame.OpenFail(Id, reason), cancellationToken).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (_current.IsEmpty)
        {
            ThrowIfAborted();
            if (_incoming.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
            {
                _current = chunk;
                break;
            }

            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ThrowIfAborted();
                return 0; // El otro extremo envió FIN y ya se ha leído todo.
            }
        }

        ThrowIfAborted();
        int count = Math.Min(buffer.Length, _current.Length);
        _current.Span[..count].CopyTo(buffer.Span);
        _current = _current[count..];
        Touch();
        await OnConsumedAsync(count, cancellationToken).ConfigureAwait(false);
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            int chunk = await AcquireSendCreditAsync(
                Math.Min(buffer.Length, ProtocolConstants.MaxDataPayload),
                cancellationToken).ConfigureAwait(false);

            await _mux.SendAsync(Frame.Data(Id, buffer[..chunk]), cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesSent, chunk);
            Touch();
            buffer = buffer[chunk..];
        }
    }

    /// <summary>Semicierre: envía CLOSE(FIN). Se puede seguir leyendo hasta que el otro extremo cierre.</summary>
    public async Task CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_localFin || _aborted)
            {
                return;
            }

            _localFin = true;
        }

        await _mux.SendAsync(Frame.Close(Id, CloseKind.Fin), cancellationToken).ConfigureAwait(false);
        CompleteIfFinished();
    }

    /// <summary>Cierre abrupto: descarta el stream en ambos sentidos y avisa al otro extremo.</summary>
    public void Abort(string reason) => AbortCore(reason, notifyPeer: true);

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
        // Cada escritura se envía inmediatamente: no hay nada pendiente.
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    // ---- Llamadas desde el bucle de lectura del multiplexor ----

    internal void OnData(ReadOnlyMemory<byte> payload)
    {
        lock (_lock)
        {
            if (_aborted)
            {
                return; // Datos en tránsito de un stream ya descartado.
            }

            if (_remoteFin)
            {
                throw new ProtocolException(ErrorCodes.UnexpectedFrame, $"DATA después de FIN en el stream {Id}.");
            }

            if (payload.Length > _receiveWindow)
            {
                throw new ProtocolException(
                    ErrorCodes.FlowControl,
                    $"El otro extremo superó la ventana del stream {Id} ({payload.Length} > {_receiveWindow}).");
            }

            // Dentro del bloqueo para que un cierre simultáneo no descuadre la contabilidad.
            _mux.AddBuffered(payload.Length);
            _receiveWindow -= payload.Length;
            _buffered += payload.Length;
        }

        Interlocked.Add(ref _bytesReceived, payload.Length);
        Touch();
        _incoming.Writer.TryWrite(payload);
    }

    internal void OnWindowUpdate(int increment)
    {
        TaskCompletionSource? waiter;
        lock (_lock)
        {
            if (_aborted)
            {
                return;
            }

            _sendWindow += increment;
            if (_sendWindow > int.MaxValue)
            {
                throw new ProtocolException(ErrorCodes.FlowControl, $"Desbordamiento de la ventana del stream {Id}.");
            }

            waiter = _sendWindowWaiter;
            _sendWindowWaiter = null;
        }

        waiter?.TrySetResult();
    }

    internal void OnRemoteClose(CloseKind kind, string reason)
    {
        if (kind == CloseKind.Abort)
        {
            AbortCore(string.IsNullOrEmpty(reason) ? "cerrado por el otro extremo" : reason, notifyPeer: false);
            return;
        }

        lock (_lock)
        {
            if (_aborted || _remoteFin)
            {
                return;
            }

            _remoteFin = true;
        }

        _incoming.Writer.TryComplete();
        CompleteIfFinished();
    }

    internal void OnOpenOk() => _openResult.TrySetResult(null);

    internal void OnOpenFail(string reason)
    {
        AbortCore(reason, notifyPeer: false);
        _openResult.TrySetResult(reason);
    }

    /// <summary>Cierra el stream sin avisar (la conexión entera se está cerrando).</summary>
    internal void AbortWithoutNotice(string reason) => AbortCore(reason, notifyPeer: false);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            AbortCore("stream liberado", notifyPeer: true);
        }

        base.Dispose(disposing);
    }

    private async ValueTask<int> AcquireSendCreditAsync(int wanted, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                ThrowIfAbortedLocked();
                if (_localFin)
                {
                    throw new InvalidOperationException("No se puede escribir después de cerrar el envío del stream.");
                }

                if (_sendWindow > 0)
                {
                    int granted = (int)Math.Min(_sendWindow, wanted);
                    _sendWindow -= granted;
                    return granted;
                }

                _sendWindowWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _sendWindowWaiter.Task;
            }

            // Sin crédito: se espera a un WINDOW_UPDATE (o a que el stream se cierre).
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask OnConsumedAsync(int count, CancellationToken cancellationToken)
    {
        int increment = 0;
        lock (_lock)
        {
            if (_aborted)
            {
                return;
            }

            _buffered -= count;
            _pendingWindowUpdate += count;
            if (_pendingWindowUpdate >= WindowUpdateThreshold && !_remoteFin)
            {
                increment = _pendingWindowUpdate;
                _pendingWindowUpdate = 0;
                _receiveWindow += increment;
            }
        }

        _mux.ReleaseBuffered(count);
        if (increment > 0)
        {
            try
            {
                await _mux.SendAsync(Frame.WindowUpdate(Id, increment), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                AbortCore("no se pudo enviar WINDOW_UPDATE", notifyPeer: false);
                throw new TunnelStreamAbortedException("conexión de túnel cerrada");
            }
        }
    }

    private void AbortCore(string reason, bool notifyPeer)
    {
        int released;
        TaskCompletionSource? waiter;
        lock (_lock)
        {
            if (_aborted || _finished)
            {
                return;
            }

            _aborted = true;
            AbortReason = reason;
            released = _buffered;
            _buffered = 0;
            waiter = _sendWindowWaiter;
            _sendWindowWaiter = null;
        }

        _mux.ReleaseBuffered(released);
        _incoming.Writer.TryComplete();
        waiter?.TrySetResult();
        _openResult.TrySetResult(reason);
        _mux.RemoveStream(this);
        _completion.TrySetResult();

        if (notifyPeer)
        {
            _ = _mux.TrySendAsync(Frame.Close(Id, CloseKind.Abort, reason), CancellationToken.None);
        }
    }

    private void CompleteIfFinished()
    {
        lock (_lock)
        {
            if (_finished || _aborted || !_localFin || !_remoteFin)
            {
                return;
            }

            _finished = true;
        }

        _mux.RemoveStream(this);
        _completion.TrySetResult();
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, _mux.TimeProvider.GetTimestamp());

    private void ThrowIfAborted()
    {
        lock (_lock)
        {
            ThrowIfAbortedLocked();
        }
    }

    private void ThrowIfAbortedLocked()
    {
        if (_aborted)
        {
            throw new TunnelStreamAbortedException(AbortReason ?? "desconocido");
        }
    }
}
