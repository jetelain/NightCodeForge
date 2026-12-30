using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Tailscale;

namespace NightCodeForge.Web.Services;

public enum HandoffWorkspaceGitHealth
{
    Clean = 0,
    Dirty = 1,
    MissingOrInvalid = 2
}

public sealed record HandoffExportWorkspaceItem(
    int WorkspaceId,
    Guid WorkspaceUid,
    string Name,
    string RepositoryPath,
    HandoffWorkspaceGitHealth GitHealth,
    int UncommittedFileCount,
    int AttachmentCount,
    string? DiagnosticError);

public sealed record HandoffExportPageSnapshot(
    InstanceOwnershipRecord Ownership,
    HandoffPreflightReport Preflight,
    IReadOnlyList<HandoffExportWorkspaceItem> Workspaces,
    TaildropAvailability Taildrop);

public enum HandoffExportDeliveryMode
{
    LocalDownload = 0,
    TaildropPeer = 1
}

public sealed record HandoffWebExportRequest(
    HandoffExportDeliveryMode DeliveryMode,
    string? TaildropPeerTarget,
    HandoffDirtyTreePolicy DefaultDirtyTreePolicy,
    IReadOnlyDictionary<Guid, HandoffDirtyTreePolicy> PerWorkspacePolicies,
    bool IsBackupOnly);

public sealed record HandoffWebExportResult(
    HandoffExportResult ExportResult,
    string DownloadUrl,
    string? TaildropTargetPeer,
    bool TailscaleRouteReleased);

public sealed record HandoffImportWorkspaceRow(
    HandoffWorkspaceManifest ManifestWorkspace,
    HandoffWorkspaceBindingPlan BindingPlan,
    string RepositoryPathInput,
    bool RequiresWsl,
    string? WslDistribution,
    bool TargetDirectoryExists,
    bool TargetIsGitRepo,
    bool TargetHasDirtyChanges,
    int TargetUncommittedCount);

public sealed record HandoffImportPlanSnapshot(
    string BundlePath,
    HandoffImportPlan Plan,
    IReadOnlyList<HandoffImportWorkspaceRow> WorkspaceRows,
    MachineBindingsDocument CurrentBindings,
    string? DefaultWslDistribution);

public sealed record HandoffWebImportRequest(
    string BundlePath,
    string? DefaultRepositoryRoot,
    bool AutoBindUsingDiscovery,
    IReadOnlyDictionary<Guid, WorkspaceMachineBinding> WorkspaceBindings,
    bool AllowOverwriteActiveNonEmpty,
    bool AllowDirtyTargetOverwrite,
    bool KeepPausedAfterImport,
    MachineRoutingTargetOverride? RequestedRoutingTargetOverride);

public enum HandoffImportRestartOutcome
{
    SupervisedAutoRestart = 0,
    ManualRestartRequired = 1
}

public sealed record HandoffDatabaseConnections(
    string DefaultConnectionString,
    string HangfireConnectionString);

public sealed record HandoffWebImportExecutionResult(
    HandoffImportResult ImportResult,
    HandoffImportRestartOutcome RestartOutcome,
    string StagedMarkerPath,
    string CurrentBootId);

public enum ReadinessCheckSeverity
{
    Pass = 0,
    Warning = 1,
    Fail = 2
}

public sealed record HandoffReadinessCheckItem(
    string Title,
    ReadinessCheckSeverity Severity,
    string Summary,
    string? Detail = null);

public sealed record HandoffMissingSandboxSecretItem(
    Guid DefinitionUid,
    string Name,
    NightCodeForge.Core.Security.SandboxSecretScope Scope,
    Guid? WorkspaceUid,
    int? WorkspaceId,
    string? WorkspaceName,
    string? Description,
    string SettingsDeepLink);

public sealed record HandoffSandboxReadinessDetails(
    IReadOnlyList<HandoffMissingSandboxSecretItem> MissingSecrets,
    IReadOnlyList<UnboundHostReferenceMountReadinessItem> UnboundHostReferenceMounts)
{
    public bool IsReady => MissingSecrets.Count == 0 && UnboundHostReferenceMounts.Count == 0;
}

public sealed record HandoffReadinessReport(
    HandoffPostImportBannerState BannerState,
    IReadOnlyList<HandoffReadinessCheckItem> Checks,
    bool IsOperationsPaused,
    HandoffSandboxReadinessDetails? SandboxDetails = null);
