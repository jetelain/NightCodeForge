using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Guarded <see cref="ITaskOrchestrator"/> for showcase mode blocking task execution,
/// human answer submission, merges, restarts, and background scheduling.
/// </summary>
public sealed class ShowcaseTaskOrchestrator : ITaskOrchestrator
{
    private readonly ILogger<ShowcaseTaskOrchestrator> _logger;

    public ShowcaseTaskOrchestrator(ILogger<ShowcaseTaskOrchestrator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task ProcessTaskAsync(int taskId, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(ProcessTaskAsync), taskId);

    public Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(SubmitHumanAnswerAsync), questionId);

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(SubmitAnswersAsync), taskId);

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(SubmitAnswersAsync), taskId);

    public Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RequestChangesAsync), taskId);

    public Task RequestChangesAsync(int taskId, string revisionNotes, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RequestChangesAsync), taskId);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch = null, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PromoteSuggestedTaskAsync), taskId);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PromoteSuggestedTaskAsync), taskId);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PromoteSuggestedTaskAsync), taskId);

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PromoteSuggestedBatchAsync), taskIds.FirstOrDefault());

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(PromoteSuggestedBatchAsync), taskIds.FirstOrDefault());

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(CompleteTaskAndCascadeAsync), taskId);

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(CompleteTaskAndCascadeAsync), taskId);

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(CloseExternallyMergedTaskAsync), taskId);

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(CloseExternallyMergedTaskAsync), taskId);

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment = null, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(ApproveAndCloseEpicAsync), epicTaskId);

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(ApproveAndCloseEpicAsync), epicTaskId);

    public Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RejectTaskAsync), taskId);

    public Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RejectTaskAsync), taskId);

    public Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(CancelTaskAsync), taskId);

    public Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(ReturnToSuggestedAsync), taskId);

    public Task<bool> RestartCurrentStageAsync(int taskId, StageRestartOptions options, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RestartCurrentStageAsync), taskId);

    public Task<bool> RestartTaskPipelineAsync(int taskId, TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RestartTaskPipelineAsync), taskId);

    public Task<bool> RestartTaskPipelineAsync(int taskId, TaskRestartGitMode gitMode, string changedBy, string? recoveryHint, CancellationToken cancellationToken = default) =>
        throw GuardOperation(nameof(RestartTaskPipelineAsync), taskId);

    public Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed SyncMergedPullRequestsAsync for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
        return Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
    }

    public Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed TryScheduleOpenTaskIfReadyAsync for Task #{TaskId} in showcase mode.", taskId);
        return Task.FromResult(false);
    }

    private ShowcaseReadOnlyOperationException GuardOperation(string operation, int targetId)
    {
        _logger.LogWarning("Blocked orchestrator mutation '{Operation}' (TargetId: {TargetId}) in showcase mode.", operation, targetId);
        return new ShowcaseReadOnlyOperationException($"Orchestrator operation '{operation}' is disabled in showcase mode.");
    }
}
