using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Shared Core service for loading task diffs across pipeline snapshots, squash commits,
/// branch-head fallbacks, and live worktrees with both lenient (UI review) and strict (API) error modes.
/// </summary>
public interface ITaskDiffReader
{
    Task<TaskDiffResult> LoadTaskDiffAsync(
        ForgeTask task,
        string baseBranch,
        bool strict,
        CancellationToken cancellationToken = default);

    Task<TaskDiffResult> GetTaskDiffByIdAsync(
        int taskId,
        bool strict,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="ITaskDiffReader"/> promoted from <c>TaskReviewService</c>.
/// </summary>
public sealed class TaskDiffReader : ITaskDiffReader
{
    public const string DefaultBaseBranch = "main";

    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly ILogger<TaskDiffReader> _logger;

    public TaskDiffReader(
        ITaskRepository taskRepository,
        IWorkspaceRepository workspaceRepository,
        IGitWorkspaceManager gitWorkspaceManager,
        ILogger<TaskDiffReader> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TaskDiffResult> GetTaskDiffByIdAsync(
        int taskId,
        bool strict,
        CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        var baseBranch = string.IsNullOrWhiteSpace(task.BaseBranch) ? DefaultBaseBranch : task.BaseBranch;
        return await LoadTaskDiffAsync(task, baseBranch, strict, cancellationToken);
    }

    public async Task<TaskDiffResult> LoadTaskDiffAsync(
        ForgeTask task,
        string baseBranch,
        bool strict,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        var effectiveBaseBranch = string.IsNullOrWhiteSpace(baseBranch) ? DefaultBaseBranch : baseBranch;

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        if (bag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var customFiles) &&
            customFiles != null &&
            customFiles.Count > 0)
        {
            return new TaskDiffResult(customFiles, DiffProvenance.PipelineSnapshot, effectiveBaseBranch);
        }

        var workspace = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken);
        if (workspace == null ||
            (string.IsNullOrWhiteSpace(workspace.RepositoryPath) && string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)))
        {
            if (strict)
            {
                var reason = workspace == null
                    ? $"Workspace #{task.WorkspaceId} for task #{task.Id} was not found."
                    : $"Workspace #{task.WorkspaceId} for task #{task.Id} has no configured repository or mirror path.";
                throw new TaskDiffUnavailableException(task.Id, DiffProvenance.BranchHeadFallback, reason);
            }

            return new TaskDiffResult(Array.Empty<FileDiffSummary>(), DiffProvenance.BranchHeadFallback, effectiveBaseBranch);
        }

        // Case B: Closed task with a recorded SquashCommitSha
        if (task.Status == TaskOverallStatus.Closed && !string.IsNullOrWhiteSpace(task.SquashCommitSha))
        {
            try
            {
                var rawDiff = await _gitWorkspaceManager.GetCommitDiffAsync(workspace, task.SquashCommitSha, cancellationToken);
                return new TaskDiffResult(UnifiedDiffParser.Parse(rawDiff), DiffProvenance.SquashCommit, effectiveBaseBranch, task.SquashCommitSha);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to retrieve squashed commit diff for closed task #{TaskId}", task.Id);
                if (strict)
                {
                    throw new TaskDiffUnavailableException(
                        task.Id,
                        DiffProvenance.SquashCommit,
                        $"Failed to retrieve squash commit '{task.SquashCommitSha}' diff for task #{task.Id}: {ex.Message}",
                        ex);
                }

                return new TaskDiffResult(Array.Empty<FileDiffSummary>(), DiffProvenance.SquashCommit, effectiveBaseBranch, task.SquashCommitSha);
            }
        }

        // Case B.2: Terminal task without a SquashCommitSha -> branch diff fallback
        if ((task.Status is TaskOverallStatus.Closed or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected) &&
            string.IsNullOrWhiteSpace(task.SquashCommitSha))
        {
            try
            {
                var rawDiff = await _gitWorkspaceManager.GenerateDiffAsync(workspace, task.Id, effectiveBaseBranch, cancellationToken);
                return new TaskDiffResult(UnifiedDiffParser.Parse(rawDiff), DiffProvenance.BranchHeadFallback, effectiveBaseBranch);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to retrieve branch diff for closed/cancelled/rejected task #{TaskId} without squash commit", task.Id);
                if (strict)
                {
                    throw new TaskDiffUnavailableException(
                        task.Id,
                        DiffProvenance.BranchHeadFallback,
                        $"Failed to retrieve branch diff against '{effectiveBaseBranch}' for task #{task.Id}: {ex.Message}",
                        ex);
                }

                return new TaskDiffResult(Array.Empty<FileDiffSummary>(), DiffProvenance.BranchHeadFallback, effectiveBaseBranch);
            }
        }

        // Case C: Active task worktree
        try
        {
            var rawDiff = await _gitWorkspaceManager.GenerateLiveDiffAsync(workspace, task.Id, effectiveBaseBranch, cancellationToken);
            return new TaskDiffResult(UnifiedDiffParser.Parse(rawDiff), DiffProvenance.LiveWorktree, effectiveBaseBranch);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is WorktreeNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogWarning(ex, "Live worktree missing for task #{TaskId}. Falling back to branch diff against '{BaseBranch}'.", task.Id, effectiveBaseBranch);
            try
            {
                var rawDiff = await _gitWorkspaceManager.GenerateDiffAsync(workspace, task.Id, effectiveBaseBranch, cancellationToken);
                return new TaskDiffResult(UnifiedDiffParser.Parse(rawDiff), DiffProvenance.BranchHeadFallback, effectiveBaseBranch);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception branchEx)
            {
                _logger.LogWarning(branchEx, "Fallback branch diff also failed for task #{TaskId}", task.Id);
                if (strict)
                {
                    throw new TaskDiffUnavailableException(
                        task.Id,
                        DiffProvenance.BranchHeadFallback,
                        $"Live worktree and fallback branch diff against '{effectiveBaseBranch}' both failed for task #{task.Id}: {branchEx.Message}",
                        branchEx);
                }

                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve live diff for active task #{TaskId}", task.Id);
            if (strict)
            {
                throw new TaskDiffUnavailableException(
                    task.Id,
                    DiffProvenance.LiveWorktree,
                    $"Failed to retrieve live worktree diff against '{effectiveBaseBranch}' for task #{task.Id}: {ex.Message}",
                    ex);
            }

            throw;
        }
    }
}
