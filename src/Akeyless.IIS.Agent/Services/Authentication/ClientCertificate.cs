using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <summary>
/// Client certificate used to sign the Akeyless challenge. The private key stays on this machine; it can be
/// non-exportable when the certificate comes from the Windows store.
/// </summary>
public sealed class ClientCertificate : IDisposable
{
    private readonly X509Certificate2 _leaf;

    private ClientCertificate(X509Certificate2 leaf, string certData)
    {
        _leaf = leaf;
        CertData = certData;
    }

    /// <summary>Base64 of the PEM chain, leaf first. Never contains private key material.</summary>
    public string CertData { get; }

    /// <summary>Loaded on every authentication, so a renewed certificate is picked up without a restart.</summary>
    public static ClientCertificate Load(AgentOptions options)
    {
        var cert = string.IsNullOrWhiteSpace(options.CertThumbprint)
            ? FromFiles(options.CertFile, options.CertKeyFile)
            : FromStore(options.CertThumbprint, options.CertStoreLocation);

        var now = DateTime.Now;
        if (now < cert._leaf.NotBefore || now > cert._leaf.NotAfter)
        {
            cert.Dispose();
            throw new AgentAuthConfigurationException("The configured client certificate is expired or not yet valid.");
        }

        return cert;
    }

    /// <summary>Signs with SHA-256: PKCS#1 v1.5 for RSA, ASN.1 DER for ECDSA (what Akeyless verifies).</summary>
    public string SignChallenge(string challengeBase64)
    {
        var challenge = Convert.FromBase64String(challengeBase64);
        try
        {
            using var rsa = _leaf.GetRSAPrivateKey();
            if (rsa != null)
            {
                return Convert.ToBase64String(
                    rsa.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }

            using var ecdsa = _leaf.GetECDsaPrivateKey();
            if (ecdsa != null)
            {
                return Convert.ToBase64String(
                    ecdsa.SignData(challenge, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            }
        }
        catch (CryptographicException ex)
        {
            throw new AgentAuthConfigurationException(
                "The certificate private key could not be used; grant the agent service account read access to it.", ex);
        }

        throw new AgentAuthConfigurationException("The client certificate needs an RSA or ECDSA private key.");
    }

    public void Dispose() => _leaf.Dispose();

    private static ClientCertificate FromFiles(string certFile, string keyFile)
    {
        try
        {
            var certPem = File.ReadAllText(certFile);
            var leaf = X509Certificate2.CreateFromPem(certPem, File.ReadAllText(keyFile));

            // Re-export instead of sending the file: it may also contain the private key.
            var chain = new X509Certificate2Collection();
            chain.ImportFromPem(certPem);
            return new ClientCertificate(leaf, EncodeChain(chain));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentAuthConfigurationException("CertFile or CertKeyFile could not be read by the agent.", ex);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new AgentAuthConfigurationException(
                "CertFile and CertKeyFile must be a matching PEM certificate and unencrypted PEM private key.", ex);
        }
    }

    private static ClientCertificate FromStore(string thumbprint, string storeLocation)
    {
        if (!Enum.TryParse<StoreLocation>(storeLocation, ignoreCase: true, out var location) || !Enum.IsDefined(location))
        {
            throw new AgentAuthConfigurationException("CertStoreLocation must be LocalMachine or CurrentUser.");
        }

        // Copying from the certificate dialog adds spaces and an invisible leading character.
        var normalized = new string(thumbprint.Where(Uri.IsHexDigit).ToArray());

        X509Certificate2Collection found;
        try
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            found = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            throw new AgentAuthConfigurationException("The certificate store could not be opened by the agent.", ex);
        }

        if (found.Count == 0)
        {
            throw new AgentAuthConfigurationException(
                "No certificate with the configured CertThumbprint was found in the Personal store.");
        }

        var leaf = found[0];
        if (!leaf.HasPrivateKey)
        {
            leaf.Dispose();
            throw new AgentAuthConfigurationException("The certificate in the store has no private key.");
        }

        return new ClientCertificate(leaf, EncodeChain(BuildChain(leaf)));
    }

    /// <summary>Adds locally installed intermediates; Akeyless already holds the CA, so roots are left out.</summary>
    private static X509Certificate2Collection BuildChain(X509Certificate2 leaf)
    {
        var result = new X509Certificate2Collection(leaf);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;

        // The result is ignored: Akeyless decides on trust, this only collects intermediates.
        _ = chain.Build(leaf);
        foreach (var element in chain.ChainElements.Skip(1))
        {
            var c = element.Certificate;
            if (!c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData))
            {
                result.Add(c);
            }
        }

        return result;
    }

    private static string EncodeChain(X509Certificate2Collection chain) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Join("\n", chain.Select(c => c.ExportCertificatePem()))));
}
