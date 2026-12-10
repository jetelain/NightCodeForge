using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Base domain exception for NightCodeForge Handoff Mode failures.
/// </summary>
public class HandoffException : Exception
{
    public HandoffException(string message)
        : base(message)
    {
    }

    public HandoffException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when machine-local handoff configuration files (<c>machine-bindings.json</c> or <c>handoff-state.json</c>)
/// contain malformed JSON or invalid state.
/// </summary>
public class HandoffConfigurationException : HandoffException
{
    public string FilePath { get; }

    public HandoffConfigurationException(string filePath, string message)
        : base(message)
    {
        FilePath = filePath;
    }

    public HandoffConfigurationException(string filePath, string message, Exception innerException)
        : base(message, innerException)
    {
        FilePath = filePath;
    }
}

/// <summary>
/// Thrown when an operation that mutates or resumes execution is attempted while the local instance is in Standby.
/// </summary>
public class InstanceStandbyException : InvalidOperationException
{
    public string? TargetPeerLabel { get; }
    public DateTimeOffset? HandedOffAtUtc { get; }

    public InstanceStandbyException(string? targetPeerLabel, DateTimeOffset? handedOffAtUtc)
        : base(BuildMessage(targetPeerLabel, handedOffAtUtc))
    {
        TargetPeerLabel = targetPeerLabel;
        HandedOffAtUtc = handedOffAtUtc;
    }

    private static string BuildMessage(string? targetPeerLabel, DateTimeOffset? handedOffAtUtc)
    {
        var peerText = string.IsNullOrWhiteSpace(targetPeerLabel) ? "another machine" : $"'{targetPeerLabel}'";
        var timeText = handedOffAtUtc.HasValue ? $" at {handedOffAtUtc.Value:O}" : string.Empty;
        return $"Instance is currently in Standby mode (handed off to {peerText}{timeText}). " +
               "Import the return handoff bundle or explicitly reclaim ownership before resuming operations.";
    }
}

/// <summary>
/// Thrown when export pre-flight checks fail (e.g., operations not paused, active workers/turns, or dirty task worktrees).
/// </summary>
public class HandoffPreflightFailedException : HandoffException
{
    public HandoffPreflightReport Report { get; }

    public HandoffPreflightFailedException(HandoffPreflightReport report)
        : base(BuildMessage(report))
    {
        Report = report ?? throw new ArgumentNullException(nameof(report));
    }

    private static string BuildMessage(HandoffPreflightReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Blockers.Count == 0)
        {
            return "Handoff pre-flight verification failed.";
        }

        return "Handoff pre-flight verification failed: " +
               string.Join("; ", report.Blockers.Select(b => b.Message));
    }
}

/// <summary>
/// Thrown when a security invariant is violated during handoff packaging or inspection
/// (e.g., Zip-Slip path traversal, duplicate entry paths, symlink/reparse point violations,
/// embedded credentials in Git URLs, or secret files detected in payload).
/// </summary>
public class HandoffSecurityException : HandoffException
{
    public HandoffSecurityException(string message)
        : base(message)
    {
    }

    public HandoffSecurityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when bundle SHA-256 digests, byte counts, or manifest entries fail verification.
/// </summary>
public class HandoffIntegrityException : HandoffException
{
    public HandoffIntegrityException(string message)
        : base(message)
    {
    }

    public HandoffIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when an incoming handoff bundle targets an EF Core schema migration unknown to this NightCodeForge version.
/// </summary>
public class HandoffSchemaIncompatibleException : HandoffException
{
    public string BundleMigrationId { get; }
    public string? LatestLocalMigrationId { get; }

    public HandoffSchemaIncompatibleException(string bundleMigrationId, string? latestLocalMigrationId)
        : base(
            $"Handoff bundle requires database schema migration '{bundleMigrationId}', which is unknown to this NightCodeForge version " +
            $"(latest supported migration: '{latestLocalMigrationId ?? "none"}'). Upgrade NightCodeForge on this machine before importing.")
    {
        BundleMigrationId = bundleMigrationId;
        LatestLocalMigrationId = latestLocalMigrationId;
    }
}

/// <summary>
/// Thrown when one or more workspaces in a handoff bundle lack valid local bindings on the target machine.
/// </summary>
public class HandoffBindingException : HandoffException
{
    public IReadOnlyList<Guid> UnresolvedWorkspaceUids { get; }

    public HandoffBindingException(string message, IReadOnlyList<Guid>? unresolvedWorkspaceUids = null)
        : base(message)
    {
        UnresolvedWorkspaceUids = unresolvedWorkspaceUids ?? [];
    }
}

/// <summary>
/// Thrown when a target repository exists and has commit history completely unrelated to the incoming bundle's root commits.
/// </summary>
public class HandoffRepositoryMismatchException : HandoffException
{
    public Guid WorkspaceUid { get; }
    public string RepositoryPath { get; }

    public HandoffRepositoryMismatchException(Guid workspaceUid, string repositoryPath, string message)
        : base(message)
    {
        WorkspaceUid = workspaceUid;
        RepositoryPath = repositoryPath;
    }
}

/// <summary>
/// Thrown when a source workspace (with AbortOnDirty) or target repository has uncommitted working-tree changes.
/// </summary>
public class HandoffDirtyTargetRepositoryException : HandoffException
{
    public string RepositoryPath { get; }

    public HandoffDirtyTargetRepositoryException(string repositoryPath, string message)
        : base(message)
    {
        RepositoryPath = repositoryPath;
    }
}

/// <summary>
/// Thrown when a workspace attachment file is missing, dangling, or fails SHA-256 verification.
/// </summary>
public class HandoffAttachmentException : HandoffException
{
    public HandoffAttachmentException(string message)
        : base(message)
    {
    }

    public HandoffAttachmentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when importing onto an Active non-empty database without explicit overwrite confirmation.
/// </summary>
public class HandoffOverwriteConfirmationRequiredException : HandoffException
{
    public int WorkspaceCount { get; }
    public int TaskCount { get; }

    public HandoffOverwriteConfirmationRequiredException(int workspaceCount, int taskCount)
        : base(
            $"Target database is Active and non-empty ({workspaceCount} workspace(s), {taskCount} task(s)). " +
            "Explicit overwrite confirmation is required before importing.")
    {
        WorkspaceCount = workspaceCount;
        TaskCount = taskCount;
    }
}

/// <summary>
/// Thrown when the target WSL2 distribution is unreachable, lacks git, or cannot write ~/.nightcodeforge/wks/.
/// </summary>
public class HandoffWslUnavailableException : HandoffException
{
    public string DistributionName { get; }

    public HandoffWslUnavailableException(string distributionName, string message)
        : base(message)
    {
        DistributionName = distributionName;
    }

    public HandoffWslUnavailableException(string distributionName, string message, Exception innerException)
        : base(message, innerException)
    {
        DistributionName = distributionName;
    }
}
