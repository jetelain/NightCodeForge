using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Result of purging stale Git locks across a workspace's host repository, ext4 mirror, and optional task worktree.
/// </summary>
public sealed record GitLockPurgeResult(
    int WorkspaceId,
    int? TaskId,
    IReadOnlyList<string> RemovedLockPaths,
    IReadOnlyList<string> InspectedPaths);

/// <summary>
/// Shared environment remediation service reused by <c>RestartCurrentStageAsync</c>,
/// <c>/api/v1/remediation/*</c>, and future autonomous Nightwatch recovery tools.
/// </summary>
public interface IEnvironmentRemediationService
{
    Task<GitLockPurgeResult> PurgeGitLocksAsync(
        int? workspaceId,
        int? taskId,
        CancellationToken cancellationToken = default);

    Task<GitLockPurgeResult> PurgeGitLocksAsync(
        int? workspaceId,
        int? taskId,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        PurgeGitLocksAsync(workspaceId, taskId, cancellationToken);

    Task<GitLockPurgeResult> PurgeGitLocksForWorkspaceAsync(
        Workspace workspace,
        int? taskId,
        CancellationToken cancellationToken = default);

    Task<GitLockPurgeResult> PurgeGitLocksForWorkspaceAsync(
        Workspace workspace,
        int? taskId,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        PurgeGitLocksForWorkspaceAsync(workspace, taskId, cancellationToken);

    Task<EnvironmentInspectionSnapshot> RecreateContainerAsync(
        int? workspaceId,
        int? taskId,
        bool readOnly,
        CancellationToken cancellationToken = default);

    Task<EnvironmentInspectionSnapshot> RecreateContainerForTaskAsync(
        Workspace workspace,
        int taskId,
        bool readOnly,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseRouterSessionAffinityAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseStageSessionAffinityAsync(
        int taskId,
        string stageId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IEnvironmentRemediationService"/>.
/// </summary>
public sealed class EnvironmentRemediationService : IEnvironmentRemediationService
{
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceGitRecoveryService _gitRecoveryService;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IEnvironmentDiagnosticShellService _diagnosticShellService;
    private readonly ILlmGatewayService _llmGatewayService;
    private readonly ILogger<EnvironmentRemediationService> _logger;

    public EnvironmentRemediationService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IWorkspaceGitRecoveryService gitRecoveryService,
        IWorkspacePathResolver pathResolver,
        IEnvironmentDiagnosticShellService diagnosticShellService,
        ILlmGatewayService llmGatewayService,
        ILogger<EnvironmentRemediationService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _gitRecoveryService = gitRecoveryService ?? throw new ArgumentNullException(nameof(gitRecoveryService));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _diagnosticShellService = diagnosticShellService ?? throw new ArgumentNullException(nameof(diagnosticShellService));
        _llmGatewayService = llmGatewayService ?? throw new ArgumentNullException(nameof(llmGatewayService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<GitLockPurgeResult> PurgeGitLocksAsync(
        int? workspaceId,
        int? taskId,
        CancellationToken cancellationToken = default) =>
        PurgeGitLocksAsync(workspaceId, taskId, AuditActors.System, cancellationToken);

    public async Task<GitLockPurgeResult> PurgeGitLocksAsync(
        int? workspaceId,
        int? taskId,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var (workspace, resolvedTaskId) = await ResolveTargetAsync(workspaceId, taskId, requireWorkspace: true, cancellationToken);
        return await PurgeGitLocksForWorkspaceAsync(workspace!, resolvedTaskId, changedBy, cancellationToken);
    }

    public Task<GitLockPurgeResult> PurgeGitLocksForWorkspaceAsync(
        Workspace workspace,
        int? taskId,
        CancellationToken cancellationToken = default) =>
        PurgeGitLocksForWorkspaceAsync(workspace, taskId, AuditActors.System, cancellationToken);

    public async Task<GitLockPurgeResult> PurgeGitLocksForWorkspaceAsync(
        Workspace workspace,
        int? taskId,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.System : changedBy.Trim();

        var inspected = new List<string>();
        var removed = new List<string>();
        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution)
            ? null
            : workspace.WslDistribution.Trim();

        void PurgePath(string? candidatePath, string? distro)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                return;
            }

            if (inspected.Contains(candidatePath, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            inspected.Add(candidatePath);
            var deleted = _gitRecoveryService.PurgeStaleGitLocksWithPaths(candidatePath, workspace.Id, distro);
            foreach (var path in deleted)
            {
                if (!removed.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    removed.Add(path);
                }
            }
        }

        PurgePath(workspace.RepositoryPath, null);
        PurgePath(workspace.Ext4MirrorPath, wslDistro);

        if (taskId.HasValue && taskId.Value > 0)
        {
            string? worktreePath = null;
            try
            {
                worktreePath = wslDistro != null
                    ? _pathResolver.GetAgentWorktreePath(workspace.Id, taskId.Value, wslDistro)
                    : _pathResolver.GetAgentWorktreePath(workspace.Id, taskId.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not resolve agent worktree path for Workspace #{WorkspaceId} Task #{TaskId}.", workspace.Id, taskId.Value);
            }

            PurgePath(worktreePath, wslDistro);
        }

        if (taskId.HasValue && taskId.Value > 0)
        {
            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = taskId.Value,
                Level = LogLevel.Information,
                Source = effectiveActor,
                Message = $"Purged {removed.Count} stale Git lock file(s) across {inspected.Count} path(s).",
                Timestamp = DateTime.UtcNow
            }, cancellationToken);
        }

        return new GitLockPurgeResult(workspace.Id, taskId, removed, inspected);
    }

    public async Task<EnvironmentInspectionSnapshot> RecreateContainerAsync(
        int? workspaceId,
        int? taskId,
        bool readOnly,
        CancellationToken cancellationToken = default)
    {
        var (workspace, resolvedTaskId) = await ResolveTargetAsync(workspaceId, taskId, requireWorkspace: false, cancellationToken);
        var scopeKind = resolvedTaskId.HasValue
            ? SandboxScopeKind.TaskWorktree
            : workspace != null
                ? SandboxScopeKind.WorkspaceClone
                : SandboxScopeKind.SystemNightwatch;

        var target = new EnvironmentDiagnosticTarget(
            WorkspaceId: workspace?.Id,
            TaskId: resolvedTaskId,
            SecurityTier: readOnly ? SandboxSecurityTier.RestrictedReadOnly : SandboxSecurityTier.Standard,
            ScopeKindOverride: scopeKind);

        await _diagnosticShellService.RecreateEnvironmentContainerAsync(target, cancellationToken);
        var snapshot = await _diagnosticShellService.InspectEnvironmentAsync(target, cancellationToken);

        _logger.LogInformation(
            "Recreated container for scope {ScopeKind} (Workspace: #{WorkspaceId}, Task: #{TaskId}, ReadOnly: {ReadOnly}, Running: {IsRunning}).",
            scopeKind, workspace?.Id, resolvedTaskId, readOnly, snapshot.IsContainerRunning);

        return snapshot;
    }

    public Task<EnvironmentInspectionSnapshot> RecreateContainerForTaskAsync(
        Workspace workspace,
        int taskId,
        bool readOnly,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return RecreateContainerAsync(workspace.Id, taskId, readOnly, cancellationToken);
    }

    public async Task<bool> ReleaseRouterSessionAffinityAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("Session ID cannot be blank or empty.", nameof(sessionId));
        }

        var trimmed = sessionId.Trim();
        var released = await _llmGatewayService.ReleaseSessionAffinityAsync(trimmed, cancellationToken);
        _logger.LogInformation("Released LLM router session affinity for '{SessionId}' (Released: {Released}).", trimmed, released);
        return released;
    }

    public async Task<bool> ReleaseStageSessionAffinityAsync(
        int taskId,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        if (taskId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(taskId), taskId, "Task ID must be a positive integer.");
        }

        if (string.IsNullOrWhiteSpace(stageId))
        {
            throw new ArgumentException("Stage ID cannot be blank or empty.", nameof(stageId));
        }

        var sessionId = LlmSessionIds.ForStage(taskId, stageId.Trim());
        return await ReleaseRouterSessionAffinityAsync(sessionId, cancellationToken);
    }

    private async Task<(Workspace? Workspace, int? TaskId)> ResolveTargetAsync(
        int? workspaceId,
        int? taskId,
        bool requireWorkspace,
        CancellationToken cancellationToken)
    {
        if (taskId.HasValue)
        {
            if (taskId.Value <= 0)
            {
                throw new ArgumentException($"Invalid taskId '{taskId.Value}'. Expected a positive integer.", nameof(taskId));
            }

            var task = await _taskRepository.GetByIdAsync(taskId.Value, cancellationToken)
                ?? throw new TaskNotFoundException(taskId.Value);

            var ws = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken)
                ?? throw new WorkspaceNotFoundException(task.WorkspaceId);

            if (workspaceId.HasValue && workspaceId.Value != task.WorkspaceId)
            {
                throw new ArgumentException(
                    $"Task #{task.Id} belongs to workspace #{task.WorkspaceId}, not workspace #{workspaceId.Value}.",
                    nameof(workspaceId));
            }

            return (ws, task.Id);
        }

        if (workspaceId.HasValue)
        {
            if (workspaceId.Value <= 0)
            {
                throw new ArgumentException($"Invalid workspaceId '{workspaceId.Value}'. Expected a positive integer.", nameof(workspaceId));
            }

            var ws = await _workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken)
                ?? throw new WorkspaceNotFoundException(workspaceId.Value);

            return (ws, null);
        }

        if (requireWorkspace)
        {
            throw new ArgumentException("Either workspaceId or taskId must be provided.", nameof(workspaceId));
        }

        return (null, null);
    }
}
