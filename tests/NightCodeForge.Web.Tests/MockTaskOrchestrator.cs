using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Tests;

public class MockTaskOrchestrator : ITaskOrchestrator
{
    public (int TaskId, TaskOverallStatus TargetStatus, int Priority, MergeMode MergeMode, string? BaseBranch)? LastPromotedCall { get; private set; }
    public TaskDifficulty? LastPromotedDifficulty { get; private set; }
    public (int QuestionId, string Answer)? LastSubmitHumanAnswerCall { get; private set; }
    public (int TaskId, IReadOnlyDictionary<int, string> Answers)? LastSubmitAnswersCall { get; private set; }
    public (int TaskId, string RevisionNotes)? LastRequestChangesCall { get; private set; }
    public (int TaskId, string FinalCommitMessage)? LastCompleteTaskCall { get; private set; }
    public (int TaskId, string? Reason)? LastRejectCall { get; private set; }
    public (int TaskId, TaskRestartGitMode GitMode)? LastRestartPipelineCall { get; private set; }
    public bool RestartPipelineResult { get; set; } = true;
    public Exception? RestartPipelineException { get; set; }
    public (int TaskId, StageRestartOptions Options)? LastRestartCurrentStageCall { get; private set; }
    public (int TaskId, string? Reason, string ChangedBy)? LastCancelCall { get; private set; }
    public (int TaskId, string? Reason, bool ConfirmDiscardWork, string ChangedBy)? LastReturnToSuggestedCall { get; private set; }
    public ReturnToSuggestedResult? ReturnToSuggestedResultOverride { get; set; }
    public Exception? ReturnToSuggestedException { get; set; }
    public string? LastChangedBy { get; private set; }
    public int? LastProcessedTaskId { get; private set; }

    public Task<bool> RestartCurrentStageAsync(int taskId, StageRestartOptions options, CancellationToken cancellationToken = default)
    {
        LastRestartCurrentStageCall = (taskId, options);
        LastChangedBy = options.ChangedBy;
        return Task.FromResult(RestartPipelineResult);
    }

    public Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default)
    {
        LastCancelCall = (taskId, reason, changedBy);
        LastChangedBy = changedBy;
        return Task.CompletedTask;
    }

    public Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        LastReturnToSuggestedCall = (taskId, reason, confirmDiscardWork, changedBy);
        LastChangedBy = changedBy;
        if (ReturnToSuggestedException != null)
        {
            throw ReturnToSuggestedException;
        }
        return Task.FromResult(ReturnToSuggestedResultOverride ?? new ReturnToSuggestedResult(
            TaskId: taskId,
            Status: TaskOverallStatus.Suggested,
            HadExecutionRun: false,
            DiscardedWork: false,
            ClearedPullRequestNumber: null,
            SkippedQuestionCount: 0,
            DependentTaskIds: Array.Empty<int>()));
    }

    public Task<bool> RestartTaskPipelineAsync(int taskId, TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork, CancellationToken cancellationToken = default) =>
        RestartTaskPipelineAsync(taskId, gitMode, AuditActors.User, recoveryHint: null, cancellationToken);

    public Task<bool> RestartTaskPipelineAsync(int taskId, TaskRestartGitMode gitMode, string changedBy, string? recoveryHint, CancellationToken cancellationToken = default)
    {
        LastRestartPipelineCall = (taskId, gitMode);
        LastChangedBy = changedBy;
        if (RestartPipelineException != null)
        {
            throw RestartPipelineException;
        }
        return Task.FromResult(RestartPipelineResult);
    }

    public Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default) =>
        RejectTaskAsync(taskId, reason, AuditActors.User, cancellationToken);

    public Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default)
    {
        LastRejectCall = (taskId, reason);
        LastChangedBy = changedBy;
        return Task.CompletedTask;
    }

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch = null, CancellationToken cancellationToken = default)
        => PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty: null, AuditActors.User, cancellationToken);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default)
        => PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty, AuditActors.User, cancellationToken);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default)
    {
        LastPromotedCall = (taskId, targetStatus, priority, mergeMode, baseBranch);
        LastPromotedDifficulty = difficulty;
        LastChangedBy = changedBy;
        return Task.CompletedTask;
    }

    public IReadOnlyList<int>? LastPromotedBatchIds { get; private set; }

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default)
        => PromoteSuggestedBatchAsync(taskIds, priority, mergeMode, baseBranch, difficulty, AuditActors.User, cancellationToken);

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, string changedBy, CancellationToken cancellationToken = default)
    {
        LastPromotedBatchIds = taskIds;
        LastPromotedDifficulty = difficulty;
        LastChangedBy = changedBy;
        return Task.FromResult(taskIds);
    }

    public Task ProcessTaskAsync(int taskId, CancellationToken cancellationToken = default)
    {
        LastProcessedTaskId = taskId;
        return Task.CompletedTask;
    }

    public Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default)
    {
        LastSubmitHumanAnswerCall = (questionId, answer);
        return Task.CompletedTask;
    }

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default)
        => SubmitAnswersAsync(taskId, answers, AuditActors.User, cancellationToken);

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, string changedBy, CancellationToken cancellationToken = default)
    {
        LastSubmitAnswersCall = (taskId, answers);
        LastChangedBy = changedBy;
        if (answers.Count == 1)
        {
            var kvp = answers.First();
            LastSubmitHumanAnswerCall = (kvp.Key, kvp.Value);
        }
        return Task.CompletedTask;
    }

    public Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default)
        => RequestChangesAsync(taskId, revisionNotes, AuditActors.User, cancellationToken);

    public Task RequestChangesAsync(int taskId, string revisionNotes, string changedBy, CancellationToken cancellationToken = default)
    {
        LastRequestChangesCall = (taskId, revisionNotes);
        LastChangedBy = changedBy;
        return Task.CompletedTask;
    }

    public CompleteTaskResult CompleteResult { get; set; } = new(CompleteTaskStatus.Completed);
    public Exception? CompleteTaskException { get; set; }
    public Func<int, string, CompleteTaskResult>? OnCompleteTaskAndCascade { get; set; }

    public int? LastCloseExternallyMergedTaskId { get; private set; }
    public CompleteTaskResult CloseExternallyMergedResult { get; set; } = new(CompleteTaskStatus.Completed, "ext-merge-sha");
    public Exception? CloseExternallyMergedException { get; set; }

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default)
        => CloseExternallyMergedTaskAsync(taskId, AuditActors.User, cancellationToken);

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, string changedBy, CancellationToken cancellationToken = default)
    {
        LastCloseExternallyMergedTaskId = taskId;
        LastChangedBy = changedBy;
        if (CloseExternallyMergedException != null)
        {
            throw CloseExternallyMergedException;
        }
        return Task.FromResult(CloseExternallyMergedResult);
    }

    public int? LastApprovedEpicTaskId { get; private set; }
    public string? LastApprovedEpicComment { get; private set; }

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment = null, CancellationToken cancellationToken = default)
        => ApproveAndCloseEpicAsync(epicTaskId, reviewComment, AuditActors.User, cancellationToken);

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment, string changedBy, CancellationToken cancellationToken = default)
    {
        LastApprovedEpicTaskId = epicTaskId;
        LastApprovedEpicComment = reviewComment;
        LastChangedBy = changedBy;
        return Task.FromResult(new CompleteTaskResult(CompleteTaskStatus.Completed));
    }

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, CancellationToken cancellationToken = default)
        => CompleteTaskAndCascadeAsync(taskId, finalCommitMessage, AuditActors.User, cancellationToken);

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, string changedBy, CancellationToken cancellationToken = default)
    {
        LastCompleteTaskCall = (taskId, finalCommitMessage);
        LastChangedBy = changedBy;
        if (CompleteTaskException != null)
        {
            throw CompleteTaskException;
        }
        if (OnCompleteTaskAndCascade != null)
        {
            return Task.FromResult(OnCompleteTaskAndCascade(taskId, finalCommitMessage));
        }
        return Task.FromResult(CompleteResult);
    }

    public int? LastSyncMergedPrWorkspaceId { get; private set; }
    public IReadOnlyList<int> SyncMergedPrResult { get; set; } = Array.Empty<int>();

    public Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        LastSyncMergedPrWorkspaceId = workspaceId;
        return Task.FromResult(SyncMergedPrResult);
    }

    public int? LastTryScheduleOpenTaskId { get; private set; }
    public List<int> TryScheduleOpenTaskCalls { get; } = new();
    public bool TryScheduleOpenTaskResult { get; set; }
    public Func<int, bool>? OnTryScheduleOpenTask { get; set; }

    public Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default)
    {
        LastTryScheduleOpenTaskId = taskId;
        TryScheduleOpenTaskCalls.Add(taskId);
        if (OnTryScheduleOpenTask != null)
        {
            return Task.FromResult(OnTryScheduleOpenTask(taskId));
        }
        return Task.FromResult(TryScheduleOpenTaskResult);
    }
}
