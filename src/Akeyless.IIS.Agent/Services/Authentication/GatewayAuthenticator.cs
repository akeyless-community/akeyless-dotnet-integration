using akeyless.Api;
using akeyless.Model;
using Microsoft.Extensions.Options;
using AkeylessClientConfiguration = akeyless.Client.Configuration;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <summary>Single Gateway client shared by secret resolution and token rotation.</summary>
public sealed class GatewayApi
{
    private readonly Lazy<V2Api> _client;

    public GatewayApi(IOptions<AgentOptions> options)
    {
        _client = new Lazy<V2Api>(() =>
            new V2Api(new AkeylessClientConfiguration { BasePath = options.Value.GatewayUrl.TrimEnd('/') }));
    }

    public V2Api Client => _client.Value;
}

/// <summary>Exchanges the configured identity for a short-lived Gateway token.</summary>
public sealed class GatewayAuthenticator
{
    private readonly AgentOptions _options;
    private readonly GatewayApi _gateway;
    private readonly CloudIdentityProvider _cloud;
    private readonly UniversalIdentityTokenManager _uid;

    public GatewayAuthenticator(
        IOptions<AgentOptions> options,
        GatewayApi gateway,
        CloudIdentityProvider cloud,
        UniversalIdentityTokenManager uid)
    {
        _options = options.Value;
        _gateway = gateway;
        _cloud = cloud;
        _uid = uid;
    }

    public AuthOutput? Authenticate()
    {
        if (AgentAuthSettings.FindProblem(_options) is { } problem)
        {
            throw new AgentAuthConfigurationException(problem);
        }

        var api = _gateway.Client;
        switch (AgentAuthSettings.Parse(_options.AccessType))
        {
            case AgentAccessType.AwsIam:
                return CloudAuth(api, "aws_iam", _cloud.GetAwsCloudId());
            case AgentAccessType.AzureAd:
                return CloudAuth(
                    api,
                    "azure_ad",
                    _cloud.GetAzureCloudId(_options.AzureObjectId, _options.AzureClientId, _options.AzureCloud));
            case AgentAccessType.Gcp:
                return CloudAuth(api, "gcp", _cloud.GetGcpCloudId(_options.GcpAudience));
            case AgentAccessType.UniversalIdentity:
                return _uid.Authenticate(api);
            case AgentAccessType.Certificate:
                return CertificateAuth(api);
            default:
                return api.Auth(new Auth(accessId: _options.AccessId, accessKey: _options.AccessKey));
        }
    }

    private AuthOutput? CloudAuth(V2Api api, string accessType, string cloudId) =>
        api.Auth(new Auth(accessId: _options.AccessId, accessType: accessType, cloudId: cloudId));

    private AuthOutput? CertificateAuth(V2Api api)
    {
        using var cert = ClientCertificate.Load(_options);
        var challenge = api.GetCertChallenge(new GetCertChallenge(accessId: _options.AccessId, certData: cert.CertData))?.Challenge;
        if (string.IsNullOrEmpty(challenge))
        {
            throw new InvalidOperationException("Gateway authentication failed: no certificate challenge was returned.");
        }

        return api.Auth(new Auth(
            accessId: _options.AccessId,
            accessType: "cert",
            certData: cert.CertData,
            certChallenge: challenge,
            signedCertChallenge: cert.SignChallenge(challenge)));
    }
}
