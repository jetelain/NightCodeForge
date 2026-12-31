using Hangfire;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Central orchestrator coordinating task DAG readiness, workspace locking, stage execution,
/// human-in-the-loop interruption/resumption, and merge cascade unblocking.
/// </summary>
public interface ITaskOrchestrator
{
    /// <summary>
    /// Executes the current workflow stage for the specified task with workspace locking and git checkout.
    /// LLM inference jobs are configured with zero automatic retries to prevent runaway edits.
    /// </summary>
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    Task ProcessTaskAsync(int taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes a task blocked on human clarification, persisting the answer and enqueuing to llm-urgent.
    /// </summary>
    Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits a batch of answers for pending questions on a task.
    /// When all questions in the interruption batch are answered, resumes the task exactly once on llm-urgent.
    /// </summary>
    Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default);

    Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-routes a task in review back to the implementation stage with reviewer notes and enqueues to llm-urgent.
    /// </summary>
    Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default);

    Task RequestChangesAsync(int taskId, string revisionNotes, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Promotes a suggested task to Open (with priority, merge mode, and optional base branch, enqueuing if dependencies closed) or Rejected.
    /// </summary>
    Task PromoteSuggestedTaskAsync(int taskId, Domain.TaskOverallStatus targetStatus, int priority, Domain.MergeMode mergeMode, string? baseBranch = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Promotes a suggested task to Open (with priority, merge mode, optional base branch, and optional difficulty override) or Rejected.
    /// </summary>
    Task PromoteSuggestedTaskAsync(int taskId, Domain.TaskOverallStatus targetStatus, int priority, Domain.MergeMode mergeMode, string? baseBranch, Domain.TaskDifficulty? difficulty, CancellationToken cancellationToken = default);

    Task PromoteSuggestedTaskAsync(int taskId, Domain.TaskOverallStatus targetStatus, int priority, Domain.MergeMode mergeMode, string? baseBranch, Domain.TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically validates and promotes a batch of Suggested tasks to Open (committing all DB status transitions with rollback on failure before enqueuing any Hangfire jobs).
    /// </summary>
    Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, Domain.MergeMode mergeMode, string? baseBranch, Domain.TaskDifficulty? difficulty, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, Domain.MergeMode mergeMode, string? baseBranch, Domain.TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a task by squash-merging its branch into base branch and cascades unblocking to dependent DAG tasks.
    /// Returns the typed CompleteTaskResult indicating whether squash succeeded or conflict resolution was dispatched.
    /// </summary>
    Task<Domain.CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, CancellationToken cancellationToken = default);

    Task<Domain.CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that the task's GitHub Pull Request has been merged on GitHub, fast-forwards the local base branch,
    /// cleans up the task worktree/container/branch, transitions the task to Closed, and cascades unblocking to dependent DAG tasks.
    /// </summary>
    Task<Domain.CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default);

    Task<Domain.CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly approves and closes an Epic whose <c>VerifyOnBaseBranch</c> verification run passed and is awaiting sign-off in <c>Ready</c>.
    /// </summary>
    Task<Domain.CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment = null, CancellationToken cancellationToken = default);

    Task<Domain.CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Transitions a non-terminal task to Rejected status, evicts/cancels any queued Hangfire jobs,
    /// records user audit history, updates dependency graph, and syncs markdown frontmatter to disk.
    /// </summary>
    Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default);

    Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels an active or queued task execution, transitioning it to Cancelled status with audit attribution.
    /// </summary>
    Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default);

    /// <summary>
    /// Suspends and returns an eligible task back to the neutral <see cref="Domain.TaskOverallStatus.Suggested"/> state
    /// for specification rework or deferred execution, preserving spec, attachments, dependencies, execution records, and history.
    /// Throws <see cref="Exceptions.ReturnToSuggestedConfirmationRequiredException"/> when started execution or an open PR
    /// would be discarded without explicit confirmation.
    /// </summary>
    Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts execution of the task's current workflow stage with optional recovery hint and environment remediation.
    /// </summary>
    Task<bool> RestartCurrentStageAsync(int taskId, StageRestartOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts execution of a task from the initial stage of its workflow,
    /// applying the specified Git branch reset strategy and recycling resources.
    /// </summary>
    Task<bool> RestartTaskPipelineAsync(
        int taskId,
        Domain.TaskRestartGitMode gitMode = Domain.TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default);

    Task<bool> RestartTaskPipelineAsync(
        int taskId,
        Domain.TaskRestartGitMode gitMode,
        string changedBy,
        string? recoveryHint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Polls GitHub Pull Requests for tasks in the workspace when <c>CloseTaskOnPrMerge</c> is enabled
    /// and closes any task whose Pull Request was merged externally, cascading downstream DAG dependents.
    /// </summary>
    Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates whether an <c>Open</c> task has no remaining unclosed prerequisites, is not waiting for human input,
    /// has not already started execution, and has no active Hangfire job, enqueuing it to its current/initial workflow stage queue if ready.
    /// </summary>
    Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default);
}
