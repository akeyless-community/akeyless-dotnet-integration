using System.Collections.Concurrent;
using System.Security.Principal;
using Microsoft.Extensions.Options;

namespace Akeyless.IIS.Agent.Services.Authorization;

/// <summary>Decides which secret paths a caller may read. Anything not listed in <c>Clients</c> is denied.</summary>
public sealed class ClientAuthorizer
{
    private readonly AgentOptions _options;
    private readonly ILogger<ClientAuthorizer> _logger;
    private readonly Func<string, string?> _resolveSid;
    private readonly ConcurrentDictionary<string, string> _sids = new(StringComparer.OrdinalIgnoreCase);

    public ClientAuthorizer(IOptions<AgentOptions> options, ILogger<ClientAuthorizer> logger)
        : this(options, logger, ResolveWindowsAccount)
    {
    }

    public ClientAuthorizer(
        IOptions<AgentOptions> options, ILogger<ClientAuthorizer> logger, Func<string, string?> resolveSid)
    {
        _options = options.Value;
        _logger = logger;
        _resolveSid = resolveSid;
        if (_options.Clients.Count == 0)
        {
            _logger.LogWarning("No Clients are configured, so every secret request will be denied.");
        }
    }

    /// <summary>Returns the normalized paths that <paramref name="caller"/> may not read.</summary>
    public IReadOnlyList<string> FindDenied(CallerIdentity caller, IEnumerable<string> normalizedPaths)
    {
        var rules = _options.Clients
            .Where(c => caller.IsDevelopment || (GetSid(c.Account) is { } sid && caller.Sids.Contains(sid)))
            .SelectMany(c => c.AllowedPaths)
            .ToList();
        return normalizedPaths.Where(p => !rules.Any(r => SecretPathRules.Matches(r, p))).ToList();
    }

    public static string? FindProblem(AgentOptions options)
    {
        foreach (var client in options.Clients)
        {
            if (string.IsNullOrWhiteSpace(client.Account))
            {
                return "Every entry in Clients needs an Account.";
            }

            if (client.AllowedPaths.FirstOrDefault(p => !SecretPathRules.IsValidRule(p)) is { } bad)
            {
                return $"Clients: '{bad}' is not a valid path for {client.Account}; use /path/item or /path/*.";
            }
        }

        return null;
    }

    /// <summary>
    /// Resolved on demand, because Windows cannot translate <c>IIS APPPOOL\\name</c> until IIS has started.
    /// </summary>
    private string? GetSid(string account)
    {
        account = account.Trim();
        if (account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return account;
        }

        if (_sids.TryGetValue(account, out var known))
        {
            return known;
        }

        var sid = _resolveSid(account);
        if (sid == null)
        {
            _logger.LogWarning("Account {Account} in Clients was not found on this machine; its rule is ignored.", account);
            return null;
        }

        return _sids[account] = sid;
    }

    private static string? ResolveWindowsAccount(string account)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }
}
