namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Exception thrown when a requested Workspace cannot be found.
/// </summary>
public sealed class WorkspaceNotFoundException : Exception
{
    public int WorkspaceId { get; }

    public WorkspaceNotFoundException(int workspaceId)
        : base($"Workspace #{workspaceId} was not found.")
    {
        WorkspaceId = workspaceId;
    }

    public WorkspaceNotFoundException(int workspaceId, string message)
        : base(message)
    {
        WorkspaceId = workspaceId;
    }
}
