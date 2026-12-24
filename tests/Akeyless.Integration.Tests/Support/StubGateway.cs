using System.Collections.Concurrent;
using System.Text.Json;
using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services;
using Akeyless.IIS.Agent.Services.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Akeyless.Integration.Tests.Support;

/// <summary>Localhost HTTP server standing in for the Gateway, so the real SDK and its wire format are exercised.</summary>
public sealed class StubGateway : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StubGateway(WebApplication app) => _app = app;

    public string Url => _app.Urls.First();

    public ConcurrentQueue<(string Path, JsonElement Body)> Requests { get; } = new();

    /// <summary>Returns a status and a response object for a request path and body.</summary>
    public Func<string, JsonElement, (int Status, object Body)> Handler { get; set; } =
        (path, _) => path switch
        {
            "/auth" => (200, new { token = "t-stub" }),
            "/get-secret-value" => (200, new Dictionary<string, string> { ["/a"] = "value-a" }),
            _ => (404, new { error = "not found" }),
        };

    public static async Task<StubGateway> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var stub = new StubGateway(app);
        app.Run(async context =>
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            var body = doc.RootElement.Clone();
            var path = context.Request.Path.Value!;
            stub.Requests.Enqueue((path, body));
            var (status, response) = stub.Handler(path, body);
            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(response);
        });
        await app.StartAsync();
        return stub;
    }

    public JsonElement LastAuth => Requests.Last(r => r.Path == "/auth").Body;

    public static string? Field(JsonElement body, string name) =>
        body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Builds the real agent service against this stub.</summary>
    public GatewaySecretService CreateService(AgentOptions options, HttpMessageHandler? metadata = null)
    {
        options.GatewayUrl = Url;
        var wrapped = Options.Create(options);
        var gateway = new GatewayApi(wrapped);
        var cloud = new CloudIdentityProvider(metadata ?? new StubMetadata(_ => null), TimeSpan.Zero);
        var uid = new UniversalIdentityTokenManager(wrapped, NullLogger<UniversalIdentityTokenManager>.Instance);
        return new GatewaySecretService(
            wrapped,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<GatewaySecretService>.Instance,
            gateway,
            new GatewayAuthenticator(wrapped, gateway, cloud, uid));
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>Cloud metadata double; a null response means the metadata service is unreachable.</summary>
public sealed class StubMetadata : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage?> _respond;

    public StubMetadata(Func<HttpRequestMessage, HttpResponseMessage?> respond) => _respond = respond;

    public List<HttpRequestMessage> Requests { get; } = new();

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return _respond(request) ?? throw new HttpRequestException("unreachable");
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));
}
