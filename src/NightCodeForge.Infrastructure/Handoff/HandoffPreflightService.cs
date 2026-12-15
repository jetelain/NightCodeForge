using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Verifies Effective Paused State across operations pause status, worker execution, Hangfire inference jobs,
/// Ideation streaming turns, and clean ephemeral <c>task-{id}</c> worktrees prior to handoff export.
/// </summary>
public sealed class HandoffPreflightService : IHandoffPreflightService
{
    private readonly IOperationsPauseProbe _pauseProbe;
    private readonly IWorkerStateService _workerStateService;
    private readonly IHangfireInferenceActivityProbe _hangfireProbe;
    private readonly IIdeationActivityProbe _ideationProbe;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IGitCliRunner _gitCliRunner;
    private readonly ILogger<HandoffPreflightService> _logger;

    public HandoffPreflightService(
        IOperationsPauseProbe pauseProbe,
        IWorkerStateService workerStateService,
        IHangfireInferenceActivityProbe hangfireProbe,
        IIdeationActivityProbe ideationProbe,
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IWorkspacePathResolver pathResolver,
        IGitCliRunner gitCliRunner,
        ILogger<HandoffPreflightService> logger)
    {
        _pauseProbe = pauseProbe ?? throw new ArgumentNullException(nameof(pauseProbe));
        _workerStateService = workerStateService ?? throw new ArgumentNullException(nameof(workerStateService));
        _hangfireProbe = hangfireProbe ?? throw new ArgumentNullException(nameof(hangfireProbe));
        _ideationProbe = ideationProbe ?? throw new ArgumentNullException(nameof(ideationProbe));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<HandoffPreflightReport> VerifyExportReadinessAsync(CancellationToken cancellationToken = default)
    {
        var blockers = new List<HandoffBlocker>();

        var isPaused = await _pauseProbe.IsPausedAsync(cancellationToken).ConfigureAwait(false);
        if (!isPaused)
        {
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.OperationsNotPaused,
                "OperationsControl",
                "Global operations are not paused. Pause operations and wait for active turns to drain before exporting a handoff bundle."));
        }

        var activeTaskIds = CollectActiveWorkerTaskIds();
        if (activeTaskIds.Count > 0)
        {
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.ActiveWorkerTasks,
                "WorkerState",
                $"Active task execution(s) still running: {string.Join(", ", activeTaskIds.Select(id => $"#{id}"))}.",
                activeTaskIds.Select(id => id.ToString()).ToList()));
        }
        else if (_workerStateService.IsRunning)
        {
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.ActiveWorkerTasks,
                "WorkerState",
                "A background task worker is currently running."));
        }

        var processingInferenceJobs = await _hangfireProbe.GetProcessingInferenceJobIdsAsync(cancellationToken).ConfigureAwait(false);
        if (processingInferenceJobs.Count > 0)
        {
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.HangfireInferenceJobProcessing,
                "HangfireInference",
                $"Hangfire inference job(s) still processing: {string.Join(", ", processingInferenceJobs)}.",
                processingInferenceJobs));
        }

        var hasActiveIdeation = _ideationProbe.HasActiveTurn;
        if (hasActiveIdeation)
        {
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.ActiveIdeationTurn,
                "IdeationCoordinator",
                "An interactive Ideation conversation turn is currently active. Wait for it to finish or cancel it before exporting."));
        }

        var dirtyWorktrees = await FindDirtyNonClosedTaskWorktreesAsync(cancellationToken).ConfigureAwait(false);
        if (dirtyWorktrees.Count > 0)
        {
            var details = dirtyWorktrees
                .Select(d => $"Task #{d.TaskId} ({d.WorktreePath}): {d.Summary}")
                .ToList();
            blockers.Add(new HandoffBlocker(
                HandoffBlockerCode.DirtyTaskWorktree,
                "TaskWorktrees",
                $"Uncommitted or unreferenced changes detected in non-closed ephemeral worktree(s): {string.Join(", ", dirtyWorktrees.Select(d => $"#{d.TaskId}"))} ({string.Join(", ", dirtyWorktrees.Select(d => d.WorktreePath))}).",
                details));
        }

        var report = new HandoffPreflightReport(
            IsReady: blockers.Count == 0,
            IsPaused: isPaused,
            ActiveWorkerTaskIds: activeTaskIds,
            ProcessingInferenceJobIds: processingInferenceJobs,
            HasActiveIdeationTurn: hasActiveIdeation,
            DirtyTaskWorktrees: dirtyWorktrees,
            Blockers: blockers);

        if (!report.IsReady)
        {
            _logger.LogWarning("Handoff pre-flight check blocked export with {BlockerCount} blocker(s).", blockers.Count);
        }

        return report;
    }

    private IReadOnlyList<int> CollectActiveWorkerTaskIds()
    {
        var ids = new List<int>();
        if (_workerStateService.ActiveTaskIds is { Count: > 0 } multiIds)
        {
            foreach (var id in multiIds)
            {
                if (id > 0 && !ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
        }

        if (_workerStateService.ActiveTaskId is > 0 && !ids.Contains(_workerStateService.ActiveTaskId.Value))
        {
            ids.Add(_workerStateService.ActiveTaskId.Value);
        }

        return ids;
    }

    private async Task<IReadOnlyList<DirtyWorktreeInfo>> FindDirtyNonClosedTaskWorktreesAsync(CancellationToken cancellationToken)
    {
        var dirty = new List<DirtyWorktreeInfo>();
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);

        foreach (var workspace in workspaces)
        {
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken).ConfigureAwait(false);
            foreach (var task in tasks)
            {
                if (task.Status is TaskOverallStatus.Closed or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected)
                {
                    continue;
                }

                var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? null
                    : workspace.WslDistribution.Trim();
                var worktreeAgentPath = wslDistro != null
                    ? _pathResolver.GetAgentWorktreePath(workspace.Id, task.Id, wslDistro)
                    : _pathResolver.GetAgentWorktreePath(workspace.Id, task.Id);
                string hostWorktreePath;
                try
                {
                    hostWorktreePath = _pathResolver.ToHostPath(worktreeAgentPath, workspace.WslDistribution);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Skipping worktree cleanliness check for task #{TaskId}: could not resolve host path for '{Path}'.", task.Id, worktreeAgentPath);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(hostWorktreePath) || !Directory.Exists(hostWorktreePath))
                {
                    continue;
                }

                var summary = await InspectWorktreeDirtinessAsync(hostWorktreePath, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    dirty.Add(new DirtyWorktreeInfo(
                        workspace.Id,
                        workspace.Uid,
                        task.Id,
                        worktreeAgentPath,
                        summary));
                }
            }
        }

        return dirty;
    }

    private async Task<string?> InspectWorktreeDirtinessAsync(string hostWorktreePath, CancellationToken cancellationToken)
    {
        GitCommandResult statusResult;
        try
        {
            statusResult = await _gitCliRunner.ExecuteAsync(
                hostWorktreePath,
                ["status", "--porcelain"],
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (GitCommandException ex)
        {
            _logger.LogWarning(ex, "Could not inspect git status for worktree '{WorktreePath}'.", hostWorktreePath);
            return "Unable to verify worktree cleanliness (corrupted or non-Git worktree directory)";
        }

        var statusLines = statusResult.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (statusLines.Length > 0)
        {
            return $"{statusLines.Length} uncommitted change(s)";
        }

        // Also guard detached HEAD commits that are not reachable from any branch/tag ref.
        try
        {
            await _gitCliRunner.ExecuteAsync(
                hostWorktreePath,
                ["symbolic-ref", "-q", "HEAD"],
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (GitCommandException)
        {
            var refsContainingHead = await _gitCliRunner.ExecuteAsync(
                hostWorktreePath,
                ["for-each-ref", "--contains", "HEAD", "refs/heads", "refs/tags"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(refsContainingHead.StandardOutput))
            {
                return "Detached HEAD commit is not reachable from any branch or tag ref";
            }
        }

        return null;
    }
}
