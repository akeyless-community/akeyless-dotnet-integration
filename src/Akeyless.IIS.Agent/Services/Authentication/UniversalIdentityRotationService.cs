using akeyless.Client;
using Microsoft.Extensions.Options;

namespace Akeyless.IIS.Agent.Services.Authentication;

/// <summary>Rotates the Universal Identity token at startup and then on an interval, before its TTL runs out.</summary>
public sealed class UniversalIdentityRotationService : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    private readonly AgentOptions _options;
    private readonly GatewayApi _gateway;
    private readonly UniversalIdentityTokenManager _tokens;
    private readonly ILogger<UniversalIdentityRotationService> _logger;

    public UniversalIdentityRotationService(
        IOptions<AgentOptions> options,
        GatewayApi gateway,
        UniversalIdentityTokenManager tokens,
        ILogger<UniversalIdentityRotationService> logger)
    {
        _options = options.Value;
        _gateway = gateway;
        _tokens = tokens;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AgentAuthSettings.TryParse(_options.AccessType, out var type) ||
            type != AgentAccessType.UniversalIdentity ||
            !_tokens.RotationEnabled)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(_options.UidRotationMinutes);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = interval;
            try
            {
                await Task.Run(() => _tokens.Rotate(_gateway.Client), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (AgentAuthConfigurationException ex)
            {
                _logger.LogError("Universal Identity rotation failed: {Reason}", ex.Message);
            }
            catch (Exception ex)
            {
                // Gateway bodies are not logged. Rejections (e.g. rotation denied) will not fix themselves in a minute.
                var status = (ex as ApiException)?.ErrorCode ?? 0;
                if (status is < 400 or >= 500 && RetryDelay < interval)
                {
                    delay = RetryDelay;
                }

                _logger.LogWarning(
                    "Universal Identity rotation failed ({Error}, HTTP {Status}); next attempt in {Minutes} minute(s).",
                    ex.GetType().Name,
                    status,
                    delay.TotalMinutes);
            }

            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        }
    }
}
