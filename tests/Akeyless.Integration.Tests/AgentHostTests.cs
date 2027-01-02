using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Principal;
using Akeyless.Agent.Client;
using Akeyless.Integration.Tests.Support;
using Xunit;

namespace Akeyless.Integration.Tests;

/// <summary>Runs the agent as a separate process, with its production pipeline and real listeners.</summary>
public sealed class AgentHostTests
{
    private sealed class AgentProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StubGateway _gateway;

        private AgentProcess(Process process, StubGateway gateway, string url, string pipe)
        {
            _process = process;
            _gateway = gateway;
            Http = new HttpClient { BaseAddress = new Uri(url) };
            Pipe = pipe;
        }

        public HttpClient Http { get; }

        public string Pipe { get; }

        public static async Task<AgentProcess> StartAsync(string environment, string account)
        {
            var gateway = await StubGateway.StartAsync();
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var pipe = "akl-test-" + Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Akeyless.IIS.Agent.dll"));
            start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["GatewayUrl"] = gateway.Url,
                ["AccessId"] = "p-test",
                ["AccessKey"] = "test",
                ["ListenUrl"] = url,
                ["PipeName"] = pipe,
                ["AllowUnauthenticatedHttpInDevelopment"] = "true",
                ["Clients__0__Account"] = account,
                ["Clients__0__AllowedPaths__0"] = "/a",
            })
            {
                start.Environment["AkeylessAgent__" + key] = value;
            }

            var agent = new AgentProcess(Process.Start(start)!, gateway, url, pipe);
            for (var i = 0; ; i++)
            {
                try
                {
                    (await agent.Http.GetAsync("/health")).EnsureSuccessStatusCode();
                    return agent;
                }
                catch (HttpRequestException) when (i < 150 && !agent._process.HasExited)
                {
                    await Task.Delay(200);
                }
            }
        }

        public Task<HttpResponseMessage> ResolveAsync(string path) =>
            Http.PostAsJsonAsync("/api/v1/resolve", new ResolveByPathsRequest { Paths = new() { path } });

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
            _process.Dispose();
            await _gateway.DisposeAsync();
        }
    }

    [Fact]
    public async Task Http_serves_health_but_never_secrets_in_production()
    {
        await using var agent = await AgentProcess.StartAsync("Production", "S-1-5-11");
        Assert.Equal(HttpStatusCode.OK, (await agent.Http.GetAsync("/health/ready")).StatusCode);

        var res = await agent.ResolveAsync("/a");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.DoesNotContain("value-a", await res.Content.ReadAsStringAsync());

        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/health");
        rebound.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.Http.SendAsync(rebound)).StatusCode);
    }

    [Fact]
    public async Task Development_http_is_still_limited_to_the_configured_paths()
    {
        await using var agent = await AgentProcess.StartAsync("Development", "S-1-5-11");
        Assert.Contains("value-a", await (await agent.ResolveAsync("/a")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.ResolveAsync("/b")).StatusCode);
    }

    [Fact]
    public async Task Pipe_authorizes_the_windows_account_of_the_caller()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        await using (var agent = await AgentProcess.StartAsync("Production", identity.User!.Value))
        {
            using var client = new AkeylessLocalAgentClient(PipeUrl(agent, identity));
            Assert.Equal("value-a", client.ResolvePaths(new[] { "/a" })["/a"]);
            var denied = Assert.ThrowsAny<HttpRequestException>(() => client.ResolvePaths(new[] { "/b" }));
            Assert.Contains("/b", denied.Message);
        }

        // Another account's rule (here NETWORK SERVICE) must not apply to this caller.
        await using (var agent = await AgentProcess.StartAsync("Production", "S-1-5-20"))
        {
            using var client = new AkeylessLocalAgentClient(PipeUrl(agent, identity));
            Assert.ThrowsAny<HttpRequestException>(() => client.ResolvePaths(new[] { "/a" }));
        }
    }

    /// <summary>Objects created by an elevated administrator belong to Administrators, otherwise to the user.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string PipeUrl(AgentProcess agent, WindowsIdentity identity) =>
        "pipe://" + agent.Pipe + (identity.Owner!.Value == "S-1-5-32-544" ? "" : "?owner=" + identity.Owner.Value);
}
