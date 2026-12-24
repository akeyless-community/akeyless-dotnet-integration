using System.Security.Cryptography;
using System.Text;
using akeyless.Api;
using akeyless.Client;
using akeyless.Model;
using Microsoft.Extensions.Options;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <summary>
/// Owns the Universal Identity token: authentication, rotation and crash recovery.
/// <para>
/// Rotation has two phases. The Gateway issues a new token, but the old one stays valid until the new one is
/// acknowledged, after which only the new one works. The new token is therefore saved before it is acknowledged.
/// </para>
/// </summary>
public sealed class UniversalIdentityTokenManager
{
    private readonly AgentOptions _options;
    private readonly ILogger<UniversalIdentityTokenManager> _logger;
    private readonly UidTokenStore? _store;

    // Also held during Gateway calls: authenticating while a rotation is acknowledged would use a dead token.
    private readonly object _lock = new();
    private UidTokenState? _state;

    public UniversalIdentityTokenManager(IOptions<AgentOptions> options, ILogger<UniversalIdentityTokenManager> logger)
    {
        _options = options.Value;
        _logger = logger;
        _store = string.IsNullOrWhiteSpace(_options.UidTokenFile) ? null : new UidTokenStore(_options.UidTokenFile);
    }

    public bool RotationEnabled => _options.UidRotationMinutes > 0;

    public AuthOutput? Authenticate(V2Api api)
    {
        lock (_lock)
        {
            return AuthWith(api, GetSettledState(api).Current);
        }
    }

    public void Rotate(V2Api api)
    {
        lock (_lock)
        {
            if (!RotationEnabled || _store == null)
            {
                throw new AgentAuthConfigurationException("Universal Identity rotation needs UidTokenFile.");
            }

            var state = GetSettledState(api);
            var next = api.UidRotateToken(new UidRotateToken(uidToken: state.Current, withManualAck: true))?.Token;
            if (string.IsNullOrEmpty(next))
            {
                throw new InvalidOperationException("Gateway did not return a rotated Universal Identity token.");
            }

            // Disk before memory: if this write fails nothing is acknowledged and the current token keeps working.
            var pending = state with { Pending = next };
            _store.Write(pending);
            _state = pending;
            Acknowledge(api, state.Current, next);
            Save(state with { Current = next, Pending = null });
            _logger.LogInformation("Universal Identity token rotated (token value not logged).");
        }
    }

    /// <summary>Loads the state and finishes a rotation that was interrupted before it was confirmed.</summary>
    private UidTokenState GetSettledState(V2Api api)
    {
        var state = LoadState();
        if (state.Pending is not { } pending)
        {
            return state;
        }

        _logger.LogWarning("Recovering an interrupted Universal Identity rotation.");
        bool committed;
        try
        {
            // Accepted only if the acknowledgement had reached the Gateway.
            AuthWith(api, pending);
            committed = true;
        }
        catch (ApiException ex) when (IsRejected(ex))
        {
            try
            {
                Acknowledge(api, state.Current, pending);
                committed = true;
            }
            catch (ApiException inner) when (IsRejected(inner))
            {
                committed = false;
            }
        }

        var settled = state with { Current = committed ? pending : state.Current, Pending = null };
        Save(settled);
        return settled;
    }

    private UidTokenState LoadState()
    {
        var seed = _options.UidToken?.Trim() ?? string.Empty;
        if (!RotationEnabled)
        {
            // Someone else rotates the token, so the file has to be read every time.
            return _store?.Read()
                ?? (seed.Length > 0 ? new UidTokenState(seed) : throw NoToken());
        }

        if (_state != null)
        {
            return _state;
        }

        var seedHash = seed.Length == 0
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));
        var stored = _store?.Read();

        UidTokenState state;
        if (stored == null)
        {
            state = seed.Length > 0 ? new UidTokenState(seed, SeedHash: seedHash) : throw NoToken();
        }
        else if (seedHash == null || stored.SeedHash == seedHash)
        {
            state = stored;
        }
        else if (stored.SeedHash == null)
        {
            state = stored with { SeedHash = seedHash };
        }
        else
        {
            _logger.LogInformation("A new UidToken is configured; it replaces the stored token.");
            state = new UidTokenState(seed, SeedHash: seedHash);
        }

        // Also encrypts a token file that an operator created in plain text.
        Save(state);
        return state;
    }

    private void Save(UidTokenState state)
    {
        // Memory first: if the disk write after an acknowledgement fails, the running agent still has the live token
        // and the file still has it as pending.
        _state = state;
        _store?.Write(state);
    }

    private AuthOutput? AuthWith(V2Api api, string token) =>
        api.Auth(new Auth(
            accessId: string.IsNullOrWhiteSpace(_options.AccessId) ? null! : _options.AccessId.Trim(),
            accessType: "universal_identity",
            uidToken: token));

    private static void Acknowledge(V2Api api, string current, string next) =>
        api.UidRotateToken(new UidRotateToken(uidToken: current, sendManualAckToken: next));

    /// <summary>The Gateway answered and refused; anything else (network, 5xx) leaves the outcome unknown.</summary>
    private static bool IsRejected(ApiException ex) => ex.ErrorCode is >= 400 and < 500 and not 408 and not 429;

    private static AgentAuthConfigurationException NoToken() =>
        new("No Universal Identity token is available: configure UidToken or create UidTokenFile.");
}
