using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol.Tests;

public class FlowControlTests
{
    [Fact]
    public async Task Stalled_reader_stops_the_sender_at_the_window()
    {
        var agentStream = new TaskCompletionSource<TunnelStream>();
        async Task AcceptButDoNotRead(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            agentStream.SetResult(stream);
        }

        await using var pair = new TunnelPair(AcceptButDoNotRead);
        TunnelStream relayStream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        TunnelStream agentSide = await agentStream.Task;

        // Se intenta enviar 4 MiB a un lector que no lee.
        byte[] payload = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        Task write = relayStream.WriteAsync(payload).AsTask();

        await MultiplexingTests.WaitUntilAsync(() => relayStream.BytesSent >= ProtocolConstants.InitialWindow);
        await Task.Delay(300);

        // El emisor se ha detenido exactamente en la ventana y el receptor no guarda más que eso.
        Assert.False(write.IsCompleted);
        Assert.Equal(ProtocolConstants.InitialWindow, relayStream.BytesSent);
        Assert.Equal(ProtocolConstants.InitialWindow, pair.Agent.BufferedBytes);

        // Al empezar a leer, el emisor continúa y todo llega íntegro.
        var received = new MemoryStream();
        var buffer = new byte[50_000];
        while (received.Length < payload.Length)
        {
            int read = await agentSide.ReadAsync(buffer);
            received.Write(buffer, 0, read);
            Assert.True(pair.Agent.BufferedBytes <= ProtocolConstants.InitialWindow);
        }

        await write.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(payload, received.ToArray());
    }

    [Fact]
    public async Task Memory_stays_bounded_with_many_stalled_streams()
    {
        var options = new TunnelOptions { MaxStreams = 8 };
        await using var pair = new TunnelPair(s => s.AcceptAsync(CancellationToken.None), options, options);

        var writes = new List<Task>();
        for (int i = 0; i < 8; i++)
        {
            TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
            writes.Add(stream.WriteAsync(new byte[2 * 1024 * 1024]).AsTask());
        }

        await MultiplexingTests.WaitUntilAsync(() => pair.Agent.BufferedBytes == 8L * ProtocolConstants.InitialWindow);
        await Task.Delay(200);
        Assert.Equal(8L * ProtocolConstants.InitialWindow, pair.Agent.BufferedBytes);
        Assert.All(writes, w => Assert.False(w.IsCompleted));
    }

    [Fact]
    public async Task Peer_that_ignores_the_window_is_disconnected()
    {
        // Un "relay" malicioso escribe tramas a mano sin respetar la ventana.
        (InMemoryFrameChannel fakeRelay, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair(capacity: 1024);
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions(), s => s.AcceptAsync(CancellationToken.None));
        Task run = agent.RunAsync(CancellationToken.None);

        await fakeRelay.SendAsync(Frame.Open(1), CancellationToken.None);
        for (int i = 0; i < 5; i++)
        {
            await fakeRelay.SendAsync(Frame.Data(1, new byte[ProtocolConstants.MaxDataPayload]), CancellationToken.None);
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ErrorCodes.FlowControl, agent.CloseReason, StringComparison.Ordinal);
        Assert.Equal(0, agent.BufferedBytes);

        ErrorMessage error = await ReadErrorAsync(fakeRelay);
        Assert.Equal(ErrorCodes.FlowControl, error.Code);
    }

    [Fact]
    public async Task Window_update_overflow_is_a_protocol_error()
    {
        (InMemoryFrameChannel fakeRelay, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions(), s => s.AcceptAsync(CancellationToken.None));
        Task run = agent.RunAsync(CancellationToken.None);

        await fakeRelay.SendAsync(Frame.Open(1), CancellationToken.None);
        await fakeRelay.SendAsync(Frame.WindowUpdate(1, int.MaxValue), CancellationToken.None);

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ErrorCodes.FlowControl, agent.CloseReason, StringComparison.Ordinal);
    }

    internal static async Task<ErrorMessage> ReadErrorAsync(InMemoryFrameChannel channel)
    {
        while (await channel.ReceiveAsync(CancellationToken.None) is { } frame)
        {
            if (frame.Type == FrameType.Error)
            {
                return ControlMessages.Deserialize<ErrorMessage>(frame.Payload);
            }
        }

        throw new InvalidOperationException("No se recibió ERROR.");
    }
}
