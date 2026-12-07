using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Hosting;
using SageConnected.Agent.Config;
using SageConnected.Agent.Enrollment;
using SageConnected.Agent.Hosting;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tests;
using SageConnected.Agent.Tunnel;
using SageConnected.Relay.Tests;

namespace SageConnected.EndToEnd.Tests;

/// <summary>
/// El host completo del agente, tal como lo arranca "SageConnectedAgent.exe run" (inyección de
/// dependencias, Serilog, auditoría en fichero, estado en disco), con carpetas temporales.
/// </summary>
public sealed class AgentHostEndToEndTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scon-host-e2e", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Agent_host_tunnels_traffic_writes_audit_and_state_and_never_logs_the_secret()
    {
        await using var sql = new FakeSqlServer("SQL");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, int port, string code) = await relay.CreateAgentAsync("Host E2E", "127.0.0.1");
        Assert.True(EnrollmentCode.TryParse(code, out EnrollmentCode? parsed));
        EnrollmentResponse enrolled = await EnrollmentClient.Create(null, insecureDev: true)
            .EnrollAsync(relay.PublicUrl, parsed!, "PRUEBAS", CancellationToken.None);

        var paths = new AgentPaths(_directory, _directory);
        var settings = new AgentRuntimeSettings
        {
            RelayUrl = relay.PublicUrl,
            AgentId = enrolled.AgentId,
            AgentSecret = enrolled.AgentSecret,
            Target = new SqlTarget("127.0.0.1", sql.Port, "SERVIDOR\\SAGE"),
            InsecureDev = true,
        };

        using (IHost host = AgentHost.Build(settings, paths, asService: false))
        {
            await host.StartAsync();
            await relay.WaitForSessionAsync(enrolled.AgentId, timeout: TimeSpan.FromSeconds(15));

            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync("SELECT 'dato confidencial'"u8.ToArray());
                byte[] response = new byte[30];
                await stream.ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal("SQL:SELECT 'dato confidencial'", Encoding.UTF8.GetString(response));
                client.Client.Shutdown(SocketShutdown.Send);
                Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            }

            AgentRuntimeState? running = await WaitForStateAsync(paths.StateFile, s => s.TotalStreams == 1);
            Assert.Equal("conectado", running?.Connection);
            Assert.Equal("Host E2E", running?.DisplayName);
            Assert.True(running?.LastSqlCheck?.Ok);

            await host.StopAsync();
        }

        // Al detener el host se liberan los ficheros de log.
        string agentLog = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(paths.LogDirectory, "agent-*.log")));
        string audit = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(paths.LogDirectory, "audit-*.log")));
        string state = await File.ReadAllTextAsync(paths.StateFile);

        Assert.Contains("Conectado al relay", agentLog, StringComparison.Ordinal);
        Assert.Contains("--insecure-dev", agentLog, StringComparison.Ordinal);
        Assert.Single(audit.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("bytes_entrada=26 bytes_salida=30 resultado=\"ok\"", audit, StringComparison.Ordinal);
        Assert.Equal("detenido", AgentStateTracker.Read(paths.StateFile)?.Connection);

        foreach (string content in new[] { agentLog, audit, state })
        {
            Assert.DoesNotContain(enrolled.AgentSecret, content, StringComparison.Ordinal);
            Assert.DoesNotContain(code, content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dato confidencial", content, StringComparison.Ordinal);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Algún fichero todavía abierto: es una carpeta temporal.
        }
    }

    private static async Task<AgentRuntimeState?> WaitForStateAsync(string path, Func<AgentRuntimeState, bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        AgentRuntimeState? state = null;
        while (DateTime.UtcNow < deadline)
        {
            state = AgentStateTracker.Read(path);
            if (state is not null && condition(state))
            {
                return state;
            }

            await Task.Delay(100);
        }

        return state;
    }
}
