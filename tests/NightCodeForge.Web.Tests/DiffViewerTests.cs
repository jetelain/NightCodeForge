using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Web.Components.Review;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class DiffViewerTests : BunitContext
{
    private readonly ReviewCommentStateService _commentState;

    public DiffViewerTests()
    {
        _commentState = new ReviewCommentStateService();
        Services.AddSingleton(_commentState);
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void DiffViewer_RendersSideBySideByDefault_AndTogglesToUnified()
    {
        var file = new FileDiffSummary(
            "src/Math.cs",
            FileChangeType.Modified,
            1,
            1,
            "int a = 1;\nint b = 2;",
            "int a = 1;\nint b = 3;");

        var cut = Render<DiffViewer>(parameters => parameters
            .Add(p => p.File, file));

        Assert.Contains("src/Math.cs", cut.Markup);
        Assert.NotNull(cut.Find(".diff-table-sbs"));
        Assert.Null(cut.FindAll(".diff-table-unified").FirstOrDefault());

        // Click Unified button
        cut.Find("#btn-diff-unified").Click();

        Assert.NotNull(cut.Find(".diff-table-unified"));
        Assert.Null(cut.FindAll(".diff-table-sbs").FirstOrDefault());
    }

    [Fact]
    public void DiffViewer_ClickingAddComment_OpensCommentBoxAndSavesComment()
    {
        var file = new FileDiffSummary(
            "src/Math.cs",
            FileChangeType.Modified,
            1,
            1,
            "int a = 1;",
            "int a = 2;");

        var cut = Render<DiffViewer>(parameters => parameters
            .Add(p => p.File, file));

        // Find the add comment button on a line
        var addBtn = cut.Find(".btn-add-comment");
        addBtn.Click();

        // Verify textarea is now rendered
        var textarea = cut.Find("textarea");
        Assert.NotNull(textarea);

        // Enter comment text
        textarea.Change("Please make this configurable.");

        // Click Save Comment
        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Comment"));
        saveBtn.Click();

        // Verify comment is saved in state
        Assert.Equal(1, _commentState.CommentCount);
        Assert.Equal("Please make this configurable.", _commentState.Comments[0].CommentText);
        Assert.Equal("src/Math.cs", _commentState.Comments[0].FilePath);

        // Verify comment bubble is rendered in the viewer
        Assert.Contains("Please make this configurable.", cut.Markup);

        // Click delete comment button
        var deleteBtn = cut.Find(".forge-btn-icon");
        deleteBtn.Click();

        Assert.Equal(0, _commentState.CommentCount);
    }

    [Fact]
    public void DiffViewer_FullFileDeepLink_TargetsFeatureBranchForModified_AndBaseBranchForDeleted()
    {
        var modifiedFile = new FileDiffSummary("src/Parser.cs", FileChangeType.Modified, 1, 1, "a", "b");
        var modifiedCut = Render<DiffViewer>(p => p
            .Add(v => v.File, modifiedFile)
            .Add(v => v.WorkspaceId, 4)
            .Add(v => v.TaskId, 55)
            .Add(v => v.FeatureBranch, "feature/task-55")
            .Add(v => v.BaseBranch, "main"));

        var modifiedLink = modifiedCut.Find("#diff-open-full-file");
        Assert.Equal("/w/4/files?ref=feature%2Ftask-55&path=src%2FParser.cs&taskId=55", modifiedLink.GetAttribute("href"));

        var deletedFile = new FileDiffSummary("src/Old.cs", FileChangeType.Deleted, 0, 1, "a", "");
        var deletedCut = Render<DiffViewer>(p => p
            .Add(v => v.File, deletedFile)
            .Add(v => v.WorkspaceId, 4)
            .Add(v => v.TaskId, 55)
            .Add(v => v.FeatureBranch, "feature/task-55")
            .Add(v => v.BaseBranch, "main"));

        var deletedLink = deletedCut.Find("#diff-open-full-file");
        Assert.Equal("/w/4/files?ref=main&path=src%2FOld.cs&taskId=55", deletedLink.GetAttribute("href"));

        // Falls back to static code label when workspace/branch omitted
        var staticCut = Render<DiffViewer>(p => p.Add(v => v.File, modifiedFile));
        Assert.Empty(staticCut.FindAll("#diff-open-full-file"));
        Assert.Contains("src/Parser.cs", staticCut.Find(".diff-file-static").TextContent);
    }

    [Fact]
    public void DiffViewer_CopyPathButton_InvokesClipboardHelperAndShowsConfirmation()
    {
        JSInterop.Setup<bool>(FilesUiConstants.CopyTextToClipboardJsFunction, "src/Math.cs")
            .SetResult(true);

        var file = new FileDiffSummary("src/Math.cs", FileChangeType.Modified, 1, 1, "a", "b");
        var cut = Render<DiffViewer>(p => p.Add(v => v.File, file));

        var copyBtn = cut.Find("#btn-diff-copy-path");
        copyBtn.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("✓", cut.Find("#btn-diff-copy-path").TextContent);
            Assert.Contains("copied", cut.Find("#btn-diff-copy-path").ClassName);
        });
    }

    [Fact]
    public void DiffViewer_HunkControls_HideForSingleHunk_AndStepAcrossMultipleHunksInBothModes()
    {
        var singleHunkFile = new FileDiffSummary(
            "src/Single.cs",
            FileChangeType.Modified,
            1,
            1,
            "line 1\nline 2\nline 3",
            "line 1\nline 2 changed\nline 3");

        var singleCut = Render<DiffViewer>(p => p.Add(v => v.File, singleHunkFile));
        Assert.Empty(singleCut.FindAll("#diff-hunk-nav"));

        var multiHunkFile = new FileDiffSummary(
            "src/Multi.cs",
            FileChangeType.Modified,
            2,
            2,
            "line 1\nline 2\nline 3\nline 4\nline 5\nline 6\nline 7",
            "line 1 mod\nline 2\nline 3\nline 4\nline 5\nline 6\nline 7 mod");

        var cut = Render<DiffViewer>(p => p.Add(v => v.File, multiHunkFile));
        Assert.NotNull(cut.Find("#diff-hunk-nav"));
        Assert.Equal("Hunk 1 / 2", cut.Find("#diff-hunk-indicator").TextContent.Trim());
        Assert.True(cut.Find("#btn-diff-prev-hunk").HasAttribute("disabled"));
        Assert.False(cut.Find("#btn-diff-next-hunk").HasAttribute("disabled"));

        // Step to hunk 2 in Side-by-Side mode
        cut.Find("#btn-diff-next-hunk").Click();
        Assert.Equal("Hunk 2 / 2", cut.Find("#diff-hunk-indicator").TextContent.Trim());
        Assert.True(cut.Find("#btn-diff-next-hunk").HasAttribute("disabled"));
        JSInterop.VerifyInvoke(FilesUiConstants.ScrollToLineJsFunction);

        // Toggle to Unified mode -> resets to hunk 1 / 2 and steps with unified anchor IDs
        cut.Find("#btn-diff-unified").Click();
        Assert.Equal("Hunk 1 / 2", cut.Find("#diff-hunk-indicator").TextContent.Trim());
        cut.Find("#btn-diff-next-hunk").Click();
        Assert.Equal("Hunk 2 / 2", cut.Find("#diff-hunk-indicator").TextContent.Trim());
        Assert.NotNull(cut.Find("#diff-hunk-uni-1"));
    }
}
