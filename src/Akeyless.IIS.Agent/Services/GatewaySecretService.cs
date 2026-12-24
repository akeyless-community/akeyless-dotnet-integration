using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Akeyless.IIS.Agent.Services.Authentication;
using akeyless.Client;
using akeyless.Model;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Akeyless.IIS.Agent.Services;

/// <summary>
/// Persistent Gateway client, token reuse, and per-path memory cache (PRD: connection reuse + TTL cache).
/// </summary>
public sealed class GatewaySecretService : IGatewaySecretService
{
    private static readonly TimeSpan ReadinessCacheTtl = TimeSpan.FromSeconds(15);
    private const string ReadinessCacheKey = "gateway:readiness";

    private readonly AgentOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<GatewaySecretService> _logger;
    private readonly GatewayApi _gateway;
    private readonly GatewayAuthenticator _authenticator;
    private readonly object _tokenLock = new();
    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresUtc = DateTimeOffset.MinValue;

    public GatewaySecretService(
        IOptions<AgentOptions> options,
        IMemoryCache cache,
        ILogger<GatewaySecretService> logger,
        GatewayApi gateway,
        GatewayAuthenticator authenticator)
    {
        _gateway = gateway;
        _authenticator = authenticator;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public Task<GatewayReadinessResult> CheckGatewayReadyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_cache.TryGetValue(ReadinessCacheKey, out GatewayReadinessResult? cached) && cached != null)
        {
            return Task.FromResult(cached);
        }

        if (AgentAuthSettings.FindProblem(_options) is { } problem)
        {
            return Task.FromResult(CacheReadiness(GatewayReadinessResult.MissingCredentials(problem)));
        }

        if (string.IsNullOrWhiteSpace(_options.GatewayUrl))
        {
            return Task.FromResult(CacheReadiness(
                GatewayReadinessResult.Unreachable("GatewayUrl is not configured.")));
        }

        try
        {
            // Force a fresh Auth against the configured Gateway (validates URL + credentials).
            lock (_tokenLock)
            {
                _cachedToken = null;
                _tokenExpiresUtc = DateTimeOffset.MinValue;
            }

            _ = GetOrRefreshToken();
            var result = GatewayReadinessResult.Ok();
            _logger.LogInformation("Gateway readiness probe succeeded.");
            return Task.FromResult(CacheReadiness(result));
        }
        catch (Exception ex)
        {
            var result = ClassifyReadinessFailure(ex);
            _logger.LogWarning(
                "Gateway readiness probe failed: gateway={Gateway} detail={Detail}",
                result.Gateway,
                result.Detail);
            return Task.FromResult(CacheReadiness(result));
        }
    }

    private GatewayReadinessResult CacheReadiness(GatewayReadinessResult result)
    {
        _cache.Set(ReadinessCacheKey, result, ReadinessCacheTtl);
        return result;
    }

    private static GatewayReadinessResult ClassifyReadinessFailure(Exception ex)
    {
        // Both exception types carry messages written by the agent, never Gateway or metadata bodies.
        if (ex is AgentAuthConfigurationException)
        {
            return GatewayReadinessResult.MissingCredentials(ex.Message);
        }

        if (ex is MachineIdentityException)
        {
            return GatewayReadinessResult.IdentityUnavailable(ex.Message);
        }

        var message = ex.Message ?? string.Empty;
        var combined = ex.ToString();
        var status = (ex as ApiException)?.ErrorCode ?? 0;

        if (status is 401 or 403 ||
            message.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
        {
            return GatewayReadinessResult.AuthFailed(
                "Gateway rejected authentication; check the access type, AccessId and auth method restrictions.");
        }

        if (combined.Contains("NameResolutionFailure", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("nodename nor servname", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("getaddrinfo", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("DNS", StringComparison.OrdinalIgnoreCase))
        {
            return GatewayReadinessResult.Unreachable("Gateway host could not be resolved (check GatewayUrl).");
        }

        if (combined.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("actively refused", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("NetworkUnreachable", StringComparison.OrdinalIgnoreCase))
        {
            return GatewayReadinessResult.Unreachable("Gateway could not be reached (network or GatewayUrl).");
        }

        return GatewayReadinessResult.Unreachable(
            status > 0
                ? $"Gateway answered the authentication request with HTTP {status}."
                : "Gateway connectivity or authentication check failed.");
    }

    public Task<IReadOnlyDictionary<string, string>> ResolvePathsAsync(
        IReadOnlyList<string> normalizedPaths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (normalizedPaths.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var toFetch = new List<string>();
        foreach (var p in normalizedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var cacheKey = "path:" + p;
            if (_cache.TryGetValue(cacheKey, out string? cached) && cached != null)
            {
                result[p] = cached;
            }
            else
            {
                toFetch.Add(p);
            }
        }

        if (toFetch.Count == 0)
        {
            _logger.LogInformation("Gateway resolve: all {Count} path(s) served from agent cache.", result.Count);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(result);
        }

        var token = GetOrRefreshToken();
        var api = _gateway.Client;
        var body = new GetSecretValue(names: toFetch.ToList(), token: token);
        var raw = api.GetSecretValue(body) ?? new Dictionary<string, object>();

        var ttl = TimeSpan.FromSeconds(Math.Max(1, _options.CacheTtlSeconds));
        foreach (var kv in raw)
        {
            if (string.IsNullOrEmpty(kv.Key))
            {
                continue;
            }

            var nk = kv.Key.StartsWith("/", StringComparison.Ordinal) ? kv.Key : "/" + kv.Key;
            var val = kv.Value?.ToString() ?? string.Empty;
            result[nk] = val;
            _cache.Set("path:" + nk, val, ttl);
        }

        foreach (var path in toFetch)
        {
            if (!result.ContainsKey(path))
            {
                throw new InvalidOperationException("Gateway did not return value for path: " + path);
            }
        }

        _logger.LogInformation(
            "Gateway resolve: fetched {Fetched} path(s), {CachedHit} from cache (no values logged).",
            toFetch.Count,
            result.Count - toFetch.Count);
        return Task.FromResult<IReadOnlyDictionary<string, string>>(result);
    }

    private string GetOrRefreshToken()
    {
        lock (_tokenLock)
        {
            if (!string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresUtc.AddMinutes(-2))
            {
                return _cachedToken;
            }
        }

        var auth = _authenticator.Authenticate();
        if (auth?.Token is not { Length: > 0 } token)
        {
            throw new InvalidOperationException("Gateway authentication failed.");
        }

        lock (_tokenLock)
        {
            _cachedToken = token;
            _tokenExpiresUtc = GetTokenExpiry(auth.Expiration, DateTimeOffset.UtcNow);
        }

        _logger.LogInformation("Gateway auth token refreshed (token value not logged).");
        return token;
    }

    /// <summary>
    /// Tokens are reused for at most 15 minutes, and for less when the Gateway issues a shorter one (a Universal
    /// Identity session ends with its token). The Gateway format is <c>2026-01-31 10:20:30 +0000 UTC</c>.
    /// </summary>
    public static DateTimeOffset GetTokenExpiry(string? expiration, DateTimeOffset now)
    {
        var limit = now.AddMinutes(15);
        var parts = expiration?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
        if (parts.Length >= 3 && parts[2].Length == 5 &&
            DateTimeOffset.TryParseExact(
                $"{parts[0]} {parts[1]} {parts[2].Insert(3, ":")}",
                "yyyy-MM-dd HH:mm:ss zzz",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed) &&
            parsed < limit)
        {
            return parsed;
        }

        return limit;
    }
}
