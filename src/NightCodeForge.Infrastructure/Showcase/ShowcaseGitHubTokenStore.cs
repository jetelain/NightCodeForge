using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="IGitHubTokenStore"/> for showcase mode that never touches the OS keyring
/// and blocks OAuth token persistence.
/// </summary>
public sealed class ShowcaseGitHubTokenStore : IGitHubTokenStore
{
    private readonly ILogger<ShowcaseGitHubTokenStore> _logger;

    public ShowcaseGitHubTokenStore(ILogger<ShowcaseGitHubTokenStore> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

#pragma warning disable CS0067 // Event required by IGitHubTokenStore; showcase secrets are immutable.
    public event EventHandler? SecretChanged;
#pragma warning restore CS0067

    public Task<GitHubOAuthTokenPayload?> GetTokenAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<GitHubOAuthTokenPayload?>(null);

    public Task SaveTokenAsync(GitHubOAuthTokenPayload payload, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked SaveTokenAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving GitHub OAuth tokens is disabled in showcase mode.");
    }

    public Task ClearTokenAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked ClearTokenAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Clearing GitHub OAuth tokens is disabled in showcase mode.");
    }

    public Task<bool> HasTokenAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public IReadOnlyCollection<string> GetKnownActiveSecrets() => Array.Empty<string>();
}
