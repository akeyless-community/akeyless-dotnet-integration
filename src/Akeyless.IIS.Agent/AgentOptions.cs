namespace Akeyless.IIS.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "AkeylessAgent";

    /// <summary>Gateway base URL (e.g. https://api.akeyless.io or your gateway).</summary>
    public string GatewayUrl { get; set; } = "https://api.akeyless.io";

    /// <summary>
    /// How the agent authenticates: <c>access_key</c> (default), <c>aws_iam</c>, <c>azure_ad</c>, <c>gcp</c>,
    /// <c>universal_identity</c> or <c>cert</c>.
    /// </summary>
    public string AccessType { get; set; } = "access_key";

    /// <summary>Access ID of the Akeyless auth method. Optional for <c>universal_identity</c>.</summary>
    public string AccessId { get; set; } = string.Empty;

    /// <summary>Access key (<c>access_key</c> only).</summary>
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>Object ID of a user-assigned managed identity (<c>azure_ad</c>, optional).</summary>
    public string AzureObjectId { get; set; } = string.Empty;

    /// <summary>Client ID of a user-assigned managed identity (<c>azure_ad</c>, optional).</summary>
    public string AzureClientId { get; set; } = string.Empty;

    /// <summary><c>AzureCloud</c> (default), <c>AzureUSGovernment</c> or <c>AzureChinaCloud</c>.</summary>
    public string AzureCloud { get; set; } = "AzureCloud";

    /// <summary>Audience of the GCP identity token; must match the auth method.</summary>
    public string GcpAudience { get; set; } = "akeyless.io";

    /// <summary>
    /// Initial Universal Identity token. With rotation enabled it is only the seed: the rotated token in
    /// <see cref="UidTokenFile"/> takes over, until a different seed is configured.
    /// </summary>
    public string UidToken { get; set; } = string.Empty;

    /// <summary>
    /// File holding the current Universal Identity token. Required when the agent rotates the token, because the
    /// previous token stops working after each rotation.
    /// </summary>
    public string UidTokenFile { get; set; } = string.Empty;

    /// <summary>
    /// Minutes between Universal Identity rotations; must be shorter than the token TTL.
    /// <c>0</c> disables rotation (use when another process owns the token file).
    /// </summary>
    public int UidRotationMinutes { get; set; } = 15;

    /// <summary>Thumbprint of a certificate in the Windows certificate store (<c>cert</c>).</summary>
    public string CertThumbprint { get; set; } = string.Empty;

    /// <summary><c>LocalMachine</c> (default) or <c>CurrentUser</c>; the <c>My</c> (Personal) store is used.</summary>
    public string CertStoreLocation { get; set; } = "LocalMachine";

    /// <summary>PEM certificate file, optionally followed by intermediates (<c>cert</c>, instead of a thumbprint).</summary>
    public string CertFile { get; set; } = string.Empty;

    /// <summary>Unencrypted PEM private key file matching <see cref="CertFile"/>.</summary>
    public string CertKeyFile { get; set; } = string.Empty;

    /// <summary>Sliding cache TTL per secret path in the agent process.</summary>
    public int CacheTtlSeconds { get; set; } = 300;

    /// <summary>Which Windows accounts may read which secrets. Empty means nobody.</summary>
    public List<AgentClient> Clients { get; set; } = new();

    /// <summary>Windows named pipe that serves secrets; applications use <c>pipe://{PipeName}</c>.</summary>
    public string PipeName { get; set; } = "akeyless-iis-agent";

    /// <summary>
    /// Serves secrets over HTTP without knowing the caller. Ignored unless the environment is Development.
    /// </summary>
    public bool AllowUnauthenticatedHttpInDevelopment { get; set; }

    /// <summary>HTTP listen URL for health checks; must use loopback (e.g. http://127.0.0.1:17890).</summary>
    public string ListenUrl { get; set; } = "http://127.0.0.1:17890";

    /// <summary>
    /// Full directory roots allowed for <c>/api/v1/discover-and-resolve</c> (e.g. <c>C:\\inetpub\\wwwroot</c>).
    /// </summary>
    public List<string> AllowedConfigurationRoots { get; set; } = new();
}

public sealed class AgentClient
{
    /// <summary>Windows account, group or SID, e.g. <c>IIS APPPOOL\SiteA</c>.</summary>
    public string Account { get; set; } = string.Empty;

    /// <summary>Exact item paths, or folders ending in <c>/*</c>. Case-sensitive.</summary>
    public List<string> AllowedPaths { get; set; } = new();
}
