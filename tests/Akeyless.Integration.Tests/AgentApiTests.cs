using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Akeyless.Agent.Client;
using Akeyless.Integration.Tests.Support;
using Akeyless.IIS.Agent.Services;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class AgentApiTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonRead = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _tempRoot;
    private readonly AgentWebApplicationFactory _factory;
    private readonly Dictionary<string, string?> _config;

    public AgentApiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "akeyless-agent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        var cfg = new Dictionary<string, string?>
        {
            ["AkeylessAgent:ListenUrl"] = "http://127.0.0.1:0",
            ["AkeylessAgent:GatewayUrl"] = "https://invalid.test",
            ["AkeylessAgent:AccessId"] = "test",
            ["AkeylessAgent:AccessKey"] = "test",
            ["AkeylessAgent:CacheTtlSeconds"] = "60",
            ["AkeylessAgent:AllowedConfigurationRoots:0"] = _tempRoot,
            ["AkeylessAgent:Clients:0:Account"] = AgentWebApplicationFactory.CallerSid,
            ["AkeylessAgent:Clients:0:AllowedPaths:0"] = "/prod/*",
        };
        _config = cfg;

        _factory = new AgentWebApplicationFactory(cfg);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // ignore
        }

        _factory.Dispose();
    }

    [Fact]
    public async Task Health_returns_ok()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("akeyless-iis-agent", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_ready_returns_healthy_when_gateway_probe_ok()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"healthy\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"gateway\":\"reachable\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AccessKey", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_ready_returns_503_when_gateway_unreachable()
    {
        var fake = new FakeGatewaySecretService
        {
            ReadinessResult = GatewayReadinessResult.Unreachable("Gateway host could not be resolved (check GatewayUrl)."),
        };
        await using var factory = new AgentWebApplicationFactory(
            new Dictionary<string, string?>
            {
                ["AkeylessAgent:ListenUrl"] = "http://127.0.0.1:0",
                ["AkeylessAgent:GatewayUrl"] = "https://dummy.url",
                ["AkeylessAgent:AccessId"] = "test",
                ["AkeylessAgent:AccessKey"] = "test",
                ["AkeylessAgent:CacheTtlSeconds"] = "60",
                ["AkeylessAgent:AllowedConfigurationRoots:0"] = _tempRoot,
            },
            fake);

        var client = factory.CreateClient();
        var res = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"unhealthy\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"gateway\":\"unreachable\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AccessKey", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_ready_returns_503_when_auth_failed()
    {
        var fake = new FakeGatewaySecretService
        {
            ReadinessResult = GatewayReadinessResult.AuthFailed("Gateway rejected AccessId/AccessKey authentication."),
        };
        await using var factory = new AgentWebApplicationFactory(
            new Dictionary<string, string?>
            {
                ["AkeylessAgent:ListenUrl"] = "http://127.0.0.1:0",
                ["AkeylessAgent:GatewayUrl"] = "https://api.akeyless.io",
                ["AkeylessAgent:AccessId"] = "bad",
                ["AkeylessAgent:AccessKey"] = "bad",
                ["AkeylessAgent:CacheTtlSeconds"] = "60",
                ["AkeylessAgent:AllowedConfigurationRoots:0"] = _tempRoot,
            },
            fake);

        var client = factory.CreateClient();
        var res = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"unhealthy\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"gateway\":\"auth_failed\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resolve_normalizes_paths_and_returns_values()
    {
        var client = _factory.CreateClient();
        var req = new ResolveByPathsRequest { Paths = new List<string> { "prod/x", "/prod/y" } };
        var res = await client.PostAsJsonAsync("/api/v1/resolve", req);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var payload = await res.Content.ReadFromJsonAsync<ResolveByPathsResponse>(JsonRead);
        Assert.NotNull(payload?.PathToValue);
        Assert.Equal("resolved-value-for:/prod/x", payload.PathToValue["/prod/x"]);
        Assert.Equal("resolved-value-for:/prod/y", payload.PathToValue["/prod/y"]);
    }

    [Fact]
    public async Task Resolve_empty_paths_returns_empty_object()
    {
        var client = _factory.CreateClient();
        var res = await client.PostAsJsonAsync("/api/v1/resolve", new ResolveByPathsRequest { Paths = new() });
        res.EnsureSuccessStatusCode();
        var payload = await res.Content.ReadFromJsonAsync<ResolveByPathsResponse>(JsonRead);
        Assert.NotNull(payload);
        Assert.Empty(payload.PathToValue);
    }

    [Fact]
    public async Task Discover_and_resolve_reads_web_config_under_allowlist()
    {
        var webConfig = Path.Combine(_tempRoot, "web.config");
        await File.WriteAllTextAsync(
            webConfig,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <appSettings>
                <add key="ApiKey" value="akeyless:///prod/app/api-key" />
              </appSettings>
              <connectionStrings>
                <add name="Db" connectionString="akeyless:///prod/app/db" providerName="System.Data.SqlClient" />
              </connectionStrings>
            </configuration>
            """);

        var client = _factory.CreateClient();
        var res = await client.PostAsJsonAsync(
            "/api/v1/discover-and-resolve",
            new DiscoverAndResolveRequest { ConfigurationFilePath = webConfig });

        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var payload = await res.Content.ReadFromJsonAsync<DiscoverAndResolveResponse>(JsonRead);
        Assert.NotNull(payload?.LogicalKeyToValue);
        Assert.Equal("resolved-value-for:/prod/app/api-key", payload.LogicalKeyToValue["ApiKey"]);
        Assert.Equal("resolved-value-for:/prod/app/db", payload.LogicalKeyToValue["ConnectionStrings:Db"]);
    }

    [Fact]
    public async Task Discover_and_resolve_rejects_path_outside_allowlist()
    {
        var outside = Path.Combine(Path.GetTempPath(), "akeyless-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var webConfig = Path.Combine(outside, "web.config");
            await File.WriteAllTextAsync(
                webConfig,
                """
                <?xml version="1.0" encoding="utf-8"?>
                <configuration><appSettings>
                  <add key="K" value="akeyless:///x" />
                </appSettings></configuration>
                """);

            var client = _factory.CreateClient();
            var res = await client.PostAsJsonAsync(
                "/api/v1/discover-and-resolve",
                new DiscoverAndResolveRequest { ConfigurationFilePath = webConfig });

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        finally
        {
            try
            {
                Directory.Delete(outside, true);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static FakeGatewaySecretService GatewayThatMustNotBeCalled() =>
        new(_ => throw new InvalidOperationException("The Gateway must not be called for a denied request."));

    private string WriteConfig(string name, string xml)
    {
        var path = Path.Combine(_tempRoot, name);
        File.WriteAllText(path, xml);
        return path;
    }

    [Fact]
    public async Task Unidentified_caller_is_denied_on_both_endpoints()
    {
        await using var factory = new AgentWebApplicationFactory(_config, GatewayThatMustNotBeCalled()) { Caller = null };
        var client = factory.CreateClient();
        var file = WriteConfig(
            "web.config", "<configuration><appSettings><add key='K' value='akeyless:///prod/x' /></appSettings></configuration>");

        var resolve = await client.PostAsJsonAsync("/api/v1/resolve", new ResolveByPathsRequest { Paths = new() { "/prod/x" } });
        var discover = await client.PostAsJsonAsync(
            "/api/v1/discover-and-resolve", new DiscoverAndResolveRequest { ConfigurationFilePath = file });

        Assert.Equal(HttpStatusCode.Forbidden, resolve.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, discover.StatusCode);
    }

    [Theory]
    [InlineData("/other/x")]
    [InlineData("/prod")]
    [InlineData("/Prod/x")]
    [InlineData("/production/x")]
    public async Task Resolve_denies_the_whole_request_when_one_path_is_not_allowed(string path)
    {
        await using var factory = new AgentWebApplicationFactory(_config, GatewayThatMustNotBeCalled());
        var res = await factory.CreateClient().PostAsJsonAsync(
            "/api/v1/resolve", new ResolveByPathsRequest { Paths = new() { "/prod/x", path } });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Contains(path, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/prod/../other/x")]
    [InlineData("/prod//x")]
    [InlineData("/prod/..\\x")]
    public async Task Resolve_rejects_ambiguous_paths(string path)
    {
        await using var factory = new AgentWebApplicationFactory(_config, GatewayThatMustNotBeCalled());
        var res = await factory.CreateClient().PostAsJsonAsync(
            "/api/v1/resolve", new ResolveByPathsRequest { Paths = new() { path } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Discover_denies_paths_of_another_site_without_revealing_them()
    {
        await using var factory = new AgentWebApplicationFactory(_config, GatewayThatMustNotBeCalled());
        var file = WriteConfig(
            "web.config", "<configuration><appSettings><add key='K' value='akeyless:///siteB/hidden' /></appSettings></configuration>");

        var res = await factory.CreateClient().PostAsJsonAsync(
            "/api/v1/discover-and-resolve", new DiscoverAndResolveRequest { ConfigurationFilePath = file });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.DoesNotContain("hidden", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("<appSettings configSource='../outside.config' />")]
    [InlineData("<appSettings file='../outside.config' />")]
    [InlineData("<connectionStrings configSource='../outside.config' />")]
    public async Task Discover_does_not_follow_includes_outside_the_allowed_roots(string section)
    {
        await using var factory = new AgentWebApplicationFactory(_config, GatewayThatMustNotBeCalled());
        var file = WriteConfig("web.config", "<configuration>" + section + "</configuration>");

        var res = await factory.CreateClient().PostAsJsonAsync(
            "/api/v1/discover-and-resolve", new DiscoverAndResolveRequest { ConfigurationFilePath = file });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
