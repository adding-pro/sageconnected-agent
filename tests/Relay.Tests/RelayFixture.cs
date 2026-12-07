using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SageConnected.Relay;
using SageConnected.Relay.Tunnels;
using Tunnel.Protocol;
using Tunnel.Protocol.Transport;

namespace SageConnected.Relay.Tests;

/// <summary>Relay real (Kestrel + SQLite temporal) en puertos libres de 127.0.0.1.</summary>
public sealed class RelayFixture : IAsyncDisposable
{
    public const string AdminToken = "token-de-pruebas-0123456789abcdef0123456789abcdef";

    private readonly string _directory;

    private RelayFixture(WebApplication app, string directory, int publicPort, int adminPort, int statusPort)
    {
        App = app;
        _directory = directory;
        PublicPort = publicPort;
        AdminPort = adminPort;
        StatusPort = statusPort;
        Public = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") };
        Admin = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{adminPort}") };
        Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        Status = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{statusPort}") };
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public WebApplication App { get; }

    public int PublicPort { get; }

    public int AdminPort { get; }

    public int StatusPort { get; }

    public HttpClient Public { get; }

    public HttpClient Admin { get; }

    public HttpClient Status { get; }

    public Uri PublicUrl => new($"http://127.0.0.1:{PublicPort}");

    public string ManifestPath => Path.Combine(_directory, "update-manifest.json");

    public static async Task<RelayFixture> StartAsync(Action<RelayOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        string directory = Path.Combine(Path.GetTempPath(), "scon-relay-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        (int publicPort, int adminPort, int statusPort) = FreeServicePorts();
        int rangeStart = NextRangeStart();

        WebApplication app = RelayApp.Create(
            ["--environment", "Testing", "--Serilog:MinimumLevel:Default", "Warning"],
            options =>
            {
                options.PublicListen = $"127.0.0.1:{publicPort}";
                options.AdminListen = $"127.0.0.1:{adminPort}";
                options.StatusListen = $"127.0.0.1:{statusPort}";
                options.TunnelBindAddress = "127.0.0.1";
                options.PortRangeStart = rangeStart;
                options.PortRangeEnd = rangeStart + 49;
                options.DatabasePath = Path.Combine(directory, "relay.db");
                options.UpdateManifestPath = Path.Combine(directory, "update-manifest.json");
                options.PublicBaseUrl = $"http://127.0.0.1:{publicPort}";
                options.AdminToken = AdminToken;
                configure?.Invoke(options);
            },
            services);
        await app.StartAsync();
        return new RelayFixture(app, directory, publicPort, adminPort, statusPort);
    }

    /// <summary>Crea un agente y devuelve (agentId, puerto, código de alta).</summary>
    public async Task<(string AgentId, int Port, string Code)> CreateAgentAsync(string name = "Cliente de prueba", params string[] allowedSources)
    {
        HttpResponseMessage response = await Admin.PostAsJsonAsync("/admin/agents", new
        {
            displayName = name,
            allowedSources = allowedSources.Length == 0 ? ["127.0.0.1"] : allowedSources,
        });
        response.EnsureSuccessStatusCode();
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("agentId").GetString()!, body.GetProperty("port").GetInt32(), body.GetProperty("enrollmentCode").GetString()!);
    }

    /// <summary>Canjea el código y devuelve el secreto, o null si el relay lo rechaza.</summary>
    public async Task<string?> EnrollAsync(string code)
    {
        HttpResponseMessage response = await Public.PostAsJsonAsync("/agent/v1/enroll", new { enrollmentCode = code, machineName = "PRUEBAS" });
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("agentSecret").GetString();
    }

    /// <summary>Crea y da de alta un agente: devuelve (agentId, puerto, secreto).</summary>
    public async Task<(string AgentId, int Port, string Secret)> CreateEnrolledAgentAsync(string name = "Cliente de prueba", params string[] allowedSources)
    {
        (string agentId, int port, string code) = await CreateAgentAsync(name, allowedSources);
        string secret = await EnrollAsync(code) ?? throw new InvalidOperationException("El alta falló.");
        return (agentId, port, secret);
    }

    /// <summary>Abre el WebSocket como lo haría un agente. Devuelve el código HTTP si se rechaza.</summary>
    public async Task<(ClientWebSocket? Socket, HttpStatusCode Status)> ConnectWebSocketAsync(string agentId, string secret, string version = "1.0.0")
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {secret}");
        ws.Options.SetRequestHeader(ProtocolConstants.AgentIdHeader, agentId);
        ws.Options.SetRequestHeader(ProtocolConstants.AgentVersionHeader, version);
        ws.Options.CollectHttpResponseDetails = true;
        try
        {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{PublicPort}{ProtocolConstants.ConnectPath}"), CancellationToken.None);
            return (ws, HttpStatusCode.SwitchingProtocols);
        }
        catch (WebSocketException)
        {
            HttpStatusCode status = ws.HttpStatusCode;
            ws.Dispose();
            return (null, status);
        }
    }

    /// <summary>Conecta un agente de prueba completo (saludo + multiplexor con manejador de OPEN).</summary>
    public async Task<FakeAgent> ConnectAgentAsync(string agentId, string secret, Func<TunnelStream, Task> onOpen, int protocolMajor = ProtocolConstants.ProtocolMajor)
    {
        var registry = App.Services.GetRequiredService<AgentSessionRegistry>();
        AgentSession? previous = registry.Get(agentId);
        (ClientWebSocket? ws, HttpStatusCode status) = await ConnectWebSocketAsync(agentId, secret);
        if (ws is null)
        {
            throw new InvalidOperationException($"Conexión rechazada: HTTP {(int)status}");
        }

        var channel = new WebSocketFrameChannel(ws);
        await channel.SendAsync(
            Frame.Hello(new HelloMessage(protocolMajor, 0, agentId, "1.0.0", "PRUEBAS", "Test", "sql:1433", null)),
            CancellationToken.None);
        HelloAckMessage ack = await Handshake.ReceiveAsync<HelloAckMessage>(channel, FrameType.HelloAck, TimeSpan.FromSeconds(10), CancellationToken.None);
        var mux = new TunnelMultiplexer(channel, TunnelRole.Agent, new TunnelOptions(), onOpen);
        var agent = new FakeAgent(ack, mux);

        // El relay envía HELLO_ACK y justo después registra la sesión: se espera a que esté registrada.
        await WaitForSessionAsync(agentId, previous);
        return agent;
    }

    /// <summary>Espera a que el relay tenga registrada una sesión del agente distinta de <paramref name="previous"/>.</summary>
    public async Task WaitForSessionAsync(string agentId, AgentSession? previous = null, TimeSpan? timeout = null)
    {
        var registry = App.Services.GetRequiredService<AgentSessionRegistry>();
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            if (registry.Get(agentId) is { } session && !ReferenceEquals(session, previous))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"El relay no registró la sesión de {agentId}.");
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Public.Dispose();
        Admin.Dispose();
        Status.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Ficheros todavía abiertos en Windows: se limpian en otra ejecución.
        }
    }

    /// <summary>
    /// Conecta al puerto y comprueba que el relay cierra la conexión sin enviar ningún byte. El relay
    /// la cierra con RST, que en Linux puede llegar incluso antes de que termine el connect del cliente.
    /// </summary>
    public static async Task AssertConnectionRejectedAsync(int port, TimeSpan? timeout = null)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            int read = await client.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            Assert.Equal(0, read);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            // Cerrada con RST: es lo esperado.
        }
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Tres puertos libres y distintos: se reservan a la vez para que el sistema no repita ninguno.</summary>
    private static (int Public, int Admin, int Status) FreeServicePorts()
    {
        var listeners = Enumerable.Range(0, 3).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        try
        {
            listeners.ForEach(l => l.Start());
            int[] ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
            return (ports[0], ports[1], ports[2]);
        }
        finally
        {
            listeners.ForEach(l => l.Stop());
        }
    }

    // Rangos de túnel de 50 puertos entre 20000 y 31999, por debajo de los puertos efímeros de Windows
    // (49152+) y Linux (32768+). Dentro de un proceso nunca se solapan; entre procesos de test que corren
    // a la vez (Relay.Tests y EndToEnd.Tests) los separa una base aleatoria y se comprueba que estén libres.
    private const int RangeSize = 50;
    private const int RangeBandStart = 20000;
    private const int RangeSlots = 240;
    private static readonly int SlotBase = Random.Shared.Next(RangeSlots);
    private static int _nextSlot = -1;

    private static int NextRangeStart()
    {
        for (int attempt = 0; attempt < RangeSlots; attempt++)
        {
            int slot = (SlotBase + Interlocked.Increment(ref _nextSlot)) % RangeSlots;
            int start = RangeBandStart + (slot * RangeSize);
            if (FirstPortsAreFree(start, 5))
            {
                return start;
            }
        }

        throw new InvalidOperationException("No se encontró un rango de puertos libre.");
    }

    private static bool FirstPortsAreFree(int start, int count)
    {
        for (int port = start; port < start + count; port++)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
            }
            catch (SocketException)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Agente de prueba conectado al relay.</summary>
public sealed class FakeAgent : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public FakeAgent(HelloAckMessage ack, TunnelMultiplexer mux)
    {
        Ack = ack;
        Mux = mux;
        Run = mux.RunAsync(_cts.Token);
    }

    public HelloAckMessage Ack { get; }

    public TunnelMultiplexer Mux { get; }

    public Task Run { get; }

    public static async Task EchoAsync(TunnelStream stream)
    {
        await stream.AcceptAsync(CancellationToken.None);
        var buffer = new byte[8192];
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
            await Run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // Esperado.
        }

        _cts.Dispose();
    }
}
