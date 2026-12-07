using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SageConnected.Agent.Enrollment;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tests;
using SageConnected.Agent.Tunnel;
using SageConnected.Relay.Tests;
using SageConnected.Relay.Tunnels;
using Tunnel.Protocol;

namespace SageConnected.EndToEnd.Tests;

/// <summary>
/// Relay real (Kestrel + SQLite) y agente real (WebSocket, alta, sondeo SQL, multiplexor) en la
/// misma máquina: un cliente TCP conecta al puerto del relay y sus bytes llegan al servidor SQL simulado.
/// </summary>
public class TunnelEndToEndTests
{
    [Fact]
    public async Task Client_reaches_the_sql_server_through_relay_and_agent()
    {
        await using var sql = new FakeSqlServer("SQL");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget("127.0.0.1", sql.Port, "SERVIDOR\\SAGE"));

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, agent.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync("SELECT 1"u8.ToArray());
        byte[] response = new byte[12];
        await stream.ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("SQL:SELECT 1", Encoding.ASCII.GetString(response));

        client.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        await WaitUntilAsync(() => agent.Audit.Records.Count == 1);
        Assert.Equal("ok", agent.Audit.Records.Single().Result);
    }

    [Fact]
    public async Task Concurrent_clients_transfer_large_payloads_intact()
    {
        await using var sql = new FakeSqlServer("SQL", tagResponses: false);
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget("127.0.0.1", sql.Port, "SQL"));

        const int clients = 8;
        const int size = 4 * 1024 * 1024;
        await Task.WhenAll(Enumerable.Range(0, clients).Select(async i =>
        {
            byte[] data = RandomNumberGenerator.GetBytes(size);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, agent.Port);
            NetworkStream stream = client.GetStream();

            Task send = Task.Run(async () =>
            {
                for (int offset = 0; offset < size; offset += 100_000)
                {
                    await stream.WriteAsync(data.AsMemory(offset, Math.Min(100_000, size - offset)));
                }

                client.Client.Shutdown(SocketShutdown.Send);
            });

            byte[] received = new byte[size];
            await stream.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
            await send;
            Assert.True(SHA256.HashData(data).AsSpan().SequenceEqual(SHA256.HashData(received)), $"Cliente {i}: datos corruptos.");
            Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        }));

        await WaitUntilAsync(() => agent.Audit.Records.Count == clients);
        Assert.All(agent.Audit.Records, r =>
        {
            Assert.Equal(size, r.BytesIn);
            Assert.Equal(size, r.BytesOut);
        });
    }

    [Fact]
    public async Task Relay_status_and_agent_state_show_the_connection_and_the_sql_check()
    {
        await using var sql = new FakeSqlServer("SQL");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget("127.0.0.1", sql.Port, "SQL"), "Talleres Pérez S.L.");

        JsonElement status = await relay.Status.GetFromJsonAsync<JsonElement>($"/status/{agent.Port}");
        Assert.True(status.GetProperty("online").GetBoolean());

        JsonElement view = await relay.Admin.GetFromJsonAsync<JsonElement>($"/admin/agents/{agent.AgentId}");
        Assert.True(view.GetProperty("online").GetBoolean());
        Assert.True(view.GetProperty("enrolled").GetBoolean());

        AgentRuntimeState state = agent.State.Snapshot();
        Assert.Equal("conectado", state.Connection);
        Assert.Equal("Talleres Pérez S.L.", state.DisplayName);
        Assert.True(state.LastSqlCheck?.Ok, state.LastSqlCheck?.Detail);
        Assert.Contains("SQL Server 2019", state.LastSqlCheck!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_is_closed_when_the_sql_server_is_down()
    {
        var sql = new FakeSqlServer("SQL");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget("127.0.0.1", sql.Port, "SQL"));
        await sql.DisposeAsync();

        await RelayFixture.AssertConnectionRejectedAsync(agent.Port, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => agent.Audit.Records.Count == 1);
        Assert.StartsWith("rechazado:", agent.Audit.Records.Single().Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_reconnects_by_itself_after_losing_the_connection()
    {
        await using var sql = new FakeSqlServer("SQL");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget("127.0.0.1", sql.Port, "SQL"));

        var registry = relay.App.Services.GetRequiredService<AgentSessionRegistry>();
        AgentSession first = registry.Get(agent.AgentId)!;
        await registry.DisconnectAsync(agent.AgentId, ErrorCodes.Shutdown, "corte de prueba");

        await WaitUntilAsync(() => registry.Get(agent.AgentId) is { } s && !ReferenceEquals(s, first), TimeSpan.FromSeconds(15));

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, agent.Port);
        await client.GetStream().WriteAsync("hola"u8.ToArray());
        byte[] response = new byte[8];
        await client.GetStream().ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("SQL:hola", Encoding.ASCII.GetString(response));
    }

    [Fact]
    public async Task Enrollment_rejects_a_reused_code_with_a_clear_message()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, _, string code) = await relay.CreateAgentAsync();
        EnrollmentClient enrollment = EnrollmentClient.Create(null, insecureDev: true);
        Assert.True(EnrollmentCode.TryParse(code, out EnrollmentCode? parsed));

        EnrollmentResponse first = await enrollment.EnrollAsync(relay.PublicUrl, parsed!, "PRUEBAS", CancellationToken.None);
        Assert.StartsWith("agt-", first.AgentId, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<EnrollmentException>(() => enrollment.EnrollAsync(relay.PublicUrl, parsed!, "PRUEBAS", CancellationToken.None));
        Assert.Contains("código", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Prueba opcional contra un SQL Server real: defina SCON_E2E_SQL_CONNECTION con una cadena de
    /// conexión (por ejemplo "Server=localhost,1433;User Id=sa;Password=...;TrustServerCertificate=True").
    /// El agente se configura con el servidor de esa cadena y la consulta viaja por el túnel.
    /// </summary>
    [SkippableFact]
    public async Task Real_sql_server_answers_through_the_tunnel()
    {
        string? connectionString = Environment.GetEnvironmentVariable("SCON_E2E_SQL_CONNECTION");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "Defina SCON_E2E_SQL_CONNECTION para probar con un SQL Server real.");

        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.True(SqlTargetSpec.TryParse(builder.DataSource, out SqlTargetSpec? spec, out string? error), error);
        int port = spec!.Port
            ?? (spec.Instance is null
                ? SqlTargetSpec.DefaultPort
                : await SqlBrowser.ResolveInstancePortAsync(spec.Host, spec.Instance, TimeSpan.FromSeconds(3), CancellationToken.None)
                  ?? throw new InvalidOperationException("SQL Browser no devolvió el puerto de la instancia."));

        await using RelayFixture relay = await RelayFixture.StartAsync();
        await using RunningAgent agent = await RunningAgent.StartAsync(relay, new SqlTarget(spec.Host, port, spec.Display));

        builder.DataSource = $"127.0.0.1,{agent.Port}";
        builder.ConnectTimeout = 15;
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = new("SELECT @@VERSION", connection);
        string? version = (string?)await command.ExecuteScalarAsync();

        Assert.Contains("Microsoft SQL Server", version, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }
}

/// <summary>Agente real dado de alta en el relay de pruebas y conectado por WebSocket.</summary>
internal sealed class RunningAgent : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task _run = Task.CompletedTask;

    private RunningAgent(string agentId, int port, AgentStateTracker state)
    {
        AgentId = agentId;
        Port = port;
        State = state;
    }

    public string AgentId { get; }

    /// <summary>Puerto del relay asignado al agente.</summary>
    public int Port { get; }

    public AgentStateTracker State { get; }

    public RecordingAuditLog Audit { get; } = new();

    public static async Task<RunningAgent> StartAsync(RelayFixture relay, SqlTarget target, string displayName = "Cliente E2E")
    {
        (_, int port, string code) = await relay.CreateAgentAsync(displayName, "127.0.0.1");

        // Alta con el cliente real del agente (como hace el asistente).
        Assert.True(EnrollmentCode.TryParse(code, out EnrollmentCode? parsed));
        EnrollmentResponse enrolled = await EnrollmentClient.Create(null, insecureDev: true)
            .EnrollAsync(relay.PublicUrl, parsed!, Environment.MachineName, CancellationToken.None);

        var settings = new AgentRuntimeSettings
        {
            RelayUrl = RelayHttp.NormalizeRelayUrl(relay.PublicUrl.ToString(), insecureDev: true),
            AgentId = enrolled.AgentId,
            AgentSecret = enrolled.AgentSecret,
            Target = target,
            InsecureDev = true,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        var state = new AgentStateTracker(null, TimeProvider.System, settings);
        var agent = new RunningAgent(enrolled.AgentId, port, state);
        var tunnel = new AgentTunnel(settings, state, agent.Audit, NullLogger<AgentTunnel>.Instance, TimeProvider.System);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnel.Connected += _ => connected.TrySetResult();
        agent._run = tunnel.RunAsync(agent._cts.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await relay.WaitForSessionAsync(enrolled.AgentId);
        return agent;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _run.WaitAsync(TimeSpan.FromSeconds(10));
        State.Dispose();
        _cts.Dispose();
    }
}

/// <summary>Registro de auditoría en memoria.</summary>
internal sealed class RecordingAuditLog : IAuditLog
{
    private readonly ConcurrentQueue<AuditEntry> _records = new();

    public IReadOnlyCollection<AuditEntry> Records => _records;

    public void RecordStream(uint streamId, DateTimeOffset openedAt, DateTimeOffset closedAt, long bytesIn, long bytesOut, string result) =>
        _records.Enqueue(new AuditEntry(streamId, bytesIn, bytesOut, result));
}

internal sealed record AuditEntry(uint StreamId, long BytesIn, long BytesOut, string Result);
