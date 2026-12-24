using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services;
using Akeyless.IIS.Agent.Services.Authentication;
using Akeyless.Integration.Tests.Support;
using Microsoft.Extensions.Options;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class AgentAuthSettingsTests
{
    [Fact]
    public async Task Existing_access_key_configuration_still_works()
    {
        await using var gateway = await StubGateway.StartAsync();
        var service = gateway.CreateService(new AgentOptions { AccessId = "p-test", AccessKey = "example-key" });

        var values = await service.ResolvePathsAsync(new[] { "/a" }, default);

        Assert.Equal("value-a", values["/a"]);
        Assert.Equal("access_key", StubGateway.Field(gateway.LastAuth, "access-type"));
        Assert.Equal("p-test", StubGateway.Field(gateway.LastAuth, "access-id"));
        Assert.Equal("example-key", StubGateway.Field(gateway.LastAuth, "access-key"));
    }

    [Theory]
    [InlineData(401, "auth_failed")]
    [InlineData(403, "auth_failed")]
    [InlineData(500, "unreachable")]
    public async Task Gateway_errors_are_classified_without_their_body(int status, string expected)
    {
        await using var gateway = await StubGateway.StartAsync();
        gateway.Handler = (_, _) => (status, new { error = "sensitive-body" });
        var service = gateway.CreateService(new AgentOptions { AccessId = "p-test", AccessKey = "example-key" });

        var result = await service.CheckGatewayReadyAsync(default);

        Assert.Equal(expected, result.Gateway);
        Assert.DoesNotContain("sensitive-body", result.Detail);
    }

    [Fact]
    public void Incomplete_or_conflicting_settings_are_named()
    {
        AssertProblem("AccessKey", new() { AccessId = "p-test" });
        AssertProblem("AccessId", new() { AccessType = "aws_iam" });
        AssertProblem("CertThumbprint", new() { AccessType = "cert", AccessId = "p-test", CertFile = "c.pem" });
        AssertProblem("not both", new() { AccessType = "cert", AccessId = "p-test", CertThumbprint = "aa", CertFile = "c.pem" });
        AssertProblem("UidTokenFile", new() { AccessType = "universal_identity", UidToken = "u-x" });
        AssertProblem("AccessType", new() { AccessType = "nope" });

        Assert.Null(AgentAuthSettings.FindProblem(new() { AccessType = "GCP", AccessId = "p-test" }));
        Assert.Null(AgentAuthSettings.FindProblem(
            new() { AccessType = "universal_identity", UidToken = "u-x", UidRotationMinutes = 0 }));
    }

    [Fact]
    public void Unknown_access_type_stops_the_agent_at_startup()
    {
        using var factory = new AgentWebApplicationFactory(new() { ["AkeylessAgent:AccessType"] = "nope" });
        var ex = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.Contains("AccessType", ex.Message);
    }

    [Fact]
    public void Token_expiry_follows_the_gateway_when_shorter_than_the_limit()
    {
        var now = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(now.AddMinutes(5), GatewaySecretService.GetTokenExpiry("2026-01-02 12:05:00 +0200 IST", now));
        Assert.Equal(now.AddMinutes(15), GatewaySecretService.GetTokenExpiry("2026-01-02 11:00:00 +0000 UTC", now));
        Assert.Equal(now.AddMinutes(15), GatewaySecretService.GetTokenExpiry(null, now));
        Assert.Equal(now.AddMinutes(15), GatewaySecretService.GetTokenExpiry("garbage", now));
    }

    private static void AssertProblem(string expected, AgentOptions options) =>
        Assert.Contains(expected, AgentAuthSettings.FindProblem(options));
}
