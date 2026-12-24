namespace Akeyless.IIS.Agent.Services.Authentication;

public enum AgentAccessType
{
    AccessKey,
    AwsIam,
    AzureAd,
    Gcp,
    UniversalIdentity,
    Certificate,
}

/// <summary>Parsing and completeness checks for the auth part of <see cref="AgentOptions"/>.</summary>
public static class AgentAuthSettings
{
    public const string SupportedTypes = "access_key, aws_iam, azure_ad, gcp, universal_identity, cert";

    public static bool TryParse(string? value, out AgentAccessType type)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "access_key" or "api_key":
                type = AgentAccessType.AccessKey;
                return true;
            case "aws_iam":
                type = AgentAccessType.AwsIam;
                return true;
            case "azure_ad":
                type = AgentAccessType.AzureAd;
                return true;
            case "gcp":
                type = AgentAccessType.Gcp;
                return true;
            case "universal_identity" or "uid":
                type = AgentAccessType.UniversalIdentity;
                return true;
            case "cert" or "certificate":
                type = AgentAccessType.Certificate;
                return true;
            default:
                type = default;
                return false;
        }
    }

    public static AgentAccessType Parse(string? value) =>
        TryParse(value, out var type)
            ? type
            : throw new AgentAuthConfigurationException("AccessType must be one of: " + SupportedTypes + ".");

    /// <summary>Returns a safe description of the missing or conflicting setting, or null when complete.</summary>
    public static string? FindProblem(AgentOptions o)
    {
        if (!TryParse(o.AccessType, out var type))
        {
            return "AccessType must be one of: " + SupportedTypes + ".";
        }

        if (type == AgentAccessType.AccessKey)
        {
            return IsBlank(o.AccessId) || IsBlank(o.AccessKey)
                ? "AccessId or AccessKey is not configured on the agent."
                : null;
        }

        if (type == AgentAccessType.UniversalIdentity)
        {
            if (o.UidRotationMinutes > 0 && IsBlank(o.UidTokenFile))
            {
                return "UidTokenFile is required when the agent rotates the Universal Identity token (or set UidRotationMinutes to 0).";
            }

            return IsBlank(o.UidToken) && IsBlank(o.UidTokenFile)
                ? "UidToken or UidTokenFile is not configured on the agent."
                : null;
        }

        if (IsBlank(o.AccessId))
        {
            return "AccessId is not configured on the agent.";
        }

        if (type == AgentAccessType.Certificate)
        {
            var hasFiles = !IsBlank(o.CertFile) || !IsBlank(o.CertKeyFile);
            if (!IsBlank(o.CertThumbprint))
            {
                return hasFiles ? "Configure either CertThumbprint or CertFile and CertKeyFile, not both." : null;
            }

            return IsBlank(o.CertFile) || IsBlank(o.CertKeyFile)
                ? "Certificate auth needs CertThumbprint, or both CertFile and CertKeyFile."
                : null;
        }

        return null;
    }

    private static bool IsBlank(string? s) => string.IsNullOrWhiteSpace(s);
}

/// <summary>Agent auth settings are missing or unusable. The message is safe to return to local callers.</summary>
public sealed class AgentAuthConfigurationException : InvalidOperationException
{
    public AgentAuthConfigurationException(string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
    }
}

/// <summary>The cloud platform did not supply an identity. The message is safe to return to local callers.</summary>
public sealed class MachineIdentityException : InvalidOperationException
{
    public MachineIdentityException(string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
    }
}
