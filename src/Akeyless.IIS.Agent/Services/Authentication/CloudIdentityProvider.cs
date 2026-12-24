using System.Net;
using System.Text;
using System.Text.Json;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <summary>
/// Produces the Akeyless <c>cloud-id</c> from the identity of the machine the agent runs on.
/// Metadata endpoints are fixed link-local addresses and are never taken from configuration.
/// </summary>
public sealed class CloudIdentityProvider
{
    private const string AwsMetadata = "http://169.254.169.254/latest/";
    private const string AzureToken = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01";
    private const string GcpIdentity =
        "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/identity?format=full&audience=";

    private const int MaxAttempts = 3;

    private readonly HttpClient _http;
    private readonly TimeSpan _retryDelay;

    public CloudIdentityProvider()
        : this(
            // A corporate proxy must never see metadata traffic, and metadata services do not redirect.
            new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3) },
            TimeSpan.FromSeconds(1))
    {
    }

    public CloudIdentityProvider(HttpMessageHandler handler, TimeSpan retryDelay)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _retryDelay = retryDelay;
    }

    public string GetAwsCloudId() => AwsStsSigner.BuildCloudId(GetAwsCredentials(), DateTimeOffset.UtcNow);

    public string GetAzureCloudId(string? objectId, string? clientId, string? azureCloud)
    {
        var url = AzureToken + "&resource=" + Uri.EscapeDataString(AzureResource(azureCloud));
        if (!string.IsNullOrWhiteSpace(objectId))
        {
            url += "&object_id=" + Uri.EscapeDataString(objectId.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(clientId))
        {
            url += "&client_id=" + Uri.EscapeDataString(clientId.Trim());
        }

        var body = Send(HttpMethod.Get, url, "Metadata", "true", "Azure managed identity");
        return Encode(ReadJsonString(body, "access_token", "Azure managed identity"));
    }

    public string GetGcpCloudId(string? audience)
    {
        var aud = string.IsNullOrWhiteSpace(audience) ? "akeyless.io" : audience.Trim();
        var token = Send(HttpMethod.Get, GcpIdentity + Uri.EscapeDataString(aud), "Metadata-Flavor", "Google", "GCP service account").Trim();
        if (token.Length == 0)
        {
            throw new MachineIdentityException("GCP service account metadata returned an empty identity token.");
        }

        return Encode(token);
    }

    private AwsCredentials GetAwsCredentials()
    {
        var id = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        var secret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(secret))
        {
            return new AwsCredentials(id.Trim(), secret.Trim(), Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN")?.Trim());
        }

        const string source = "EC2 instance profile";
        const string rolesUrl = AwsMetadata + "meta-data/iam/security-credentials/";
        var session = Send(HttpMethod.Put, AwsMetadata + "api/token", "X-aws-ec2-metadata-token-ttl-seconds", "300", source).Trim();
        var role = Send(HttpMethod.Get, rolesUrl, "X-aws-ec2-metadata-token", session, source).Split('\n')[0].Trim();
        if (role.Length == 0)
        {
            throw new MachineIdentityException("No IAM role is attached to this EC2 instance.");
        }

        var body = Send(HttpMethod.Get, rolesUrl + Uri.EscapeDataString(role), "X-aws-ec2-metadata-token", session, source);
        return new AwsCredentials(
            ReadJsonString(body, "AccessKeyId", source),
            ReadJsonString(body, "SecretAccessKey", source),
            ReadJsonString(body, "Token", source));
    }

    private static string AzureResource(string? cloud) => cloud?.Trim().ToLowerInvariant() switch
    {
        null or "" or "azurecloud" => "https://management.azure.com/",
        "azureusgovernment" => "https://management.usgovcloudapi.net/",
        "azurechinacloud" => "https://management.chinacloudapi.cn/",
        _ => throw new AgentAuthConfigurationException(
            "AzureCloud must be AzureCloud, AzureUSGovernment or AzureChinaCloud."),
    };

    private string Send(HttpMethod method, string url, string headerName, string headerValue, string source)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpStatusCode status;
            try
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.TryAddWithoutValidation(headerName, headerValue);
                using var response = _http.Send(request);
                if (response.IsSuccessStatusCode)
                {
                    using var reader = new StreamReader(response.Content.ReadAsStream(), Encoding.UTF8);
                    return reader.ReadToEnd();
                }

                status = response.StatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                throw new MachineIdentityException(
                    source + " metadata is not reachable; check that the agent runs on that cloud.", ex);
            }

            var transient = status == HttpStatusCode.TooManyRequests || (int)status >= 500;
            if (!transient || attempt == MaxAttempts)
            {
                // The body is left out on purpose: metadata responses can carry credentials.
                throw new MachineIdentityException(
                    $"{source} metadata returned HTTP {(int)status}; check that an identity is attached to this machine.");
            }

            Thread.Sleep(_retryDelay * attempt);
        }
    }

    private static string ReadJsonString(string json, string property, string source)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(property, out var value) && value.GetString() is { Length: > 0 } s)
            {
                return s;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Fall through: parser messages can quote the response.
        }

        throw new MachineIdentityException(source + " metadata response did not contain " + property + ".");
    }

    private static string Encode(string token) => Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
}
