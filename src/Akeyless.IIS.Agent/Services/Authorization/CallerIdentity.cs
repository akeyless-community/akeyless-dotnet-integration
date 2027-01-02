using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.AspNetCore.Connections.Features;

namespace Akeyless.IIS.Agent.Services.Authorization;

/// <param name="Name">Account name for logs.</param>
/// <param name="Sids">The account's SID and the SIDs of its groups.</param>
/// <param name="IsDevelopment">Unauthenticated HTTP caller, accepted only in the Development environment.</param>
public sealed record CallerIdentity(string Name, IReadOnlySet<string> Sids, bool IsDevelopment = false);

public interface ICallerIdentityProvider
{
    /// <summary>Returns the verified caller, or null when the connection does not prove who is calling.</summary>
    CallerIdentity? GetCaller(HttpContext context);
}

/// <summary>Reads the Windows account of the process at the other end of the named pipe.</summary>
public sealed class CallerIdentityProvider : ICallerIdentityProvider
{
    private static readonly IReadOnlySet<string> NoSids = new HashSet<string>();
    private readonly bool _allowDevelopmentHttp;
    private readonly ILogger<CallerIdentityProvider> _logger;

    public CallerIdentityProvider(bool allowDevelopmentHttp, ILogger<CallerIdentityProvider> logger)
    {
        _allowDevelopmentHttp = allowDevelopmentHttp;
        _logger = logger;
    }

    public CallerIdentity? GetCaller(HttpContext context)
    {
        if (OperatingSystem.IsWindows() && context.Features.Get<IConnectionNamedPipeFeature>() is { } pipe)
        {
            return FromPipe(pipe);
        }

        return _allowDevelopmentHttp ? new CallerIdentity("unauthenticated HTTP (Development)", NoSids, true) : null;
    }

    [SupportedOSPlatform("windows")]
    private CallerIdentity? FromPipe(IConnectionNamedPipeFeature pipe)
    {
        try
        {
            // Loads everything the callback needs first: assemblies cannot be loaded while impersonating.
            WindowsIdentity.GetCurrent().Dispose();

            WindowsIdentity? identity = null;
            pipe.NamedPipe.RunAsClient(() => identity = WindowsIdentity.GetCurrent(ifImpersonating: true));
            using (identity)
            {
                if (identity?.User is not { } user || identity.IsAnonymous)
                {
                    return null;
                }

                var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { user.Value };
                foreach (var group in identity.Groups ?? new IdentityReferenceCollection())
                {
                    sids.Add(group.Value);
                }

                return new CallerIdentity(NameOf(user), sids);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The caller's Windows identity could not be read ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string NameOf(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return sid.Value;
        }
    }
}
