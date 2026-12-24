using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Akeyless.IIS.Agent.Services.Authentication;

public sealed record AwsCredentials(string AccessKeyId, string SecretAccessKey, string? SessionToken);

/// <summary>
/// Builds the Akeyless AWS IAM cloud-id: a SigV4-signed STS GetCallerIdentity request that Akeyless replays to
/// verify the caller. The AWS secret key itself is never sent.
/// </summary>
public static class AwsStsSigner
{
    // Akeyless replays to the global STS endpoint, which is scoped to us-east-1.
    private const string StsUrl = "https://sts.amazonaws.com/";
    private const string StsHost = "sts.amazonaws.com";
    private const string Region = "us-east-1";
    private const string Body = "Action=GetCallerIdentity&Version=2011-06-15";
    private const string ContentType = "application/x-www-form-urlencoded; charset=utf-8";

    public static string BuildCloudId(AwsCredentials credentials, DateTimeOffset now)
    {
        var amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var contentLength = Body.Length.ToString(CultureInfo.InvariantCulture);
        var hasSession = !string.IsNullOrEmpty(credentials.SessionToken);

        // SigV4 requires these in alphabetical order.
        var signed = new List<KeyValuePair<string, string>>
        {
            new("content-length", contentLength),
            new("content-type", ContentType),
            new("host", StsHost),
            new("x-amz-date", amzDate),
        };
        if (hasSession)
        {
            signed.Add(new("x-amz-security-token", credentials.SessionToken!));
        }

        var signedHeaders = string.Join(";", signed.Select(h => h.Key));
        var canonicalRequest = string.Join(
            "\n",
            "POST",
            "/",
            string.Empty,
            string.Concat(signed.Select(h => h.Key + ":" + h.Value + "\n")),
            signedHeaders,
            Sha256Hex(Body));

        var dateStamp = amzDate[..8];
        var scope = $"{dateStamp}/{Region}/sts/aws4_request";
        var stringToSign = string.Join("\n", "AWS4-HMAC-SHA256", amzDate, scope, Sha256Hex(canonicalRequest));

        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + credentials.SecretAccessKey), dateStamp);
        key = Hmac(key, Region);
        key = Hmac(key, "sts");
        key = Hmac(key, "aws4_request");
        var signature = Convert.ToHexString(Hmac(key, stringToSign)).ToLowerInvariant();

        var headers = new Dictionary<string, string[]>
        {
            ["Authorization"] = new[]
            {
                $"AWS4-HMAC-SHA256 Credential={credentials.AccessKeyId}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}",
            },
            ["Content-Length"] = new[] { contentLength },
            ["Content-Type"] = new[] { ContentType },
            ["Host"] = new[] { StsHost },
            ["X-Amz-Date"] = new[] { amzDate },
        };
        if (hasSession)
        {
            headers["X-Amz-Security-Token"] = new[] { credentials.SessionToken! };
        }

        var payload = new Dictionary<string, string>
        {
            ["sts_request_method"] = "POST",
            ["sts_request_url"] = Base64(StsUrl),
            ["sts_request_body"] = Base64(Body),
            ["sts_request_headers"] = Base64(JsonSerializer.Serialize(headers)),
        };
        return Base64(JsonSerializer.Serialize(payload));
    }

    private static string Base64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Sha256Hex(string data) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
}
