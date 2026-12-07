using Tunnel.Protocol.Transport;

namespace Tunnel.Protocol.Tests;

/// <summary>Relay y agente conectados en memoria, con un manejador de OPEN configurable.</summary>
internal sealed class TunnelPair : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public TunnelPair(Func<TunnelStream, Task> onOpen, TunnelOptions? relayOptions = null, TunnelOptions? agentOptions = null)
    {
        (InMemoryFrameChannel relayChannel, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
        RelayChannel = relayChannel;
        AgentChannel = agentChannel;
        Relay = new TunnelMultiplexer(relayChannel, TunnelRole.Relay, relayOptions ?? new TunnelOptions());
        Agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, agentOptions ?? new TunnelOptions(), onOpen);
        RelayRun = Relay.RunAsync(_cts.Token);
        AgentRun = Agent.RunAsync(_cts.Token);
    }

    public InMemoryFrameChannel RelayChannel { get; }

    public InMemoryFrameChannel AgentChannel { get; }

    public TunnelMultiplexer Relay { get; }

    public TunnelMultiplexer Agent { get; }

    public Task RelayRun { get; }

    public Task AgentRun { get; }

    /// <summary>Manejador de eco: devuelve todo lo recibido y cierra al recibir FIN.</summary>
    public static async Task EchoAsync(TunnelStream stream)
    {
        await stream.AcceptAsync(CancellationToken.None);
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read));
        }

        await stream.CompleteWritesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await Task.WhenAll(RelayRun, AgentRun).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // Esperado.
        }

        _cts.Dispose();
    }
}
