using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Akeyless.IIS.Agent;
using Akeyless.Integration.Tests.Support;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class CertificateAuthTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("akl-cert").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public async Task Signs_the_gateway_challenge_and_never_sends_the_private_key(string algorithm)
    {
        using var cert = CreateCertificate(algorithm, DateTimeOffset.UtcNow.AddDays(1), out var keyPem);

        // The key is also placed in the certificate file, which is common for combined PEM files.
        var options = FileOptions(cert.ExportCertificatePem() + "\n" + keyPem + "\n", keyPem);

        await using var gateway = await StubGateway.StartAsync();
        var challenge = RandomNumberGenerator.GetBytes(16);
        gateway.Handler = (path, _) => path switch
        {
            "/get-cert-challenge" => (200, new { challenge = Convert.ToBase64String(challenge) }),
            "/auth" => (200, new { token = "t-cert" }),
            _ => (404, new { }),
        };

        var result = await gateway.CreateService(options).CheckGatewayReadyAsync(default);

        Assert.True(result.IsReady, result.Detail);
        var auth = gateway.LastAuth;
        Assert.Equal("cert", StubGateway.Field(auth, "access-type"));
        Assert.Equal(Convert.ToBase64String(challenge), StubGateway.Field(auth, "cert-challenge"));

        var sentPem = Encoding.ASCII.GetString(Convert.FromBase64String(StubGateway.Field(auth, "cert-data")!));
        Assert.Equal(cert.ExportCertificatePem(), sentPem);
        Assert.True(string.IsNullOrEmpty(StubGateway.Field(auth, "key-data")));

        // The same verification the Akeyless auth service performs.
        var signature = Convert.FromBase64String(StubGateway.Field(auth, "signed-cert-challenge")!);
        using var rsa = cert.GetRSAPublicKey();
        using var ecdsa = cert.GetECDsaPublicKey();
        Assert.True(rsa != null
            ? rsa.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : ecdsa!.VerifyData(challenge, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public async Task Expired_certificate_is_reported_without_calling_the_gateway()
    {
        using var cert = CreateCertificate("rsa", DateTimeOffset.UtcNow.AddDays(-1), out var keyPem);
        await AssertProblem(FileOptions(cert.ExportCertificatePem(), keyPem), "expired");
    }

    [Fact]
    public async Task Mismatched_key_is_reported_without_calling_the_gateway()
    {
        using var cert = CreateCertificate("rsa", DateTimeOffset.UtcNow.AddDays(1), out _);
        using var other = CreateCertificate("rsa", DateTimeOffset.UtcNow.AddDays(1), out var otherKey);
        await AssertProblem(FileOptions(cert.ExportCertificatePem(), otherKey), "matching PEM");
    }

    [WindowsFact]
    public async Task Windows_store_certificate_with_non_exportable_key_works()
    {
        using var created = CreateCertificate("rsa", DateTimeOffset.UtcNow.AddDays(1), out var keyPem);
        using var withKey = X509Certificate2.CreateFromPem(created.ExportCertificatePem(), keyPem);

        // No Exportable flag, so Windows refuses to hand out the key.
        using var stored = new X509Certificate2(
            withKey.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.PersistKeySet);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(stored);
        try
        {
            await using var gateway = await StubGateway.StartAsync();
            var challenge = RandomNumberGenerator.GetBytes(16);
            gateway.Handler = (path, _) => path == "/get-cert-challenge"
                ? (200, new { challenge = Convert.ToBase64String(challenge) })
                : (200, new { token = "t-cert" });

            var result = await gateway.CreateService(new AgentOptions
            {
                AccessType = "cert",
                AccessId = "p-test",
                CertThumbprint = "\u200e" + stored.Thumbprint.ToLowerInvariant().Insert(2, " "),
                CertStoreLocation = "CurrentUser",
            }).CheckGatewayReadyAsync(default);

            Assert.True(result.IsReady, result.Detail);
            using var rsa = created.GetRSAPublicKey();
            Assert.True(rsa!.VerifyData(
                challenge,
                Convert.FromBase64String(StubGateway.Field(gateway.LastAuth, "signed-cert-challenge")!),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1));
        }
        finally
        {
            store.Remove(stored);
        }
    }

    private static async Task AssertProblem(AgentOptions options, string expected)
    {
        await using var gateway = await StubGateway.StartAsync();
        var result = await gateway.CreateService(options).CheckGatewayReadyAsync(default);
        Assert.Equal("missing_credentials", result.Gateway);
        Assert.Contains(expected, result.Detail);
        Assert.Empty(gateway.Requests);
    }

    private AgentOptions FileOptions(string certPem, string keyPem)
    {
        var certFile = Path.Combine(_dir, "client.crt");
        var keyFile = Path.Combine(_dir, "client.key");
        File.WriteAllText(certFile, certPem);
        File.WriteAllText(keyFile, keyPem);
        return new AgentOptions { AccessType = "cert", AccessId = "p-test", CertFile = certFile, CertKeyFile = keyFile };
    }

    private static X509Certificate2 CreateCertificate(string algorithm, DateTimeOffset notAfter, out string keyPem)
    {
        var notBefore = notAfter.AddDays(-30);
        if (algorithm == "rsa")
        {
            using var rsa = RSA.Create(2048);
            keyPem = rsa.ExportPkcs8PrivateKeyPem();
            return new CertificateRequest("CN=iis-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(notBefore, notAfter);
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
        return new CertificateRequest("CN=iis-test", ecdsa, HashAlgorithmName.SHA256).CreateSelfSigned(notBefore, notAfter);
    }
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only";
        }
    }
}
