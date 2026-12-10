using System.Text.Json.Serialization;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Deterministic staging marker written when a handoff bundle is staged for atomic swap on next boot.
/// </summary>
public sealed record HandoffPendingApplyMarker
{
    [JsonPropertyName("bundleId")]
    public Guid BundleId { get; init; }

    [JsonPropertyName("stagedDatabasePath")]
    public string StagedDatabasePath { get; init; } = string.Empty;

    [JsonPropertyName("keepPaused")]
    public bool KeepPaused { get; init; } = true;

    [JsonPropertyName("sourceMachineName")]
    public string SourceMachineName { get; init; } = string.Empty;

    [JsonPropertyName("bundleCreatedAtUtc")]
    public DateTimeOffset BundleCreatedAtUtc { get; init; }

    [JsonPropertyName("stagedAtUtc")]
    public DateTimeOffset StagedAtUtc { get; init; }

    [JsonPropertyName("workspaceCount")]
    public int WorkspaceCount { get; init; }

    [JsonPropertyName("hasLocalRoutingProfiles")]
    public bool HasLocalRoutingProfiles { get; init; }
}

/// <summary>
/// Dismissible post-import readiness checklist banner marker persisted in <c>config/handoff-post-import.json</c>.
/// </summary>
public sealed record HandoffPostImportBannerState
{
    [JsonPropertyName("bundleId")]
    public Guid BundleId { get; init; }

    [JsonPropertyName("sourceMachineName")]
    public string SourceMachineName { get; init; } = string.Empty;

    [JsonPropertyName("importedAtUtc")]
    public DateTimeOffset ImportedAtUtc { get; init; }

    [JsonPropertyName("workspaceCount")]
    public int WorkspaceCount { get; init; }

    [JsonPropertyName("hasLocalRoutingProfiles")]
    public bool HasLocalRoutingProfiles { get; init; }

    [JsonPropertyName("keptPaused")]
    public bool KeptPaused { get; init; }
}
