namespace Akeyless.IIS.Agent.Services.Authorization;

/// <summary>Path syntax shared by requests and rules. Comparison is case-sensitive, like the secret cache.</summary>
public static class SecretPathRules
{
    /// <summary>Adds the leading slash; rejects anything the Gateway could interpret as a different path.</summary>
    public static bool TryNormalize(string? path, out string normalized)
    {
        normalized = path?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Any(c => char.IsControl(c) || c == '\\'))
        {
            return false;
        }

        if (normalized[0] != '/')
        {
            normalized = "/" + normalized;
        }

        return normalized.Split('/').Skip(1).All(s => s.Length > 0 && s != "." && s != "..");
    }

    /// <summary>A rule is an exact path, or a folder ending in <c>/*</c> that covers everything below it.</summary>
    public static bool IsValidRule(string? rule)
    {
        var value = rule?.Trim() ?? string.Empty;
        if (value == "/*")
        {
            return true;
        }

        var path = value.EndsWith("/*", StringComparison.Ordinal) ? value[..^2] : value;
        return path.StartsWith('/') && !path.Contains('*') && TryNormalize(path, out _);
    }

    public static bool Matches(string rule, string normalizedPath)
    {
        rule = rule.Trim();
        return rule.EndsWith("/*", StringComparison.Ordinal)
            ? normalizedPath.Length >= rule.Length && normalizedPath.StartsWith(rule[..^1], StringComparison.Ordinal)
            : string.Equals(rule, normalizedPath, StringComparison.Ordinal);
    }
}
