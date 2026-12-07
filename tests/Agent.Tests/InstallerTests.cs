using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Text;
using SageConnected.Agent.Cli;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tunnel;

namespace SageConnected.Agent.Tests;

/// <summary>Piezas que usa el instalador de Windows: fichero de resultado, destinos SQL y comandos de comprobación.</summary>
public sealed class InstallerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scon-installer-tests", Guid.NewGuid().ToString("N"));

    public InstallerTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void Result_file_is_a_utf16_ini_with_single_line_values()
    {
        string path = Path.Combine(_directory, "r.ini");
        InstallerResult.Failure("Línea uno\r\nlínea dos")
            .Set("displayName", "Adding Serveis de Gestió")
            .Set("sql1", "target", "SERVIDOR\\SAGE,1433")
            .Write(path);

        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes[..2]);
        Assert.Equal(
            "[result]\r\nok=0\r\nerror=Línea uno  línea dos\r\ndisplayName=Adding Serveis de Gestió\r\n\r\n[sql1]\r\ntarget=SERVIDOR\\SAGE,1433\r\n\r\n",
            Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("  \"entre comillas\"  ", "entre comillas")]
    [InlineData("a\tb\nc", "a b c")]
    public void Values_are_cleaned_for_the_ini_reader(string? input, string expected)
    {
        Assert.Equal(expected, InstallerResult.Clean(input));
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public void Windows_ini_reader_used_by_the_installer_sees_the_values_with_accents()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "GetPrivateProfileString solo existe en Windows.");
        string path = Path.Combine(_directory, "r.ini");
        InstallerResult.Success().Set("displayName", "Adding Serveis de Gestió · Ñandú").Write(path);

        Assert.Equal("1", NativeIni.Read(path, "result", "ok"));
        Assert.Equal("Adding Serveis de Gestió · Ñandú", NativeIni.Read(path, "result", "displayName"));
        Assert.Equal("(no)", NativeIni.Read(path, "result", "error", "(no)"));
    }

    [Theory]
    [InlineData("localhost", null, 1433, "localhost,1433")]
    [InlineData("SRV", "SAGE", 1500, "SRV\\SAGE,1500")]
    [InlineData("SRV", "SAGE", null, "SRV\\SAGE")]
    public void Detected_instances_are_passed_on_with_their_port_when_known(string host, string? instance, int? port, string expected)
    {
        Assert.Equal(expected, SqlTargetResolver.TargetText(new SqlInstanceInfo(host, instance, port, null, "registro")));
    }

    [Fact]
    public async Task Resolver_uses_the_explicit_or_default_port_and_reports_bad_input()
    {
        SqlTargetResolution withPort = await SqlTargetResolver.ResolveAsync("SRV\\SAGE,1500", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(new SqlTarget("SRV", 1500, "SRV\\SAGE,1500"), withPort.Target);

        SqlTargetResolution plain = await SqlTargetResolver.ResolveAsync(" 192.168.1.10 ", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(1433, plain.Target?.Port);

        SqlTargetResolution bad = await SqlTargetResolver.ResolveAsync("SRV,99999", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Null(bad.Target);
        Assert.Contains("99999", bad.Error, StringComparison.Ordinal);

        Assert.NotNull((await SqlTargetResolver.ResolveAsync("", TimeSpan.FromSeconds(1), CancellationToken.None)).Error);
    }

    [Fact]
    public void Relay_connection_failures_are_explained_in_spanish()
    {
        Assert.Contains("certificado", RelayHttp.DescribeFailure(
            new HttpRequestException("The SSL connection could not be established.", new AuthenticationException("bad"))), StringComparison.Ordinal);
        Assert.Contains("no se encuentra", RelayHttp.DescribeFailure(
            new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound))), StringComparison.Ordinal);
        Assert.Equal("no responde", RelayHttp.DescribeFailure(new TaskCanceledException()));
        Assert.Equal("respondió con el error HTTP 502", RelayHttp.DescribeFailure(
            new HttpRequestException("x", null, HttpStatusCode.BadGateway)));
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public async Task Check_sql_reports_a_server_that_answers_and_one_that_does_not()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Los comandos del instalador solo existen en Windows.");
        await using var sql = new FakeSqlServer("SQL");
        string ok = Path.Combine(_directory, "ok.ini");
        Assert.Equal(0, await InstallerCommands.CheckSqlAsync(Args("check-sql", "--target", $"127.0.0.1,{sql.Port}", "--result", ok), CancellationToken.None));
        Assert.Equal("1", IniFile.Get(ok, "result", "ok"));
        Assert.Contains("SQL Server", IniFile.Get(ok, "result", "detail"), StringComparison.Ordinal);

        int closedPort = ClosedPort();
        string failed = Path.Combine(_directory, "failed.ini");
        Assert.Equal(1, await InstallerCommands.CheckSqlAsync(Args("check-sql", "--target", $"127.0.0.1,{closedPort}", "--result", failed), CancellationToken.None));
        Assert.Equal("0", IniFile.Get(failed, "result", "ok"));
        Assert.Contains("rechazada", IniFile.Get(failed, "result", "error"), StringComparison.Ordinal);
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public async Task Check_code_rejects_a_malformed_code_or_proxy_without_network_access()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Los comandos del instalador solo existen en Windows.");
        string path = Path.Combine(_directory, "code.ini");
        Assert.Equal(1, await InstallerCommands.CheckCodeAsync(Args("check-code", "--code", "SCON-12", "--result", path), insecureDev: false, CancellationToken.None));
        Assert.Contains("formato", IniFile.Get(path, "result", "error"), StringComparison.Ordinal);

        Assert.Equal(1, await InstallerCommands.CheckCodeAsync(
            Args("check-code", "--code", "SCON-7K2M-Q9XT-4HDP@relay.example.com", "--proxy", "ftp://proxy", "--result", path), insecureDev: false, CancellationToken.None));
        Assert.Contains("proxy", IniFile.Get(path, "result", "error"), StringComparison.Ordinal);

        Assert.Equal(1, await InstallerCommands.CheckCodeAsync(Args("check-code", "--code", "SCON-7K2M-Q9XT-4HDP", "--result", path), insecureDev: false, CancellationToken.None));
        Assert.Contains("@", IniFile.Get(path, "result", "error"), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    internal static CommandLine Args(params string[] args) => CommandLine.Parse(args);

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>La misma función de Windows con la que Inno Setup lee el fichero (GetIniString).</summary>
    [SupportedOSPlatform("windows")]
    private static class NativeIni
    {
        public static string Read(string path, string section, string key, string defaultValue = "")
        {
            char[] buffer = new char[512];
            uint length = GetPrivateProfileStringW(section, key, defaultValue, buffer, (uint)buffer.Length, path);
            return new string(buffer, 0, (int)length);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetPrivateProfileStringW(string section, string key, string defaultValue, [Out] char[] buffer, uint size, string fileName);
    }
}
