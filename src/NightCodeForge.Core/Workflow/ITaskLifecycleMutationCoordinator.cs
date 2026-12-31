using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Options controlling stage-level restart orchestration and optional environment remediation.
/// </summary>
public sealed record StageRestartOptions(
    string ChangedBy,
    string? Reason = null,
    string? RecoveryHint = null,
    bool PurgeGitLocks = false,
    bool RecreateContainer = false,
    bool ReleaseSessionAffinity = true,
    bool ResetRetryCounters = true);

/// <summary>
/// Outcome returned when a task is cleanly suspended and returned to <see cref="TaskOverallStatus.Suggested"/>.
/// </summary>
public sealed record ReturnToSuggestedResult(
    int TaskId,
    TaskOverallStatus Status,
    bool HadExecutionRun,
    bool DiscardedWork,
    int? ClearedPullRequestNumber,
    int SkippedQuestionCount,
    IReadOnlyList<int> DependentTaskIds);

/// <summary>
/// Collaborator encapsulating human interaction state transitions (answer submission, change requests,
/// suggested task promotion, rejection, cancellation, return to suggested, stage/pipeline restart) and task cancellation registration.
/// </summary>
public interface ITaskLifecycleMutationCoordinator
{
    CancellationTokenSource RegisterExecutionCancellation(int taskId, CancellationToken externalToken = default);
    void UnregisterExecutionCancellation(int taskId, CancellationTokenSource cts);
    bool CancelExecution(int taskId);
    bool IsCancelRequested(int taskId);
    bool IsPauseRequested(int taskId);
    bool IsHostShuttingDown { get; }
    bool CanRestoreCheckpointMemory(IEnumerable<Conversation>? conversations, StageCheckpoint? checkpoint, string? stageId);

    Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default);
    Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default);
    Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, string changedBy, CancellationToken cancellationToken = default);
    Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default);
    Task RequestChangesAsync(int taskId, string revisionNotes, string changedBy, CancellationToken cancellationToken = default);
    Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch = null,
        CancellationToken cancellationToken = default);
    Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default);
    Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default);
    Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default);
    Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default);
    Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default);
    Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default);
    Task<bool> RestartCurrentStageAsync(
        int taskId,
        StageRestartOptions options,
        CancellationToken cancellationToken = default);
    Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default);
    Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode,
        string changedBy,
        string? recoveryHint,
        CancellationToken cancellationToken = default);
    Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default);
    Task<bool> TryReevaluateParentEpicAsync(int parentEpicTaskId, CancellationToken cancellationToken = default);
    Task<int> ResolveWorkflowIdByCodeAsync(string workflowCode, int? workspaceId, CancellationToken cancellationToken = default);
}

