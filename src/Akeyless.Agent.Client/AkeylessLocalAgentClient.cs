using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace Akeyless.Agent.Client;

/// <summary>
/// Calls the local Akeyless IIS Agent. Does not log secret values.
/// </summary>
public sealed class AkeylessLocalAgentClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private const string PipeScheme = "pipe://";
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    /// <param name="agentBaseUrl">
    /// <c>pipe://akeyless-iis-agent</c>, optionally with <c>?owner=SID</c> when the service runs under a custom account.
    /// An <c>http://</c> URL reaches secrets only on a development agent.
    /// </param>
    /// <param name="handler">Replaces the transport (tests).</param>
    public AkeylessLocalAgentClient(string agentBaseUrl, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(agentBaseUrl))
        {
            throw new ArgumentException("Agent base URL is required.", nameof(agentBaseUrl));
        }

        agentBaseUrl = agentBaseUrl.Trim();
        _baseUrl = agentBaseUrl.TrimEnd('/');
        if (agentBaseUrl.StartsWith(PipeScheme, StringComparison.OrdinalIgnoreCase))
        {
            const string ownerKey = "?owner=";
            var name = agentBaseUrl.Substring(PipeScheme.Length);
            var query = name.IndexOf(ownerKey, StringComparison.OrdinalIgnoreCase);
            var owner = query < 0 ? null : name.Substring(query + ownerKey.Length);
            name = (query < 0 ? name : name.Substring(0, query)).TrimEnd('/');
            if (name.Length == 0 || name.IndexOfAny(new[] { '/', '\\', '?' }) >= 0 || owner?.Length == 0)
            {
                throw new ArgumentException("Use pipe://<name> or pipe://<name>?owner=<SID>.", nameof(agentBaseUrl));
            }

            handler ??= new AgentPipeHandler(name, owner);
            _baseUrl = "http://localhost";
        }

        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(120);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// POST /api/v1/resolve — resolves Akeyless item paths to values.
    /// </summary>
    public IReadOnlyDictionary<string, string> ResolvePaths(IEnumerable<string> normalizedPaths)
    {
        return ResolvePathsAsync(normalizedPaths, CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolvePathsAsync(
        IEnumerable<string> normalizedPaths,
        CancellationToken cancellationToken)
    {
        var paths = normalizedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var req = new ResolveByPathsRequest { Paths = paths };
        var json = JsonSerializer.Serialize(req, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(_baseUrl + "/api/v1/resolve", content, cancellationToken)
            .ConfigureAwait(false);
        await ThrowIfFailedAsync(resp).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<ResolveByPathsResponse>(body, JsonOptions);
        return parsed?.PathToValue ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// POST /api/v1/discover-and-resolve — agent parses XML (allowlisted paths only) and resolves all references.
    /// </summary>
    public IReadOnlyDictionary<string, string> DiscoverAndResolve(string configurationFilePath)
    {
        return DiscoverAndResolveAsync(configurationFilePath, CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task<IReadOnlyDictionary<string, string>> DiscoverAndResolveAsync(
        string configurationFilePath,
        CancellationToken cancellationToken)
    {
        var req = new DiscoverAndResolveRequest { ConfigurationFilePath = configurationFilePath };
        var json = JsonSerializer.Serialize(req, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http
            .PostAsync(_baseUrl + "/api/v1/discover-and-resolve", content, cancellationToken)
            .ConfigureAwait(false);
        await ThrowIfFailedAsync(resp).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<DiscoverAndResolveResponse>(body, JsonOptions);
        return parsed?.LogicalKeyToValue ??
               new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Error bodies come from the agent and name accounts and paths, never values.</summary>
    private static async Task ThrowIfFailedAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            error = doc.RootElement.GetProperty("error").GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // No usable detail; the status code is reported.
        }

        throw new HttpRequestException($"Akeyless agent returned HTTP {(int)response.StatusCode}. {error}".TrimEnd());
    }

    public void Dispose() => _http.Dispose();
}
