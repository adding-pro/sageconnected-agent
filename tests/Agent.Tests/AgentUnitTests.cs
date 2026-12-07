using System.Net;
using System.Runtime.Versioning;
using SageConnected.Agent.Config;
using SageConnected.Agent.Enrollment;
using SageConnected.Agent.Tunnel;

namespace SageConnected.Agent.Tests;

public class ReconnectBackoffTests
{
    [Fact]
    public void Grows_exponentially_with_jitter_up_to_sixty_seconds()
    {
        var backoff = new ReconnectBackoff(new Random(1234));
        double[] ceilings = [1, 2, 4, 8, 16, 32, 60, 60, 60, 60];

        foreach (double ceiling in ceilings)
        {
            TimeSpan delay = backoff.Next();
            Assert.InRange(delay.TotalSeconds, ceiling / 2, ceiling);
        }
    }

    [Fact]
    public void Reset_starts_again_from_one_second()
    {
        var backoff = new ReconnectBackoff(new Random(1));
        for (int i = 0; i < 8; i++)
        {
            backoff.Next();
        }

        backoff.Reset();
        Assert.InRange(backoff.Next().TotalSeconds, 0.5, 1);
    }

    [Fact]
    public void Jitter_spreads_reconnections()
    {
        var delays = Enumerable.Range(0, 50).Select(i =>
        {
            var b = new ReconnectBackoff(new Random(i));
            for (int n = 0; n < 6; n++)
            {
                b.Next();
            }

            return b.Next().TotalSeconds;
        }).ToList();

        Assert.True(delays.Max() - delays.Min() > 10, "Las esperas deberían repartirse entre 30 y 60 s.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 300)]
    [InlineData(HttpStatusCode.Forbidden, 300)]
    [InlineData(HttpStatusCode.UpgradeRequired, 3600)]
    public void Rejections_have_their_own_waits(HttpStatusCode status, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), ReconnectBackoff.ForRejection(status));
    }

    [Fact]
    public void Other_rejections_use_the_normal_backoff()
    {
        Assert.Null(ReconnectBackoff.ForRejection(HttpStatusCode.BadGateway));
    }
}

public class EnrollmentCodeTests
{
    [Theory]
    [InlineData("SCON-7K2M-Q9XT-4HDP", "SCON-7K2M-Q9XT-4HDP", null)]
    [InlineData("  scon-7k2m-q9xt-4hdp ", "SCON-7K2M-Q9XT-4HDP", null)]
    [InlineData("SCON 7K2M Q9XT 4HDP", "SCON-7K2M-Q9XT-4HDP", null)]
    [InlineData("SCON-7K2M-Q9XT-4HDP@relay.example.com", "SCON-7K2M-Q9XT-4HDP", "relay.example.com")]
    [InlineData("SCON-7K2M-Q9XT-4HDP@http://localhost:5080", "SCON-7K2M-Q9XT-4HDP", "http://localhost:5080")]
    public void Parses_codes_with_or_without_relay(string input, string code, string? host)
    {
        Assert.True(EnrollmentCode.TryParse(input, out EnrollmentCode? parsed));
        Assert.Equal(code, parsed!.Code);
        Assert.Equal(host, parsed.RelayHost);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SCON-7K2M-Q9XT")]
    [InlineData("ABCD-7K2M-Q9XT-4HDP")]
    [InlineData("SCON-7K2M-Q9XT-4HD!")]
    [InlineData("SCON-7K2M-Q9XT-4HDP-XXXX")]
    public void Rejects_malformed_codes(string? input)
    {
        Assert.False(EnrollmentCode.TryParse(input, out _));
    }
}

public class RelayHttpTests
{
    [Theory]
    [InlineData("relay.example.com", "https://relay.example.com/")]
    [InlineData("https://relay.example.com/", "https://relay.example.com/")]
    [InlineData("https://relay.example.com/cualquier/ruta", "https://relay.example.com/")]
    [InlineData("https://relay.example.com:8443", "https://relay.example.com:8443/")]
    public void Normalizes_relay_addresses(string input, string expected)
    {
        Assert.Equal(new Uri(expected), RelayHttp.NormalizeRelayUrl(input, insecureDev: false));
    }

    [Fact]
    public void Plain_http_requires_insecure_dev()
    {
        Assert.Throws<ArgumentException>(() => RelayHttp.NormalizeRelayUrl("http://localhost:5080", insecureDev: false));
        Assert.Equal(new Uri("http://localhost:5080/"), RelayHttp.NormalizeRelayUrl("http://localhost:5080", insecureDev: true));
    }

    [Theory]
    [InlineData("ftp://relay.example.com")]
    [InlineData("https://")]
    [InlineData("no es una url")]
    public void Rejects_invalid_addresses(string input)
    {
        Assert.Throws<ArgumentException>(() => RelayHttp.NormalizeRelayUrl(input, insecureDev: true));
    }

    [Fact]
    public void Websocket_uri_uses_wss_for_https()
    {
        Assert.Equal(new Uri("wss://relay.example.com/agent/v1/connect"), RelayHttp.WebSocketUri(new Uri("https://relay.example.com/")));
        Assert.Equal(new Uri("ws://localhost:5080/agent/v1/connect"), RelayHttp.WebSocketUri(new Uri("http://localhost:5080/")));
    }
}

public class ConfigStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scon-agent-tests", Guid.NewGuid().ToString("N"));

    [SkippableFact]
    [SupportedOSPlatform("windows")] // Fuera de Windows, Skip.IfNot la marca como omitida.
    public void Dpapi_round_trip_and_the_file_never_contains_the_plain_secret()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI solo existe en Windows.");
        var protector = new DpapiSecretProtector();
        var store = new ConfigStore(new AgentPaths(_directory, _directory), protector, securePermissions: false);
        const string secret = "Zm9vYmFyLXNlY3JldG8tZGUtcHJ1ZWJhcy0xMjM0NTY3ODkw";

        AgentConfig config = SampleConfig(store.ProtectSecret(secret));
        store.Save(config);

        string json = File.ReadAllText(Path.Combine(_directory, "config.json"));
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        AgentConfig loaded = store.Load();
        Assert.Equal(secret, store.UnprotectSecret(loaded));
        Assert.Equal("SERVIDOR\\SAGE200", loaded.Target.Display);
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")]
    public void Corrupted_protected_secret_gives_a_clear_error()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI solo existe en Windows.");
        var protector = new DpapiSecretProtector();
        var ex = Assert.Throws<ConfigException>(() => protector.Unprotect(Convert.ToBase64String(new byte[64])));
        Assert.Contains("asistente", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_or_incomplete_configuration_is_reported()
    {
        var store = new ConfigStore(new AgentPaths(_directory, _directory), new ReversingProtector(), securePermissions: false);
        Assert.False(store.Exists);
        Assert.Throws<ConfigException>(store.Load);

        AgentConfig incomplete = SampleConfig("x");
        incomplete.Target.Port = 0;
        Assert.Throws<ConfigException>(() => store.Save(incomplete));

        AgentConfig badLimits = SampleConfig("x");
        badLimits.MaxStreams = 0;
        Assert.Throws<ConfigException>(() => store.Save(badLimits));
    }

    [Fact]
    public void Configuration_round_trips_and_builds_runtime_settings()
    {
        var store = new ConfigStore(new AgentPaths(_directory, _directory), new ReversingProtector(), securePermissions: false);
        store.Save(SampleConfig(store.ProtectSecret("secreto")));

        AgentConfig loaded = store.Load();
        AgentRuntimeSettings settings = AgentRuntimeSettings.FromConfig(loaded, store.UnprotectSecret(loaded), insecureDev: false);

        Assert.Equal("secreto", settings.AgentSecret);
        Assert.Equal("10.0.0.5", settings.Target.Host);
        Assert.Equal(49712, settings.Target.Port);
        Assert.Equal(new Uri("https://relay.example.com/"), settings.RelayUrl);
    }

    [Fact]
    public void Broken_json_is_reported_as_configuration_error()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "config.json"), "{ esto no es json");
        var store = new ConfigStore(new AgentPaths(_directory, _directory), new ReversingProtector(), securePermissions: false);
        Assert.Throws<ConfigException>(store.Load);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private static AgentConfig SampleConfig(string protectedSecret) => new()
    {
        AgentId = "agt-123456789012",
        RelayUrl = "https://relay.example.com",
        ProtectedSecret = protectedSecret,
        DisplayName = "Cliente de prueba",
        Target = new SqlTargetConfig { Host = "10.0.0.5", Port = 49712, Display = "SERVIDOR\\SAGE200" },
    };

    /// <summary>Protector trivial para probar la configuración fuera de Windows.</summary>
    private sealed class ReversingProtector : ISecretProtector
    {
        public string Protect(string secret) => new(secret.Reverse().ToArray());

        public string Unprotect(string protectedSecret) => new(protectedSecret.Reverse().ToArray());
    }
}
