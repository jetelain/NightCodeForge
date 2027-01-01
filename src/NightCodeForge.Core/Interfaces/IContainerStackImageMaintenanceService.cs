namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Describes a single <c>ncf-stack-*</c> container image evaluated during orphan diagnostics or pruning.
/// </summary>
public sealed record StackImageEntry(
    string ImageTag,
    string ImageId,
    long SizeBytes,
    string? CreatedAt,
    bool IsReferencedByContainer,
    bool IsProtectedTarget,
    string? ProtectionReason);

/// <summary>
/// Result of scanning and optionally pruning orphaned <c>ncf-stack-*</c> container images.
/// </summary>
public sealed record StackImagePruneResult(
    bool DryRun,
    int TotalStackImages,
    int KeptCount,
    int CandidateCount,
    int RemovedCount,
    long ReclaimableBytes,
    long ReclaimedBytes,
    IReadOnlyList<StackImageEntry> Candidates,
    IReadOnlyList<StackImageEntry> Kept,
    IReadOnlyList<string> RemovedImageTags);

/// <summary>
/// Host-side service for inspecting and safely pruning superseded <c>ncf-stack-*</c> container images.
/// </summary>
public interface IContainerStackImageMaintenanceService
{
    /// <summary>
    /// Scans all local <c>ncf-stack-*</c> images, excludes those referenced by any running or stopped container
    /// or matching any registered workspace's / active task's computed target stack image tag, and optionally removes
    /// the remaining orphaned images when <paramref name="dryRun"/> is <see langword="false"/>.
    /// </summary>
    Task<StackImagePruneResult> PruneStackImagesAsync(
        bool dryRun,
        CancellationToken cancellationToken = default);
}
