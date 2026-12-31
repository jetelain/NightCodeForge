namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when returning a task to <c>Suggested</c> would discard started execution state
/// or unlink an open Pull Request, and explicit confirmation was not provided.
/// </summary>
public sealed class ReturnToSuggestedConfirmationRequiredException : InvalidOperationException
{
    public int TaskId { get; }
    public bool HasExecutionRun { get; }
    public bool HasOpenPullRequest { get; }
    public IReadOnlyList<int> DependentTaskIds { get; }

    public ReturnToSuggestedConfirmationRequiredException(
        int taskId,
        bool hasExecutionRun,
        bool hasOpenPullRequest,
        IReadOnlyList<int> dependentTaskIds,
        string? message = null)
        : base(message ?? BuildDefaultMessage(taskId, hasExecutionRun, hasOpenPullRequest, dependentTaskIds))
    {
        TaskId = taskId;
        HasExecutionRun = hasExecutionRun;
        HasOpenPullRequest = hasOpenPullRequest;
        DependentTaskIds = dependentTaskIds ?? Array.Empty<int>();
    }

    private static string BuildDefaultMessage(
        int taskId,
        bool hasExecutionRun,
        bool hasOpenPullRequest,
        IReadOnlyList<int> dependentTaskIds)
    {
        var reasons = new List<string>(2);
        if (hasExecutionRun)
        {
            reasons.Add("discard started execution state, unmerged worktree changes, and local feature branch");
        }
        if (hasOpenPullRequest)
        {
            reasons.Add("unlink the open GitHub Pull Request (which must be closed or superseded manually)");
        }

        var impact = reasons.Count > 0
            ? string.Join(" and ", reasons)
            : "discard active task state";

        var depsSuffix = dependentTaskIds is { Count: > 0 }
            ? $" {dependentTaskIds.Count} dependent task(s) ({string.Join(", ", dependentTaskIds.Select(id => $"#{id}"))}) will remain blocked until this task is re-promoted and closed."
            : string.Empty;

        return $"Confirmation required to return task #{taskId} to Suggested: this will {impact}.{depsSuffix} Re-run with confirmation (--confirm / confirmDiscardWork=true) to proceed.";
    }
}
