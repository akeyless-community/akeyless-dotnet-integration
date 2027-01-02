using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class ClientAuthorizationTests
{
    private static ClientAuthorizer Create(Func<string, string?> resolveSid, params (string Account, string Path)[] rules) =>
        new(
            Options.Create(new AgentOptions
            {
                Clients = rules.Select(r => new AgentClient { Account = r.Account, AllowedPaths = { r.Path } }).ToList(),
            }),
            NullLogger<ClientAuthorizer>.Instance,
            resolveSid);

    private static CallerIdentity Caller(params string[] sids) => new("caller", sids.ToHashSet());

    [Theory]
    [InlineData("/a/*", "/a/b", true)]
    [InlineData("/a/*", "/a/b/c", true)]
    [InlineData("/a/*", "/a", false)]
    [InlineData("/a/*", "/ab", false)]
    [InlineData("/a/*", "/A/b", false)]
    [InlineData("/a/b", "/a/b", true)]
    [InlineData("/a/b", "/a/bc", false)]
    [InlineData("/a/b", "/a/b/c", false)]
    [InlineData("/*", "/anything/below", true)]
    public void Rules_match_exact_items_or_folders(string rule, string path, bool expected) =>
        Assert.Equal(expected, SecretPathRules.Matches(rule, path));

    [Theory]
    [InlineData("/a/b", true)]
    [InlineData("/a/*", true)]
    [InlineData("/*", true)]
    [InlineData("a/b", false)]
    [InlineData("*", false)]
    [InlineData("/a*", false)]
    [InlineData("/a/*/b", false)]
    [InlineData("/a/../b", false)]
    [InlineData("", false)]
    public void Invalid_rules_are_reported(string rule, bool valid)
    {
        var options = new AgentOptions { Clients = { new AgentClient { Account = "X", AllowedPaths = { rule } } } };
        Assert.Equal(valid, ClientAuthorizer.FindProblem(options) is null);
    }

    [Fact]
    public void Each_account_gets_only_its_own_paths()
    {
        var authorizer = Create(a => "S-" + a, ("SiteA", "/a/*"), ("SiteB", "/b/*"));
        Assert.Equal(new[] { "/b/x" }, authorizer.FindDenied(Caller("S-SiteA"), new[] { "/a/x", "/b/x" }));
        Assert.Equal(new[] { "/a/x" }, authorizer.FindDenied(Caller("S-SiteB"), new[] { "/a/x", "/b/x" }));
    }

    [Fact]
    public void Group_membership_grants_the_groups_paths() =>
        Assert.Empty(Create(a => "S-" + a, ("Group", "/a/*")).FindDenied(Caller("S-user", "S-Group"), new[] { "/a/x" }));

    [Fact]
    public void Nothing_is_allowed_without_rules() =>
        Assert.Single(Create(a => a).FindDenied(Caller("S-1"), new[] { "/a/x" }));

    [Fact]
    public void Account_that_appears_later_is_picked_up_without_restart()
    {
        string? sid = null;
        var authorizer = Create(_ => sid, ("IIS APPPOOL\\SiteA", "/a/*"));
        Assert.Single(authorizer.FindDenied(Caller("S-A"), new[] { "/a/x" }));
        sid = "S-A";
        Assert.Empty(authorizer.FindDenied(Caller("S-A"), new[] { "/a/x" }));
    }

    [Theory]
    [InlineData("akeyless-iis-agent", true)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("", false)]
    public void Pipe_name_is_restricted(string name, bool valid) => Assert.Equal(valid, AgentPipe.IsValidName(name));
}
