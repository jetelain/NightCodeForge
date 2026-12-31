using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation rules and copy formatting for the Return to Suggested (suspend &amp; rework) workflow.
/// </summary>
public static class ReturnToSuggestedPresentationHelper
{
    public const string ActionLabel = "Return to Suggested";
    public const string ConfirmButtonLabel = "Return to Suggested";
    public const string ReasonPlaceholder = "Why is this task being paused or returned for rework (e.g. spec needs refinement, blocked on upstream decision)?";

    /// <summary>
    /// Returns true when a task is in an eligible source state and has not been merged.
    /// </summary>
    public static bool CanReturnToSuggested(ForgeTask? task) =>
        task != null && CanReturnToSuggested(task.Status, task.SquashCommitSha);

    /// <summary>
    /// Returns true when a review snapshot is eligible to be returned to <see cref="TaskOverallStatus.Suggested"/>.
    /// </summary>
    public static bool CanReturnToSuggested(TaskReviewSnapshot? snapshot) =>
        snapshot != null && CanReturnToSuggested(snapshot.Status, squashCommitSha: null);

    public static bool CanReturnToSuggested(TaskOverallStatus status, string? squashCommitSha)
    {
        if (!string.IsNullOrWhiteSpace(squashCommitSha))
        {
            return false;
        }

        return status is
            TaskOverallStatus.Open or
            TaskOverallStatus.Reviewed or
            TaskOverallStatus.Implemented or
            TaskOverallStatus.Ready or
            TaskOverallStatus.Failed or
            TaskOverallStatus.Cancelled;
    }

    public static bool RequiresExecutionWarning(ForgeTask? task) =>
        task is { HasExecutionRun: true };

    public static bool RequiresOpenPullRequestWarning(ForgeTask? task) =>
        task is { PullRequestNumber: > 0 };

    public static string BuildExecutionWarningText(int taskId) =>
        $"This task has already started execution. Returning it to Suggested will cancel any active run, clear pending questions and checkpoints, supersede active stage conversations, and discard unmerged worktree and local branch changes for feature/task-{taskId}. Your specification, attachments, dependencies, execution records, and history will be preserved.";

    public static string BuildOpenPullRequestWarningText(int pullRequestNumber) =>
        $"Open GitHub Pull Request #{pullRequestNumber} will be unlinked from this task, but it will NOT be closed automatically on GitHub. Close or supersede PR #{pullRequestNumber} manually if it is no longer needed.";

    public static string BuildDependentsNoticeText(IReadOnlyList<int>? dependentTaskIds)
    {
        if (dependentTaskIds is null || dependentTaskIds.Count == 0)
        {
            return string.Empty;
        }

        var idList = string.Join(", ", dependentTaskIds.OrderBy(id => id).Select(id => $"#{id}"));
        return $"{dependentTaskIds.Count} dependent task(s) ({idList}) will remain blocked until this task is re-promoted and completed.";
    }

    public static string BuildCancelledRestoreNoticeText() =>
        "This cancelled task will be restored to active backlog status (and moved out of docs/tasks/archive/ on next markdown sync).";

    public static string BuildSuccessToastMessage(int taskId, IReadOnlyList<int>? dependentTaskIds)
    {
        if (dependentTaskIds is { Count: > 0 })
        {
            return $"Task #{taskId} was returned to Suggested. {dependentTaskIds.Count} dependent task(s) remain blocked until it is completed.";
        }

        return $"Task #{taskId} was returned to Suggested and is ready for rework.";
    }

    public static string GetStatusLabel(TaskOverallStatus status) => status switch
    {
        TaskOverallStatus.Suggested => "Suggested",
        TaskOverallStatus.Open => "Open",
        TaskOverallStatus.Reviewed => "Reviewed",
        TaskOverallStatus.Implemented => "Implemented",
        TaskOverallStatus.Ready => "Ready for Review",
        TaskOverallStatus.Failed => "Failed",
        TaskOverallStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static IReadOnlyList<int> ComputeOutgoingDependentIds(
        int taskId,
        IEnumerable<(int TaskId, int DependsOnTaskId)> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        return dependencies
            .Where(d => d.DependsOnTaskId == taskId && d.TaskId != taskId)
            .Select(d => d.TaskId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    public static IReadOnlyList<int> ComputeOutgoingDependentIds(
        int taskId,
        IReadOnlyDictionary<int, IReadOnlyList<int>>? workspaceDependencies)
    {
        if (workspaceDependencies is null || workspaceDependencies.Count == 0)
        {
            return Array.Empty<int>();
        }

        return workspaceDependencies
            .Where(kvp => kvp.Key != taskId && kvp.Value != null && kvp.Value.Contains(taskId))
            .Select(kvp => kvp.Key)
            .OrderBy(id => id)
            .ToList();
    }
}
