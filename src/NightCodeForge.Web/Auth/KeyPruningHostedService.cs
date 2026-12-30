using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Periodic background cleanup service pruning expired user API keys (including expired renewal grace predecessors)
/// from <c>config/api-keys.json</c> and expired pairing OTP tokens from memory.
/// </summary>
public sealed class KeyPruningHostedService : BackgroundService
{
    public static readonly TimeSpan DefaultPruneInterval = TimeSpan.FromMinutes(15);

    private readonly IApiKeyStore _apiKeyStore;
    private readonly IOneTimePasswordStore _otpStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KeyPruningHostedService> _logger;

    public KeyPruningHostedService(
        IApiKeyStore apiKeyStore,
        IOneTimePasswordStore otpStore,
        TimeProvider timeProvider,
        ILogger<KeyPruningHostedService> logger)
    {
        _apiKeyStore = apiKeyStore ?? throw new ArgumentNullException(nameof(apiKeyStore));
        _otpStore = otpStore ?? throw new ArgumentNullException(nameof(otpStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(DefaultPruneInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await PruneOnceAsync().ConfigureAwait(false);
        }
    }

    internal async Task<(int PrunedKeys, int PrunedOtps)> PruneOnceAsync()
    {
        try
        {
            var prunedOtps = _otpStore.PruneExpired();
            var prunedKeys = File.Exists(_apiKeyStore.UserKeysFilePath)
                ? await _apiKeyStore.PruneExpiredUserKeysAsync().ConfigureAwait(false)
                : 0;

            if (prunedKeys > 0 || prunedOtps > 0)
            {
                _logger.LogInformation(
                    "Pruned {PrunedKeys} expired API key(s) and {PrunedOtps} expired pairing OTP(s).",
                    prunedKeys,
                    prunedOtps);
            }

            return (prunedKeys, prunedOtps);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Periodic API key / OTP pruning encountered an error.");
            return (0, 0);
        }
    }
}
