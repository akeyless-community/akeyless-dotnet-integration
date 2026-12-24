using System.Net;
using System.Text;
using System.Text.Json;
using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services;
using Akeyless.IIS.Agent.Services.Authentication;
using Akeyless.Integration.Tests.Support;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class CloudAuthTests
{
    // Expected signatures were computed with a separate Python SigV4 implementation.
    [Theory]
    [InlineData(null, "content-length;content-type;host;x-amz-date", "d0c76f6447c64a836d2258bb5934b0de4fc3fb97313f9999334bf1af5353c949")]
    [InlineData("example-session-token", "content-length;content-type;host;x-amz-date;x-amz-security-token", "487cfbccc2473ad0649ec8929e93054bcb847fed47a66f203bae6b329ccd2682")]
    public void Aws_cloud_id_is_a_signed_GetCallerIdentity_request(string? session, string signedHeaders, string signature)
    {
        var cloudId = AwsStsSigner.BuildCloudId(
            new AwsCredentials("AKIDEXAMPLE", "example-secret", session),
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

        Assert.DoesNotContain("example-secret", Decode(cloudId));
        var payload = JsonSerializer.Deserialize<Dictionary<string, string>>(Decode(cloudId))!;
        Assert.Equal("POST", payload["sts_request_method"]);
        Assert.Equal("https://sts.amazonaws.com/", Decode(payload["sts_request_url"]));
        Assert.Equal("Action=GetCallerIdentity&Version=2011-06-15", Decode(payload["sts_request_body"]));

        var headers = JsonSerializer.Deserialize<Dictionary<string, string[]>>(Decode(payload["sts_request_headers"]))!;
        Assert.Equal("sts.amazonaws.com", headers["Host"].Single());
        Assert.Equal(session, headers.TryGetValue("X-Amz-Security-Token", out var t) ? t.Single() : null);
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20260102/us-east-1/sts/aws4_request, " +
            $"SignedHeaders={signedHeaders}, Signature={signature}",
            headers["Authorization"].Single());
    }

    [Fact]
    public async Task Aws_uses_IMDSv2_role_credentials()
    {
        await using var gateway = await StubGateway.StartAsync();
        var metadata = new StubMetadata(r => Ok(r.RequestUri!.AbsolutePath switch
        {
            "/latest/api/token" when r.Method == HttpMethod.Put => "imds-session",
            "/latest/meta-data/iam/security-credentials/" => "iis-role",
            "/latest/meta-data/iam/security-credentials/iis-role" =>
                """{"AccessKeyId":"AKIDEXAMPLE","SecretAccessKey":"example-secret","Token":"example-session-token"}""",
            _ => throw new InvalidOperationException(r.RequestUri.ToString()),
        }));

        await AssertReady(gateway.CreateService(Options("aws_iam"), metadata));

        Assert.All(
            metadata.Requests.Skip(1),
            r => Assert.Equal("imds-session", r.Headers.GetValues("X-aws-ec2-metadata-token").Single()));
        AssertCloudAuth(gateway, "aws_iam");
        Assert.Contains("sts_request_headers", Decode(StubGateway.Field(gateway.LastAuth, "cloud-id")!));
    }

    [Theory]
    [InlineData("", "", "AzureCloud", "https://management.azure.com/", null)]
    [InlineData("obj-1", "", "AzureUSGovernment", "https://management.usgovcloudapi.net/", "object_id=obj-1")]
    [InlineData("", "client-1", "AzureCloud", "https://management.azure.com/", "client_id=client-1")]
    public async Task Azure_sends_the_managed_identity_token(
        string objectId, string clientId, string cloud, string resource, string? selector)
    {
        await using var gateway = await StubGateway.StartAsync();
        var metadata = new StubMetadata(_ => Ok("""{"access_token":"azure-jwt"}"""));
        var options = Options("azure_ad");
        options.AzureObjectId = objectId;
        options.AzureClientId = clientId;
        options.AzureCloud = cloud;

        await AssertReady(gateway.CreateService(options, metadata));

        var request = metadata.Requests.Single();
        Assert.Equal("169.254.169.254", request.RequestUri!.Host);
        Assert.Equal("true", request.Headers.GetValues("Metadata").Single());
        Assert.Contains("resource=" + Uri.EscapeDataString(resource), request.RequestUri.AbsoluteUri);
        Assert.Equal(selector != null, request.RequestUri.Query.Contains("_id="));
        Assert.Contains(selector ?? string.Empty, request.RequestUri.Query);
        AssertCloudAuth(gateway, "azure_ad");
        Assert.Equal("azure-jwt", Decode(StubGateway.Field(gateway.LastAuth, "cloud-id")!));
    }

    [Fact]
    public async Task Gcp_sends_the_instance_identity_token()
    {
        await using var gateway = await StubGateway.StartAsync();
        var metadata = new StubMetadata(_ => Ok("gcp-jwt\n"));

        await AssertReady(gateway.CreateService(Options("gcp"), metadata));

        var request = metadata.Requests.Single();
        Assert.Equal("metadata.google.internal", request.RequestUri!.Host);
        Assert.Equal("Google", request.Headers.GetValues("Metadata-Flavor").Single());
        Assert.Contains("audience=akeyless.io", request.RequestUri.Query);
        AssertCloudAuth(gateway, "gcp");
        Assert.Equal("gcp-jwt", Decode(StubGateway.Field(gateway.LastAuth, "cloud-id")!));
    }

    [Fact]
    public async Task Transient_metadata_errors_are_retried()
    {
        await using var gateway = await StubGateway.StartAsync();
        var calls = 0;
        var metadata = new StubMetadata(_ => ++calls < 3
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Ok("""{"access_token":"azure-jwt"}"""));

        await AssertReady(gateway.CreateService(Options("azure_ad"), metadata));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Metadata_failure_is_reported_without_its_body_and_without_calling_the_gateway()
    {
        await using var gateway = await StubGateway.StartAsync();
        var metadata = new StubMetadata(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("sensitive-body"),
        });

        var result = await gateway.CreateService(Options("azure_ad"), metadata).CheckGatewayReadyAsync(default);

        Assert.False(result.IsReady);
        Assert.Equal("identity_unavailable", result.Gateway);
        Assert.Contains("HTTP 400", result.Detail);
        Assert.DoesNotContain("sensitive-body", result.Detail);
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public async Task Unreachable_metadata_is_reported_as_identity_unavailable()
    {
        await using var gateway = await StubGateway.StartAsync();
        var result = await gateway.CreateService(Options("gcp")).CheckGatewayReadyAsync(default);
        Assert.Equal("identity_unavailable", result.Gateway);
    }

    private static AgentOptions Options(string type) => new() { AccessType = type, AccessId = "p-test" };

    private static void AssertCloudAuth(StubGateway gateway, string type)
    {
        Assert.Equal(type, StubGateway.Field(gateway.LastAuth, "access-type"));
        Assert.Equal("p-test", StubGateway.Field(gateway.LastAuth, "access-id"));
    }

    private static async Task AssertReady(GatewaySecretService service)
    {
        var result = await service.CheckGatewayReadyAsync(default);
        Assert.True(result.IsReady, result.Gateway + ": " + result.Detail);
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static string Decode(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));
}
