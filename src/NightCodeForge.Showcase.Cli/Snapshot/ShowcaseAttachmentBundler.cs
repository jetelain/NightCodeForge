using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Materializes retained <see cref="TaskAttachment"/> files (including symlinked attachments)
/// into <c>&lt;bundle&gt;/attachments/wks/{workspaceId}/...</c>, neutralizes machine-specific
/// <see cref="TaskAttachment.SourceRef"/> paths, scrubs copied plaintext attachments, and writes
/// post-scrub/post-reanchor workspace manifests.
/// </summary>
public static class ShowcaseAttachmentBundler
{
    private const string UserProfileConfigDirName = ".nightcodeforge";
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { WriteIndented = true };

    public static async Task BundleAttachmentFilesAsync(
        AppDbContext db,
        string bundleDirectory,
        string? explicitAttachmentsDir,
        Action<string> logWarning,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(logWarning);

        var bundleAttachmentsRoot = Path.Combine(
            Path.GetFullPath(bundleDirectory),
            ShowcaseOptions.DefaultAttachmentsDirectoryName);
        if (Directory.Exists(bundleAttachmentsRoot))
        {
            Directory.Delete(bundleAttachmentsRoot, recursive: true);
        }

        var attachments = await db.TaskAttachments
            .OrderBy(a => a.WorkspaceId)
            .ThenBy(a => a.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (attachments.Count == 0)
        {
            return;
        }

        foreach (var attachment in attachments)
        {
            var destWorkspaceDir = Path.Combine(
                bundleAttachmentsRoot,
                ShowcaseOptions.WorkspaceAttachmentsSegment,
                attachment.WorkspaceId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(destWorkspaceDir);

            // 1. Copy primary file (materializing symlink target when IsSymlink == true)
            var destPrimaryPath = ResolveContainedPath(destWorkspaceDir, attachment.RelativePath, "TaskAttachment.RelativePath");
            var primarySource = ResolveSourceAttachmentFile(attachment, attachment.RelativePath, explicitAttachmentsDir, isPrimary: true);
            if (primarySource != null && File.Exists(primarySource))
            {
                await CopyMaterializedFileSafeAsync(primarySource, destPrimaryPath, attachment.Id, logWarning, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                logWarning($"Attachment #{attachment.Id} ('{attachment.RelativePath}') source file was not found on host; keeping DB metadata.");
            }

            // 2. Copy companion markdown file if present
            if (!string.IsNullOrWhiteSpace(attachment.MarkdownPath))
            {
                var destMdPath = ResolveContainedPath(destWorkspaceDir, attachment.MarkdownPath, "TaskAttachment.MarkdownPath");
                var mdSource = ResolveSourceAttachmentFile(attachment, attachment.MarkdownPath, explicitAttachmentsDir, isPrimary: false);
                if (mdSource != null && File.Exists(mdSource))
                {
                    await CopyMaterializedFileSafeAsync(mdSource, destMdPath, attachment.Id, logWarning, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    logWarning($"Attachment #{attachment.Id} companion markdown ('{attachment.MarkdownPath}') was not found on host.");
                }
            }

            // 3. Materialize & sanitize DB metadata
            attachment.IsSymlink = false;
            var safeLeaf = Path.GetFileName(attachment.RelativePath.Replace('\\', '/'));
            attachment.SourceRef = string.IsNullOrWhiteSpace(safeLeaf) ? attachment.Slug : safeLeaf;
        }
    }

    /// <summary>
    /// Scrubs copied plaintext attachment files and writes normalized <c>manifest.json</c> files
    /// using post-scrub, post-reanchor <see cref="TaskAttachment"/> metadata.
    /// </summary>
    public static async Task ScrubBundledFilesAndWriteManifestsAsync(
        AppDbContext db,
        string bundleDirectory,
        ShowcaseRecipe recipe,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(recipe);

        var attachments = await db.TaskAttachments
            .OrderBy(a => a.WorkspaceId)
            .ThenBy(a => a.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (attachments.Count == 0)
        {
            return;
        }

        var bundleAttachmentsRoot = Path.Combine(
            Path.GetFullPath(bundleDirectory),
            ShowcaseOptions.DefaultAttachmentsDirectoryName);

        var manifestEntriesByWorkspace = new Dictionary<int, List<AttachmentManifestEntry>>();

        foreach (var attachment in attachments)
        {
            var wsDir = Path.Combine(
                bundleAttachmentsRoot,
                ShowcaseOptions.WorkspaceAttachmentsSegment,
                attachment.WorkspaceId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(wsDir);

            var destPrimaryPath = ResolveContainedPath(wsDir, attachment.RelativePath, "TaskAttachment.RelativePath");
            if (File.Exists(destPrimaryPath))
            {
                var changed = await ShowcaseScrubber.ScrubPlaintextFileAsync(destPrimaryPath, recipe, cancellationToken)
                    .ConfigureAwait(false);
                if (changed)
                {
                    var bytes = await File.ReadAllBytesAsync(destPrimaryPath, cancellationToken).ConfigureAwait(false);
                    attachment.SizeBytes = bytes.Length;
                    attachment.Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                }
            }

            if (!string.IsNullOrWhiteSpace(attachment.MarkdownPath))
            {
                var destMdPath = ResolveContainedPath(wsDir, attachment.MarkdownPath, "TaskAttachment.MarkdownPath");
                if (File.Exists(destMdPath))
                {
                    await ShowcaseScrubber.ScrubPlaintextFileAsync(destMdPath, recipe, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (!manifestEntriesByWorkspace.TryGetValue(attachment.WorkspaceId, out var entries))
            {
                entries = new List<AttachmentManifestEntry>();
                manifestEntriesByWorkspace[attachment.WorkspaceId] = entries;
            }
            entries.Add(AttachmentManifestEntry.FromDomain(attachment));
        }

        var updatedAtUtc = referenceNowUtc.Kind == DateTimeKind.Utc
            ? referenceNowUtc
            : DateTime.SpecifyKind(referenceNowUtc, DateTimeKind.Utc);

        foreach (var (wsId, entries) in manifestEntriesByWorkspace)
        {
            var wsDir = Path.Combine(
                bundleAttachmentsRoot,
                ShowcaseOptions.WorkspaceAttachmentsSegment,
                wsId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(wsDir);

            var manifest = new AttachmentManifest
            {
                WorkspaceId = wsId,
                UpdatedAt = updatedAtUtc,
                Attachments = entries
            };
            var manifestPath = Path.Combine(wsDir, AttachmentConstants.ManifestFileName);
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal static string ResolveContainedPath(string baseDirectory, string relativePath, string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ShowcaseCliException($"Invalid empty attachment path in '{fieldName}'.");
        }

        var trimmed = relativePath.Trim();
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new ShowcaseCliException($"Attachment path traversal / rooted path rejected in '{fieldName}': '{relativePath}'.");
        }

        var normalized = NormalizeRelativeOsPath(trimmed);
        var fullBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(Path.Combine(baseDirectory, normalized));

        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullTarget.StartsWith(fullBase, comparison))
        {
            throw new ShowcaseCliException($"Attachment path '{relativePath}' escapes target directory '{baseDirectory}'.");
        }

        return fullTarget;
    }

    private static string? ResolveSourceAttachmentFile(
        TaskAttachment attachment,
        string relativePath,
        string? explicitAttachmentsDir,
        bool isPrimary)
    {
        // For symlinked primary attachments, resolve the host-readable SourceRef first so Windows hosts
        // never traverse broken/POSIX symlinks under WSL folders.
        if (isPrimary && attachment.IsSymlink && !string.IsNullOrWhiteSpace(attachment.SourceRef))
        {
            var readableSource = AttachmentHostPathResolver.ResolveHostReadableSourceRef(attachment.SourceRef, pathResolver: null);
            if (!string.IsNullOrWhiteSpace(readableSource) && File.Exists(readableSource))
            {
                return readableSource;
            }
        }

        var wsSegment = attachment.WorkspaceId.ToString(CultureInfo.InvariantCulture);
        var candidateDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitAttachmentsDir))
        {
            candidateDirs.Add(Path.Combine(explicitAttachmentsDir, ShowcaseOptions.WorkspaceAttachmentsSegment, wsSegment));
            candidateDirs.Add(Path.Combine(explicitAttachmentsDir, wsSegment));
            candidateDirs.Add(explicitAttachmentsDir);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidateDirs.Add(Path.Combine(userProfile, UserProfileConfigDirName, ShowcaseOptions.WorkspaceAttachmentsSegment, wsSegment, AttachmentConstants.AttachmentsDirectoryName));
        }

        foreach (var dir in candidateDirs)
        {
            if (Path.IsPathRooted(relativePath))
            {
                continue;
            }

            var fullBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
            var directCandidate = Path.GetFullPath(Path.Combine(dir, NormalizeRelativeOsPath(relativePath)));
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (directCandidate.StartsWith(fullBase, comparison) && File.Exists(directCandidate))
            {
                return directCandidate;
            }

            var resolved = AttachmentHostPathResolver.EnumerateReadableAttachmentPaths(
                attachment,
                dir,
                pathResolver: null,
                readPrimaryFile: isPrimary);
            if (resolved.Count > 0)
            {
                return resolved[0];
            }
        }

        return null;
    }

    private static async Task CopyMaterializedFileSafeAsync(
        string sourcePath,
        string destinationPath,
        int attachmentId,
        Action<string> logWarning,
        CancellationToken cancellationToken)
    {
        var destParent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destParent))
        {
            Directory.CreateDirectory(destParent);
        }

        try
        {
            var info = new FileInfo(sourcePath);
            var resolvedSource = info.LinkTarget != null
                ? (info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? sourcePath)
                : sourcePath;

            await using var input = new FileStream(resolvedSource, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logWarning($"Could not materialize attachment #{attachmentId} from '{sourcePath}': {ex.Message}");
        }
    }

    private static string NormalizeRelativeOsPath(string relativePath) =>
        relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
}
