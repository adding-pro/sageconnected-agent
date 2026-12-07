using System.Net;
using System.Net.Sockets;
using System.Text;
using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol.Tests;

public class CloseTests
{
    [Fact]
    public async Task Half_close_from_relay_still_allows_the_response()
    {
        // El agente lee la petición completa (hasta FIN) y solo entonces responde.
        async Task RespondAfterFin(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            string request = await reader.ReadToEndAsync();
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"respuesta a '{request}'"));
            await stream.CompleteWritesAsync();
        }

        await using var pair = new TunnelPair(RespondAfterFin);
        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        await stream.WriteAsync("hola"u8.ToArray());
        await stream.CompleteWritesAsync();

        using var responseReader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        string response = await responseReader.ReadToEndAsync();

        Assert.Equal("respuesta a 'hola'", response);
        await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(stream.AbortReason);
    }

    [Fact]
    public async Task Half_close_from_agent_still_allows_relay_to_send()
    {
        var agentReceived = new TaskCompletionSource<string>();
        async Task FinFirst(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            await stream.WriteAsync("saludo"u8.ToArray());
            await stream.CompleteWritesAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            agentReceived.SetResult(await reader.ReadToEndAsync());
        }

        await using var pair = new TunnelPair(FinFirst);
        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        Assert.Equal("saludo", await reader.ReadToEndAsync());

        // El agente ya cerró su envío, pero el relay aún puede enviar.
        await stream.WriteAsync("después del FIN"u8.ToArray());
        await stream.CompleteWritesAsync();
        Assert.Equal("después del FIN", await agentReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Abort_from_relay_fails_the_agent_reader()
    {
        var agentResult = new TaskCompletionSource<Exception?>();
        async Task ReadForever(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            try
            {
                await stream.ReadAsync(new byte[10]);
                agentResult.SetResult(null);
            }
            catch (Exception ex)
            {
                agentResult.SetResult(ex);
            }
        }

        await using var pair = new TunnelPair(ReadForever);
        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        stream.Abort("prueba");

        Exception? error = await agentResult.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var aborted = Assert.IsType<TunnelStreamAbortedException>(error);
        Assert.Equal("prueba", aborted.Reason);
        await MultiplexingTests.WaitUntilAsync(() => pair.Agent.ActiveStreams == 0);
    }

    [Fact]
    public async Task Abort_from_agent_fails_the_relay_reader_and_writer()
    {
        await using var pair = new TunnelPair(async s =>
        {
            await s.AcceptAsync(CancellationToken.None);
            s.Abort("SQL cerró la conexión");
        });

        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        var ex = await Assert.ThrowsAsync<TunnelStreamAbortedException>(async () => await stream.ReadAsync(new byte[10]));
        Assert.Equal("SQL cerró la conexión", ex.Reason);
        await Assert.ThrowsAsync<TunnelStreamAbortedException>(async () => await stream.WriteAsync(new byte[10]));
        Assert.Equal(0, pair.Relay.ActiveStreams);
    }

    [Fact]
    public async Task Abort_unblocks_a_writer_waiting_for_window()
    {
        await using var pair = new TunnelPair(s => s.AcceptAsync(CancellationToken.None));
        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        Task write = stream.WriteAsync(new byte[1024 * 1024]).AsTask();
        await MultiplexingTests.WaitUntilAsync(() => stream.BytesSent == ProtocolConstants.InitialWindow);

        stream.Abort("cancelado");
        await Assert.ThrowsAsync<TunnelStreamAbortedException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
        await MultiplexingTests.WaitUntilAsync(() => pair.Agent.BufferedBytes == 0);
    }

    [Fact]
    public async Task Losing_the_connection_aborts_every_stream()
    {
        await using var pair = new TunnelPair(s => s.AcceptAsync(CancellationToken.None));
        TunnelStream a = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        TunnelStream b = await pair.Relay.OpenStreamAsync(CancellationToken.None);

        pair.AgentChannel.Abort();

        await Task.WhenAll(a.Completion, b.Completion).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(a.AbortReason);
        Assert.NotNull(b.AbortReason);
        await pair.RelayRun.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TunnelOpenException>(() => pair.Relay.OpenStreamAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Dead_connection_is_detected_without_traffic()
    {
        // El otro extremo no responde a los PING: se cierra tras DeadTimeout.
        (InMemoryFrameChannel silent, InMemoryFrameChannel relayChannel) = InMemoryFrameChannel.CreatePair(capacity: 1024);
        var options = new TunnelOptions { PingInterval = TimeSpan.FromMilliseconds(50), DeadTimeout = TimeSpan.FromMilliseconds(400) };
        var relay = new TunnelMultiplexer(relayChannel, TunnelRole.Relay, options);
        await relay.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ErrorCodes.Timeout, relay.CloseReason, StringComparison.Ordinal);
        GC.KeepAlive(silent);
    }

    [Fact]
    public async Task Pings_keep_an_idle_connection_alive()
    {
        var options = new TunnelOptions { PingInterval = TimeSpan.FromMilliseconds(50), DeadTimeout = TimeSpan.FromMilliseconds(400) };
        await using var pair = new TunnelPair(TunnelPair.EchoAsync, options, options);
        await Task.Delay(1500);
        Assert.False(pair.RelayRun.IsCompleted);
        Assert.False(pair.AgentRun.IsCompleted);
    }

    [Fact]
    public async Task Idle_streams_are_closed()
    {
        var options = new TunnelOptions { StreamIdleTimeout = TimeSpan.FromMilliseconds(300), PingInterval = TimeSpan.FromMilliseconds(100) };
        await using var pair = new TunnelPair(s => s.AcceptAsync(CancellationToken.None), options, options);
        TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("inactividad", stream.AbortReason);
    }

    [Fact]
    public async Task Relay_never_accepts_an_open_from_the_agent()
    {
        (InMemoryFrameChannel fakeAgent, InMemoryFrameChannel relayChannel) = InMemoryFrameChannel.CreatePair();
        var relay = new TunnelMultiplexer(relayChannel, TunnelRole.Relay, new TunnelOptions());
        Task run = relay.RunAsync(CancellationToken.None);
        await fakeAgent.SendAsync(Frame.Open(1), CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(ErrorCodes.UnexpectedFrame, relay.CloseReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_rejects_non_increasing_stream_ids_and_unknown_streams()
    {
        (InMemoryFrameChannel fakeRelay, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions(), s => s.AcceptAsync(CancellationToken.None));
        Task run = agent.RunAsync(CancellationToken.None);
        await fakeRelay.SendAsync(Frame.Open(5), CancellationToken.None);
        await fakeRelay.SendAsync(Frame.Open(5), CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(ErrorCodes.InvalidFrame, agent.CloseReason, StringComparison.Ordinal);

        (fakeRelay, agentChannel) = InMemoryFrameChannel.CreatePair();
        agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions(), s => s.AcceptAsync(CancellationToken.None));
        run = agent.RunAsync(CancellationToken.None);
        await fakeRelay.SendAsync(Frame.Data(9, new byte[1]), CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(ErrorCodes.InvalidFrame, agent.CloseReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Garbage_bytes_close_the_connection_with_an_error()
    {
        (InMemoryFrameChannel fakeRelay, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions(), s => s.AcceptAsync(CancellationToken.None));
        Task run = agent.RunAsync(CancellationToken.None);
        await fakeRelay.SendRawAsync([0x99, 0, 0, 0, 1, 2, 3], CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        ErrorMessage error = await FlowControlTests.ReadErrorAsync(fakeRelay);
        Assert.Equal(ErrorCodes.InvalidFrame, error.Code);
    }

    [Fact]
    public async Task Pump_propagates_half_close_and_reset_between_sockets_and_tunnel()
    {
        // Servidor TCP "destino" en loopback: lee la petición hasta FIN y responde.
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        Task server = Task.Run(async () =>
        {
            using Socket s = await target.AcceptSocketAsync();
            var buffer = new byte[1024];
            var request = new MemoryStream();
            int read;
            while ((read = await s.ReceiveAsync(buffer, SocketFlags.None)) > 0)
            {
                request.Write(buffer, 0, read);
            }

            await s.SendAsync(Encoding.UTF8.GetBytes($"eco:{Encoding.UTF8.GetString(request.ToArray())}"), SocketFlags.None);
            s.Shutdown(SocketShutdown.Send);
        });

        var pumpResult = new TaskCompletionSource<PumpResult>();
        async Task AgentPump(TunnelStream stream)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync((IPEndPoint)target.LocalEndpoint);
            await stream.AcceptAsync(CancellationToken.None);
            pumpResult.SetResult(await StreamPump.RunAsync(socket, stream, CancellationToken.None));
        }

        await using var pair = new TunnelPair(AgentPump);
        TunnelStream tunnel = await pair.Relay.OpenStreamAsync(CancellationToken.None);
        await tunnel.WriteAsync("ping"u8.ToArray());
        await tunnel.CompleteWritesAsync();
        using var reader = new StreamReader(tunnel, Encoding.UTF8, leaveOpen: true);
        Assert.Equal("eco:ping", await reader.ReadToEndAsync());

        PumpResult result = await pumpResult.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Clean);
        Assert.Equal(4, result.BytesFromTunnel);
        Assert.Equal(8, result.BytesToTunnel);
        await server;
    }
}
