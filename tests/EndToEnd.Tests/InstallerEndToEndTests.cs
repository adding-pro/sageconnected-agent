using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using SageConnected.Agent.Cli;
using SageConnected.Agent.Tests;
using SageConnected.Relay.Tests;

namespace SageConnected.EndToEnd.Tests;

/// <summary>La comprobación del código que hace el instalador antes de instalar nada, contra un relay real.</summary>
public sealed class InstallerEndToEndTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scon-installer-e2e", Guid.NewGuid().ToString("N"));

    public InstallerEndToEndTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public async Task Check_code_reaches_the_relay_without_using_up_the_code()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Los comandos del instalador solo existen en Windows.");
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, _, string code) = await relay.CreateAgentAsync("Instalador E2E");
        string path = Path.Combine(_directory, "code.ini");

        int exit = await InstallerCommands.CheckCodeAsync(
            CommandLine.Parse(["check-code", "--code", code, "--relay", relay.PublicUrl.ToString(), "--result", path]),
            insecureDev: true,
            CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("1", IniFile.Get(path, "result", "ok"));
        Assert.Equal(relay.PublicUrl.Authority, IniFile.Get(path, "result", "relay"));

        // El código sigue sirviendo para el alta que hace después el instalador.
        Assert.NotNull(await relay.EnrollAsync(code));
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public async Task Check_code_explains_that_the_relay_cannot_be_reached()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Los comandos del instalador solo existen en Windows.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int closedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string path = Path.Combine(_directory, "code.ini");

        int exit = await InstallerCommands.CheckCodeAsync(
            CommandLine.Parse(["check-code", "--code", "SCON-7K2M-Q9XT-4HDP", "--relay", $"http://127.0.0.1:{closedPort}", "--result", path]),
            insecureDev: true,
            CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal("0", IniFile.Get(path, "result", "ok"));
        Assert.Contains("conexión rechazada", IniFile.Get(path, "result", "error"), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
