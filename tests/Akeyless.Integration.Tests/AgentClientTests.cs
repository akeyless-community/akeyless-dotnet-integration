using System.Net;
using System.Text;
using System.Text.Json;
using Akeyless.Agent.Client;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class AgentClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    [Fact]
    public void ResolvePaths_posts_json_and_maps_response()
    {
        var handler = new StubHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.EndsWith("/api/v1/resolve", req.RequestUri?.AbsolutePath, StringComparison.Ordinal);
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("paths", body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/prod/a", body);

            var json = JsonSerializer.Serialize(new ResolveByPathsResponse
            {
                PathToValue = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["/prod/a"] = "secret-a",
                },
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var client = new AkeylessLocalAgentClient("http://127.0.0.1:9999", handler);
        var result = client.ResolvePaths(new[] { "/prod/a" });
        Assert.Single(result);
        Assert.Equal("secret-a", result["/prod/a"]);
    }

    [Fact]
    public void DiscoverAndResolve_posts_configuration_path()
    {
        var handler = new StubHandler(req =>
        {
            Assert.EndsWith("/api/v1/discover-and-resolve", req.RequestUri?.AbsolutePath, StringComparison.Ordinal);
            var json = JsonSerializer.Serialize(new DiscoverAndResolveResponse
            {
                LogicalKeyToValue = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["MyKey"] = "v",
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var client = new AkeylessLocalAgentClient("http://localhost:9999", handler);
        var result = client.DiscoverAndResolve(@"C:\inetpub\wwwroot\app\web.config");
        Assert.Equal("v", result["MyKey"]);
    }

    private sealed class ScriptedStream : MemoryStream
    {
        private readonly MemoryStream _response;

        public ScriptedStream(string response) => _response = new MemoryStream(Encoding.UTF8.GetBytes(response));

        public string Sent => Encoding.UTF8.GetString(ToArray());

        // One byte at a time: pipe reads can end anywhere.
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(_response.Read(buffer, offset, 1));
    }

    [Theory]
    [InlineData("Content-Length: 30\r\n\r\n{\"pathToValue\":{\"/p/a\":\"v\u00e9\"}}")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\n10\r\n{\"pathToValue\":{\r\ne\r\n\"/p/a\":\"v\u00e9\"}}\r\n0\r\n\r\n")]
    public void Pipe_transport_sends_the_request_and_reads_the_response(string rest)
    {
        var stream = new ScriptedStream("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" + rest);
        using var client = new AkeylessLocalAgentClient(
            "http://localhost", new AgentPipeHandler(_ => Task.FromResult<Stream>(stream)));

        Assert.Equal("v\u00e9", client.ResolvePaths(new[] { "/p/a" })["/p/a"]);
        Assert.StartsWith("POST /api/v1/resolve HTTP/1.1\r\nHost: localhost\r\n", stream.Sent);
        Assert.Contains("Content-Type: application/json", stream.Sent);
        Assert.Contains("/p/a", stream.Sent[stream.Sent.IndexOf("\r\n\r\n", StringComparison.Ordinal)..]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 50\r\n\r\n{}")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: -1\r\n\r\n{}")]
    [InlineData("garbage\r\n\r\n")]
    public void Pipe_transport_rejects_incomplete_or_invalid_responses(string response)
    {
        using var client = new AkeylessLocalAgentClient(
            "http://localhost", new AgentPipeHandler(_ => Task.FromResult<Stream>(new ScriptedStream(response))));
        Assert.ThrowsAny<HttpRequestException>(() => client.ResolvePaths(new[] { "/p/a" }));
    }

    [Fact]
    public void Error_message_of_the_agent_reaches_the_application()
    {
        using var client = new AkeylessLocalAgentClient(
            "http://localhost",
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"error\":\"X is not allowed to read: /b\"}", Encoding.UTF8, "application/json"),
            }));
        var ex = Assert.ThrowsAny<HttpRequestException>(() => client.ResolvePaths(new[] { "/b" }));
        Assert.Contains("403", ex.Message);
        Assert.Contains("X is not allowed to read: /b", ex.Message);
    }

    [Theory]
    [InlineData("pipe://")]
    [InlineData("pipe://server/name")]
    [InlineData("pipe://name?owner=")]
    [InlineData("pipe://name?other=1")]
    public void Invalid_pipe_urls_are_rejected(string url) =>
        Assert.Throws<ArgumentException>(() => new AkeylessLocalAgentClient(url));
}
