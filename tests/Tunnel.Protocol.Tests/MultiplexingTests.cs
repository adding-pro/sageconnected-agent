using System.Collections.Concurrent;

namespace Tunnel.Protocol.Tests;

public class MultiplexingTests
{
    [Fact]
    public async Task Thirty_two_concurrent_echo_streams_keep_integrity()
    {
        await using var pair = new TunnelPair(TunnelPair.EchoAsync);

        async Task RunStreamAsync(int index)
        {
            TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
            long size = 100_000 + (index * 37_000);
            Task<byte[]> send = Task.Run(async () =>
            {
                byte[] sent = await TestData.WriteRandomAsync(stream, index, size);
                await stream.CompleteWritesAsync();
                return sent;
            });

            (byte[] receivedHash, long receivedBytes) = await TestData.ReadToEndHashAsync(stream);
            byte[] sentHash = await send;

            Assert.Equal(size, receivedBytes);
            Assert.Equal(sentHash, receivedHash);
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(stream.AbortReason);
        }

        await Task.WhenAll(Enumerable.Range(0, 32).Select(RunStreamAsync)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(0, pair.Relay.ActiveStreams);
        Assert.Equal(0, pair.Relay.BufferedBytes);
        await WaitUntilAsync(() => pair.Agent.ActiveStreams == 0);
    }

    [Fact]
    public async Task Independent_data_in_both_directions_including_50_MB()
    {
        var agentReceived = new ConcurrentDictionary<uint, (byte[] Hash, long Bytes)>();
        var agentSent = new ConcurrentDictionary<uint, byte[]>();
        const long bigSize = 50L * 1024 * 1024;

        long SizeFor(uint id) => id == 1 ? bigSize : 300_000;

        async Task AgentHandler(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            Task send = Task.Run(async () =>
            {
                agentSent[stream.Id] = await TestData.WriteRandomAsync(stream, 1000 + (int)stream.Id, SizeFor(stream.Id));
                await stream.CompleteWritesAsync();
            });
            agentReceived[stream.Id] = await TestData.ReadToEndHashAsync(stream);
            await send;
        }

        await using var pair = new TunnelPair(AgentHandler);

        async Task RunStreamAsync()
        {
            TunnelStream stream = await pair.Relay.OpenStreamAsync(CancellationToken.None);
            long size = SizeFor(stream.Id);
            Task<byte[]> send = Task.Run(async () =>
            {
                byte[] hash = await TestData.WriteRandomAsync(stream, (int)stream.Id, size);
                await stream.CompleteWritesAsync();
                return hash;
            });

            (byte[] fromAgentHash, long fromAgentBytes) = await TestData.ReadToEndHashAsync(stream);
            byte[] toAgentHash = await send;
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(size, fromAgentBytes);
            Assert.Equal(agentSent[stream.Id], fromAgentHash);
            await WaitUntilAsync(() => agentReceived.ContainsKey(stream.Id));
            Assert.Equal(size, agentReceived[stream.Id].Bytes);
            Assert.Equal(toAgentHash, agentReceived[stream.Id].Hash);
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunStreamAsync())).WaitAsync(TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task Relay_cannot_exceed_max_streams()
    {
        var release = new TaskCompletionSource();
        async Task HoldOpen(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            await release.Task;
            stream.Abort("fin de la prueba");
        }

        var options = new TunnelOptions { MaxStreams = 3 };
        await using var pair = new TunnelPair(HoldOpen, options, options);
        for (int i = 0; i < 3; i++)
        {
            await pair.Relay.OpenStreamAsync(CancellationToken.None);
        }

        await Assert.ThrowsAsync<TunnelOpenException>(() => pair.Relay.OpenStreamAsync(CancellationToken.None));
        release.SetResult();
    }

    [Fact]
    public async Task Agent_rejects_opens_beyond_its_own_limit()
    {
        var release = new TaskCompletionSource();
        async Task HoldOpen(TunnelStream stream)
        {
            await stream.AcceptAsync(CancellationToken.None);
            await release.Task;
        }

        // El relay permite más streams que el agente: el agente responde OPEN_FAIL.
        await using var pair = new TunnelPair(HoldOpen, new TunnelOptions { MaxStreams = 10 }, new TunnelOptions { MaxStreams = 2 });
        await pair.Relay.OpenStreamAsync(CancellationToken.None);
        await pair.Relay.OpenStreamAsync(CancellationToken.None);
        var ex = await Assert.ThrowsAsync<TunnelOpenException>(() => pair.Relay.OpenStreamAsync(CancellationToken.None));
        Assert.Contains("límite", ex.Message, StringComparison.Ordinal);
        release.SetResult();
    }

    [Fact]
    public async Task Open_failure_reason_reaches_the_relay()
    {
        await using var pair = new TunnelPair(s => s.RejectAsync("destino SQL inaccesible", CancellationToken.None));
        var ex = await Assert.ThrowsAsync<TunnelOpenException>(() => pair.Relay.OpenStreamAsync(CancellationToken.None));
        Assert.Contains("destino SQL inaccesible", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, pair.Relay.ActiveStreams);
    }

    [Fact]
    public async Task Open_times_out_when_agent_does_not_answer()
    {
        var never = new TaskCompletionSource();
        await using var pair = new TunnelPair(_ => never.Task, new TunnelOptions { OpenTimeout = TimeSpan.FromMilliseconds(200) });
        await Assert.ThrowsAsync<TunnelOpenException>(() => pair.Relay.OpenStreamAsync(CancellationToken.None));
        Assert.Equal(0, pair.Relay.ActiveStreams);
        await WaitUntilAsync(() => pair.Agent.ActiveStreams == 0);
        never.SetResult();
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("La condición no se cumplió a tiempo.");
            }

            await Task.Delay(10);
        }
    }
}
