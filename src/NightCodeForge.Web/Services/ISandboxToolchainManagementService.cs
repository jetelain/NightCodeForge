using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Web.Services;

public enum ManagedImageStatus
{
    NotBuilt = 0,
    Ready = 1,
    Stale = 2
}

public enum VolumeStatus
{
    Missing = 0,
    Present = 1,
    Unknown = 2
}

public sealed record ManagedImageInfo(
    string ImageTag,
    string Category,
    ManagedImageStatus Status,
    IReadOnlyList<string> DotnetWorkloads,
    DateTimeOffset? CreatedAtUtc,
    string? SizeDisplay,
    string? ImageId,
    bool CanBuild,
    bool CanRemove);

public sealed record NamedVolumeInfo(
    string VolumeName,
    string ContainerPath,
    string Category,
    VolumeStatus Status,
    bool CanReprovision,
    string? Detail);

public sealed record ContainerCompanionToolStatus(
    string Command,
    string PackageId,
    string StatusLabel,
    bool IsAvailable,
    bool IsImageMissing,
    string Detail);

public sealed record ToolchainActionResult(
    bool Succeeded,
    string Message);

public sealed record SandboxToolchainSnapshot(
    string HostOsDescription,
    string HostArchitecture,
    ContainerRuntimeCapabilities Runtime,
    string ActiveUserMappingStrategy,
    bool AirGappedMode,
    bool UseWsl,
    string? WslDistribution,
    IReadOnlyList<ManagedImageInfo> Images,
    IReadOnlyList<NamedVolumeInfo> Volumes,
    IReadOnlyList<ContainerCompanionToolStatus> CompanionTools,
    string? AgyVersion,
    string? DiagnosticError);

/// <summary>
/// Provides container runtime inspection, managed stack image lifecycle management,
/// named toolchain/cache volume management, and container-native companion tool probing.
/// </summary>
public interface ISandboxToolchainManagementService
{
    Task<SandboxToolchainSnapshot> LoadSnapshotAsync(
        bool clearCache,
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> BuildOrRebuildImageAsync(
        string imageTag,
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> PruneUnusedImagesAsync(
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> ClearVolumeAsync(
        string volumeName,
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> ProvisionAgyAsync(
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> ProvisionAndroidSdkAsync(
        CancellationToken cancellationToken = default);

    Task<ToolchainActionResult> ReprovisionVolumeAsync(
        string volumeName,
        CancellationToken cancellationToken = default);
}
