using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Tunnel.Protocol;

namespace SageConnected.Relay.Tests;

public class RelayIsolationTests
{
    [Fact]
    public async Task Connection_from_a_source_not_in_the_allowlist_is_closed_and_never_reaches_the_agent()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        // Solo se permite 10.99.99.99: la prueba conecta desde 127.0.0.1.
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync("Cliente A", "10.99.99.99");
        int opens = 0;
        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, s =>
        {
            Interlocked.Increment(ref opens);
            return FakeAgent.EchoAsync(s);
        });

        await RelayFixture.AssertConnectionRejectedAsync(port);
        await Task.Delay(200);
        Assert.Equal(0, opens);
    }

    [Fact]
    public async Task Allowed_source_reaches_the_agent()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync("Cliente A", "10.0.0.0/8", "127.0.0.1");
        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync("eco"u8.ToArray());
        byte[] buffer = new byte[3];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("eco"u8.ToArray(), buffer);
    }

    [Fact]
    public async Task Allowlist_changes_apply_without_restart()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync("Cliente A", "127.0.0.1");
        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);

        HttpResponseMessage patch = await relay.Admin.PatchAsJsonAsync($"/admin/agents/{agentId}", new { allowedSources = new[] { "10.1.2.3" } });
        patch.EnsureSuccessStatusCode();

        await RelayFixture.AssertConnectionRejectedAsync(port);
    }

    [Fact]
    public async Task Client_is_disconnected_immediately_when_the_agent_is_offline()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, int port, _) = await relay.CreateEnrolledAgentAsync();

        await RelayFixture.AssertConnectionRejectedAsync(port, TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("")]
    [InlineData("no-es-ip")]
    public void Relay_refuses_to_start_if_tunnel_ports_would_bind_to_all_interfaces(string bindAddress)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RelayApp.Create(
            ["--environment", "Testing"],
            options =>
            {
                options.TunnelBindAddress = bindAddress;
                options.AdminToken = RelayFixture.AdminToken;
                options.PublicBaseUrl = "https://relay.example.com";
                options.DatabasePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
            }));
        Assert.Contains("TunnelBindAddress", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Relay_refuses_to_start_without_a_strong_admin_token()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RelayApp.Create(
            ["--environment", "Testing"],
            options =>
            {
                options.TunnelBindAddress = "127.0.0.1";
                options.AdminToken = "corto";
                options.PublicBaseUrl = "https://relay.example.com";
            }));
        Assert.Contains("token", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_endpoint_only_answers_the_allowed_source_of_that_port()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync("Cliente A", "127.0.0.1");
        (_, int otherPort, _) = await relay.CreateEnrolledAgentAsync("Cliente B", "10.1.1.1");

        JsonElement offline = await relay.Status.GetFromJsonAsync<JsonElement>($"/status/{port}");
        Assert.False(offline.GetProperty("online").GetBoolean());

        await using (FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync))
        {
            JsonElement online = await relay.Status.GetFromJsonAsync<JsonElement>($"/status/{port}");
            Assert.True(online.GetProperty("online").GetBoolean());
            Assert.Equal("1.0.0", online.GetProperty("version").GetString());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await relay.Status.GetAsync($"/status/{otherPort}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await relay.Status.GetAsync("/status/1")).StatusCode);
    }

    [Fact]
    public async Task Max_streams_per_agent_is_enforced()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync(o => o.MaxStreamsPerAgent = 2);
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync();
        var release = new TaskCompletionSource();
        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, async s =>
        {
            await s.AcceptAsync(CancellationToken.None);
            await release.Task;
        });

        var clients = new List<TcpClient>();
        for (int i = 0; i < 2; i++)
        {
            var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            clients.Add(c);
        }

        await WaitUntilAsync(() => agent.Mux.ActiveStreams == 2);
        await RelayFixture.AssertConnectionRejectedAsync(port, TimeSpan.FromSeconds(5));
        Assert.Equal(2, agent.Mux.ActiveStreams);
        release.SetResult();
        clients.ForEach(c => c.Dispose());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
