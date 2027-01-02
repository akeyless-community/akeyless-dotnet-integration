using System.Net;
using System.Text.Json;
using Akeyless.Agent.Client;
using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services;
using Akeyless.IIS.Agent.Services.Authentication;
using Akeyless.IIS.Agent.Services.Authorization;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWindowsService(options => options.ServiceName = "Akeyless IIS Agent");

builder.Services
    .AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.SectionName))
    .Validate(o =>
    {
        if (string.IsNullOrWhiteSpace(o.ListenUrl))
        {
            return false;
        }

        try
        {
            var u = new Uri(o.ListenUrl);
            if (!u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                (!IPAddress.TryParse(u.Host, out var addr) || !IPAddress.IsLoopback(addr)))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }, "ListenUrl must be a loopback URL (127.0.0.1 or localhost).")
    .Validate(
        o => AgentAuthSettings.TryParse(o.AccessType, out _),
        "AccessType must be one of: " + AgentAuthSettings.SupportedTypes + ".")
    .Validate(o => AgentPipe.IsValidName(o.PipeName), "PipeName may contain only letters, digits, '-', '_' and '.'.")
    .Validate(o => ClientAuthorizer.FindProblem(o) is null, "Clients: every entry needs an Account and paths like /path/item or /path/*.")
    .ValidateOnStart();

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<GatewayApi>();
builder.Services.AddSingleton(_ => new CloudIdentityProvider());
builder.Services.AddSingleton<UniversalIdentityTokenManager>();
builder.Services.AddSingleton<GatewayAuthenticator>();
builder.Services.AddHostedService<UniversalIdentityRotationService>();
builder.Services.AddSingleton<IGatewaySecretService, GatewaySecretService>();
builder.Services.AddSingleton<ConfigurationDiscoveryService>();
builder.Services.AddSingleton<AllowedPathValidator>();
builder.Services.AddSingleton<ClientAuthorizer>();
builder.Services.AddSingleton<ICallerIdentityProvider>(sp => new CallerIdentityProvider(
    sp.GetRequiredService<IHostEnvironment>().IsDevelopment() &&
    sp.GetRequiredService<IOptions<AgentOptions>>().Value.AllowUnauthenticatedHttpInDevelopment,
    sp.GetRequiredService<ILogger<CallerIdentityProvider>>()));

if (OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog(settings => settings.SourceName = "Akeyless IIS Agent");

    // The Event Log only receives warnings by default; who read which path belongs there too.
    builder.Logging.AddFilter<EventLogLoggerProvider>(AuditCategory, LogLevel.Information);
}

var agentSection = builder.Configuration.GetSection(AgentOptions.SectionName);
var listenUrl = agentSection["ListenUrl"] ?? "http://127.0.0.1:17890";
if (OperatingSystem.IsWindows())
{
    builder.WebHost.UseNamedPipes(pipes =>
    {
        pipes.CurrentUserOnly = false;
        pipes.PipeSecurity = AgentPipe.CreateSecurity();
    });
    builder.WebHost.UseUrls(listenUrl, "http://pipe:/" + (agentSection["PipeName"] ?? new AgentOptions().PipeName));
}
else
{
    builder.WebHost.UseUrls(listenUrl);
}

var app = builder.Build();

if (!app.Environment.IsEnvironment("Testing"))
{
    app.Use(async (context, next) =>
    {
        if (context.Features.Get<IConnectionNamedPipeFeature>() is null)
        {
            var remote = context.Connection.RemoteIpAddress;
            if (remote is null || !IPAddress.IsLoopback(remote))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            // A web page can point its own host name at 127.0.0.1 (DNS rebinding), so the name is checked too.
            var host = context.Request.Host.Host.Trim('[', ']');
            if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                (!IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address)))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }

        await next(context).ConfigureAwait(false);
    });
}

var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var audit = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(AuditCategory);

IResult Unidentified(HttpContext context)
{
    audit.LogWarning("Denied {Endpoint}: the caller did not connect through the named pipe.", context.Request.Path);
    return Results.Json(
        new { error = "Secrets are served only over the agent's named pipe. Set AKEYLESS_AGENT_URL to pipe://<PipeName>." },
        statusCode: StatusCodes.Status403Forbidden);
}

app.MapGet("/health", () => Results.Ok(new { status = "ok", role = "akeyless-iis-agent" }));

app.MapGet("/health/ready", async (IGatewaySecretService gw, IOptions<AgentOptions> options, CancellationToken ct) =>
{
    var probe = await gw.CheckGatewayReadyAsync(ct).ConfigureAwait(false);
    var body = new
    {
        status = probe.IsReady ? "healthy" : "unhealthy",
        role = "akeyless-iis-agent",
        accessType = options.Value.AccessType,
        gateway = probe.Gateway,
        detail = probe.Detail,
    };

    return probe.IsReady
        ? Results.Json(body, json)
        : Results.Json(body, json, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapPost("/api/v1/resolve", async (HttpContext context, ResolveByPathsRequest req, ICallerIdentityProvider callers, ClientAuthorizer authorizer, IGatewaySecretService gw, CancellationToken ct) =>
{
    if (callers.GetCaller(context) is not { } caller)
    {
        return Unidentified(context);
    }

    if (req.Paths == null || req.Paths.Count == 0)
    {
        return Results.Json(new ResolveByPathsResponse());
    }

    var normalized = new List<string>();
    foreach (var path in req.Paths.Where(p => !string.IsNullOrWhiteSpace(p)))
    {
        if (!SecretPathRules.TryNormalize(path, out var clean))
        {
            return Results.BadRequest(new { error = "A requested path is not valid." });
        }

        normalized.Add(clean);
    }

    normalized = normalized.Distinct(StringComparer.Ordinal).ToList();
    var denied = authorizer.FindDenied(caller, normalized);
    if (denied.Count > 0)
    {
        audit.LogWarning("Denied {Caller}: {Paths}", caller.Name, string.Join(", ", denied));
        return Results.Json(
            new { error = $"{caller.Name} is not allowed to read: {string.Join(", ", denied)}. Add the paths to Clients in the agent settings." },
            statusCode: StatusCodes.Status403Forbidden);
    }

    audit.LogInformation("Allowed {Caller}: {Paths}", caller.Name, string.Join(", ", normalized));
    var dict = await gw.ResolvePathsAsync(normalized, ct).ConfigureAwait(false);
    return Results.Json(new ResolveByPathsResponse { PathToValue = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase) }, json);
});

app.MapPost(
    "/api/v1/discover-and-resolve",
    async (HttpContext context, DiscoverAndResolveRequest req, ICallerIdentityProvider callers, ClientAuthorizer authorizer, AllowedPathValidator pathValidator, ConfigurationDiscoveryService discovery, IGatewaySecretService gw, CancellationToken ct) =>
    {
        if (callers.GetCaller(context) is not { } caller)
        {
            return Unidentified(context);
        }

        if (string.IsNullOrWhiteSpace(req.ConfigurationFilePath))
        {
            return Results.BadRequest(new { error = "ConfigurationFilePath is required." });
        }

        if (!pathValidator.IsConfigurationFileAllowed(req.ConfigurationFilePath, out var err))
        {
            return Results.Json(new { error = err }, statusCode: StatusCodes.Status403Forbidden);
        }

        IReadOnlyList<(string LogicalKey, string SecretPath)> bindings;
        try
        {
            bindings = discovery.DiscoverBindings(
                req.ConfigurationFilePath, file => pathValidator.IsConfigurationFileAllowed(file, out _));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Json(
                new { error = "The configuration file, or a file it includes, is not readable or is outside the allowed roots." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (bindings.Count == 0)
        {
            return Results.Json(new DiscoverAndResolveResponse());
        }

        var uniquePaths = bindings.Select(b => b.SecretPath).Distinct(StringComparer.Ordinal).ToList();
        var denied = uniquePaths
            .Where(p => !SecretPathRules.TryNormalize(p, out var clean) || clean != p)
            .Union(authorizer.FindDenied(caller, uniquePaths))
            .ToList();
        if (denied.Count > 0)
        {
            // The paths come from a file the caller may not be able to read, so they are only logged.
            audit.LogWarning(
                "Denied {Caller}: {Count} path(s) referenced by {File}", caller.Name, denied.Count, Path.GetFullPath(req.ConfigurationFilePath));
            return Results.Json(
                new { error = $"{caller.Name} is not allowed to read every secret referenced by this file." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        audit.LogInformation("Allowed {Caller}: {Paths}", caller.Name, string.Join(", ", uniquePaths));
        var pathValues = await gw.ResolvePathsAsync(uniquePaths, ct).ConfigureAwait(false);
        var logical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (logicalKey, secretPath) in bindings)
        {
            if (!pathValues.TryGetValue(secretPath, out var val))
            {
                return Results.Problem("Missing value for path: " + secretPath);
            }

            logical[logicalKey] = val;
        }

        return Results.Json(new DiscoverAndResolveResponse { LogicalKeyToValue = logical }, json);
    });

app.Run();

public partial class Program
{
    private const string AuditCategory = "Akeyless.IIS.Agent.Audit";
}
