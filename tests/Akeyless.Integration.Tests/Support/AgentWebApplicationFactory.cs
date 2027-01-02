using System.Collections.Generic;
using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services;
using Akeyless.IIS.Agent.Services.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Akeyless.Integration.Tests.Support;

public sealed class AgentWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _config;
    private readonly FakeGatewaySecretService _fakeGateway;

    public AgentWebApplicationFactory(
        Dictionary<string, string?> config,
        FakeGatewaySecretService? fakeGateway = null)
    {
        _config = config;
        _fakeGateway = fakeGateway ?? new FakeGatewaySecretService();
    }

    public const string CallerSid = "S-1-5-21-1000";

    /// <summary>The Windows account the named pipe would report; null means the caller is not identified.</summary>
    public CallerIdentity? Caller { get; init; } = new("TEST\\caller", new HashSet<string> { CallerSid });

    private sealed class FakeCallers(CallerIdentity? caller) : ICallerIdentityProvider
    {
        public CallerIdentity? GetCaller(HttpContext context) => caller;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(_config);
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll(typeof(IGatewaySecretService));
            services.AddSingleton<IGatewaySecretService>(_fakeGateway);
            services.RemoveAll(typeof(ICallerIdentityProvider));
            services.AddSingleton<ICallerIdentityProvider>(new FakeCallers(Caller));
        });
    }

    public FakeGatewaySecretService FakeGateway => _fakeGateway;
}
