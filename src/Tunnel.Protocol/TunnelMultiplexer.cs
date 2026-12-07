using System.Collections.Concurrent;
using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol;

/// <summary>Papel de cada extremo: solo el relay abre streams; solo el agente los acepta.</summary>
public enum TunnelRole
{
    Agent,
    Relay,
}

/// <summary>Error al abrir un stream (rechazo del agente, timeout o límite alcanzado).</summary>
public sealed class TunnelOpenException : IOException
{
    public TunnelOpenException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Multiplexa muchos streams TCP sobre un único canal de tramas, una vez terminado el saludo
/// HELLO/HELLO_ACK. Gestiona PING/PONG, detección de conexión muerta, cierre por inactividad,
/// control de flujo y el límite de streams. Es propietario del canal desde <see cref="RunAsync"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "_closing no usa temporizadores ni WaitHandle; se cancela desde otros hilos incluso tras cerrar. "
                    + "_openLock solo se espera con WaitAsync, que no crea WaitHandle.")]
public sealed class TunnelMultiplexer
{
    private static readonly TimeSpan ErrorSendTimeout = TimeSpan.FromSeconds(5);

    private readonly IFrameChannel _channel;
    private readonly TunnelRole _role;
    private readonly TunnelOptions _options;
    private readonly Func<TunnelStream, Task>? _onOpen;
    private readonly ConcurrentDictionary<uint, TunnelStream> _streams = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly SemaphoreSlim _openLock = new(1, 1);

    private uint _lastStreamId;
    private long _bufferedBytes;
    private long _lastReceived;
    private int _closeStarted;
    private string? _closeReason;

    /// <param name="channel">Canal ya saludado (HELLO/HELLO_ACK completado).</param>
    /// <param name="role">Papel de este extremo.</param>
    /// <param name="options">Límites y temporizadores.</param>
    /// <param name="onOpen">
    /// (Solo agente) Se invoca por cada OPEN recibido. Debe llamar a <see cref="TunnelStream.AcceptAsync"/>
    /// o <see cref="TunnelStream.RejectAsync"/>. Nunca recibe un destino: no existe en el protocolo.
    /// </param>
    public TunnelMultiplexer(IFrameChannel channel, TunnelRole role, TunnelOptions options, Func<TunnelStream, Task>? onOpen = null)
    {
        if (role == TunnelRole.Agent && onOpen is null)
        {
            throw new ArgumentException("El agente necesita un manejador de OPEN.", nameof(onOpen));
        }

        _channel = channel;
        _role = role;
        _options = options;
        _onOpen = onOpen;
        _lastReceived = options.TimeProvider.GetTimestamp();
    }

    /// <summary>Streams abiertos en este momento.</summary>
    public int ActiveStreams => _streams.Count;

    /// <summary>Motivo del cierre de la conexión (disponible al terminar <see cref="RunAsync"/>).</summary>
    public string? CloseReason => Volatile.Read(ref _closeReason);

    /// <summary>Se cancela cuando la conexión empieza a cerrarse.</summary>
    public CancellationToken Closing => _closing.Token;

    internal TimeProvider TimeProvider => _options.TimeProvider;

    /// <summary>Procesa la conexión hasta que se cierra. Al volver, todos los streams están cerrados.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        Task keepalive = KeepaliveLoopAsync(linked.Token);
        try
        {
            await ReadLoopAsync(linked.Token).ConfigureAwait(false);
        }
        catch (ProtocolException ex)
        {
            Log(TunnelLogLevel.Warning, $"Error de protocolo ({ex.Code}): {ex.Message}");
            await CloseAsync(ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !_closing.IsCancellationRequested)
        {
            await CloseAsync(ErrorCodes.Shutdown, "Cierre del servicio").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            // Cierre ya iniciado por CloseAsync.
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            SetCloseReason($"conexión perdida: {ex.Message}");
        }
        finally
        {
            SetCloseReason("conexión cerrada");
            _closing.Cancel();
            foreach (TunnelStream stream in _streams.Values)
            {
                stream.AbortWithoutNotice(CloseReason ?? "conexión cerrada");
            }

            try
            {
                await keepalive.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Esperado al cerrar.
            }

            await _channel.CloseAsync(CloseReason ?? string.Empty, CancellationToken.None).ConfigureAwait(false);
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>(Relay) Abre un stream nuevo hacia el agente y espera su OPEN_OK.</summary>
    /// <exception cref="TunnelOpenException">El agente lo rechazó, no respondió a tiempo o se alcanzó el límite.</exception>
    public async Task<TunnelStream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        if (_role != TunnelRole.Relay)
        {
            throw new InvalidOperationException("Solo el relay puede abrir streams.");
        }

        if (_closing.IsCancellationRequested)
        {
            throw new TunnelOpenException("La conexión con el agente se está cerrando.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        timeout.CancelAfter(_options.OpenTimeout);
        TunnelStream? stream = null;
        string? failure;
        try
        {
            // Los streamId tienen que llegar al agente estrictamente crecientes (docs/TUNNEL.md): si dos aperturas
            // simultáneas enviaran sus OPEN en otro orden, el agente cortaría el túnel entero. Por eso el límite se
            // comprueba, el id se asigna y el OPEN se envía sin que otra apertura pueda colarse en medio.
            await _openLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (_streams.Count >= _options.MaxStreams)
                {
                    throw new TunnelOpenException($"Límite de {_options.MaxStreams} streams simultáneos alcanzado.");
                }

                uint id = Interlocked.Increment(ref _lastStreamId);
                stream = new TunnelStream(this, id);
                _streams[id] = stream;
                await SendAsync(Frame.Open(id), timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _openLock.Release();
            }

            failure = await stream.OpenResult.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stream?.Abort("apertura cancelada");
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TunnelOpenException("El agente no respondió a tiempo a la apertura.");
        }
        catch (IOException ex) when (ex is not TunnelOpenException)
        {
            stream?.AbortWithoutNotice("conexión cerrada");
            throw new TunnelOpenException($"No se pudo enviar OPEN: {ex.Message}");
        }

        if (failure is not null)
        {
            throw new TunnelOpenException($"El agente rechazó la apertura: {failure}");
        }

        return stream;
    }

    /// <summary>Envía ERROR (si es posible) y cierra la conexión.</summary>
    public async Task CloseAsync(string code, string message)
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) == 1)
        {
            return;
        }

        SetCloseReason($"{code}: {message}");
        using var timeout = new CancellationTokenSource(ErrorSendTimeout);
        try
        {
            await _channel.SendAsync(Frame.Error(code, message), timeout.Token).ConfigureAwait(false);
            await _channel.CloseAsync(message, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                       or System.Net.WebSockets.WebSocketException or ProtocolException)
        {
            // La conexión ya estaba rota: no hay nada más que hacer.
        }
        finally
        {
            _closing.Cancel();
        }
    }

    internal async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        if (_closing.IsCancellationRequested)
        {
            throw new IOException("La conexión de túnel está cerrada.");
        }

        try
        {
            await _channel.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            _closing.Cancel();
            throw new IOException("La conexión de túnel se ha perdido.", ex);
        }
    }

    /// <summary>Envío "lo mejor posible": los errores se ignoran (la conexión ya se está cerrando).</summary>
    internal async Task TrySendAsync(Frame frame, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            Log(TunnelLogLevel.Debug, $"No se pudo enviar {frame.Type} del stream {frame.StreamId}: {ex.Message}");
        }
    }

    internal void AddBuffered(int count)
    {
        long total = Interlocked.Add(ref _bufferedBytes, count);
        if (total > _options.EffectiveMaxBufferedBytes)
        {
            throw new ProtocolException(
                ErrorCodes.FlowControl,
                $"Se superó el máximo de datos pendientes por conexión ({_options.EffectiveMaxBufferedBytes} bytes).");
        }
    }

    internal void ReleaseBuffered(int count) => Interlocked.Add(ref _bufferedBytes, -count);

    /// <summary>Bytes recibidos y todavía no leídos en toda la conexión.</summary>
    public long BufferedBytes => Interlocked.Read(ref _bufferedBytes);

    internal void RemoveStream(TunnelStream stream) =>
        _streams.TryRemove(new KeyValuePair<uint, TunnelStream>(stream.Id, stream));

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Frame? received = await _channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (received is not { } frame)
            {
                SetCloseReason("el otro extremo cerró la conexión");
                return;
            }

            Interlocked.Exchange(ref _lastReceived, _options.TimeProvider.GetTimestamp());
            if (!await HandleFrameAsync(frame, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <returns><c>false</c> si la conexión debe terminar.</returns>
    private async ValueTask<bool> HandleFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case FrameType.Ping:
                await SendAsync(Frame.Pong(frame.Payload), cancellationToken).ConfigureAwait(false);
                return true;

            case FrameType.Pong:
                return true;

            case FrameType.Error:
                ErrorMessage error = ReadErrorMessage(frame);
                SetCloseReason($"el otro extremo envió ERROR {error.Code}: {error.Message}");
                Log(TunnelLogLevel.Warning, $"Error recibido del otro extremo ({error.Code}): {error.Message}");
                return false;

            case FrameType.Hello:
            case FrameType.HelloAck:
                throw new ProtocolException(ErrorCodes.UnexpectedFrame, $"{frame.Type} fuera del saludo inicial.");

            case FrameType.Open:
                await HandleOpenAsync(frame.StreamId, cancellationToken).ConfigureAwait(false);
                return true;

            case FrameType.OpenOk:
            case FrameType.OpenFail:
                if (_role != TunnelRole.Relay)
                {
                    throw new ProtocolException(ErrorCodes.UnexpectedFrame, $"El agente no puede recibir {frame.Type}.");
                }

                if (FindStream(frame.StreamId) is { } opened)
                {
                    if (frame.Type == FrameType.OpenOk)
                    {
                        opened.OnOpenOk();
                    }
                    else
                    {
                        opened.OnOpenFail(frame.ReadText());
                    }
                }

                return true;

            case FrameType.Data:
                FindStream(frame.StreamId)?.OnData(frame.Payload);
                return true;

            case FrameType.WindowUpdate:
                FindStream(frame.StreamId)?.OnWindowUpdate(frame.ReadWindowIncrement());
                return true;

            case FrameType.Close:
                FindStream(frame.StreamId)?.OnRemoteClose(frame.ReadCloseKind(), frame.ReadCloseReason());
                return true;

            default:
                throw new ProtocolException(ErrorCodes.InvalidFrame, $"Tipo de trama desconocido: {frame.Type}.");
        }
    }

    private async ValueTask HandleOpenAsync(uint streamId, CancellationToken cancellationToken)
    {
        if (_role != TunnelRole.Agent || _onOpen is null)
        {
            // El relay nunca acepta streams abiertos por el agente.
            throw new ProtocolException(ErrorCodes.UnexpectedFrame, "Solo el relay puede abrir streams.");
        }

        if (streamId <= _lastStreamId)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"OPEN con streamId no creciente ({streamId}).");
        }

        _lastStreamId = streamId;
        if (_streams.Count >= _options.MaxStreams)
        {
            Log(TunnelLogLevel.Warning, $"Apertura rechazada: límite de {_options.MaxStreams} streams simultáneos.");
            await SendAsync(Frame.OpenFail(streamId, "límite de streams simultáneos alcanzado"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var stream = new TunnelStream(this, streamId);
        _streams[streamId] = stream;
        _ = Task.Run(() => RunOpenHandlerAsync(stream), CancellationToken.None);
    }

    private async Task RunOpenHandlerAsync(TunnelStream stream)
    {
        try
        {
            await _onOpen!(stream).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log(TunnelLogLevel.Warning, $"Error en el stream {stream.Id}: {ex.Message}");
            stream.Abort("error interno del agente");
        }
    }

    /// <summary>
    /// Busca un stream. Un id ya usado y cerrado se ignora (pueden quedar tramas en tránsito);
    /// un id que nunca se ha abierto es una violación del protocolo.
    /// </summary>
    private TunnelStream? FindStream(uint streamId)
    {
        if (_streams.TryGetValue(streamId, out TunnelStream? stream))
        {
            return stream;
        }

        if (streamId <= Volatile.Read(ref _lastStreamId))
        {
            return null;
        }

        throw new ProtocolException(ErrorCodes.InvalidFrame, $"Trama para un stream que no existe ({streamId}).");
    }

    private async Task KeepaliveLoopAsync(CancellationToken cancellationToken)
    {
        TimeProvider time = _options.TimeProvider;
        long tickMs = Math.Clamp((long)_options.PingInterval.TotalMilliseconds / 4, 10, 1000);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(tickMs), time);
        long lastPing = time.GetTimestamp();
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            long now = time.GetTimestamp();
            TimeSpan silence = time.GetElapsedTime(Interlocked.Read(ref _lastReceived), now);
            if (silence >= _options.DeadTimeout)
            {
                Log(TunnelLogLevel.Warning, $"Sin tráfico durante {silence.TotalSeconds:F0} s: conexión dada por muerta.");
                await CloseAsync(ErrorCodes.Timeout, "Sin tráfico de la otra parte").ConfigureAwait(false);
                return;
            }

            if (time.GetElapsedTime(lastPing, now) >= _options.PingInterval)
            {
                lastPing = now;
                try
                {
                    await SendAsync(Frame.Ping(time.GetUtcNow().ToUnixTimeMilliseconds()), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    return;
                }
            }

            foreach (TunnelStream stream in _streams.Values)
            {
                if (time.GetElapsedTime(stream.LastActivity, now) >= _options.StreamIdleTimeout)
                {
                    Log(TunnelLogLevel.Information, $"Stream {stream.Id} cerrado por inactividad.");
                    stream.Abort("inactividad");
                }
            }
        }
    }

    private static ErrorMessage ReadErrorMessage(Frame frame)
    {
        try
        {
            return ControlMessages.Deserialize<ErrorMessage>(frame.Payload);
        }
        catch (ProtocolException)
        {
            return new ErrorMessage("unknown", "ERROR sin formato válido");
        }
    }

    private void SetCloseReason(string reason) => Interlocked.CompareExchange(ref _closeReason, reason, null);

    private void Log(TunnelLogLevel level, string message) => _options.Log?.Invoke(level, message);
}
