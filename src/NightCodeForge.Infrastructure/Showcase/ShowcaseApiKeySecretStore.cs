using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="IApiKeySecretStore"/> for showcase mode that never accesses the host OS keyring
/// and blocks credential writes or deletions.
/// </summary>
public sealed class ShowcaseApiKeySecretStore : IApiKeySecretStore
{
    private readonly ILogger<ShowcaseApiKeySecretStore> _logger;

    public ShowcaseApiKeySecretStore(ILogger<ShowcaseApiKeySecretStore> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

#pragma warning disable CS0067 // Event required by IApiKeySecretStore; showcase secrets are immutable.
    public event EventHandler<ApiKeySecretChangedEventArgs>? SecretChanged;
#pragma warning restore CS0067

    public bool IsKeyringAvailable() => false;

    public string? GetOpenAiApiKey(string? endpoint) => null;

    public string? ResolveEffectiveOpenAiApiKey(string? endpoint) => null;

    public bool HasOpenAiApiKey(string? endpoint) => false;

    public void SetOpenAiApiKey(string endpoint, string apiKey)
    {
        _logger.LogWarning("Blocked SetOpenAiApiKey for '{Endpoint}' in showcase mode.", endpoint);
        throw new ShowcaseReadOnlyOperationException("Saving API keys to the OS keyring is disabled in showcase mode.");
    }

    public void DeleteOpenAiApiKey(string endpoint)
    {
        _logger.LogWarning("Blocked DeleteOpenAiApiKey for '{Endpoint}' in showcase mode.", endpoint);
        throw new ShowcaseReadOnlyOperationException("Deleting API keys from the OS keyring is disabled in showcase mode.");
    }

    public string? GetOllamaWebSearchApiKey() => null;

    public string? ResolveEffectiveOllamaWebSearchApiKey() => null;

    public bool HasOllamaWebSearchApiKey() => false;

    public void SetOllamaWebSearchApiKey(string apiKey)
    {
        _logger.LogWarning("Blocked SetOllamaWebSearchApiKey in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving API keys to the OS keyring is disabled in showcase mode.");
    }

    public void DeleteOllamaWebSearchApiKey()
    {
        _logger.LogWarning("Blocked DeleteOllamaWebSearchApiKey in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Deleting API keys from the OS keyring is disabled in showcase mode.");
    }

    public IReadOnlyCollection<string> GetKnownActiveSecrets() => Array.Empty<string>();
}
