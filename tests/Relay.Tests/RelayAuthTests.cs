using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Tunnel.Protocol;
using Tunnel.Protocol.Transport;

namespace SageConnected.Relay.Tests;

public class RelayAuthTests
{
    [Fact]
    public async Task Bad_secret_or_unknown_agent_is_rejected_with_401()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync();

        (_, HttpStatusCode wrongSecret) = await relay.ConnectWebSocketAsync(agentId, secret + "x");
        (_, HttpStatusCode unknownAgent) = await relay.ConnectWebSocketAsync("agt-noexiste", secret);
        (ClientWebSocket? ok, HttpStatusCode good) = await relay.ConnectWebSocketAsync(agentId, secret);

        Assert.Equal(HttpStatusCode.Unauthorized, wrongSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownAgent);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, good);
        ok!.Dispose();
    }

    [Fact]
    public async Task Agent_that_never_enrolled_cannot_connect()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, _) = await relay.CreateAgentAsync();
        (_, HttpStatusCode status) = await relay.ConnectWebSocketAsync(agentId, "cualquier-cosa");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Disabled_agent_is_rejected_with_403_and_disconnected()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync();
        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);

        (await relay.Admin.PostAsync($"/admin/agents/{agentId}/disable", null)).EnsureSuccessStatusCode();

        await agent.Run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ErrorCodes.Disabled, agent.Mux.CloseReason, StringComparison.Ordinal);
        (_, HttpStatusCode status) = await relay.ConnectWebSocketAsync(agentId, secret);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        (await relay.Admin.PostAsync($"/admin/agents/{agentId}/enable", null)).EnsureSuccessStatusCode();
        (ClientWebSocket? ws, HttpStatusCode again) = await relay.ConnectWebSocketAsync(agentId, secret);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, again);
        ws!.Dispose();
    }

    [Theory]
    [InlineData("0.9.0")]
    [InlineData("no-es-version")]
    [InlineData("")]
    public async Task Old_or_unknown_agent_version_gets_426(string version)
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync();
        (_, HttpStatusCode status) = await relay.ConnectWebSocketAsync(agentId, secret, version);
        Assert.Equal(HttpStatusCode.UpgradeRequired, status);
    }

    [Fact]
    public async Task Unknown_protocol_major_version_is_rejected_with_a_clear_error()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync();

        var ex = await Assert.ThrowsAsync<ProtocolException>(() =>
            relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync, protocolMajor: 2));
        Assert.Equal(ErrorCodes.UnsupportedProtocol, ex.Code);
        Assert.Contains("Actualice el agente", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hello_ack_carries_display_name_latest_version_and_time()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await File.WriteAllTextAsync(relay.ManifestPath,
            """{"version":"1.4.0","url":"https://example.com/a.exe","sha256":"0000000000000000000000000000000000000000000000000000000000000000","signature":"AAAA"}""");
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync("Talleres Pérez S.L.");

        await using FakeAgent agent = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);

        Assert.Equal("Talleres Pérez S.L.", agent.Ack.DisplayName);
        Assert.Equal("1.4.0", agent.Ack.LatestAgentVersion);
        Assert.True(Math.Abs((agent.Ack.ServerTime - DateTimeOffset.UtcNow).TotalMinutes) < 1);
    }

    [Fact]
    public async Task A_new_connection_replaces_the_previous_one()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, int port, string secret) = await relay.CreateEnrolledAgentAsync();

        await using FakeAgent first = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);
        await using FakeAgent second = await relay.ConnectAgentAsync(agentId, secret, FakeAgent.EchoAsync);

        await first.Run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ErrorCodes.Replaced, first.Mux.CloseReason, StringComparison.Ordinal);
        Assert.False(second.Run.IsCompleted);

        // El tráfico va a la conexión nueva.
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync("hola"u8.ToArray());
        byte[] buffer = new byte[4];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("hola"u8.ToArray(), buffer);
    }

    [Fact]
    public async Task Websocket_endpoint_requires_a_websocket_request()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        HttpResponseMessage response = await relay.Public.GetAsync("/agent/v1/connect");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Relay_never_accepts_an_open_from_an_agent()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string secret) = await relay.CreateEnrolledAgentAsync();
        (ClientWebSocket? ws, _) = await relay.ConnectWebSocketAsync(agentId, secret);
        var channel = new WebSocketFrameChannel(ws!);
        await channel.SendAsync(Frame.Hello(new HelloMessage(1, 0, agentId, "1.0.0", "PC", "Test", "sql:1433", null)), CancellationToken.None);
        await Handshake.ReceiveAsync<HelloAckMessage>(channel, FrameType.HelloAck, TimeSpan.FromSeconds(5), CancellationToken.None);

        await channel.SendAsync(Frame.Open(1), CancellationToken.None);

        ErrorMessage? error = null;
        while (await channel.ReceiveAsync(CancellationToken.None) is { } frame)
        {
            if (frame.Type == FrameType.Error)
            {
                error = ControlMessages.Deserialize<ErrorMessage>(frame.Payload);
                break;
            }
        }

        Assert.Equal(ErrorCodes.UnexpectedFrame, error?.Code);
        await channel.DisposeAsync();
    }
}
