using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tunnel;
using Tunnel.Protocol;
using Tunnel.Protocol.Transport;

namespace SageConnected.Agent.Tests;

/// <summary>
/// La garantía principal del agente: todo stream termina en el destino configurado y en ningún otro.
/// </summary>
public class AgentTunnelTargetTests
{
    [Fact]
    public async Task Every_stream_reaches_the_configured_target_and_never_another_server()
    {
        await using var serverA = new FakeSqlServer("A");
        await using var serverB = new FakeSqlServer("B");
        var audit = new RecordingAuditLog();
        await using var harness = new AgentHarness(new SqlTarget("127.0.0.1", serverA.Port, "A"), audit);

        var tasks = Enumerable.Range(0, 20).Select(async i =>
        {
            TunnelStream stream = await harness.Relay.OpenStreamAsync(CancellationToken.None);
            byte[] message = Encoding.ASCII.GetBytes($"mensaje-{i}");
            await stream.WriteAsync(message);
            byte[] expected = Encoding.ASCII.GetBytes($"A:mensaje-{i}");
            byte[] received = new byte[expected.Length];
            await stream.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await stream.CompleteWritesAsync();
            Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            return Encoding.ASCII.GetString(received);
        });

        string[] responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.StartsWith("A:", r, StringComparison.Ordinal));
        Assert.Equal(20, serverA.Connections);
        Assert.Equal(0, serverB.Connections);
        await WaitUntilAsync(() => audit.Records.Count == 20);
        Assert.All(audit.Records, r => Assert.Equal("ok", r.Result));
    }

    [Fact]
    public async Task An_open_frame_carrying_a_destination_is_rejected_and_nothing_is_connected()
    {
        await using var serverA = new FakeSqlServer("A");
        await using var serverB = new FakeSqlServer("B");
        (InMemoryFrameChannel relaySide, InMemoryFrameChannel agentSide) = InMemoryFrameChannel.CreatePair();
        var tunnel = CreateTunnel(new SqlTarget("127.0.0.1", serverA.Port, "A"), new RecordingAuditLog());
        var mux = new TunnelMultiplexer(agentSide, TunnelRole.Agent, new TunnelOptions(), s => tunnel.HandleOpenAsync(s, CancellationToken.None));
        Task run = mux.RunAsync(CancellationToken.None);

        // OPEN "manipulado" con un destino en la carga útil: el formato no lo admite.
        byte[] destination = Encoding.ASCII.GetBytes($"127.0.0.1:{serverB.Port}");
        byte[] raw = new byte[5 + destination.Length];
        raw[0] = (byte)FrameType.Open;
        raw[4] = 1;
        destination.CopyTo(raw, 5);
        await relaySide.SendRawAsync(raw, CancellationToken.None);

        Frame? error = await relaySide.ReceiveAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FrameType.Error, error?.Type);
        Assert.Equal(ErrorCodes.InvalidFrame, ControlMessages.Deserialize<ErrorMessage>(error!.Value.Payload).Code);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, serverA.Connections);
        Assert.Equal(0, serverB.Connections);
        await relaySide.DisposeAsync();
    }

    [Fact]
    public async Task Unreachable_target_answers_open_fail_and_is_audited()
    {
        int closedPort = FreePort();
        var audit = new RecordingAuditLog();
        await using var harness = new AgentHarness(new SqlTarget("127.0.0.1", closedPort, "cerrado"), audit);

        var ex = await Assert.ThrowsAsync<TunnelOpenException>(() => harness.Relay.OpenStreamAsync(CancellationToken.None));

        Assert.Contains("servidor SQL", ex.Message, StringComparison.Ordinal);
        await WaitUntilAsync(() => audit.Records.Count == 1);
        Assert.StartsWith("rechazado:", audit.Records.Single().Result, StringComparison.Ordinal);
        Assert.Equal(0, harness.Agent.ActiveStreams);
    }

    [Fact]
    public async Task Audit_records_byte_counts_but_never_payload()
    {
        await using var server = new FakeSqlServer("A");
        var audit = new RecordingAuditLog();
        await using var harness = new AgentHarness(new SqlTarget("127.0.0.1", server.Port, "A"), audit);

        TunnelStream stream = await harness.Relay.OpenStreamAsync(CancellationToken.None);
        await stream.WriteAsync("SELECT secreto"u8.ToArray());
        byte[] response = new byte[16];
        await stream.ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await stream.CompleteWritesAsync();
        await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await WaitUntilAsync(() => audit.Records.Count == 1);
        AuditRecord record = audit.Records.Single();
        Assert.Equal(14, record.BytesIn);
        Assert.Equal(16, record.BytesOut);
        Assert.DoesNotContain("secreto", record.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stream_limit_from_the_configuration_is_respected()
    {
        await using var server = new FakeSqlServer("A");
        await using var harness = new AgentHarness(new SqlTarget("127.0.0.1", server.Port, "A"), new RecordingAuditLog(), maxStreams: 2);

        await harness.Relay.OpenStreamAsync(CancellationToken.None);
        await harness.Relay.OpenStreamAsync(CancellationToken.None);
        await Assert.ThrowsAsync<TunnelOpenException>(() => harness.Relay.OpenStreamAsync(CancellationToken.None));
    }

    [Fact]
    public void Settings_text_never_contains_the_secret()
    {
        var settings = new AgentRuntimeSettings
        {
            RelayUrl = new Uri("https://relay.example.com"),
            AgentId = "agt-123",
            AgentSecret = "super-secreto-que-no-debe-salir",
            Target = new SqlTarget("srv", 1433, "srv"),
        };
        Assert.DoesNotContain("super-secreto", settings.ToString(), StringComparison.Ordinal);
        Assert.Contains("agt-123", settings.ToString(), StringComparison.Ordinal);
    }

    internal static AgentTunnel CreateTunnel(SqlTarget target, IAuditLog audit, int maxStreams = 32)
    {
        var settings = new AgentRuntimeSettings
        {
            RelayUrl = new Uri("https://relay.example.com"),
            AgentId = "agt-pruebas",
            AgentSecret = "secreto",
            Target = target,
            MaxStreams = maxStreams,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new AgentTunnel(settings, new AgentStateTracker(null, TimeProvider.System, settings), audit, NullLogger<AgentTunnel>.Instance, TimeProvider.System);
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    /// <summary>Relay simulado en memoria frente al AgentTunnel real.</summary>
    private sealed class AgentHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _relayRun;
        private readonly Task _agentRun;

        public AgentHarness(SqlTarget target, IAuditLog audit, int maxStreams = 32)
        {
            (InMemoryFrameChannel relayChannel, InMemoryFrameChannel agentChannel) = InMemoryFrameChannel.CreatePair();
            AgentTunnel tunnel = CreateTunnel(target, audit, maxStreams);
            Relay = new TunnelMultiplexer(relayChannel, TunnelRole.Relay, new TunnelOptions());
            Agent = new TunnelMultiplexer(agentChannel, TunnelRole.Agent, new TunnelOptions { MaxStreams = maxStreams }, s => tunnel.HandleOpenAsync(s, _cts.Token));
            _relayRun = Relay.RunAsync(_cts.Token);
            _agentRun = Agent.RunAsync(_cts.Token);
        }

        public TunnelMultiplexer Relay { get; }

        public TunnelMultiplexer Agent { get; }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                await Task.WhenAll(_relayRun, _agentRun).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                // Esperado.
            }

            _cts.Dispose();
        }
    }
}

internal sealed record AuditRecord(uint StreamId, long BytesIn, long BytesOut, string Result);

internal sealed class RecordingAuditLog : IAuditLog
{
    private readonly ConcurrentQueue<AuditRecord> _records = new();

    public IReadOnlyCollection<AuditRecord> Records => _records;

    public void RecordStream(uint streamId, DateTimeOffset openedAt, DateTimeOffset closedAt, long bytesIn, long bytesOut, string result) =>
        _records.Enqueue(new AuditRecord(streamId, bytesIn, bytesOut, result));
}
