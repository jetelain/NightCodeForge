using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Web.Components.Review;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class DiffWorkspaceTests : BunitContext
{
    public DiffWorkspaceTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ReviewCommentStateService>();
        Services.AddSingleton<ReviewViewedStateService>();
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
    }

    [Fact]
    public void DiffWorkspace_WhenEmpty_RendersEmptyMessage()
    {
        var cut = Render<DiffWorkspace>(p => p
            .Add(x => x.Files, Array.Empty<FileDiffSummary>())
            .Add(x => x.EmptyMessage, "No changes found."));

        Assert.Contains("No changes found.", cut.Markup);
        Assert.NotNull(cut.Find("#diff-workspace-grid"));
        Assert.Empty(cut.FindAll(".review-file-node"));
    }

    [Fact]
    public void DiffWorkspace_WithFiles_RendersFileTreeAndDiffViewer()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 10, 2, "old", "new"),
            new("src/Core/Config.cs", FileChangeType.Added, 5, 0, "", "config")
        };

        FileDiffSummary? selected = null;
        var cut = Render<DiffWorkspace>(p => p
            .Add(x => x.Files, files)
            .Add(x => x.SelectedFileChanged, f => selected = f));

        Assert.NotNull(cut.Find("#diff-workspace-grid"));
        Assert.NotNull(cut.Find("#file-list"));
        Assert.NotNull(cut.Find("#diff-viewer-panel"));

        // Tree structure: directory node and file nodes
        var dirNodes = cut.FindAll(".review-dir-node");
        Assert.NotEmpty(dirNodes);

        var fileNodes = cut.FindAll(".review-file-node");
        Assert.Equal(2, fileNodes.Count);

        // First file is selected by default in DiffViewer
        Assert.Contains("src/Core/App.cs", cut.Find("#diff-viewer-panel").TextContent);

        // Click second file
        fileNodes[1].Click();
        Assert.NotNull(selected);
        Assert.Equal("src/Core/Config.cs", selected!.Path);
        Assert.Contains("src/Core/Config.cs", cut.Find("#diff-viewer-panel").TextContent);
    }

    [Fact]
    public void DiffWorkspace_PreservesDirectoryCollapsedState_AcrossFileSelection()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 10, 2, "old", "new"),
            new("src/Core/Config.cs", FileChangeType.Added, 5, 0, "", "config")
        };

        var cut = Render<DiffWorkspace>(p => p.Add(x => x.Files, files));

        // Initially directory is expanded and children are visible
        Assert.NotEmpty(cut.FindAll(".review-dir-children"));
        Assert.Contains("▼", cut.Find(".review-dir-chevron").TextContent);

        // Click directory header to collapse it
        cut.Find(".review-dir-header").Click();
        Assert.Empty(cut.FindAll(".review-dir-children"));
        Assert.Contains("▶", cut.Find(".review-dir-chevron").TextContent);

        // Re-render parameters (e.g. parent state change)
        cut.Render(p => p.Add(x => x.Files, files));

        // Must still be collapsed
        Assert.Empty(cut.FindAll(".review-dir-children"));
        Assert.Contains("▶", cut.Find(".review-dir-chevron").TextContent);

        // Expand it again
        cut.Find(".review-dir-header").Click();
        Assert.NotEmpty(cut.FindAll(".review-dir-children"));
        Assert.Contains("▼", cut.Find(".review-dir-chevron").TextContent);
    }

    [Fact]
    public void DiffWorkspace_WhenParentClearsSelection_RendersNoFileSelectedMessage()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 10, 2, "old", "new")
        };

        var cut = Render<DiffWorkspace>(p => p
            .Add(x => x.Files, files)
            .Add(x => x.SelectedFile, files[0]));

        Assert.Contains("src/Core/App.cs", cut.Find("#diff-viewer-panel").TextContent);

        // Parent explicitly clears selection
        cut.Render(p => p.Add(x => x.SelectedFile, null));

        Assert.Contains("Select a file on the left to inspect diff and add inline comments.", cut.Find("#diff-viewer-panel").TextContent);
    }

    [Fact]
    public void DiffWorkspace_WhenTaskIdOmitted_HidesViewedControlsAndProgressPill()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 2, 1, "old", "new")
        };

        var cut = Render<DiffWorkspace>(p => p.Add(x => x.Files, files));

        Assert.Empty(cut.FindAll("#diff-viewed-progress"));
        Assert.Empty(cut.FindAll("#checkbox-diff-file-viewed"));
        Assert.Empty(cut.FindAll("#diff-file-nav-bar"));
    }

    [Fact]
    public async Task DiffWorkspace_TracksViewedProgress_TreeIndicator_AndInvalidatesOnDiffChange()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 2, 1, "old", "new"),
            new("src/Core/Config.cs", FileChangeType.Added, 5, 0, "", "config")
        };

        var cut = Render<DiffWorkspace>(p => p
            .Add(x => x.Files, files)
            .Add(x => x.TaskId, 101));

        Assert.Equal("0 / 2 viewed", cut.Find("#diff-viewed-progress").TextContent.Trim());
        Assert.DoesNotContain("all-viewed", cut.Find("#diff-viewed-progress").ClassName);

        // Mark first file viewed
        cut.Find("#checkbox-diff-file-viewed").Change(true);
        Assert.Equal("1 / 2 viewed", cut.Find("#diff-viewed-progress").TextContent.Trim());
        Assert.Single(cut.FindAll(".file-viewed-indicator"));

        // Step to second file via Next File button and mark viewed
        cut.Find("#btn-diff-next-file").Click();
        Assert.Contains("src/Core/Config.cs", cut.Find("#diff-viewer-panel").TextContent);
        cut.Find("#checkbox-diff-file-viewed").Change(true);

        Assert.Equal("2 / 2 viewed", cut.Find("#diff-viewed-progress").TextContent.Trim());
        Assert.Contains("all-viewed", cut.Find("#diff-viewed-progress").ClassName);
        Assert.Equal(2, cut.FindAll(".file-viewed-indicator").Count);

        // Step back via shortcut callback
        await cut.InvokeAsync(() => cut.Instance.OnDiffFileShortcutAsync(ReviewDiffNavigationHelper.ShortcutDirectionPrev));
        Assert.Contains("src/Core/App.cs", cut.Find("#diff-viewer-panel").TextContent);

        // Re-render with changed diff content for App.cs -> stale viewed flag auto-invalidates
        var updatedFiles = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 3, 1, "old", "new\nmore"),
            new("src/Core/Config.cs", FileChangeType.Added, 5, 0, "", "config")
        };
        cut.Render(p => p
            .Add(x => x.Files, updatedFiles)
            .Add(x => x.TaskId, 101));

        Assert.Equal("1 / 2 viewed", cut.Find("#diff-viewed-progress").TextContent.Trim());
        Assert.DoesNotContain("all-viewed", cut.Find("#diff-viewed-progress").ClassName);
        Assert.Single(cut.FindAll(".file-viewed-indicator"));
    }

    [Fact]
    public void DiffWorkspace_PrevNextFileButtons_AreBoundedAndRespectCollapsedDirectories()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/A/One.cs", FileChangeType.Modified, 1, 0, "", "1"),
            new("src/B/Two.cs", FileChangeType.Modified, 1, 0, "", "2"),
            new("README.md", FileChangeType.Modified, 1, 0, "", "readme")
        };

        var cut = Render<DiffWorkspace>(p => p.Add(x => x.Files, files));

        Assert.True(cut.Find("#btn-diff-prev-file").HasAttribute("disabled"));
        Assert.False(cut.Find("#btn-diff-next-file").HasAttribute("disabled"));
        Assert.Contains("File 1 / 3", cut.Find("#diff-file-position").TextContent);

        // Navigate forward to second file
        cut.Find("#btn-diff-next-file").Click();
        Assert.Contains("src/B/Two.cs", cut.Find("#diff-viewer-panel").TextContent);
        Assert.Contains("File 2 / 3", cut.Find("#diff-file-position").TextContent);
        Assert.False(cut.Find("#btn-diff-prev-file").HasAttribute("disabled"));
        Assert.False(cut.Find("#btn-diff-next-file").HasAttribute("disabled"));

        // Navigate to last file (README.md)
        cut.Find("#btn-diff-next-file").Click();
        Assert.Contains("README.md", cut.Find("#diff-viewer-panel").TextContent);
        Assert.True(cut.Find("#btn-diff-next-file").HasAttribute("disabled"));

        // Collapse src directory so only README.md is visible
        cut.Find(".review-dir-header").Click();
        Assert.Contains("File 1 / 1", cut.Find("#diff-file-position").TextContent);
        Assert.True(cut.Find("#btn-diff-prev-file").HasAttribute("disabled"));
        Assert.True(cut.Find("#btn-diff-next-file").HasAttribute("disabled"));
    }

    [Fact]
    public void DiffWorkspace_WhenShowViewedControlsTrueButTaskIdMissing_HidesViewedControls()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Core/App.cs", FileChangeType.Modified, 1, 0, "old", "new")
        };

        var cut = Render<DiffWorkspace>(p => p
            .Add(x => x.Files, files)
            .Add(x => x.ShowViewedControls, true));

        Assert.Empty(cut.FindAll("#diff-viewed-progress"));
        Assert.Empty(cut.FindAll("#checkbox-diff-file-viewed"));
    }
}
