using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Shared UI constants for sandbox customization settings, diagnostics, and handoff deep links.
/// </summary>
public static class SandboxCustomizationUiConstants
{
    public const string MaskedSecretDisplay = "•••••••• (OS Keyring)";
    public const string ReadOnlyBadgeLabel = "Read-Only (:ro)";
    public const string GlobalTabKey = "sandbox-env";
    public const string WorkspaceTabKey = "sandbox-env";
    public const string GlobalScopeQueryValue = "global";
    public const string WorkspaceScopeQueryValue = "workspace";
    public const string GlobalSettingsDeepLink = "/settings?scope=global&tab=sandbox-env";
    public const string CustomEnvCheckName = "Custom Environment Variables";
    public const string CustomEnvLinePrefix = "CUSTOM_ENV";
    public const string CustomEnvSetToken = "SET";
    public const string CustomEnvMissingToken = "MISSING";
    public const string DefaultFallbackAlias = "ref";
    public const string ReferenceAliasSuffix = "-ref";
    public const string ReferenceAliasPrefix = "ref-";

    public static string BuildWorkspaceSettingsDeepLink(int workspaceId) =>
        $"/w/{workspaceId}/settings?scope={WorkspaceScopeQueryValue}&tab={WorkspaceTabKey}";
}

/// <summary>
/// Effective inheritance/override status for an environment variable shown in Workspace Settings.
/// </summary>
public enum SandboxEnvVarBindingStatus
{
    Inherited = 0,
    Overridden = 1,
    OptedOut = 2,
    OptedIn = 3,
    WorkspaceLocal = 4
}

/// <summary>
/// Outcome record returned by <see cref="ISandboxCustomizationUiService"/> mutations without exposing secret material.
/// </summary>
public sealed record SandboxCustomizationActionResult(
    bool Succeeded,
    string? Message = null,
    string? ErrorMessage = null)
{
    public static SandboxCustomizationActionResult Ok(string? message = null) =>
        new(Succeeded: true, Message: message, ErrorMessage: null);

    public static SandboxCustomizationActionResult Fail(string errorMessage) =>
        new(Succeeded: false, Message: null, ErrorMessage: errorMessage);
}

/// <summary>
/// Display badge metadata (label and CSS class) for sandbox customization UI rows.
/// </summary>
public sealed record SandboxCustomizationBadgeInfo(
    string Label,
    string CssClass);

/// <summary>
/// Parsed status entry from an Environment Doctor <c>CUSTOM_ENV</c> diagnostic line (strictly secret-free).
/// </summary>
public sealed record DiagnosticCustomEnvStatusItem(
    string Name,
    bool IsSet);

/// <summary>
/// Secret-safe view model for a global sandbox environment variable or secret definition.
/// <see cref="PlainValue"/> is always <see langword="null"/> when <see cref="IsSecret"/> is <see langword="true"/>.
/// </summary>
public sealed record GlobalSandboxEnvVarRow(
    int Id,
    Guid Uid,
    string Name,
    bool IsSecret,
    string? PlainValue,
    bool IsSecretSet,
    SandboxEnvExposurePolicy ExposurePolicy,
    bool AllowInReadOnlyIdeation,
    string? Description,
    DateTime UpdatedAt);

/// <summary>
/// View model for a global reusable read-only reference mount (<c>/workspace/refs/&lt;alias&gt;</c>).
/// </summary>
public sealed record GlobalSandboxRefMountRow(
    int Id,
    Guid Uid,
    string Alias,
    string VirtualMountPath,
    SandboxReferenceSourceKind SourceKind,
    Guid? TargetWorkspaceUid,
    string? TargetWorkspaceName,
    string? HostDirectoryPath,
    string? MachineBindingOverridePath,
    string EffectiveHostDirectoryPath,
    bool TargetExists,
    string TargetStatusLabel,
    string? Description,
    DateTime UpdatedAt);

/// <summary>
/// View model showing how a global sandbox environment variable applies to the active workspace.
/// </summary>
public sealed record WorkspaceGlobalEnvBindingRow(
    GlobalSandboxEnvVarRow GlobalDefinition,
    SandboxEnvVarBindingStatus Status,
    bool IsEnabledForWorkspace,
    bool HasExplicitBinding,
    bool IsOverriddenByWorkspaceLocal,
    int? WorkspaceOverrideId);

/// <summary>
/// Secret-safe view model for a workspace-local sandbox environment variable or secret definition.
/// <see cref="PlainValue"/> is always <see langword="null"/> when <see cref="IsSecret"/> is <see langword="true"/>.
/// </summary>
public sealed record WorkspaceLocalEnvVarRow(
    int Id,
    Guid Uid,
    string Name,
    bool IsSecret,
    string? PlainValue,
    bool IsSecretSet,
    bool AllowInReadOnlyIdeation,
    bool ShadowsGlobal,
    string? Description,
    DateTime UpdatedAt);

/// <summary>
/// View model for a reference mount effective in the active workspace (either workspace-local or attached global).
/// </summary>
public sealed record WorkspaceRefMountRow(
    int? BindingId,
    int MountId,
    Guid MountUid,
    string Alias,
    string? BaseGlobalAlias,
    string VirtualMountPath,
    SandboxReferenceSourceKind SourceKind,
    bool IsFromGlobal,
    Guid? TargetWorkspaceUid,
    string? TargetWorkspaceName,
    string? HostDirectoryPath,
    string? MachineBindingOverridePath,
    string EffectiveHostDirectoryPath,
    bool TargetExists,
    string TargetStatusLabel,
    string? Description,
    DateTime UpdatedAt);

/// <summary>
/// Candidate workspace item for linking a sibling working clone (<c>clone/</c>).
/// </summary>
public sealed record SiblingWorkspacePickerItem(
    int WorkspaceId,
    Guid WorkspaceUid,
    string Name,
    string SuggestedAlias,
    bool WorkingCloneExists,
    string WorkingClonePath);

/// <summary>
/// Candidate global reference mount item available to attach inside a workspace.
/// </summary>
public sealed record AvailableGlobalRefPickerItem(
    int MountId,
    Guid MountUid,
    string Alias,
    SandboxReferenceSourceKind SourceKind,
    string SourceSummary,
    bool TargetExists,
    bool IsAlreadyAttached,
    string? Description);

/// <summary>
/// Secret-free summary item for the effective sandbox preview table.
/// </summary>
public sealed record EffectiveEnvVarPreviewItem(
    string Name,
    bool IsSecret,
    bool FromGlobal,
    bool IsMissingSecret);

/// <summary>
/// Read-only reference mount item for the effective sandbox preview table.
/// </summary>
public sealed record EffectiveRefMountPreviewItem(
    string Alias,
    string VirtualMountPath,
    SandboxReferenceSourceKind SourceKind,
    bool FromGlobal,
    bool TargetExists);

/// <summary>
/// Side-by-side comparison of effective environment variable names and mounts across Standard and Ideation (-ro).
/// </summary>
public sealed record EffectiveSandboxPreview(
    IReadOnlyList<EffectiveEnvVarPreviewItem> StandardEnvVars,
    IReadOnlyList<EffectiveEnvVarPreviewItem> IdeationEnvVars,
    IReadOnlyList<EffectiveRefMountPreviewItem> ActiveMounts);

/// <summary>
/// Complete UI snapshot for <c>GlobalSandboxCustomizationTab.razor</c>.
/// </summary>
public sealed record GlobalSandboxCustomizationSnapshot(
    bool IsKeyringAvailable,
    IReadOnlyList<GlobalSandboxEnvVarRow> EnvVars,
    IReadOnlyList<GlobalSandboxRefMountRow> ReferenceMounts,
    IReadOnlyList<SiblingWorkspacePickerItem> Workspaces);

/// <summary>
/// Complete UI snapshot for <c>WorkspaceSandboxCustomizationTab.razor</c>.
/// </summary>
public sealed record WorkspaceSandboxCustomizationSnapshot(
    int WorkspaceId,
    Guid WorkspaceUid,
    string WorkspaceName,
    ExecutionMode ExecutionMode,
    bool IsKeyringAvailable,
    IReadOnlyList<WorkspaceGlobalEnvBindingRow> GlobalEnvBindings,
    IReadOnlyList<WorkspaceLocalEnvVarRow> LocalEnvVars,
    IReadOnlyList<WorkspaceRefMountRow> ReferenceMounts,
    IReadOnlyList<SiblingWorkspacePickerItem> SiblingWorkspaces,
    IReadOnlyList<AvailableGlobalRefPickerItem> AvailableGlobalReferences,
    EffectiveSandboxPreview Preview);

public sealed record CreateSandboxEnvVarRequest(
    string Name,
    bool IsSecret,
    string? Value,
    SandboxEnvExposurePolicy ExposurePolicy,
    bool AllowInReadOnlyIdeation,
    string? Description);

public sealed record UpdateSandboxEnvVarRequest(
    int Id,
    string Name,
    string? PlainValue,
    SandboxEnvExposurePolicy ExposurePolicy,
    bool AllowInReadOnlyIdeation,
    string? Description);

public sealed record CreateSandboxRefMountRequest(
    string Alias,
    SandboxReferenceSourceKind SourceKind,
    Guid? TargetWorkspaceUid,
    string? HostDirectoryPath,
    string? Description);

public sealed record UpdateSandboxRefMountRequest(
    int Id,
    string Alias,
    Guid? TargetWorkspaceUid,
    string? HostDirectoryPath,
    string? Description);

/// <summary>
/// Pure presentation helpers mapping sandbox customization enums and states to labels and theme badge classes.
/// </summary>
public static class SandboxCustomizationBadgeHelper
{
    public static SandboxCustomizationBadgeInfo FormatEnvBindingStatus(SandboxEnvVarBindingStatus status) => status switch
    {
        SandboxEnvVarBindingStatus.Inherited => new("Inherited", "badge-teal"),
        SandboxEnvVarBindingStatus.OptedIn => new("Opted In", "badge-teal"),
        SandboxEnvVarBindingStatus.Overridden => new("Overridden", "badge-indigo"),
        SandboxEnvVarBindingStatus.OptedOut => new("Opted Out", "badge-gray"),
        SandboxEnvVarBindingStatus.WorkspaceLocal => new("Workspace Local", "badge-indigo"),
        _ => new(status.ToString(), "badge-gray")
    };

    public static SandboxCustomizationBadgeInfo FormatKeyringStatus(bool isSecretSet) => isSecretSet
        ? new("Keyring Set", "badge-teal")
        : new("Missing in Keyring", "badge-amber");

    public static SandboxCustomizationBadgeInfo FormatExposurePolicy(SandboxEnvExposurePolicy policy) => policy switch
    {
        SandboxEnvExposurePolicy.AllWorkspaces => new("All workspaces", "badge-indigo"),
        _ => new("Opt-in per workspace", "badge-gray")
    };

    public static string FormatSourceKindLabel(SandboxReferenceSourceKind sourceKind, bool isFromGlobal)
    {
        if (isFromGlobal)
        {
            return "Global Ref";
        }

        return sourceKind switch
        {
            SandboxReferenceSourceKind.WorkspaceClone => "Sibling Working Clone",
            SandboxReferenceSourceKind.HostDirectory => "Host Directory",
            _ => sourceKind.ToString()
        };
    }

    public static string FormatScopeKindLabel(SandboxReferenceSourceKind sourceKind) => sourceKind switch
    {
        SandboxReferenceSourceKind.WorkspaceClone => "Sibling Working Clone",
        SandboxReferenceSourceKind.HostDirectory => "Host Directory",
        _ => sourceKind.ToString()
    };
}
