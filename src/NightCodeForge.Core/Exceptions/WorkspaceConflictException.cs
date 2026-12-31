using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Raised when creating, updating, or removing a workspace conflicts with existing workspace state
/// (for example, duplicate name/path or active tasks/sessions preventing deletion).
/// </summary>
public sealed class WorkspaceConflictException : InvalidOperationException
{
    public WorkspaceConflictException(string message, string errorCode)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }

    public static WorkspaceConflictException DuplicateName(string name) =>
        new($"A workspace named '{name}' already exists.", ControlPlaneErrorCodes.WorkspaceConflict);

    public static WorkspaceConflictException DuplicateRepositoryPath(string canonicalPath) =>
        new($"A workspace is already registered for repository path '{canonicalPath}'.", ControlPlaneErrorCodes.WorkspaceConflict);

    public static WorkspaceConflictException InUse(int workspaceId, string reason) =>
        new($"Workspace #{workspaceId} cannot be removed while in use: {reason}", ControlPlaneErrorCodes.WorkspaceInUse);
}
