using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <param name="Current">Token the Gateway accepts now.</param>
/// <param name="Pending">Rotated token whose acknowledgement has not been confirmed.</param>
/// <param name="SeedHash">SHA-256 of the configured seed, to notice when an operator supplies a new one.</param>
public sealed record UidTokenState(string Current, string? Pending = null, string? SeedHash = null);

/// <summary>
/// Persists the Universal Identity token. On Windows the file is DPAPI-encrypted for the service account;
/// elsewhere (development) it is readable by the owner only.
/// </summary>
public sealed class UidTokenStore
{
    private const string DpapiPrefix = "dpapi:";
    private readonly string _path;

    public UidTokenStore(string path) => _path = path;

    /// <summary>Reads agent state, or a plain token written by an operator or another rotator.</summary>
    public UidTokenState? Read()
    {
        string text;
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            text = File.ReadAllText(_path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentAuthConfigurationException("UidTokenFile could not be read by the agent.", ex);
        }

        if (text.StartsWith("u-", StringComparison.Ordinal))
        {
            return new UidTokenState(text);
        }

        try
        {
            if (text.StartsWith(DpapiPrefix, StringComparison.Ordinal) && OperatingSystem.IsWindows())
            {
                var clear = ProtectedData.Unprotect(
                    Convert.FromBase64String(text[DpapiPrefix.Length..]), null, DataProtectionScope.CurrentUser);
                text = Encoding.UTF8.GetString(clear);
            }

            if (JsonSerializer.Deserialize<UidTokenState>(text) is { Current.Length: > 0 } state)
            {
                return state;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            // Fall through without the cause: parser messages can quote the content.
        }

        throw new AgentAuthConfigurationException(
            "UidTokenFile is not readable as a token. If the service account changed, delete the file and configure a new UidToken.");
    }

    /// <summary>Replaces the file atomically, so a crash leaves either the old or the new state.</summary>
    public void Write(UidTokenState state)
    {
        var text = JsonSerializer.Serialize(state);
        if (OperatingSystem.IsWindows())
        {
            text = DpapiPrefix + Convert.ToBase64String(
                ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }

        var temp = _path + ".tmp";
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(_path)) is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
            }

            File.Delete(temp);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temp, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentAuthConfigurationException("UidTokenFile could not be written by the agent.", ex);
        }
    }
}
