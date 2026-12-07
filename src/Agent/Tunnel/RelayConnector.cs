using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using Tunnel.Protocol;
using Tunnel.Protocol.Transport;

namespace SageConnected.Agent.Tunnel;

/// <summary>El relay rechazó la conexión con un código HTTP (401, 403, 426...).</summary>
public sealed class RelayRejectedException : Exception
{
    public RelayRejectedException(HttpStatusCode statusCode, Exception inner)
        : base($"El relay rechazó la conexión (HTTP {(int)statusCode}).", inner)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

/// <summary>Conexión con el relay ya saludada (HELLO/HELLO_ACK).</summary>
public sealed class RelayConnection : IAsyncDisposable
{
    private readonly HttpMessageInvoker _invoker;

    internal RelayConnection(IFrameChannel channel, HelloAckMessage ack, HttpMessageInvoker invoker)
    {
        Channel = channel;
        Ack = ack;
        _invoker = invoker;
    }

    public IFrameChannel Channel { get; }

    public HelloAckMessage Ack { get; }

    public async ValueTask DisposeAsync()
    {
        await Channel.DisposeAsync().ConfigureAwait(false);
        _invoker.Dispose();
    }
}

/// <summary>Abre el WebSocket saliente hacia el relay y hace el saludo.</summary>
public static class RelayConnector
{
    private static readonly TimeSpan HelloAckTimeout = TimeSpan.FromSeconds(15);

    public static async Task<RelayConnection> ConnectAsync(AgentRuntimeSettings settings, HelloMessage hello, CancellationToken cancellationToken)
    {
        var invoker = new HttpMessageInvoker(RelayHttp.CreateHandler(settings.ProxyUrl, settings.InsecureDev));
        var webSocket = new ClientWebSocket();
        try
        {
            webSocket.Options.SetRequestHeader("Authorization", $"Bearer {settings.AgentSecret}");
            webSocket.Options.SetRequestHeader(ProtocolConstants.AgentIdHeader, settings.AgentId);
            webSocket.Options.SetRequestHeader(ProtocolConstants.AgentVersionHeader, AgentInfo.VersionText);
            webSocket.Options.SetRequestHeader("User-Agent", $"SageConnectedAgent/{AgentInfo.VersionText}");
            webSocket.Options.KeepAliveInterval = TimeSpan.Zero; // El protocolo tiene su propio PING.
            webSocket.Options.CollectHttpResponseDetails = true;

            try
            {
                await webSocket.ConnectAsync(RelayHttp.WebSocketUri(settings.RelayUrl), invoker, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException ex) when (webSocket.HttpStatusCode is not 0 and not HttpStatusCode.SwitchingProtocols)
            {
                throw new RelayRejectedException(webSocket.HttpStatusCode, ex);
            }

            var channel = new WebSocketFrameChannel(webSocket);
            await channel.SendAsync(Frame.Hello(hello), cancellationToken).ConfigureAwait(false);
            HelloAckMessage ack = await Handshake.ReceiveAsync<HelloAckMessage>(channel, FrameType.HelloAck, HelloAckTimeout, cancellationToken)
                .ConfigureAwait(false);
            return new RelayConnection(channel, ack, invoker);
        }
        catch
        {
            webSocket.Dispose();
            invoker.Dispose();
            throw;
        }
    }
}
