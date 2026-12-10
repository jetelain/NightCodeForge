using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Coordinates staged pending handoff database swaps across process restarts:
/// 1. Pre-build SQLite + Hangfire file swap (strictly before DI / Hangfire / EF initialization),
/// 2. Post-build workspace binding remapping, stale Hangfire job cleanup, pause state persistence,
///    ownership activation, and staging cleanup (strictly before <c>IOperationsControlService</c> or recovery).
/// </summary>
public static class HandoffStartupCoordinator
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string GetStagingDirectoryPath(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);
        return Path.Combine(Path.GetFullPath(contentRootPath), HandoffConstants.StagingDirectoryName);
    }

    public static string GetPendingMarkerPath(string contentRootPath) =>
        Path.Combine(GetStagingDirectoryPath(contentRootPath), HandoffConstants.PendingApplyMarkerFileName);

    public static string GetPostImportBannerPath(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);
        return Path.Combine(
            Path.GetFullPath(contentRootPath),
            HandoffConstants.ConfigDirectoryName,
            HandoffConstants.PostImportBannerFileName);
    }

    public static void WritePendingMarker(string contentRootPath, HandoffPendingApplyMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        var markerPath = GetPendingMarkerPath(contentRootPath);
        WriteJsonAtomically(markerPath, marker);
    }

    public static HandoffPendingApplyMarker? TryReadPendingMarker(string contentRootPath)
    {
        var markerPath = GetPendingMarkerPath(contentRootPath);
        if (!File.Exists(markerPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(markerPath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new HandoffConfigurationException(markerPath, $"Pending handoff marker '{markerPath}' is empty.");
            }

            return JsonSerializer.Deserialize<HandoffPendingApplyMarker>(json, JsonOptions)
                ?? throw new HandoffConfigurationException(markerPath, $"Pending handoff marker '{markerPath}' deserialized to null.");
        }
        catch (HandoffConfigurationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new HandoffConfigurationException(markerPath, $"Failed to read pending handoff marker '{markerPath}': {ex.Message}", ex);
        }
    }

    public static void WritePostImportBanner(string contentRootPath, HandoffPostImportBannerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var bannerPath = GetPostImportBannerPath(contentRootPath);
        WriteJsonAtomically(bannerPath, state);
    }

    public static HandoffPostImportBannerState? TryReadPostImportBanner(string contentRootPath) =>
        TryReadPostImportBanner(contentRootPath, NullLogger.Instance);

    public static HandoffPostImportBannerState? TryReadPostImportBanner(string contentRootPath, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var bannerPath = GetPostImportBannerPath(contentRootPath);
        if (!File.Exists(bannerPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(bannerPath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<HandoffPostImportBannerState>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Justification: Post-import readiness banner is advisory UI state; fail open with warning if unreadable/corrupt.
            logger.LogWarning(ex, "Ignoring unreadable post-import readiness banner '{BannerPath}'.", bannerPath);
            return null;
        }
    }

    public static void DismissPostImportBanner(string contentRootPath) =>
        DismissPostImportBanner(contentRootPath, NullLogger.Instance);

    public static void DismissPostImportBanner(string contentRootPath, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var bannerPath = GetPostImportBannerPath(contentRootPath);
        TryDeleteFile(bannerPath, logger);
    }

    /// <summary>
    /// Clears any stale pending-apply marker and its validated staged snapshot directory if present
    /// (for example, when an offline CLI direct import supersedes an earlier <c>--stage</c>).
    /// </summary>
    public static void ClearPendingApplyIfPresent(string contentRootPath, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        var markerPath = GetPendingMarkerPath(contentRootPath);
        if (!File.Exists(markerPath))
        {
            return;
        }

        HandoffPendingApplyMarker? marker = null;
        try
        {
            marker = TryReadPendingMarker(contentRootPath);
        }
        catch (HandoffConfigurationException ex)
        {
            logger.LogWarning(ex, "Removing unreadable pending handoff marker '{MarkerPath}' before direct import.", markerPath);
        }

        File.Delete(markerPath);

        if (marker is not null && !string.IsNullOrWhiteSpace(marker.StagedDatabasePath))
        {
            try
            {
                var validatedStagedPath = ResolveValidatedStagedDatabasePath(contentRootPath, marker.StagedDatabasePath);
                CleanupValidatedStagedSnapshot(contentRootPath, validatedStagedPath, logger);
            }
            catch (HandoffSecurityException ex)
            {
                logger.LogWarning(ex, "Skipped cleanup of out-of-bounds staged database path '{StagedPath}'.", marker.StagedDatabasePath);
            }
        }
    }

    /// <summary>
    /// Phase 1 (Pre-Build): If a pending handoff marker exists and Showcase Mode is disabled,
    /// atomically replaces <c>nightcodeforge.db</c> (creating a <c>.pre-handoff-&lt;utc&gt;.bak</c> backup when present)
    /// and clears stale <c>nightcodeforge_hangfire.db</c> + WAL/SHM sidecars before DI/Hangfire open SQLite.
    /// </summary>
    public static async Task<HandoffPendingApplyMarker?> ApplyPendingFileSwapIfPresentAsync(
        string contentRootPath,
        string targetDbConnectionString,
        string? hangfireDbConnectionString,
        bool isShowcaseEnabled,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (isShowcaseEnabled)
        {
            return null;
        }

        var marker = TryReadPendingMarker(contentRootPath);
        if (marker is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(marker.StagedDatabasePath))
        {
            throw new FileNotFoundException(
                "Pending handoff marker is missing a staged SQLite snapshot path.",
                marker.StagedDatabasePath);
        }

        var validatedStagedPath = ResolveValidatedStagedDatabasePath(contentRootPath, marker.StagedDatabasePath);
        if (!File.Exists(validatedStagedPath))
        {
            throw new FileNotFoundException(
                $"Pending handoff marker references missing staged SQLite snapshot '{validatedStagedPath}'.",
                validatedStagedPath);
        }

        logger.LogInformation(
            "Applying staged handoff database snapshot for bundle {BundleId} from '{SourceMachine}'...",
            marker.BundleId,
            marker.SourceMachineName);

        await HandoffDatabaseApplier.ApplyDatabaseFileSwapCoreAsync(
            validatedStagedPath,
            targetDbConnectionString,
            hangfireDbConnectionString,
            logger,
            cancellationToken).ConfigureAwait(false);

        return marker;
    }

    /// <summary>
    /// Phase 2 (Post-Build, Pre-Singleton/Recovery): Applies local <c>machine-bindings.json</c> rows to SQLite,
    /// clears stale Hangfire job IDs, sets <c>Operations.IsPaused</c>, transitions ownership to <c>Active</c>,
    /// writes the post-import checklist banner state, and removes the pending apply marker and staged files.
    /// </summary>
    public static async Task FinalizePendingImportAfterBuildAsync(
        string contentRootPath,
        HandoffPendingApplyMarker marker,
        AppDbContext dbContext,
        IMachineBindingsStore bindingsStore,
        IWorkspacePathResolver pathResolver,
        IInstanceOwnershipStore ownershipStore,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(ownershipStore);
        ArgumentNullException.ThrowIfNull(logger);

        var validatedStagedPath = string.IsNullOrWhiteSpace(marker.StagedDatabasePath)
            ? null
            : ResolveValidatedStagedDatabasePath(contentRootPath, marker.StagedDatabasePath);

        var bindingsDoc = bindingsStore.Load();
        await HandoffDatabaseApplier.ApplyFinalizationMutationsAsync(
            dbContext,
            bindingsDoc.Workspaces,
            pathResolver,
            marker.KeepPaused,
            cancellationToken).ConfigureAwait(false);

        var workspaceCount = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .CountAsync(dbContext.Workspaces, cancellationToken)
            .ConfigureAwait(false);

        ownershipStore.ReclaimOwnership();

        WritePostImportBanner(
            contentRootPath,
            new HandoffPostImportBannerState
            {
                BundleId = marker.BundleId,
                SourceMachineName = marker.SourceMachineName,
                ImportedAtUtc = DateTimeOffset.UtcNow,
                WorkspaceCount = workspaceCount,
                HasLocalRoutingProfiles = marker.HasLocalRoutingProfiles,
                KeptPaused = marker.KeepPaused
            });

        // Fail fast if the pending marker cannot be deleted so we never delete the staged snapshot while the marker remains.
        var markerPath = GetPendingMarkerPath(contentRootPath);
        if (File.Exists(markerPath))
        {
            File.Delete(markerPath);
        }

        if (!string.IsNullOrWhiteSpace(validatedStagedPath))
        {
            CleanupValidatedStagedSnapshot(contentRootPath, validatedStagedPath, logger);
        }

        logger.LogInformation(
            "Finalized pending handoff import for bundle {BundleId} ({WorkspaceCount} workspace(s), KeepPaused={KeepPaused}). Instance ownership is now Active.",
            marker.BundleId,
            workspaceCount,
            marker.KeepPaused);
    }

    private static string ResolveValidatedStagedDatabasePath(string contentRootPath, string stagedDatabasePath)
    {
        if (string.IsNullOrWhiteSpace(stagedDatabasePath))
        {
            throw new HandoffSecurityException("Staged database path cannot be empty.");
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetStagingDirectoryPath(contentRootPath)));
        var fullRootWithSep = fullRoot + Path.DirectorySeparatorChar;
        var fullStaged = Path.GetFullPath(stagedDatabasePath);

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullStaged.StartsWith(fullRootWithSep, pathComparison))
        {
            throw new HandoffSecurityException(
                $"Staged database path '{stagedDatabasePath}' escapes handoff staging directory '{fullRoot}'.");
        }

        HandoffSecurityGuards.EnsureNoReparsePoints(fullRoot, fullStaged);
        return fullStaged;
    }

    private static void CleanupValidatedStagedSnapshot(string contentRootPath, string validatedStagedPath, ILogger logger)
    {
        TryDeleteFile(validatedStagedPath, logger);

        var stagedDir = Path.GetDirectoryName(validatedStagedPath);
        if (string.IsNullOrWhiteSpace(stagedDir))
        {
            return;
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GetStagingDirectoryPath(contentRootPath)));
        var fullRootWithSep = fullRoot + Path.DirectorySeparatorChar;
        var fullStagedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagedDir));
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (fullStagedDir.StartsWith(fullRootWithSep, pathComparison))
        {
            TryDeleteDirectory(fullStagedDir, logger);
        }
    }

    private static void WriteJsonAtomically<T>(string filePath, T payload)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath, NullLogger.Instance);
        }
    }

    private static void TryDeleteFile(string path, ILogger logger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Best-effort cleanup failed for file '{Path}'.", path);
        }
    }

    private static void TryDeleteDirectory(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Best-effort cleanup failed for directory '{Path}'.", path);
        }
    }
}
