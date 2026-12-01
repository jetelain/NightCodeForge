using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Showcase <see cref="IGitHubPullRequestDeliveryService"/> that avoids OS keyring / GitHub API probes
/// and blocks Pull Request delivery mutations.
/// </summary>
public sealed class ShowcaseGitHubPullRequestDeliveryService : IGitHubPullRequestDeliveryService
{
    private readonly ILogger<ShowcaseGitHubPullRequestDeliveryService> _logger;

    public ShowcaseGitHubPullRequestDeliveryService(ILogger<ShowcaseGitHubPullRequestDeliveryService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<bool> IsPullRequestDeliveryAvailableAsync(Workspace? workspace, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task FetchAndFastForwardBaseBranchFromRemoteAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(FetchAndFastForwardBaseBranchFromRemoteAsync));

    public Task StripTaskMarkdownDeliverablesFromBranchAsync(string workingDirectory, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(StripTaskMarkdownDeliverablesFromBranchAsync));

    public Task<string> PushTaskBranchWithLeaseAsync(
        string repoDirectory,
        string remoteUrl,
        string localBranch,
        string remoteBranchName,
        string? accessToken = null,
        CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PushTaskBranchWithLeaseAsync));

    public Task<GitHubPullRequest> DeliverPullRequestAsync(ForgeTask task, Workspace workspace, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(DeliverPullRequestAsync));

    public Task<GitHubPullRequest> VerifyAndSyncExternallyMergedPullRequestAsync(ForgeTask task, Workspace workspace, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(VerifyAndSyncExternallyMergedPullRequestAsync));

    private ShowcaseReadOnlyOperationException GuardOperation(string operation)
    {
        _logger.LogWarning("Blocked GitHub Pull Request operation '{Operation}' in showcase mode.", operation);
        return new ShowcaseReadOnlyOperationException($"GitHub Pull Request operation '{operation}' is disabled in showcase mode.");
    }
}
