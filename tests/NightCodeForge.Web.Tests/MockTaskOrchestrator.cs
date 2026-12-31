using NightCodeForge.Core.Domain;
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
    public int? LastProcessedTaskId { get; private set; }

    public Task<bool> RestartTaskPipelineAsync(int taskId, TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork, CancellationToken cancellationToken = default)
    {
        LastRestartPipelineCall = (taskId, gitMode);
        if (RestartPipelineException != null)
        {
            throw RestartPipelineException;
        }
        return Task.FromResult(RestartPipelineResult);
    }

    public Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default)
    {
        LastRejectCall = (taskId, reason);
        return Task.CompletedTask;
    }

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch = null, CancellationToken cancellationToken = default)
        => PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty: null, cancellationToken);

    public Task PromoteSuggestedTaskAsync(int taskId, TaskOverallStatus targetStatus, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default)
    {
        LastPromotedCall = (taskId, targetStatus, priority, mergeMode, baseBranch);
        LastPromotedDifficulty = difficulty;
        return Task.CompletedTask;
    }

    public IReadOnlyList<int>? LastPromotedBatchIds { get; private set; }

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(IReadOnlyList<int> taskIds, int priority, MergeMode mergeMode, string? baseBranch, TaskDifficulty? difficulty, CancellationToken cancellationToken = default)
    {
        LastPromotedBatchIds = taskIds;
        LastPromotedDifficulty = difficulty;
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
    {
        LastSubmitAnswersCall = (taskId, answers);
        if (answers.Count == 1)
        {
            var kvp = answers.First();
            LastSubmitHumanAnswerCall = (kvp.Key, kvp.Value);
        }
        return Task.CompletedTask;
    }

    public Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default)
    {
        LastRequestChangesCall = (taskId, revisionNotes);
        return Task.CompletedTask;
    }

    public CompleteTaskResult CompleteResult { get; set; } = new(CompleteTaskStatus.Completed);
    public Exception? CompleteTaskException { get; set; }
    public Func<int, string, CompleteTaskResult>? OnCompleteTaskAndCascade { get; set; }

    public int? LastCloseExternallyMergedTaskId { get; private set; }
    public CompleteTaskResult CloseExternallyMergedResult { get; set; } = new(CompleteTaskStatus.Completed, "ext-merge-sha");
    public Exception? CloseExternallyMergedException { get; set; }

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default)
    {
        LastCloseExternallyMergedTaskId = taskId;
        if (CloseExternallyMergedException != null)
        {
            throw CloseExternallyMergedException;
        }
        return Task.FromResult(CloseExternallyMergedResult);
    }

    public int? LastApprovedEpicTaskId { get; private set; }
    public string? LastApprovedEpicComment { get; private set; }

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment = null, CancellationToken cancellationToken = default)
    {
        LastApprovedEpicTaskId = epicTaskId;
        LastApprovedEpicComment = reviewComment;
        return Task.FromResult(new CompleteTaskResult(CompleteTaskStatus.Completed));
    }

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, CancellationToken cancellationToken = default)
    {
        LastCompleteTaskCall = (taskId, finalCommitMessage);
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
