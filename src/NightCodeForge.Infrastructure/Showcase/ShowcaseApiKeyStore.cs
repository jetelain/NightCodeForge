using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Ephemeral in-memory <see cref="IApiKeyStore"/> for showcase mode.
/// Never reads or writes <c>config/default-key.dat</c> or <c>config/user-keys.dat</c>.
/// </summary>
public sealed class ShowcaseApiKeyStore : IApiKeyStore
{
    private const string DefaultKeyName = "default";

    private readonly string _ephemeralDefaultKey;
    private readonly DateTimeOffset _generatedAt;
    private readonly ILogger<ShowcaseApiKeyStore> _logger;

    public ShowcaseApiKeyStore(
        TimeProvider timeProvider,
        ILogger<ShowcaseApiKeyStore> logger)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _generatedAt = timeProvider.GetUtcNow();
        _ephemeralDefaultKey = ApiKeyCrypto.GenerateKey();
    }

    public string DefaultKeyFilePath => string.Empty;
    public string UserKeysFilePath => string.Empty;

    public string GetDefaultKey() => _ephemeralDefaultKey;

    public DateTimeOffset GetDefaultKeyGeneratedAt() => _generatedAt;

    public Task<string> RotateDefaultKeyAsync()
    {
        _logger.LogWarning("Blocked API key rotation in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("API key rotation is disabled in showcase mode.");
    }

    public Task<bool> RotateDefaultKeyIfStaleAsync(TimeSpan maxAge)
    {
        _logger.LogInformation("Suppressed stale API key rotation check in showcase mode.");
        return Task.FromResult(false);
    }

    public Task<ApiKeyCreateResult> CreateUserKeyAsync(string name, int? validForHours)
    {
        _logger.LogWarning("Blocked user API key creation '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Creating user API keys is disabled in showcase mode.");
    }

    public Task<ApiKeyCreateResult> CreateUserKeyAsync(string name, ApiKeyCreateOptions options)
    {
        _logger.LogWarning("Blocked user API key creation '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Creating user API keys is disabled in showcase mode.");
    }

    public IReadOnlyList<ApiKeyInfo> GetUserKeys() => Array.Empty<ApiKeyInfo>();

    public Task<bool> DeleteUserKeyAsync(string name)
    {
        _logger.LogWarning("Blocked user API key deletion '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Deleting user API keys is disabled in showcase mode.");
    }

    public Task<ApiKeyReplaceResult> ReplaceUserKeyAsync(string name, ApiKeyReplaceOptions? options = null)
    {
        _logger.LogWarning("Blocked user API key replacement '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Replacing user API keys is disabled in showcase mode.");
    }

    public Task<ApiKeyReplaceResult> ReplaceUserKeyByValueAsync(
        string presentedKey,
        ApiKeyReplaceOptions? options = null,
        string? requiredScope = null,
        ApiKeyRequestContext? context = null)
    {
        _logger.LogWarning("Blocked user API key replacement by value in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Replacing user API keys is disabled in showcase mode.");
    }

    public Task<int> PruneExpiredUserKeysAsync()
    {
        _logger.LogInformation("Suppressed expired user API key pruning in showcase mode.");
        return Task.FromResult(0);
    }

    public bool ValidateKey(string? presentedKey) =>
        ValidateKeyDetailed(presentedKey).IsValid;

    public bool ValidateKey(string? presentedKey, string? requiredScope, ApiKeyRequestContext? context = null) =>
        ValidateKeyDetailed(presentedKey, requiredScope, context).IsValid;

    public ApiKeyValidationResult ValidateKeyDetailed(
        string? presentedKey,
        string? requiredScope = null,
        ApiKeyRequestContext? context = null)
    {
        if (requiredScope is not null && ApiKeyScopes.ValidateScope(requiredScope) is not null)
        {
            return ApiKeyValidationResult.Failed(ApiKeyValidationFailure.ScopeMismatch);
        }

        var trimmedKey = presentedKey?.Trim();
        if (!ApiKeyCrypto.IsValidApiKeyFormat(trimmedKey))
        {
            return ApiKeyValidationResult.Failed(ApiKeyValidationFailure.InvalidFormat);
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_ephemeralDefaultKey);
        var presentedBytes = Encoding.UTF8.GetBytes(trimmedKey!);
        var isMatch = expectedBytes.Length == presentedBytes.Length &&
                      CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
        if (!isMatch)
        {
            return ApiKeyValidationResult.Failed(ApiKeyValidationFailure.NotFound);
        }

        var defaultKeyInfo = new ApiKeyInfo(
            DefaultKeyName,
            _generatedAt,
            ExpiresAt: null,
            ApiKeyScopes.DefaultApiScopes,
            ApiKeyConstraints.None);

        if (requiredScope is not null && !defaultKeyInfo.HasScope(requiredScope))
        {
            return ApiKeyValidationResult.Failed(
                ApiKeyValidationFailure.ScopeMismatch,
                isDefaultKey: true,
                keyInfo: defaultKeyInfo);
        }

        return new ApiKeyValidationResult(
            IsValid: true,
            ApiKeyValidationFailure.None,
            IsDefaultKey: true,
            KeyInfo: defaultKeyInfo);
    }
}
