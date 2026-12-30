using NightCodeForge.Core.Security;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Tailscale;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Services;

public sealed record MobilePairingQrResult(
    bool Success,
    string? OtpId,
    string? OtpToken,
    string? PairingUrl,
    string? QrSvg,
    DateTimeOffset? ExpiresAt,
    string? ErrorMessage);

public sealed record AccessKeyCreationResult(
    bool Success,
    string? KeyName,
    string? RawKeyOnce,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string> Scopes,
    string? ErrorMessage);

public interface IAccessManagementUiService
{
    IReadOnlyList<ApiKeyInfo> GetActiveUserKeys();
    IReadOnlyList<OneTimePasswordInfo> GetPendingPairingTokens();
    Task<bool> RevokeUserKeyAsync(string keyName);
    Task<int> PruneExpiredKeysAsync();
    bool RevokePairingToken(string otpId);
    Task<AccessKeyCreationResult> CreateScopedApiKeyAsync(
        string name,
        IReadOnlyCollection<string> scopes,
        int? validForDays);
    MobilePairingQrResult IssueTailscaleMobilePairingQr(string magicDnsUrl);
    bool IsOwnerPassphraseConfigured();
    string GetOwnerPassphraseBackendDescription();
    Task SetOwnerPassphraseAsync(string passphrase, CancellationToken cancellationToken);
    Task ClearOwnerPassphraseAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Backing UI service isolating API key management, pending OTP pairing tokens, Tailscale mobile
/// QR issuance, and optional owner passphrase administration from Razor components.
/// </summary>
public sealed class AccessManagementUiService : IAccessManagementUiService
{
    public const string TailscaleMobileKeyPrefix = "tailscale-mobile";
    public static readonly TimeSpan TailscaleOtpLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan TailscaleSessionKeyLifetime = TimeSpan.FromDays(30);
    public const int DefaultScopedKeyDays = 30;
    public const int MaxScopedKeyDays = 365;

    private readonly IApiKeyStore _apiKeyStore;
    private readonly IOneTimePasswordStore _otpStore;
    private readonly IOwnerPassphraseService _passphraseService;
    private readonly ILogger<AccessManagementUiService> _logger;

    public AccessManagementUiService(
        IApiKeyStore apiKeyStore,
        IOneTimePasswordStore otpStore,
        IOwnerPassphraseService passphraseService,
        ILogger<AccessManagementUiService> logger)
    {
        _apiKeyStore = apiKeyStore ?? throw new ArgumentNullException(nameof(apiKeyStore));
        _otpStore = otpStore ?? throw new ArgumentNullException(nameof(otpStore));
        _passphraseService = passphraseService ?? throw new ArgumentNullException(nameof(passphraseService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<ApiKeyInfo> GetActiveUserKeys() =>
        _apiKeyStore.GetUserKeys()
            .OrderByDescending(k => k.CreatedAt)
            .ToList();

    public IReadOnlyList<OneTimePasswordInfo> GetPendingPairingTokens() =>
        _otpStore.GetPending()
            .OrderBy(o => o.ExpiresAt)
            .ToList();

    public Task<bool> RevokeUserKeyAsync(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return Task.FromResult(false);
        }

        return _apiKeyStore.DeleteUserKeyAsync(keyName.Trim());
    }

    public Task<int> PruneExpiredKeysAsync() => _apiKeyStore.PruneExpiredUserKeysAsync();

    public bool RevokePairingToken(string otpId) =>
        !string.IsNullOrWhiteSpace(otpId) && _otpStore.Revoke(otpId.Trim());

    public async Task<AccessKeyCreationResult> CreateScopedApiKeyAsync(
        string name,
        IReadOnlyCollection<string> scopes,
        int? validForDays)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new AccessKeyCreationResult(false, null, null, null, [], "Key name is required.");
        }

        if (scopes is null || scopes.Count == 0)
        {
            return new AccessKeyCreationResult(false, null, null, null, [], "Select at least one scope.");
        }

        var normalizedScopes = scopes
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var scope in normalizedScopes)
        {
            if (!ControlPlaneScopes.AssignableApiScopes.Contains(scope, StringComparer.Ordinal))
            {
                return new AccessKeyCreationResult(false, null, null, null, [], $"Scope '{scope}' is not permitted.");
            }
        }

        TimeSpan? validFor = null;
        if (validForDays.HasValue)
        {
            if (validForDays.Value < 1 || validForDays.Value > MaxScopedKeyDays)
            {
                return new AccessKeyCreationResult(
                    false,
                    null,
                    null,
                    null,
                    [],
                    $"Lifetime must be between 1 and {MaxScopedKeyDays} days (or empty for non-expiring).");
            }

            validFor = TimeSpan.FromDays(validForDays.Value);
        }

        var result = await _apiKeyStore.CreateUserKeyAsync(name.Trim(), new ApiKeyCreateOptions
        {
            Scopes = normalizedScopes,
            ValidFor = validFor
        }).ConfigureAwait(false);

        if (!result.Success || result.Created is null)
        {
            return new AccessKeyCreationResult(
                false,
                null,
                null,
                null,
                [],
                result.Error ?? $"Failed to create API key ({result.Failure}).");
        }

        _logger.LogInformation(
            "Created scoped API key '{KeyName}' with scopes [{Scopes}].",
            result.Created.Name,
            string.Join(", ", result.Created.Scopes));

        return new AccessKeyCreationResult(
            true,
            result.Created.Name,
            result.Created.Key,
            result.Created.ExpiresAt,
            result.Created.Scopes,
            null);
    }

    public MobilePairingQrResult IssueTailscaleMobilePairingQr(string magicDnsUrl)
    {
        if (string.IsNullOrWhiteSpace(magicDnsUrl))
        {
            return new MobilePairingQrResult(false, null, null, null, null, null, "Tailscale MagicDNS URL is not available.");
        }

        var issued = _otpStore.Issue(new OneTimePasswordIssueOptions
        {
            Scopes = [ApiKeyScopes.WebUi],
            OtpValidFor = TailscaleOtpLifetime,
            KeyValidFor = TailscaleSessionKeyLifetime,
            KeyNamePrefix = TailscaleMobileKeyPrefix,
            OtpConstraints = new ApiKeyConstraints(
                AllowedNetworks: ApiKeyNetworkType.Tailscale | ApiKeyNetworkType.Local,
                Protocol: "https"),
            BindKeyToRedeemContext = OneTimePasswordKeyBinding.All
        });

        if (!issued.Success || issued.Issued is null)
        {
            return new MobilePairingQrResult(
                false,
                null,
                null,
                null,
                null,
                null,
                issued.Error ?? $"Could not issue pairing OTP ({issued.Failure}).");
        }

        var baseUrl = magicDnsUrl.Trim().TrimEnd('/');
        var pairingUrl = $"{baseUrl}{AuthEndpoints.OtpExchangePath}?otp={Uri.EscapeDataString(issued.Issued.Token)}";
        var svg = QrCodeSvgGenerator.GenerateSvg(pairingUrl);

        _logger.LogInformation(
            "Issued Tailscale mobile pairing OTP '{OtpId}' expiring at {ExpiresAt:O}.",
            issued.Issued.Id,
            issued.Issued.ExpiresAt);

        return new MobilePairingQrResult(
            true,
            issued.Issued.Id,
            issued.Issued.Token,
            pairingUrl,
            svg,
            issued.Issued.ExpiresAt,
            null);
    }

    public bool IsOwnerPassphraseConfigured() => _passphraseService.IsConfigured();

    public string GetOwnerPassphraseBackendDescription() => _passphraseService.GetStorageBackendDescription();

    public Task SetOwnerPassphraseAsync(string passphrase, CancellationToken cancellationToken) =>
        _passphraseService.SetPassphraseAsync(passphrase, cancellationToken);

    public Task ClearOwnerPassphraseAsync(CancellationToken cancellationToken) =>
        _passphraseService.ClearPassphraseAsync(cancellationToken);

    public static string FormatCountdown(DateTimeOffset expiresAt, DateTimeOffset utcNow)
    {
        var remaining = expiresAt - utcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return "Expired";
        }

        return $"{(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}";
    }

    public static string FormatConstraintsSummary(ApiKeyConstraints? constraints)
    {
        if (constraints is null || !constraints.HasAnyConstraint)
        {
            return "Unrestricted";
        }

        var parts = new List<string>();
        if (constraints.AllowedNetworks.HasValue)
        {
            parts.Add($"Net: {constraints.AllowedNetworks.Value}");
        }

        if (!string.IsNullOrWhiteSpace(constraints.Protocol))
        {
            parts.Add($"Proto: {constraints.Protocol}");
        }

        if (!string.IsNullOrWhiteSpace(constraints.UserAgentFamily))
        {
            parts.Add($"UA: {constraints.UserAgentFamily}");
        }

        return string.Join(" · ", parts);
    }
}
