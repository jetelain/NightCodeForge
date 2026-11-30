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
    private const int KeyByteLength = 32;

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
        _ephemeralDefaultKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(KeyByteLength)).ToLowerInvariant();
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

    public IReadOnlyList<ApiKeyInfo> GetUserKeys() => Array.Empty<ApiKeyInfo>();

    public Task<bool> DeleteUserKeyAsync(string name)
    {
        _logger.LogWarning("Blocked user API key deletion '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Deleting user API keys is disabled in showcase mode.");
    }

    public bool ValidateKey(string? presentedKey)
    {
        if (string.IsNullOrWhiteSpace(presentedKey))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_ephemeralDefaultKey);
        var presentedBytes = Encoding.UTF8.GetBytes(presentedKey);
        return expectedBytes.Length == presentedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
    }
}
