namespace NightCodeForge.Core.Execution;

using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

/// <summary>
/// Execution environment provider that consistently returns a single pre-configured execution environment.
/// Useful for testing, single-environment deployments, and deterministic quality gates.
/// </summary>
public class SingleExecutionEnvironmentProvider : IExecutionEnvironmentProvider
{
    private readonly IExecutionEnvironment _environment;

    public SingleExecutionEnvironmentProvider(IExecutionEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
    }

    public Task<IExecutionEnvironment> GetEnvironmentAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default) => Task.FromResult(_environment);

    public Task<IExecutionEnvironment> GetEnvironmentAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier = SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default) => Task.FromResult(_environment);

    public Task CleanupTaskContainerAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task CleanupWorkspaceContainersAsync(Workspace workspace, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default) => Task.FromResult(_environment);

    public Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier = SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default) => Task.FromResult(_environment);

    public Task<IReadOnlyList<int>> ListTaskContainerIdsAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    public Task<int> EvictIdleWorkspaceContainersAsync(Workspace workspace, TimeSpan idleTimeout, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    public Task CleanupScopeEnvironmentAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task InvalidateWorkspaceEnvironmentsAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task InvalidateAllEnvironmentsAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<ContainerImageDriftRecoveryResult> ReconcileTaskContainerImageAsync(
        Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Task.FromResult(new ContainerImageDriftRecoveryResult(
            workspace.Id,
            taskId,
            ContainerName: string.Empty,
            Outcome: ContainerImageDriftOutcome.NotApplicable,
            PreviousImageTag: null,
            TargetImageTag: null,
            Reason: null));
    }
}
