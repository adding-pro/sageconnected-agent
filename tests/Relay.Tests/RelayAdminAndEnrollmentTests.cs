using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SageConnected.Relay.Security;

namespace SageConnected.Relay.Tests;

public class RelayAdminAndEnrollmentTests
{
    [Fact]
    public async Task Admin_api_only_answers_on_its_port_and_with_the_token()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();

        // Puerto público y de estado: la API no existe ahí, ni siquiera con token.
        using var publicRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/agents");
        publicRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RelayFixture.AdminToken);
        Assert.Equal(HttpStatusCode.NotFound, (await relay.Public.SendAsync(publicRequest)).StatusCode);
        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/agents");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RelayFixture.AdminToken);
        Assert.Equal(HttpStatusCode.NotFound, (await relay.Status.SendAsync(statusRequest)).StatusCode);

        // Puerto de administración: sin token o con token incorrecto, 401.
        using var anonymous = new HttpClient { BaseAddress = relay.Admin.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/admin/agents")).StatusCode);
        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RelayFixture.AdminToken + "x");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/admin/agents")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await relay.Admin.GetAsync("/admin/agents")).StatusCode);

        // Y las rutas públicas no se sirven en el puerto de administración.
        Assert.Equal(HttpStatusCode.NotFound, (await relay.Admin.GetAsync("/agent/v1/update")).StatusCode);
    }

    [Fact]
    public async Task Admin_api_rejects_sources_outside_its_allowlist()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync(o => o.AdminAllowedSources = ["10.20.30.40/32"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await relay.Admin.GetAsync("/admin/agents")).StatusCode);
    }

    [Fact]
    public async Task Agent_lifecycle_through_the_admin_api()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        HttpResponseMessage created = await relay.Admin.PostAsJsonAsync("/admin/agents", new
        {
            displayName = "Distribuciones Norte",
            allowedSources = new[] { "172.30.0.21" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement body = await created.Content.ReadFromJsonAsync<JsonElement>();
        string agentId = body.GetProperty("agentId").GetString()!;
        string code = body.GetProperty("enrollmentCode").GetString()!;
        Assert.Matches("^SCON-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", code);
        Assert.EndsWith($"@{relay.PublicUrl.GetLeftPart(UriPartial.Authority)}", body.GetProperty("enrollmentCodeWithHost").GetString(), StringComparison.Ordinal);

        JsonElement agent = await relay.Admin.GetFromJsonAsync<JsonElement>($"/admin/agents/{agentId}");
        Assert.Equal("Distribuciones Norte", agent.GetProperty("displayName").GetString());
        Assert.False(agent.GetProperty("online").GetBoolean());
        Assert.False(agent.GetProperty("enrolled").GetBoolean());
        Assert.Equal("172.30.0.21/32", agent.GetProperty("allowedSources")[0].GetString());

        JsonElement list = await relay.Admin.GetFromJsonAsync<JsonElement>("/admin/agents");
        Assert.Equal(1, list.GetArrayLength());

        HttpResponseMessage patched = await relay.Admin.PatchAsJsonAsync($"/admin/agents/{agentId}", new { displayName = "Distribuciones Norte S.A." });
        Assert.Equal("Distribuciones Norte S.A.", (await patched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("displayName").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await relay.Admin.DeleteAsync($"/admin/agents/{agentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await relay.Admin.GetAsync($"/admin/agents/{agentId}")).StatusCode);
        Assert.Null(await relay.EnrollAsync(code));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"0.0.0.0/0\"]")]
    [InlineData("[\"no-es-ip\"]")]
    public async Task Invalid_allowed_sources_are_rejected(string sources)
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        using var content = new StringContent($"{{\"displayName\":\"X\",\"allowedSources\":{sources}}}", System.Text.Encoding.UTF8, "application/json");
        HttpResponseMessage response = await relay.Admin.PostAsync("/admin/agents", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Ports_are_auto_assigned_and_explicit_ports_must_be_free_and_in_range()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, int first, _) = await relay.CreateAgentAsync("A");
        (_, int second, _) = await relay.CreateAgentAsync("B");
        Assert.NotEqual(first, second);

        HttpResponseMessage duplicate = await relay.Admin.PostAsJsonAsync("/admin/agents", new { displayName = "C", port = first, allowedSources = new[] { "127.0.0.1" } });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        HttpResponseMessage outOfRange = await relay.Admin.PostAsJsonAsync("/admin/agents", new { displayName = "D", port = 80, allowedSources = new[] { "127.0.0.1" } });
        Assert.Equal(HttpStatusCode.BadRequest, outOfRange.StatusCode);
    }

    [Fact]
    public async Task Enrollment_code_is_single_use()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, _, string code) = await relay.CreateAgentAsync();

        Assert.NotNull(await relay.EnrollAsync(code));
        Assert.Null(await relay.EnrollAsync(code));
    }

    [Fact]
    public async Task Enrollment_code_is_accepted_in_lowercase_and_with_host_suffix()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (_, _, string code) = await relay.CreateAgentAsync();
        Assert.NotNull(await relay.EnrollAsync($"{code.ToLowerInvariant()}@relay.example.com"));
    }

    [Fact]
    public async Task Enrollment_code_expires_after_seven_days()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using RelayFixture relay = await RelayFixture.StartAsync(services: s => s.AddSingleton<TimeProvider>(clock));
        (_, _, string expiring) = await relay.CreateAgentAsync("A");
        (_, _, string valid) = await relay.CreateAgentAsync("B");

        clock.Advance(TimeSpan.FromDays(6));
        Assert.NotNull(await relay.EnrollAsync(valid));

        clock.Advance(TimeSpan.FromDays(1.1));
        Assert.Null(await relay.EnrollAsync(expiring));
    }

    [Fact]
    public async Task Rotating_the_enrollment_invalidates_the_old_code_and_reenrolling_invalidates_the_old_secret()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string oldCode) = await relay.CreateAgentAsync();
        string oldSecret = (await relay.EnrollAsync(oldCode))!;

        JsonElement rotated = await (await relay.Admin.PostAsync($"/admin/agents/{agentId}/rotate-enrollment", null))
            .Content.ReadFromJsonAsync<JsonElement>();
        string newCode = rotated.GetProperty("enrollmentCode").GetString()!;
        Assert.NotEqual(oldCode, newCode);

        string newSecret = (await relay.EnrollAsync(newCode))!;
        Assert.NotEqual(oldSecret, newSecret);

        (_, HttpStatusCode oldStatus) = await relay.ConnectWebSocketAsync(agentId, oldSecret);
        (var ws, HttpStatusCode newStatus) = await relay.ConnectWebSocketAsync(agentId, newSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, oldStatus);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, newStatus);
        ws!.Dispose();
    }

    [Fact]
    public async Task Rotating_before_use_invalidates_the_previous_pending_code()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string firstCode) = await relay.CreateAgentAsync();
        await relay.Admin.PostAsync($"/admin/agents/{agentId}/rotate-enrollment", null);
        Assert.Null(await relay.EnrollAsync(firstCode));
    }

    [Fact]
    public async Task Enrolling_a_disabled_agent_fails_without_using_up_the_code()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        (string agentId, _, string code) = await relay.CreateAgentAsync();
        (await relay.Admin.PostAsync($"/admin/agents/{agentId}/disable", null)).EnsureSuccessStatusCode();

        Assert.Null(await relay.EnrollAsync(code));

        (await relay.Admin.PostAsync($"/admin/agents/{agentId}/enable", null)).EnsureSuccessStatusCode();
        Assert.NotNull(await relay.EnrollAsync(code));
    }

    [Fact]
    public void Configured_source_lists_replace_the_loopback_defaults()
    {
        var options = new RelayOptions
        {
            TunnelBindAddress = "127.0.0.1",
            AdminToken = RelayFixture.AdminToken,
            PublicBaseUrl = "https://relay.example.com",
        };
        options.Validate();
        Assert.Equal(["127.0.0.1/32", "::1/128"], options.AdminAllowedSources);

        var configured = new RelayOptions
        {
            TunnelBindAddress = "127.0.0.1",
            AdminToken = RelayFixture.AdminToken,
            PublicBaseUrl = "https://relay.example.com",
        };
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Relay:TrustedProxies:0"] = "172.30.0.1/32" })
            .Build()
            .GetSection(RelayOptions.SectionName)
            .Bind(configured);
        configured.Validate();
        Assert.Equal(["172.30.0.1/32"], configured.TrustedProxies);
        Assert.False(configured.ProxySources.Contains(IPAddress.Loopback));
    }

    [Fact]
    public async Task Enrollment_is_rate_limited()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        HttpStatusCode last = HttpStatusCode.OK;
        for (int i = 0; i < 12; i++)
        {
            HttpResponseMessage response = await relay.Public.PostAsJsonAsync("/agent/v1/enroll", new { enrollmentCode = "SCON-0000-0000-0000", machineName = "x" });
            last = response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task Update_manifest_is_served_when_present()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await relay.Public.GetAsync("/agent/v1/update")).StatusCode);

        await File.WriteAllTextAsync(relay.ManifestPath,
            """{"version":"1.2.0","url":"https://example.com/SageConnectedAgent.exe","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","signature":"c2ln"}""");
        JsonElement manifest = await relay.Public.GetFromJsonAsync<JsonElement>("/agent/v1/update");
        Assert.Equal("1.2.0", manifest.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Health_endpoint_answers_on_every_port()
    {
        await using RelayFixture relay = await RelayFixture.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await relay.Public.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await relay.Status.GetAsync("/healthz")).StatusCode);
    }

    [Theory]
    [InlineData("SCON-7K2M-Q9XT-4HDP", "SCON-7K2M-Q9XT-4HDP")]
    [InlineData("scon 7k2m q9xt 4hdp", "SCON-7K2M-Q9XT-4HDP")]
    [InlineData("SCON7K2MQ9XT4HDP@relay.example.com", "SCON-7K2M-Q9XT-4HDP")]
    [InlineData("SCON-OOOO-IIII-LLLL", "SCON-0000-1111-1111")]
    [InlineData("SCON-7K2M-Q9XT", null)]
    [InlineData("ABCD-7K2M-Q9XT-4HDP", null)]
    [InlineData("SCON-7K2M-Q9XT-4HDU", null)]
    [InlineData("", null)]
    public void Enrollment_codes_are_normalized(string input, string? expected)
    {
        Assert.Equal(expected, Credentials.NormalizeEnrollmentCode(input));
    }

    [Fact]
    public void Generated_codes_and_secrets_have_the_expected_shape()
    {
        string code = Credentials.GenerateEnrollmentCode();
        Assert.Equal(code, Credentials.NormalizeEnrollmentCode(code));
        string secret = Credentials.GenerateAgentSecret();
        Assert.Equal(43, secret.Length);
        (byte[] hash, byte[] salt) = Credentials.HashSecret(secret);
        Assert.True(Credentials.VerifySecret(secret, hash, salt));
        Assert.False(Credentials.VerifySecret(secret + "x", hash, salt));
    }

    [Fact]
    public void Source_allowlist_parses_ips_and_networks()
    {
        Assert.True(SourceAllowList.TryParse(["172.30.0.21", "10.0.0.0/8", "::1"], out SourceAllowList? list, out _));
        Assert.True(list!.Contains(IPAddress.Parse("172.30.0.21")));
        Assert.True(list.Contains(IPAddress.Parse("::ffff:172.30.0.21")));
        Assert.True(list.Contains(IPAddress.Parse("10.200.1.1")));
        Assert.False(list.Contains(IPAddress.Parse("172.30.0.22")));
        Assert.False(SourceAllowList.TryParse(["::/0"], out _, out _));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
