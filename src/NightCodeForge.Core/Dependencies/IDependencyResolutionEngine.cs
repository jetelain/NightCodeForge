using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Dependencies;

/// <summary>
/// Rich readiness evaluation result explaining why a task or Epic is runnable or blocked.
/// </summary>
public sealed record TaskReadinessEvaluation(
    bool IsReady,
    TaskOverallStatus? Status,
    bool IsWaitingForHuman,
    IReadOnlyList<int> UnclosedPrerequisiteIds,
    IReadOnlyList<int> BlockingChildTaskIds,
    bool HasNoActiveChildren)
{
    public string DescribeBlockReason()
    {
        if (IsWaitingForHuman)
        {
            return "waiting for human clarification input";
        }
        if (Status != TaskOverallStatus.Open && Status != TaskOverallStatus.Reviewed && Status != TaskOverallStatus.Implemented)
        {
            return $"not in an executable status (Status: {Status})";
        }
        if (UnclosedPrerequisiteIds.Count > 0)
        {
            return $"waiting on prerequisite tasks before execution ({string.Join(", ", UnclosedPrerequisiteIds.Select(id => $"#{id}"))})";
        }
        if (HasNoActiveChildren)
        {
            return "waiting on child tasks (no active child tasks)";
        }
        if (BlockingChildTaskIds.Count > 0)
        {
            return $"waiting on {BlockingChildTaskIds.Count} active child task(s): {string.Join(", ", BlockingChildTaskIds.Select(id => $"#{id}"))}";
        }
        return "ready";
    }
}

/// <summary>
/// Directed Acyclic Graph (DAG) engine for managing task execution order, cycle detection, and readiness.
/// </summary>
public interface IDependencyResolutionEngine
{
    /// <summary>
    /// Checks whether the given set of dependencies contains a circular dependency.
    /// </summary>
    bool HasCycle(int workspaceId, IEnumerable<(int TaskId, int DependsOnTaskId)> dependencies);

    /// <summary>
    /// Validates that dependencies do not contain cycles, throwing <see cref="CircularDependencyException"/> if detected.
    /// </summary>
    void ValidateNoCycles(int workspaceId, IEnumerable<(int TaskId, int DependsOnTaskId)> dependencies);

    /// <summary>
    /// Computes the topological execution order of tasks for a workspace based on stored dependencies.
    /// </summary>
    IReadOnlyList<int> GetTopologicalOrder(int workspaceId);

    /// <summary>
    /// Computes the topological execution order for an explicit collection of dependencies.
    /// </summary>
    IReadOnlyList<int> GetTopologicalOrder(IEnumerable<(int TaskId, int DependsOnTaskId)> dependencies);

    /// <summary>
    /// Determines if a task is ready to be executed (i.e. all its prerequisites are completed).
    /// </summary>
    bool IsReadyForExecution(int taskId);

    /// <summary>
    /// Asynchronously determines if a task is ready to be executed.
    /// </summary>
    Task<bool> IsReadyForExecutionAsync(int taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates full readiness for a task or Epic including prerequisite and active child blocker metadata.
    /// </summary>
    Task<TaskReadinessEvaluation> EvaluateReadinessAsync(int taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves dependent tasks unblocked by the completion of a prerequisite task, transitioning them to Pending.
    /// </summary>
    Task<IReadOnlyList<int>> ResolveCascadeUnblockedTasksAsync(int completedTaskId);
}
