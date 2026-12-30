using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Decorator over <see cref="IWorkspaceRepository"/> that automatically keeps
/// <c>config/machine-bindings.json</c> synchronized whenever workspaces are created,
/// cloned, edited, or deleted on the local machine.
/// </summary>
public sealed class MachineBindingSyncingWorkspaceRepository : IWorkspaceRepository
{
    private readonly IWorkspaceRepository _inner;
    private readonly ISandboxCustomizationRepository _sandboxCustomizationRepository;
    private readonly IMachineBindingsStore _bindingsStore;
    private readonly TimeProvider _timeProvider;

    public MachineBindingSyncingWorkspaceRepository(
        IWorkspaceRepository inner,
        ISandboxCustomizationRepository sandboxCustomizationRepository,
        IMachineBindingsStore bindingsStore,
        TimeProvider timeProvider)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _sandboxCustomizationRepository = sandboxCustomizationRepository ?? throw new ArgumentNullException(nameof(sandboxCustomizationRepository));
        _bindingsStore = bindingsStore ?? throw new ArgumentNullException(nameof(bindingsStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public Task<Workspace?> GetByIdAsync(int id, CancellationToken cancellationToken = default) =>
        _inner.GetByIdAsync(id, cancellationToken);

    public Task<Workspace?> GetByUidAsync(Guid uid, CancellationToken cancellationToken = default) =>
        _inner.GetByUidAsync(uid, cancellationToken);

    public Task<IReadOnlyList<Workspace>> GetAllAsync(CancellationToken cancellationToken = default) =>
        _inner.GetAllAsync(cancellationToken);

    public async Task<Workspace> CreateAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var created = await _inner.CreateAsync(workspace, cancellationToken);
        SyncBinding(created);
        return created;
    }

    public async Task UpdateAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        await _inner.UpdateAsync(workspace, cancellationToken);
        SyncBinding(workspace);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _inner.GetByIdAsync(id, cancellationToken);
        var hostRefMountUids = existing != null
            ? (await _sandboxCustomizationRepository.GetWorkspaceReferenceMountsAsync(id, cancellationToken))
                .Where(m => m.SourceKind == SandboxReferenceSourceKind.HostDirectory && m.Uid != Guid.Empty)
                .Select(m => m.Uid)
                .ToList()
            : [];

        await _inner.DeleteAsync(id, cancellationToken);

        foreach (var mountUid in hostRefMountUids)
        {
            _bindingsStore.RemoveSandboxReferencePath(mountUid);
        }

        if (existing != null && existing.Uid != Guid.Empty)
        {
            _bindingsStore.RemoveWorkspaceBinding(existing.Uid);
        }
    }

    public Task<AgentProfile?> GetEffectiveAgentProfileAsync(int? workspaceId, string stageId, CancellationToken cancellationToken = default) =>
        _inner.GetEffectiveAgentProfileAsync(workspaceId, stageId, cancellationToken);

    public Task<AgentProfile?> GetEffectiveAgentProfileAsync(int? workspaceId, string stageId, TaskDifficulty difficulty, CancellationToken cancellationToken = default) =>
        _inner.GetEffectiveAgentProfileAsync(workspaceId, stageId, difficulty, cancellationToken);

    public Task<IReadOnlyList<AgentProfile>> GetGlobalAgentProfilesAsync(CancellationToken cancellationToken = default) =>
        _inner.GetGlobalAgentProfilesAsync(cancellationToken);

    private void SyncBinding(Workspace workspace)
    {
        if (workspace.Uid == Guid.Empty || string.IsNullOrWhiteSpace(workspace.RepositoryPath))
        {
            return;
        }

        _bindingsStore.UpsertWorkspaceBinding(
            workspace.Uid,
            new WorkspaceMachineBinding
            {
                RepositoryPath = workspace.RepositoryPath.Trim(),
                WslDistribution = string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? null
                    : workspace.WslDistribution.Trim(),
                LastBoundAtUtc = _timeProvider.GetUtcNow()
            });
    }
}
