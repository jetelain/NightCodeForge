using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Repositories;

/// <summary>
/// Persistence contract for two-tier Global and Workspace sandbox environment variable definitions,
/// reference mounts, and workspace-to-global bindings.
/// </summary>
public interface ISandboxCustomizationRepository
{
    Task<IReadOnlyList<SandboxEnvVarDefinition>> GetGlobalEnvVarsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SandboxEnvVarDefinition>> GetWorkspaceEnvVarsAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<SandboxEnvVarDefinition?> GetEnvVarByUidAsync(Guid uid, CancellationToken cancellationToken = default);

    Task<SandboxEnvVarDefinition?> GetEnvVarByIdAsync(int id, CancellationToken cancellationToken = default);

    Task<SandboxEnvVarDefinition> AddEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default);

    Task<SandboxEnvVarDefinition> UpdateEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default);

    Task DeleteEnvVarAsync(int id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkspaceSandboxEnvVarBinding>> GetWorkspaceEnvVarBindingsAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<WorkspaceSandboxEnvVarBinding> UpsertWorkspaceEnvVarBindingAsync(
        int workspaceId,
        int envVarDefinitionId,
        bool isEnabled,
        CancellationToken cancellationToken = default);

    Task DeleteWorkspaceEnvVarBindingAsync(int workspaceId, int envVarDefinitionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SandboxReferenceMount>> GetGlobalReferenceMountsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SandboxReferenceMount>> GetWorkspaceReferenceMountsAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<SandboxReferenceMount?> GetReferenceMountByUidAsync(Guid uid, CancellationToken cancellationToken = default);

    Task<SandboxReferenceMount?> GetReferenceMountByIdAsync(int id, CancellationToken cancellationToken = default);

    Task<SandboxReferenceMount> AddReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default);

    Task<SandboxReferenceMount> UpdateReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default);

    Task DeleteReferenceMountAsync(int id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkspaceSandboxReferenceBinding>> GetWorkspaceReferenceBindingsAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<WorkspaceSandboxReferenceBinding> UpsertWorkspaceReferenceBindingAsync(
        int workspaceId,
        int referenceMountId,
        string? aliasOverride,
        string? descriptionOverride,
        CancellationToken cancellationToken = default);

    Task DeleteWorkspaceReferenceBindingAsync(int workspaceId, int referenceMountId, CancellationToken cancellationToken = default);

    Task<int> DeleteReferenceMountsTargetingWorkspaceAsync(Guid targetWorkspaceUid, CancellationToken cancellationToken = default);
}
