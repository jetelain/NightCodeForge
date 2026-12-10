namespace NightCodeForge.Core.Handoff;

public enum HandoffDirtyTreePolicy
{
    IncludeAsPatch = 0,
    CommittedOnly = 1,
    AbortOnDirty = 2
}

public enum HandoffBlockerCode
{
    OperationsNotPaused = 0,
    ActiveWorkerTasks = 1,
    HangfireInferenceJobProcessing = 2,
    ActiveIdeationTurn = 3,
    DirtyTaskWorktree = 4
}

public sealed record HandoffBlocker(
    HandoffBlockerCode Code,
    string Component,
    string Message,
    IReadOnlyList<string>? Details = null);

public sealed record DirtyWorktreeInfo(
    int WorkspaceId,
    Guid WorkspaceUid,
    int TaskId,
    string WorktreePath,
    string Summary);

public sealed record HandoffPreflightReport(
    bool IsReady,
    bool IsPaused,
    IReadOnlyList<int> ActiveWorkerTaskIds,
    IReadOnlyList<string> ProcessingInferenceJobIds,
    bool HasActiveIdeationTurn,
    IReadOnlyList<DirtyWorktreeInfo> DirtyTaskWorktrees,
    IReadOnlyList<HandoffBlocker> Blockers);

public enum TargetDatabaseState
{
    NoDatabase = 0,
    FreshEmptyDatabase = 1,
    NonEmptyDatabase = 2
}

public sealed record TargetDatabaseClassification(
    TargetDatabaseState State,
    string DatabasePath,
    int WorkspaceCount,
    int TaskCount,
    InstanceOwnershipState OwnershipState,
    bool RequiresOverwriteConfirmation);

/// <summary>
/// Optional delta hints (used by P2P incremental transport in Step 12.52C)
/// allowing the bundle engine to omit already-present Git commits and attachment blobs.
/// </summary>
public sealed record HandoffDeltaFilter(
    IReadOnlyDictionary<Guid, IReadOnlySet<string>>? KnownHostCommitsByWorkspace = null,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>>? KnownCloneCommitsByWorkspace = null,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>>? KnownAttachmentSha256ByWorkspace = null);

public sealed record HandoffExportRequest(
    string OutputBundlePath,
    HandoffDirtyTreePolicy DefaultDirtyTreePolicy = HandoffDirtyTreePolicy.IncludeAsPatch,
    IReadOnlyDictionary<Guid, HandoffDirtyTreePolicy>? PerWorkspaceDirtyTreePolicies = null,
    bool IsBackupOnly = false,
    string? TargetPeerLabel = null,
    HandoffDeltaFilter? DeltaFilter = null);

public sealed record HandoffExportResult(
    string BundlePath,
    Guid BundleId,
    string BundleSha256,
    long BundleSizeBytes,
    HandoffManifest Manifest,
    bool EnteredStandby);

public enum HandoffWorkspaceBindingResolutionKind
{
    Unresolved = 0,
    ExistingBinding = 1,
    AutoMatchedLocalRepository = 2,
    CreateAndCloneFromBundle = 3,
    ManualOverride = 4
}

public sealed record HandoffWorkspaceBindingPlan(
    Guid WorkspaceUid,
    string WorkspaceName,
    HandoffWorkspaceBindingResolutionKind ResolutionKind,
    WorkspaceMachineBinding? ResolvedBinding,
    string? ErrorMessage = null);

public sealed record HandoffImportPlan(
    HandoffManifest Manifest,
    TargetDatabaseClassification DatabaseClassification,
    IReadOnlyList<HandoffWorkspaceBindingPlan> WorkspacePlans,
    bool IsSchemaCompatible,
    string? SchemaCompatibilityError)
{
    public bool HasUnresolvedBindings => WorkspacePlans.Any(p =>
        p.ResolutionKind == HandoffWorkspaceBindingResolutionKind.Unresolved || p.ResolvedBinding == null);
}

public sealed record HandoffImportRequest(
    string BundlePath,
    IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? WorkspaceBindingsOverride = null,
    string? DefaultRepositoryRootOverride = null,
    bool AutoBindUsingDiscovery = false,
    bool AllowOverwriteActiveNonEmpty = false,
    bool AllowDirtyTargetOverwrite = false,
    bool KeepPausedAfterImport = true,
    bool StageOnly = false);

public sealed record HandoffImportResult(
    Guid BundleId,
    HandoffManifest Manifest,
    TargetDatabaseClassification DatabaseClassification,
    IReadOnlyDictionary<Guid, WorkspaceMachineBinding> AppliedBindings,
    bool DatabaseSwapped,
    string? StagedDatabasePath,
    string? BackupDatabasePath);
