namespace NightCodeForge.Core.Interfaces;

public enum ExecutionTier
{
    BareHost = 0,
    WslDirect = 1,
    ContainerSandbox = 2
}

public record CommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool Truncated = false)
{
    public bool Success => ExitCode == 0;
}

/// <summary>
/// Outcome of eager container image-tag drift reconciliation during startup or task recovery.
/// </summary>
public enum ContainerImageDriftOutcome
{
    NotApplicable = 0,
    NoContainer = 1,
    UpToDate = 2,
    Recreated = 3,
    SkippedExecuting = 4
}

/// <summary>
/// Result of checking and optionally recreating a task sandbox container when its image tag or ID drifts.
/// </summary>
public sealed record ContainerImageDriftRecoveryResult(
    int WorkspaceId,
    int TaskId,
    string ContainerName,
    ContainerImageDriftOutcome Outcome,
    string? PreviousImageTag,
    string? TargetImageTag,
    string? Reason);

/// <summary>
/// Execution environment abstraction supporting BareHost, WslDirect, and ContainerSandbox.
/// </summary>
public interface IExecutionEnvironment
{
    ExecutionTier Tier { get; }

    Task<CommandResult> ExecuteAsync(
        string command,
        string? workingDirectory = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provider factory resolving the appropriate execution environment for a sandbox scope or workspace.
/// </summary>
public interface IExecutionEnvironmentProvider
{
    Task<IExecutionEnvironment> GetEnvironmentAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default);

    Task<IExecutionEnvironment> GetEnvironmentAsync(
        NightCodeForge.Core.Domain.Workspace workspace,
        NightCodeForge.Core.Domain.SandboxSecurityTier securityTier = NightCodeForge.Core.Domain.SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the per-task sandbox container of a task (no-op when the workspace is not container-sandboxed
    /// or the container does not exist). Never throws on Docker/WSL failures: failures are logged.
    /// </summary>
    Task CleanupTaskContainerAsync(NightCodeForge.Core.Domain.Workspace workspace, int taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all per-task and base sandbox containers belonging to the workspace.
    /// </summary>
    Task CleanupWorkspaceContainersAsync(NightCodeForge.Core.Domain.Workspace workspace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tears down and recreates the container for a specific sandbox scope.
    /// </summary>
    Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tears down and recreates the container for a workspace/task scope.
    /// </summary>
    Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        NightCodeForge.Core.Domain.Workspace workspace,
        NightCodeForge.Core.Domain.SandboxSecurityTier securityTier = NightCodeForge.Core.Domain.SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the ids of tasks that currently own a (running or stopped) sandbox container in the workspace.
    /// </summary>
    Task<IReadOnlyList<int>> ListTaskContainerIdsAsync(NightCodeForge.Core.Domain.Workspace workspace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evicts idle workspace-level sandbox containers that have been inactive longer than <paramref name="idleTimeout"/>.
    /// </summary>
    Task<int> EvictIdleWorkspaceContainersAsync(NightCodeForge.Core.Domain.Workspace workspace, TimeSpan idleTimeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evicts and disposes the cached execution environment for <paramref name="scope"/> and removes its
    /// container when running in <see cref="NightCodeForge.Core.Domain.ExecutionMode.ContainerSandbox"/>.
    /// </summary>
    Task CleanupScopeEnvironmentAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evicts and disposes all cached execution environments for <paramref name="workspaceId"/>
    /// (base, <c>-ro</c>, <c>-triage-ro</c>, and task worktree scopes) without forcibly removing containers
    /// so drift detection decides whether to recreate on next use.
    /// </summary>
    Task InvalidateWorkspaceEnvironmentsAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evicts and disposes all cached execution environments across all workspaces
    /// without forcibly removing containers so drift detection decides whether to recreate on next use.
    /// </summary>
    Task InvalidateAllEnvironmentsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks an existing recoverable task sandbox container for image-tag or image-ID drift against the currently
    /// computed target stack image and recreates it cleanly (preserving worktree mounts, toolchain named volumes,
    /// and sandbox configuration) when drift is detected and the container is not actively executing.
    /// Fails fast on image build or container recreation errors.
    /// </summary>
    Task<ContainerImageDriftRecoveryResult> ReconcileTaskContainerImageAsync(
        NightCodeForge.Core.Domain.Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default);
}

