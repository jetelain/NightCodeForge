namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Exception thrown when a task hierarchy invariant (Epic-only parent, 1-level depth,
/// same-workspace parent, self-parent prevention, demotion guard, or TaskKind/WorkflowExecutionMode compatibility)
/// is violated.
/// </summary>
public class TaskHierarchyValidationException : Exception
{
    public int? TaskId { get; }
    public int? ParentTaskId { get; }

    public TaskHierarchyValidationException(string message, int? taskId = null, int? parentTaskId = null)
        : base(message)
    {
        TaskId = taskId;
        ParentTaskId = parentTaskId;
    }

    public TaskHierarchyValidationException(string message, Exception innerException, int? taskId = null, int? parentTaskId = null)
        : base(message, innerException)
    {
        TaskId = taskId;
        ParentTaskId = parentTaskId;
    }
}
