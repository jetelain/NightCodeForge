using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when a strict task diff lookup cannot produce a diff because required workspace paths,
/// Git refs, commits, or worktrees are unavailable or Git execution failed.
/// </summary>
public sealed class TaskDiffUnavailableException : Exception
{
    public int TaskId { get; }
    public DiffProvenance? Provenance { get; }

    public TaskDiffUnavailableException(int taskId, string message)
        : base(message)
    {
        TaskId = taskId;
    }

    public TaskDiffUnavailableException(int taskId, DiffProvenance provenance, string message)
        : base(message)
    {
        TaskId = taskId;
        Provenance = provenance;
    }

    public TaskDiffUnavailableException(int taskId, DiffProvenance provenance, string message, Exception innerException)
        : base(message, innerException)
    {
        TaskId = taskId;
        Provenance = provenance;
    }
}
