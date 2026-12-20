using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class ReviewDiffNavigationAndViewedTests
{
    [Fact]
    public void ViewedState_ComputeFingerprint_IsDeterministicAndSensitiveToChanges()
    {
        var fileA = new FileDiffSummary("src/App.cs", FileChangeType.Modified, 2, 1, "old\nline", "new\nline");
        var fileASame = new FileDiffSummary("src/App.cs", FileChangeType.Modified, 2, 1, "old\nline", "new\nline");
        var fileDifferentContent = new FileDiffSummary("src/App.cs", FileChangeType.Modified, 2, 1, "old\nline", "new\nline2");
        var fileDifferentStats = new FileDiffSummary("src/App.cs", FileChangeType.Modified, 3, 1, "old\nline", "new\nline");
        var fileDifferentType = new FileDiffSummary("src/App.cs", FileChangeType.Added, 2, 1, "old\nline", "new\nline");

        Assert.Equal(ReviewViewedStateService.ComputeFingerprint(fileA), ReviewViewedStateService.ComputeFingerprint(fileASame));
        Assert.NotEqual(ReviewViewedStateService.ComputeFingerprint(fileA), ReviewViewedStateService.ComputeFingerprint(fileDifferentContent));
        Assert.NotEqual(ReviewViewedStateService.ComputeFingerprint(fileA), ReviewViewedStateService.ComputeFingerprint(fileDifferentStats));
        Assert.NotEqual(ReviewViewedStateService.ComputeFingerprint(fileA), ReviewViewedStateService.ComputeFingerprint(fileDifferentType));
    }

    [Fact]
    public void ViewedState_TracksPerTaskAndPath_AndAutoInvalidatesWhenFingerprintChanges()
    {
        var service = new ReviewViewedStateService();
        var notifications = 0;
        service.OnViewedStateChanged += () => notifications++;

        var original = new FileDiffSummary(@"src\Core\App.cs", FileChangeType.Modified, 1, 1, "a", "b");
        var normalizedSame = new FileDiffSummary("src/Core/App.cs", FileChangeType.Modified, 1, 1, "a", "b");
        var updatedAfterRerun = new FileDiffSummary("src/Core/App.cs", FileChangeType.Modified, 2, 1, "a", "b\nc");

        Assert.True(service.SetViewed(10, original, true));
        Assert.False(service.SetViewed(10, normalizedSame, true)); // idempotent
        Assert.True(service.IsViewed(10, normalizedSame));
        Assert.False(service.IsViewed(20, normalizedSame)); // isolated by TaskId
        Assert.Equal(1, service.CountViewed(10, new[] { original, normalizedSame }));
        Assert.Equal(1, notifications);

        // Agent re-run modifies the file's diff: viewed flag auto-invalidates.
        Assert.False(service.IsViewed(10, updatedAfterRerun));
        Assert.Equal(2, notifications);

        // Even reverting back to the original content requires re-marking viewed.
        Assert.False(service.IsViewed(10, original));
    }

    [Fact]
    public void ViewedState_InvalidateStaleEntries_RemovesChangedAndDeletedFiles()
    {
        var service = new ReviewViewedStateService();
        var unchanged = new FileDiffSummary("src/A.cs", FileChangeType.Modified, 1, 0, "a", "a\nb");
        var changedV1 = new FileDiffSummary("src/B.cs", FileChangeType.Modified, 1, 0, "x", "y");
        var removed = new FileDiffSummary("src/C.cs", FileChangeType.Added, 1, 0, "", "z");

        service.SetViewed(7, unchanged, true);
        service.SetViewed(7, changedV1, true);
        service.SetViewed(7, removed, true);

        var changedV2 = new FileDiffSummary("src/B.cs", FileChangeType.Modified, 1, 0, "x", "y2");
        var invalidatedCount = service.InvalidateStaleEntries(7, new[] { unchanged, changedV2 });

        Assert.Equal(2, invalidatedCount);
        Assert.True(service.IsViewed(7, unchanged));
        Assert.False(service.IsViewed(7, changedV2));
        Assert.False(service.IsViewed(7, removed));
    }

    [Fact]
    public void ViewedState_ExportImportJson_RoundTripsAndIgnoresMalformedPayload()
    {
        var source = new ReviewViewedStateService();
        var file = new FileDiffSummary("src/Service.cs", FileChangeType.Modified, 3, 1, "old", "new");
        source.SetViewed(42, file, true);

        var json = source.ExportTaskStateJson(42);
        var target = new ReviewViewedStateService();

        Assert.False(target.ImportTaskStateJson(42, "{not-valid-json"));
        Assert.False(target.ImportTaskStateJson(42, null));
        Assert.False(target.ImportTaskStateJson(42, new string('a', ReviewViewedStateService.MaxStorageJsonLength + 1)));
        Assert.False(target.ImportTaskStateJson(42, "{\"src/Null.cs\":null}"));
        Assert.False(target.HasViewedEntries(42));
        Assert.True(target.ImportTaskStateJson(42, json));
        Assert.True(target.HasViewedEntries(42));
        Assert.True(target.IsViewed(42, file));
        Assert.Equal(1, target.CountViewed(42, new[] { file }));
    }

    [Fact]
    public void ViewedState_UsesConsistentOrdinalCaseSensitivity()
    {
        var service = new ReviewViewedStateService();
        var upper = new FileDiffSummary("src/App.cs", FileChangeType.Modified, 1, 0, "a", "b");
        var lower = new FileDiffSummary("src/app.cs", FileChangeType.Modified, 1, 0, "a", "b");

        service.SetViewed(15, upper, true);
        Assert.True(service.IsViewed(15, upper));
        Assert.False(service.IsViewed(15, lower));
        Assert.Equal(1, service.CountViewed(15, new[] { upper, lower }));

        // Removing only lower does not invalidate upper
        Assert.Equal(1, service.InvalidateStaleEntries(15, new[] { lower }));
        Assert.False(service.HasViewedEntries(15));
    }

    [Fact]
    public void ComputeSideBySideHunks_HandlesDeletedOnlyAndUnchangedFiles()
    {
        var unchangedModel = new SideBySideDiffBuilder(new Differ()).BuildDiffModel("a\nb", "a\nb");
        Assert.Empty(ReviewDiffNavigationHelper.ComputeSideBySideHunks(unchangedModel));

        var deletedModel = new SideBySideDiffBuilder(new Differ()).BuildDiffModel("keep\nremoved 1\nremoved 2\nend", "keep\nend");
        Assert.Contains(deletedModel.NewText.Lines, l => l.Type == ChangeType.Imaginary);

        var hunks = ReviewDiffNavigationHelper.ComputeSideBySideHunks(deletedModel);
        Assert.Single(hunks);
        Assert.Equal(1, hunks[0].StartRowIndex);
        Assert.Equal(2, hunks[0].EndRowIndex);
    }

    [Fact]
    public void ComputeUnifiedHunks_HandlesNullAndTrailingHunk()
    {
        Assert.Empty(ReviewDiffNavigationHelper.ComputeUnifiedHunks(null));

        var hunks = ReviewDiffNavigationHelper.ComputeUnifiedHunks(new[]
        {
            ChangeType.Unchanged,
            ChangeType.Unchanged,
            ChangeType.Deleted,
            ChangeType.Inserted
        });

        Assert.Single(hunks);
        Assert.Equal(new DiffHunkAnchor(0, 2, 3, "diff-hunk-uni-0"), hunks[0]);
    }

    [Fact]
    public void FlattenFiles_RespectsExpandedStateAndTreeOrder()
    {
        var files = new[]
        {
            new FileDiffSummary("src/B/Two.cs", FileChangeType.Modified, 1, 0, "", "2"),
            new FileDiffSummary("src/A/One.cs", FileChangeType.Modified, 1, 0, "", "1"),
            new FileDiffSummary("README.md", FileChangeType.Modified, 1, 0, "", "readme")
        };

        var tree = ReviewFileTreeBuilder.BuildTree(files);
        var allFlattened = ReviewDiffNavigationHelper.FlattenFiles(tree, respectExpandedState: true);
        Assert.Equal(new[] { "src/A/One.cs", "src/B/Two.cs", "README.md" }, allFlattened.Select(f => f.Path));

        // Collapse src directory (first node in sorted tree)
        var srcDir = tree.First(n => n.IsDirectory);
        srcDir.IsExpanded = false;

        var visibleOnly = ReviewDiffNavigationHelper.FlattenFiles(tree, respectExpandedState: true);
        Assert.Equal(new[] { "README.md" }, visibleOnly.Select(f => f.Path));

        var ignoringCollapse = ReviewDiffNavigationHelper.FlattenFiles(tree, respectExpandedState: false);
        Assert.Equal(3, ignoringCollapse.Count);
    }

    [Fact]
    public void GetAdjacentFile_IsBoundedAtEdges()
    {
        var ordered = new[]
        {
            new FileDiffSummary("a.cs", FileChangeType.Modified, 1, 0, "", "a"),
            new FileDiffSummary("b.cs", FileChangeType.Modified, 1, 0, "", "b"),
            new FileDiffSummary("c.cs", FileChangeType.Modified, 1, 0, "", "c")
        };

        Assert.Null(ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "a.cs", -1));
        Assert.Equal("b.cs", ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "a.cs", 1)?.Path);
        Assert.Equal("a.cs", ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "b.cs", -1)?.Path);
        Assert.Equal("c.cs", ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "b.cs", 1)?.Path);
        Assert.Null(ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "c.cs", 1));
        Assert.Null(ReviewDiffNavigationHelper.GetAdjacentFile(ordered, "missing.cs", 1));
        Assert.Null(ReviewDiffNavigationHelper.GetAdjacentFile(Array.Empty<FileDiffSummary>(), "a.cs", 1));
    }

    [Fact]
    public void ComputeSideBySideHunks_HandlesImaginaryPaddingRowsAndMultipleHunks()
    {
        var oldText = string.Join('\n', new[]
        {
            "line 1",
            "line 2",
            "line 3",
            "line 4",
            "line 5",
            "line 6",
            "line 7",
            "line 8"
        });
        var newText = string.Join('\n', new[]
        {
            "line 1",
            "line 2",
            "inserted A",
            "inserted B",
            "line 3",
            "line 4",
            "line 5",
            "line 6",
            "line 7 modified",
            "line 8"
        });

        var model = new SideBySideDiffBuilder(new Differ()).BuildDiffModel(oldText, newText);

        // Sanity check: DiffPlex inserts Imaginary padding lines on the Old side for pure insertions.
        Assert.Contains(model.OldText.Lines, l => l.Type == ChangeType.Imaginary);

        var hunks = ReviewDiffNavigationHelper.ComputeSideBySideHunks(model);

        Assert.Equal(2, hunks.Count);
        Assert.Equal("diff-hunk-sbs-0", hunks[0].ElementId);
        Assert.Equal("diff-hunk-sbs-1", hunks[1].ElementId);
        Assert.Equal(2, hunks[0].StartRowIndex);
        Assert.Equal(3, hunks[0].EndRowIndex);
        Assert.True(hunks[1].StartRowIndex > hunks[0].EndRowIndex + 1);
    }

    [Fact]
    public void ComputeUnifiedHunks_GroupsContiguousChangedLinesAndReturnsEmptyWhenUnchanged()
    {
        Assert.Empty(ReviewDiffNavigationHelper.ComputeUnifiedHunks(new[] { ChangeType.Unchanged, ChangeType.Unchanged }));

        var lineTypes = new[]
        {
            ChangeType.Unchanged,
            ChangeType.Deleted,
            ChangeType.Inserted,
            ChangeType.Unchanged,
            ChangeType.Unchanged,
            ChangeType.Modified,
            ChangeType.Unchanged
        };

        var hunks = ReviewDiffNavigationHelper.ComputeUnifiedHunks(lineTypes);

        Assert.Equal(2, hunks.Count);
        Assert.Equal(new DiffHunkAnchor(0, 1, 2, "diff-hunk-uni-0"), hunks[0]);
        Assert.Equal(new DiffHunkAnchor(1, 5, 5, "diff-hunk-uni-1"), hunks[1]);

        Assert.Equal(-1, ReviewDiffNavigationHelper.StepHunkIndex(0, 0, 1));
        Assert.Equal(0, ReviewDiffNavigationHelper.StepHunkIndex(0, 2, -1));
        Assert.Equal(1, ReviewDiffNavigationHelper.StepHunkIndex(0, 2, 1));
        Assert.Equal(1, ReviewDiffNavigationHelper.StepHunkIndex(1, 2, 1));
    }

    [Fact]
    public void BuildFullFileUrl_SelectsFeatureBranchForModifiedAndBaseBranchForDeleted()
    {
        var modified = new FileDiffSummary("src/Core/Parser.cs", FileChangeType.Modified, 4, 2, "old", "new");
        var deleted = new FileDiffSummary("src/Core/Obsolete.cs", FileChangeType.Deleted, 0, 10, "old", "");

        var modifiedUrl = ReviewDiffNavigationHelper.BuildFullFileUrl(
            workspaceId: 3,
            taskId: 88,
            featureBranch: "feature/task-88",
            baseBranch: "main",
            file: modified);

        Assert.Equal("/w/3/files?ref=feature%2Ftask-88&path=src%2FCore%2FParser.cs&taskId=88", modifiedUrl);

        var deletedUrl = ReviewDiffNavigationHelper.BuildFullFileUrl(
            workspaceId: 3,
            taskId: 88,
            featureBranch: "feature/task-88",
            baseBranch: "main",
            file: deleted);

        Assert.Equal("/w/3/files?ref=main&path=src%2FCore%2FObsolete.cs&taskId=88", deletedUrl);

        Assert.Null(ReviewDiffNavigationHelper.BuildFullFileUrl(null, 88, "feature/task-88", "main", modified));
        Assert.Null(ReviewDiffNavigationHelper.BuildFullFileUrl(3, 88, null, "main", modified));
        Assert.Null(ReviewDiffNavigationHelper.BuildFullFileUrl(3, 88, "feature/task-88", null, deleted));
    }
}
