using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol.Tests;

public class OpenOrderTests
{
    /// <summary>
    /// Los streamId de OPEN tienen que llegar al agente estrictamente crecientes (docs/TUNNEL.md), también cuando el
    /// relay abre streams desde varios hilos a la vez: dos conexiones SQL que llegan juntas. Si no, el agente recibe un
    /// id menor que el anterior y corta el túnel entero. El canal del relay retrasa cada envío un tiempo aleatorio
    /// para que, si el id se asignara fuera del orden de envío, unos OPEN adelantaran a otros.
    /// </summary>
    [Fact]
    public async Task Concurrent_opens_reach_the_agent_in_order_and_all_succeed()
    {
        const int count = 64;
        var options = new TunnelOptions { MaxStreams = count };
        (InMemoryFrameChannel relayChannel, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        var relay = new TunnelMultiplexer(new JitterFrameChannel(relayChannel), TunnelRole.Relay, options);
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, options, s => s.AcceptAsync(CancellationToken.None));
        using var cts = new CancellationTokenSource();
        Task relayRun = relay.RunAsync(cts.Token);
        Task agentRun = agent.RunAsync(cts.Token);
        try
        {
            TunnelStream[] streams = await Task.WhenAll(Enumerable.Range(0, count)
                    .Select(_ => Task.Run(() => relay.OpenStreamAsync(CancellationToken.None))))
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(count, streams.Select(s => s.Id).Distinct().Count());
            Assert.Null(agent.CloseReason);
            Assert.Equal(count, agent.ActiveStreams);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await Task.WhenAll(relayRun, agentRun).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                // Esperado.
            }
        }
    }

    /// <summary>
    /// Con aperturas simultáneas el relay no supera su propio límite: las que sobran fallan en el relay,
    /// sin llegar a enviar OPEN, y el túnel sigue en pie.
    /// </summary>
    [Fact]
    public async Task Concurrent_opens_never_exceed_the_stream_limit()
    {
        const int limit = 4;
        var options = new TunnelOptions { MaxStreams = limit };
        (InMemoryFrameChannel relayChannel, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        var relay = new TunnelMultiplexer(new JitterFrameChannel(relayChannel), TunnelRole.Relay, options);
        var agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, options, s => s.AcceptAsync(CancellationToken.None));
        using var cts = new CancellationTokenSource();
        Task relayRun = relay.RunAsync(cts.Token);
        Task agentRun = agent.RunAsync(cts.Token);
        try
        {
            Task<TunnelStream>[] opens = Enumerable.Range(0, limit * 4)
                .Select(_ => Task.Run(() => relay.OpenStreamAsync(CancellationToken.None)))
                .ToArray();
            try
            {
                await Task.WhenAll(opens).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TunnelOpenException)
            {
                // Esperado: las que superan el límite.
            }

            Assert.Equal(limit, opens.Count(t => t.IsCompletedSuccessfully));
            Assert.All(opens.Where(t => t.IsFaulted), t => Assert.IsType<TunnelOpenException>(t.Exception!.InnerException));
            Assert.Equal(limit, relay.ActiveStreams);
            Assert.Null(agent.CloseReason);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await Task.WhenAll(relayRun, agentRun).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                // Esperado.
            }
        }
    }

    /// <summary>Canal que retrasa cada envío entre 0 y 2 ms, para que los envíos concurrentes se desordenen.</summary>
    private sealed class JitterFrameChannel(IFrameChannel inner) : IFrameChannel
    {
        public async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken)
        {
            await Task.Delay(Random.Shared.Next(0, 3), cancellationToken).ConfigureAwait(false);
            await inner.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken) => inner.ReceiveAsync(cancellationToken);

        public Task CloseAsync(string reason, CancellationToken cancellationToken) => inner.CloseAsync(reason, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
