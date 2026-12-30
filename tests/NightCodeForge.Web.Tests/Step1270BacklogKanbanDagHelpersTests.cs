using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class Step1270BacklogKanbanDagHelpersTests
{
    private static Dictionary<BacklogKanbanColumn, int> Counts(
        int suggested = 0,
        int open = 0,
        int inFlight = 0,
        int ready = 0,
        int closed = 0) => new()
        {
            [BacklogKanbanColumn.Suggested] = suggested,
            [BacklogKanbanColumn.Open] = open,
            [BacklogKanbanColumn.InFlight] = inFlight,
            [BacklogKanbanColumn.ReadyForReview] = ready,
            [BacklogKanbanColumn.Closed] = closed
        };

    [Fact]
    public void KanbanColumnCollapseState_AutoCollapsesEmptyNonClosedColumns_AndNeverAutoCollapsesClosed()
    {
        var state = new KanbanColumnCollapseState();

        var changed = state.ObserveColumnCounts(Counts(suggested: 0, open: 2, inFlight: 0, ready: 0, closed: 0));

        Assert.True(changed);
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Suggested));
        Assert.False(state.IsCollapsed(BacklogKanbanColumn.Open));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.InFlight));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.ReadyForReview));
        Assert.False(state.IsCollapsed(BacklogKanbanColumn.Closed));
    }

    [Fact]
    public void KanbanColumnCollapseState_ClosedNonEmpty_RemainsExpandedByDefault_AndSupportsOptInCollapse()
    {
        var state = new KanbanColumnCollapseState();
        state.ObserveColumnCounts(Counts(open: 1, closed: 5));

        Assert.False(state.IsCollapsed(BacklogKanbanColumn.Closed));

        var collapsed = state.ToggleCollapsed(BacklogKanbanColumn.Closed);
        Assert.True(collapsed);
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Closed));

        // Explicit collapse on a non-empty column persists even when more tasks arrive
        state.ObserveColumnCounts(Counts(open: 1, closed: 6));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Closed));
    }

    [Fact]
    public void KanbanColumnCollapseState_AutoExpandsEmptyAutoCollapsedColumn_WhenTaskArrives()
    {
        var state = new KanbanColumnCollapseState();
        state.ObserveColumnCounts(Counts(open: 1, inFlight: 0, ready: 0));

        Assert.True(state.IsCollapsed(BacklogKanbanColumn.InFlight));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.ReadyForReview));

        var changed = state.ObserveColumnCounts(Counts(open: 0, inFlight: 1, ready: 0));

        Assert.True(changed);
        Assert.False(state.IsCollapsed(BacklogKanbanColumn.InFlight));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Open));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.ReadyForReview));
    }

    [Fact]
    public void KanbanColumnCollapseState_PersistsOnlyExplicitPreferences_AndFallsBackOnCorruptJson()
    {
        var source = new KanbanColumnCollapseState();
        source.ObserveColumnCounts(Counts(open: 2, ready: 0, closed: 3));
        source.SetCollapsed(BacklogKanbanColumn.Closed, true);
        source.SetCollapsed(BacklogKanbanColumn.ReadyForReview, false);

        var json = source.ToStorageJson();
        Assert.Contains("\"Closed\":true", json);
        Assert.Contains("\"ReadyForReview\":false", json);
        Assert.DoesNotContain("Suggested", json);

        var restored = new KanbanColumnCollapseState();
        restored.LoadFromStorageJson(json, Counts(suggested: 0, open: 2, inFlight: 0, ready: 0, closed: 3));

        Assert.True(restored.IsCollapsed(BacklogKanbanColumn.Closed));
        Assert.False(restored.IsCollapsed(BacklogKanbanColumn.ReadyForReview));
        Assert.True(restored.IsCollapsed(BacklogKanbanColumn.Suggested));
        Assert.True(restored.IsCollapsed(BacklogKanbanColumn.InFlight));
        Assert.False(restored.IsCollapsed(BacklogKanbanColumn.Open));

        // Corrupt JSON gracefully resets to defaults
        restored.LoadFromStorageJson("{not-valid-json", Counts(open: 1, closed: 2));
        Assert.False(restored.IsCollapsed(BacklogKanbanColumn.Closed));
        Assert.False(restored.IsCollapsed(BacklogKanbanColumn.Open));
        Assert.True(restored.IsCollapsed(BacklogKanbanColumn.Suggested));
    }

    [Fact]
    public void BacklogPresentationHelper_ShouldShowEmptyHero_RespectsLoadingAndArchivedCounts()
    {
        Assert.False(BacklogPresentationHelper.ShouldShowEmptyHero(isLoading: true, retainedCount: 0, archivedCutoffCount: 0));
        Assert.False(BacklogPresentationHelper.ShouldShowEmptyHero(isLoading: false, retainedCount: 1, archivedCutoffCount: 0));
        Assert.False(BacklogPresentationHelper.ShouldShowEmptyHero(isLoading: false, retainedCount: 0, archivedCutoffCount: 5));
        Assert.True(BacklogPresentationHelper.ShouldShowEmptyHero(isLoading: false, retainedCount: 0, archivedCutoffCount: 0));
    }

    [Fact]
    public void BacklogPresentationHelper_FormatArchiveSummary_FormatsCompactVariants()
    {
        Assert.Equal("45 active · 107 archived (>7d) →", BacklogPresentationHelper.FormatArchiveSummary(45, 107));
        Assert.Equal("12 active →", BacklogPresentationHelper.FormatArchiveSummary(12, 0));
        Assert.Equal("0 active →", BacklogPresentationHelper.FormatArchiveSummary(-3, -1));
    }

    [Fact]
    public void DagFitZoomCalculator_ComputesClampedFitScale_AndHandlesInvalidBounds()
    {
        // Wide graph (1800x600) in 932x532 viewport -> available 900x500 -> min(0.5, 0.833) = 0.5
        Assert.Equal(0.5f, DagFitZoomCalculator.CalculateFitZoom(1800, 600, 932, 532), precision: 2);

        // Huge graph clamps to MinZoom (0.2)
        Assert.Equal(DagFitZoomCalculator.MinZoom, DagFitZoomCalculator.CalculateFitZoom(10000, 4000, 800, 600));

        // Tiny graph clamps to MaxZoom (2.0)
        Assert.Equal(DagFitZoomCalculator.MaxZoom, DagFitZoomCalculator.CalculateFitZoom(100, 100, 1200, 800));

        // Invalid bounds return DefaultZoom (1.0)
        Assert.Equal(DagFitZoomCalculator.DefaultZoom, DagFitZoomCalculator.CalculateFitZoom(0, 400, 800, 600));
        Assert.Equal(DagFitZoomCalculator.DefaultZoom, DagFitZoomCalculator.CalculateFitZoom(800, -1, 800, 600));
        Assert.Equal(DagFitZoomCalculator.DefaultZoom, DagFitZoomCalculator.CalculateFitZoom(double.NaN, 400, 800, 600));
        Assert.Equal(DagFitZoomCalculator.DefaultZoom, DagFitZoomCalculator.CalculateFitZoom(800, 400, 0, 600));
        Assert.Equal(DagFitZoomCalculator.DefaultZoom, DagFitZoomCalculator.CalculateFitZoom(800, 400, 800, double.PositiveInfinity));
    }

    [Fact]
    public void DagFitZoomCalculator_ZoomInOut_AndViewportSmallerThanPadding_ClampCorrectly()
    {
        Assert.Equal(1.15f, DagFitZoomCalculator.ZoomIn(1.0f), precision: 2);
        Assert.Equal(DagFitZoomCalculator.MaxZoom, DagFitZoomCalculator.ZoomIn(1.95f));
        Assert.Equal(0.85f, DagFitZoomCalculator.ZoomOut(1.0f), precision: 2);
        Assert.Equal(DagFitZoomCalculator.MinZoom, DagFitZoomCalculator.ZoomOut(0.25f));

        // Viewport smaller than ViewportPaddingPx (32px) falls back to raw viewport dimensions rather than negative scale
        Assert.Equal(DagFitZoomCalculator.MinZoom, DagFitZoomCalculator.CalculateFitZoom(1000, 500, 20, 20));
        Assert.Equal(0.2f, DagFitZoomCalculator.CalculateFitZoom(100, 100, 20, 20), precision: 2);
    }

    [Fact]
    public void KanbanColumnCollapseState_LoadFromStorageJson_HandlesCaseInsensitiveAndUnknownKeys()
    {
        var state = new KanbanColumnCollapseState();

        var changed = state.LoadFromStorageJson(
            "{\"closed\":true,\"unknownColumn\":true,\"NonBacklog\":true}",
            Counts(suggested: 0, open: 1, closed: 2));

        Assert.True(changed);
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Closed));
        Assert.False(state.IsCollapsed(BacklogKanbanColumn.Open));
        Assert.True(state.IsCollapsed(BacklogKanbanColumn.Suggested));

        // Re-loading identical preferences reports no change
        var changedAgain = state.LoadFromStorageJson(
            "{\"closed\":true}",
            Counts(suggested: 0, open: 1, closed: 2));
        Assert.False(changedAgain);
    }

    [Fact]
    public void KanbanColumnCollapseState_UnmanagedColumn_ThrowsArgumentOutOfRangeException()
    {
        var state = new KanbanColumnCollapseState();

        Assert.Throws<ArgumentOutOfRangeException>(() => state.SetCollapsed(BacklogKanbanColumn.NonBacklog, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.ToggleCollapsed(BacklogKanbanColumn.NonBacklog));
    }
}
