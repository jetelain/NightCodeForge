namespace NightCodeForge.Web.Services;

/// <summary>
/// UI orchestration service encapsulating two-tier sandbox environment variable CRUD,
/// OS keyring secret operations (zero plaintext round-trip), read-only reference mount management,
/// machine-local path overrides, validation, effective tier preview, and cache invalidation/recreation.
/// </summary>
public interface ISandboxCustomizationUiService
{
    Task<GlobalSandboxCustomizationSnapshot> GetGlobalSnapshotAsync(CancellationToken cancellationToken = default);

    Task<WorkspaceSandboxCustomizationSnapshot> GetWorkspaceSnapshotAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> CreateGlobalEnvVarAsync(CreateSandboxEnvVarRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpdateGlobalEnvVarAsync(UpdateSandboxEnvVarRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> DeleteGlobalEnvVarAsync(int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> SetGlobalSecretAsync(int id, string secretValue, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> ClearGlobalSecretAsync(int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> CreateWorkspaceEnvVarAsync(int workspaceId, CreateSandboxEnvVarRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpdateWorkspaceEnvVarAsync(int workspaceId, UpdateSandboxEnvVarRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> DeleteWorkspaceEnvVarAsync(int workspaceId, int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> SetWorkspaceSecretAsync(int workspaceId, int id, string secretValue, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> ClearWorkspaceSecretAsync(int workspaceId, int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> SetWorkspaceGlobalEnvBindingAsync(int workspaceId, int globalEnvVarId, bool isEnabled, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> ResetWorkspaceGlobalEnvBindingAsync(int workspaceId, int globalEnvVarId, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> CreateGlobalReferenceMountAsync(CreateSandboxRefMountRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpdateGlobalReferenceMountAsync(UpdateSandboxRefMountRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> DeleteGlobalReferenceMountAsync(int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> CreateWorkspaceReferenceMountAsync(int workspaceId, CreateSandboxRefMountRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpdateWorkspaceReferenceMountAsync(int workspaceId, UpdateSandboxRefMountRequest request, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> DeleteWorkspaceReferenceMountAsync(int workspaceId, int id, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> AttachGlobalReferenceAsync(int workspaceId, int globalRefMountId, string? aliasOverride, string? descriptionOverride, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpdateGlobalReferenceBindingAsync(int workspaceId, int globalRefMountId, string? aliasOverride, string? descriptionOverride, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> DetachGlobalReferenceAsync(int workspaceId, int globalRefMountId, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> UpsertMachineBindingOverrideAsync(Guid refMountUid, string hostPath, int? workspaceId, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> ClearMachineBindingOverrideAsync(Guid refMountUid, int? workspaceId, CancellationToken cancellationToken = default);

    Task<SandboxCustomizationActionResult> RecreateWorkspaceSandboxAsync(int workspaceId, CancellationToken cancellationToken = default);

    string SuggestAlias(string sourceName);
}
