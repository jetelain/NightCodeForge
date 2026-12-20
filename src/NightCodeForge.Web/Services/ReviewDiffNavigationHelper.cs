using DiffPlex.DiffBuilder.Model;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Represents a contiguous changed hunk inside a Side-by-Side or Unified diff view.
/// </summary>
public sealed record DiffHunkAnchor(
    int Index,
    int StartRowIndex,
    int EndRowIndex,
    string ElementId);

/// <summary>
/// Pure presentation helpers for Review Room file stepping, hunk anchor indexing,
/// and full-file deep link resolution.
/// </summary>
public static class ReviewDiffNavigationHelper
{
    public const string SideBySideHunkPrefix = "diff-hunk-sbs-";
    public const string UnifiedHunkPrefix = "diff-hunk-uni-";
    public const string RegisterShortcutsJsFunction = "NightCodeForge.registerDiffFileShortcuts";
    public const string DisposeShortcutsJsFunction = "NightCodeForge.disposeDiffFileShortcuts";
    public const string SaveLocalStorageJsFunction = "NightCodeForge.saveLocalStorageItem";
    public const string LoadLocalStorageJsFunction = "NightCodeForge.loadLocalStorageItem";
    public const string ShortcutDirectionPrev = "prev";
    public const string ShortcutDirectionNext = "next";

    /// <summary>
    /// Flattens a hierarchical review file tree in depth-first display order.
    /// </summary>
    public static IReadOnlyList<FileDiffSummary> FlattenFiles(
        IEnumerable<ReviewFileTreeNode>? nodes,
        bool respectExpandedState = false)
    {
        if (nodes == null)
        {
            return Array.Empty<FileDiffSummary>();
        }

        var result = new List<FileDiffSummary>();
        AppendFlattenedFiles(nodes, respectExpandedState, result);
        return result;
    }

    private static void AppendFlattenedFiles(
        IEnumerable<ReviewFileTreeNode> nodes,
        bool respectExpandedState,
        List<FileDiffSummary> output)
    {
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                if (!respectExpandedState || node.IsExpanded)
                {
                    AppendFlattenedFiles(node.Children, respectExpandedState, output);
                }
            }
            else if (node.File != null)
            {
                output.Add(node.File);
            }
        }
    }

    /// <summary>
    /// Returns the index of <paramref name="activeFilePath"/> inside <paramref name="orderedFiles"/>, or -1 if absent.
    /// </summary>
    public static int GetFileIndex(IReadOnlyList<FileDiffSummary>? orderedFiles, string? activeFilePath)
    {
        if (orderedFiles == null || orderedFiles.Count == 0 || string.IsNullOrWhiteSpace(activeFilePath))
        {
            return -1;
        }

        var normalizedTarget = ReviewViewedStateService.NormalizeFilePath(activeFilePath);
        for (var i = 0; i < orderedFiles.Count; i++)
        {
            if (string.Equals(orderedFiles[i].Path, activeFilePath, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < orderedFiles.Count; i++)
        {
            if (string.Equals(
                ReviewViewedStateService.NormalizeFilePath(orderedFiles[i].Path),
                normalizedTarget,
                StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Steps cleanly by <paramref name="delta"/> within <paramref name="orderedFiles"/> without wrapping.
    /// Returns <c>null</c> when stepping past either boundary or when the list is empty.
    /// </summary>
    public static FileDiffSummary? GetAdjacentFile(
        IReadOnlyList<FileDiffSummary>? orderedFiles,
        string? activeFilePath,
        int delta)
    {
        if (orderedFiles == null || orderedFiles.Count == 0 || delta == 0)
        {
            return null;
        }

        var currentIndex = GetFileIndex(orderedFiles, activeFilePath);
        if (currentIndex < 0)
        {
            return null;
        }

        var targetIndex = currentIndex + delta;
        if (targetIndex < 0 || targetIndex >= orderedFiles.Count)
        {
            return null;
        }

        return orderedFiles[targetIndex];
    }

    /// <summary>
    /// Computes contiguous changed hunk anchors for a DiffPlex Side-by-Side diff model.
    /// Treats any row where either Old or New line is not <see cref="ChangeType.Unchanged"/>
    /// (including <see cref="ChangeType.Imaginary"/> padding rows paired with insertions/deletions) as changed.
    /// </summary>
    public static IReadOnlyList<DiffHunkAnchor> ComputeSideBySideHunks(SideBySideDiffModel? model)
    {
        if (model == null)
        {
            return Array.Empty<DiffHunkAnchor>();
        }

        var oldLines = model.OldText?.Lines ?? [];
        var newLines = model.NewText?.Lines ?? [];
        var maxLines = Math.Max(oldLines.Count, newLines.Count);
        if (maxLines == 0)
        {
            return Array.Empty<DiffHunkAnchor>();
        }

        var hunks = new List<DiffHunkAnchor>();
        var inHunk = false;
        var hunkStart = 0;

        for (var i = 0; i < maxLines; i++)
        {
            var oldLine = i < oldLines.Count ? oldLines[i] : null;
            var newLine = i < newLines.Count ? newLines[i] : null;
            var isChanged = (oldLine is { Type: not ChangeType.Unchanged }) ||
                            (newLine is { Type: not ChangeType.Unchanged });

            if (isChanged && !inHunk)
            {
                inHunk = true;
                hunkStart = i;
            }
            else if (!isChanged && inHunk)
            {
                var hunkIndex = hunks.Count;
                hunks.Add(new DiffHunkAnchor(hunkIndex, hunkStart, i - 1, $"{SideBySideHunkPrefix}{hunkIndex}"));
                inHunk = false;
            }
        }

        if (inHunk)
        {
            var hunkIndex = hunks.Count;
            hunks.Add(new DiffHunkAnchor(hunkIndex, hunkStart, maxLines - 1, $"{SideBySideHunkPrefix}{hunkIndex}"));
        }

        return hunks;
    }

    /// <summary>
    /// Computes contiguous changed hunk anchors for a Unified diff sequence of line change types.
    /// </summary>
    public static IReadOnlyList<DiffHunkAnchor> ComputeUnifiedHunks(IEnumerable<ChangeType>? lineTypes)
    {
        if (lineTypes == null)
        {
            return Array.Empty<DiffHunkAnchor>();
        }

        var hunks = new List<DiffHunkAnchor>();
        var inHunk = false;
        var hunkStart = 0;
        var index = 0;

        foreach (var type in lineTypes)
        {
            var isChanged = type != ChangeType.Unchanged;
            if (isChanged && !inHunk)
            {
                inHunk = true;
                hunkStart = index;
            }
            else if (!isChanged && inHunk)
            {
                var hunkIndex = hunks.Count;
                hunks.Add(new DiffHunkAnchor(hunkIndex, hunkStart, index - 1, $"{UnifiedHunkPrefix}{hunkIndex}"));
                inHunk = false;
            }

            index++;
        }

        if (inHunk)
        {
            var hunkIndex = hunks.Count;
            hunks.Add(new DiffHunkAnchor(hunkIndex, hunkStart, index - 1, $"{UnifiedHunkPrefix}{hunkIndex}"));
        }

        return hunks;
    }

    /// <summary>
    /// Builds a row-index lookup map for hunk start anchors.
    /// </summary>
    public static Dictionary<int, DiffHunkAnchor> BuildHunkStartMap(IReadOnlyList<DiffHunkAnchor>? hunks)
    {
        var map = new Dictionary<int, DiffHunkAnchor>();
        if (hunks == null)
        {
            return map;
        }

        foreach (var hunk in hunks)
        {
            map[hunk.StartRowIndex] = hunk;
        }

        return map;
    }

    /// <summary>
    /// Steps cleanly within <c>[0, hunkCount - 1]</c>, returning <c>-1</c> when there are no hunks.
    /// </summary>
    public static int StepHunkIndex(int currentIndex, int hunkCount, int delta)
    {
        if (hunkCount <= 0)
        {
            return -1;
        }

        var clampedCurrent = Math.Clamp(currentIndex, 0, hunkCount - 1);
        return Math.Clamp(clampedCurrent + delta, 0, hunkCount - 1);
    }

    /// <summary>
    /// Builds a full-file <c>/files</c> deep link targeting the task's feature branch
    /// (or base branch for deleted files), returning <c>null</c> when workspace or target branch context is absent.
    /// </summary>
    public static string? BuildFullFileUrl(
        int? workspaceId,
        int? taskId,
        string? featureBranch,
        string? baseBranch,
        FileDiffSummary? file)
    {
        if (file == null || string.IsNullOrWhiteSpace(file.Path) || !workspaceId.HasValue || workspaceId.Value <= 0)
        {
            return null;
        }

        var targetRef = ResolveTargetBranch(featureBranch, baseBranch, file.ChangeType);
        if (string.IsNullOrWhiteSpace(targetRef))
        {
            return null;
        }

        return FileViewerPresentationHelper.BuildFileViewerUrl(
            workspaceId: workspaceId.Value,
            gitRef: targetRef,
            path: file.Path,
            taskId: taskId is > 0 ? taskId : null);
    }

    /// <summary>
    /// Selects the target branch for opening a diffed file: base branch for deleted files, feature branch otherwise.
    /// </summary>
    public static string? ResolveTargetBranch(string? featureBranch, string? baseBranch, FileChangeType changeType)
    {
        var preferred = changeType == FileChangeType.Deleted ? baseBranch : featureBranch;
        return string.IsNullOrWhiteSpace(preferred) ? null : preferred.Trim();
    }
}
