using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline/read-only <see cref="IGitWorkspaceManager"/> for showcase mode.
/// Bypasses startup Git preflight checks, returns empty offline diffs without requiring local repositories,
/// and blocks all Git mutations with <see cref="ShowcaseReadOnlyOperationException"/>.
/// </summary>
public sealed class ShowcaseGitWorkspaceManager : IGitWorkspaceManager
{
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ILogger<ShowcaseGitWorkspaceManager> _logger;

    public ShowcaseGitWorkspaceManager(
        IWorkspacePathResolver pathResolver,
        ILogger<ShowcaseGitWorkspaceManager> logger)
    {
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task ValidateGitVersionAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Bypassed Git CLI version preflight check in showcase mode.");
        return Task.CompletedTask;
    }

    public Task EnsureRepositoryValidAsync(string repoPath, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public string GetWorktreePath(Workspace workspace, int taskId)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _pathResolver.GetAgentWorktreePath(workspace.Id, taskId);
    }

    public Task<string> ResolveEffectiveBaseBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.IsNullOrWhiteSpace(baseBranch) ? (workspace?.DefaultBaseBranch ?? "main") : baseBranch);

    public Task<string> GenerateDiffAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Returning empty offline diff for Task #{TaskId} in showcase mode.", taskId);
        return Task.FromResult(string.Empty);
    }

    public Task<string> GenerateLiveDiffAsync(Workspace workspace, int taskId, string baseBranch = "main", CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Returning empty offline live diff for Task #{TaskId} in showcase mode.", taskId);
        return Task.FromResult(string.Empty);
    }

    public Task<string> GenerateDiffStatAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Empty);

    public Task<string> GenerateLiveDiffStatAsync(Workspace workspace, int taskId, string baseBranch = "main", CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Empty);

    public Task<string> GetCommitDiffAsync(Workspace workspace, string commitSha, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Returning empty offline commit diff for SHA '{CommitSha}' in showcase mode.", commitSha);
        return Task.FromResult(string.Empty);
    }

    public Task<string> GetBranchShaAsync(Workspace workspace, string branchName, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Empty);

    public Task<MergeabilityCheckResult> CheckMergeableAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        Task.FromResult(new MergeabilityCheckResult(IsMergeable: false, ConflictedFiles: Array.Empty<string>(), BaseBranchSha: string.Empty, FeatureBranchSha: string.Empty));

    public Task CheckoutTaskBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(CheckoutTaskBranchAsync), taskId);

    public Task<string> CreateWipCheckpointAsync(Workspace workspace, int taskId, string stageName, string summary, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(CreateWipCheckpointAsync), taskId);

    public Task<string> SquashAndMergeAsync(Workspace workspace, int taskId, string baseBranch, string commitMessage, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(SquashAndMergeAsync), taskId);

    public Task<string> SquashAndMergeAsync(Workspace workspace, int taskId, string baseBranch, string commitMessage, bool allowCreateBaseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(SquashAndMergeAsync), taskId);

    public Task<string> EnsureWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(EnsureWorktreeAsync), taskId);

    public Task<string> CheckoutVerificationWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(CheckoutVerificationWorktreeAsync), taskId);

    public Task<string> CheckoutWorkspaceVerificationWorktreeAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(CheckoutWorkspaceVerificationWorktreeAsync), null);

    public Task RemoveWorkspaceVerificationWorktreeAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(RemoveWorkspaceVerificationWorktreeAsync), null);

    public string GetWorkspaceVerificationWorktreePath(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var root = _pathResolver.GetAgentWorkspaceRootPath(workspace.Id, workspace.WslDistribution);
        return root.Contains('\\')
            ? Path.Combine(root, SandboxScopeDescriptor.VerifyWorktreeDirectoryName)
            : $"{root}/{SandboxScopeDescriptor.VerifyWorktreeDirectoryName}";
    }

    public Task<string?> GetWorkspaceVerificationWorktreeHeadShaAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetBaseBranchHeadShaAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task EnsureWorktreeRelativePathsAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(EnsureWorktreeRelativePathsAsync), taskId);

    public Task RemoveWorktreeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(RemoveWorktreeAsync), taskId);

    public Task RevertOrCleanAsync(Workspace workspace, int? taskId, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(RevertOrCleanAsync), taskId);

    public Task<MergeSyncResult> SyncFromBaseBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(SyncFromBaseBranchAsync), taskId);

    public Task AbortMergeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(AbortMergeAsync), taskId);

    public Task ResetCanonicalBranchAsync(Workspace workspace, string baseBranch, string targetSha, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(ResetCanonicalBranchAsync), null);

    public Task ResetTaskBranchToBaseAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(ResetTaskBranchToBaseAsync), taskId);

    public Task DeleteTaskBranchAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) =>
        throw GuardMutation(nameof(DeleteTaskBranchAsync), taskId);

    private ShowcaseReadOnlyOperationException GuardMutation(string operation, int? taskId)
    {
        _logger.LogWarning("Blocked Git mutation '{Operation}' (TaskId: {TaskId}) in showcase mode.", operation, taskId);
        return new ShowcaseReadOnlyOperationException($"Git operation '{operation}' is disabled in showcase mode.");
    }
}
