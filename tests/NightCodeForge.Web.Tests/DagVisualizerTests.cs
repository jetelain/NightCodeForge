using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Components.Backlog;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class DagVisualizerTests : BunitContext
{
    public DagVisualizerTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IDagLayoutEngine, DagLayoutEngine>();
    }

    [Fact]
    public void WhenNoTasks_RendersEmptyState()
    {
        var cut = Render<DagVisualizer>();

        Assert.NotEmpty(cut.FindAll(".dag-empty-state"));
        Assert.Contains("No Tasks in Active Workspace", cut.Find(".dag-empty-state").TextContent);
    }

    [Fact]
    public void WhenTasksAndDependencies_RendersSvgNodesAndEdges()
    {
        var task1 = new ForgeTask { Id = 1, Title = "Foundation Architecture", Status = TaskOverallStatus.Closed };
        var task2 = new ForgeTask { Id = 2, Title = "Feature Implementation", Status = TaskOverallStatus.Open };
        var task3 = new ForgeTask { Id = 3, Title = "Documentation Update", Status = TaskOverallStatus.Open };

        var tasks = new List<ForgeTask> { task1, task2, task3 };
        var deps = new List<(int TaskId, int DependsOnTaskId)>
        {
            (TaskId: 2, DependsOnTaskId: 1), // 2 depends on 1 (1 is Closed -> satisfied edge)
            (TaskId: 3, DependsOnTaskId: 2)  // 3 depends on 2 (2 is Open -> pending edge)
        };

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, tasks)
            .Add(v => v.Dependencies, deps));

        // SVG element present
        var svg = cut.Find("svg.dag-svg");
        Assert.NotNull(svg);

        // Nodes present
        var nodeGroups = cut.FindAll(".dag-node-group");
        Assert.Equal(3, nodeGroups.Count);

        // Edges present
        var edges = cut.FindAll("path.dag-edge");
        Assert.Equal(2, edges.Count);

        // First edge is completed (source task 1 is Closed)
        Assert.Contains("edge-completed", edges[0].ClassName);

        // Second edge is pending (source task 2 is Open)
        Assert.Contains("edge-pending", edges[1].ClassName);
    }

    [Fact]
    public void ZoomControls_AdjustZoomPercentage()
    {
        var tasks = new List<ForgeTask> { new ForgeTask { Id = 1, Title = "Item" } };

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, tasks));

        Assert.Contains("100%", cut.Find(".zoom-level-text").TextContent);

        // Click Zoom In (+)
        var zoomInBtn = cut.FindAll(".zoom-controls button").First(b => b.TextContent == "+");
        zoomInBtn.Click();

        Assert.Contains("115%", cut.Find(".zoom-level-text").TextContent);

        // Click Reset
        var resetBtn = cut.FindAll(".zoom-controls button").First(b => b.TextContent == "Reset");
        resetBtn.Click();

        Assert.Contains("100%", cut.Find(".zoom-level-text").TextContent);
    }

    [Fact]
    public void NodeClick_InvokesOnTaskSelected()
    {
        var task = new ForgeTask { Id = 5, Title = "Selected Task" };
        var tasks = new List<ForgeTask> { task };

        ForgeTask? selected = null;
        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, tasks)
            .Add(v => v.OnTaskSelected, t => selected = t));

        var node = cut.Find(".dag-node-group");
        node.Click();

        Assert.NotNull(selected);
        Assert.Equal(5, selected.Id);
    }

    [Fact]
    public void WhenTasksRendered_PriorityPillHasCorrectColors()
    {
        var tasks = new List<ForgeTask>
        {
            new() { Id = 1, Title = "Critical Task", Priority = TaskPriority.Critical },
            new() { Id = 2, Title = "High Task", Priority = TaskPriority.High },
            new() { Id = 3, Title = "Normal Task", Priority = TaskPriority.Normal },
            new() { Id = 4, Title = "Low Task", Priority = TaskPriority.Low },
            new() { Id = 5, Title = "Trivial Task", Priority = TaskPriority.Trivial }
        };

        var cut = Render<DagVisualizer>(p => p.Add(v => v.Tasks, tasks));

        var textElements = cut.FindAll("text");
        Assert.Contains(textElements, t => t.TextContent == "P1" && t.GetAttribute("fill") == "#fca5a5");
        Assert.Contains(textElements, t => t.TextContent == "P2" && t.GetAttribute("fill") == "#fed7aa");
        Assert.Contains(textElements, t => t.TextContent == "P3" && t.GetAttribute("fill") == "#93c5fd");
        Assert.Contains(textElements, t => t.TextContent == "P4" && t.GetAttribute("fill") == "#cbd5e1");
        Assert.Contains(textElements, t => t.TextContent == "P5" && t.GetAttribute("fill") == "#94a3b8");
    }

    [Fact]
    public void RunningBadgeClick_WithOnInspectTask_InvokesInspectAndStopsPropagation()
    {
        var runningTask = new ForgeTask { Id = 42, Title = "Running Task", Status = TaskOverallStatus.Open };
        ForgeTask? inspected = null;
        ForgeTask? selected = null;

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, new[] { runningTask })
            .Add(v => v.ActiveTaskId, 42)
            .Add(v => v.OnInspectTask, EventCallback.Factory.Create<ForgeTask>(this, t => inspected = t))
            .Add(v => v.OnTaskSelected, EventCallback.Factory.Create<ForgeTask>(this, t => selected = t)));

        var runningBadge = cut.Find("#dag-badge-running-42");
        Assert.Equal("a", runningBadge.TagName, ignoreCase: true);
        Assert.Equal("/inspector/42", runningBadge.GetAttribute("href"));

        runningBadge.Click();

        Assert.NotNull(inspected);
        Assert.Equal(42, inspected.Id);
        Assert.Null(selected);
    }

    [Fact]
    public void RunningBadgeClick_WithoutOnInspectTask_NavigatesToInspectorAndStopsPropagation()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        var runningTask = new ForgeTask { Id = 77, Title = "Running Task", Status = TaskOverallStatus.Open };
        ForgeTask? selected = null;

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, new[] { runningTask })
            .Add(v => v.RunningTaskIds, new[] { 77 })
            .Add(v => v.OnTaskSelected, EventCallback.Factory.Create<ForgeTask>(this, t => selected = t)));

        var runningBadge = cut.Find("#dag-badge-running-77");
        Assert.Equal("a", runningBadge.TagName, ignoreCase: true);
        Assert.Equal("/inspector/77", runningBadge.GetAttribute("href"));

        runningBadge.Click();

        Assert.EndsWith("/inspector/77", nav.Uri);
        Assert.Null(selected);
    }

    [Fact]
    public void RunningBadge_WhenTaskHasWorkspaceId_UsesWorkspaceScopedHrefAndFallbackNavigation()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        var runningTask = new ForgeTask
        {
            Id = 77,
            WorkspaceId = 9,
            Title = "Scoped Running Task",
            Status = TaskOverallStatus.Open
        };
        ForgeTask? selected = null;

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, new[] { runningTask })
            .Add(v => v.RunningTaskIds, new[] { 77 })
            .Add(v => v.OnTaskSelected, EventCallback.Factory.Create<ForgeTask>(this, t => selected = t)));

        var runningBadge = cut.Find("#dag-badge-running-77");
        Assert.Equal("a", runningBadge.TagName, ignoreCase: true);
        Assert.Equal("/w/9/inspector/77", runningBadge.GetAttribute("href"));

        runningBadge.Click();

        Assert.EndsWith("/w/9/inspector/77", nav.Uri);
        Assert.Null(selected);
    }

    [Fact]
    public void LegendOverlay_StartsCollapsed_AndTogglesPopoverOnClickEscapeAndBackdrop()
    {
        var tasks = new List<ForgeTask> { new() { Id = 1, Title = "Item" } };
        var cut = Render<DagVisualizer>(p => p.Add(v => v.Tasks, tasks));

        Assert.Empty(cut.FindAll("#dag-legend-popover"));
        Assert.Equal("false", cut.Find("button.dag-legend-toggle-btn").GetAttribute("aria-expanded"));

        cut.Find("button.dag-legend-toggle-btn").Click();
        Assert.Equal("true", cut.Find("button.dag-legend-toggle-btn").GetAttribute("aria-expanded"));
        Assert.Contains("legend-open", cut.Find(".dag-overlay-left").ClassName);
        var popover = cut.Find("#dag-legend-popover");
        Assert.Contains("Running", popover.TextContent);
        Assert.Contains("Satisfied Prereq", popover.TextContent);

        // Close via Escape
        cut.Find(".dag-overlay-left").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll("#dag-legend-popover"));
        Assert.Equal("false", cut.Find("button.dag-legend-toggle-btn").GetAttribute("aria-expanded"));

        // Re-open and close via backdrop click
        cut.Find("button.dag-legend-toggle-btn").Click();
        Assert.NotEmpty(cut.FindAll("#dag-legend-popover"));
        cut.Find(".dag-legend-backdrop").Click();
        Assert.Empty(cut.FindAll("#dag-legend-popover"));
    }

    [Fact]
    public async Task FitZoomControl_ComputesClampedZoomFromMeasuredViewport()
    {
        JSInterop.Setup<DagViewportSize?>(DagVisualizer.GetElementClientSizeJsFunction, DagVisualizer.ViewportElementId)
            .SetResult(new DagViewportSize(500.0, 300.0));

        var tasks = new List<ForgeTask>
        {
            new() { Id = 1, Title = "A" },
            new() { Id = 2, Title = "B" },
            new() { Id = 3, Title = "C" },
            new() { Id = 4, Title = "D" }
        };
        var deps = new List<(int, int)> { (2, 1), (3, 2), (4, 3) };

        var cut = Render<DagVisualizer>(p => p
            .Add(v => v.Tasks, tasks)
            .Add(v => v.Dependencies, deps));

        Assert.Contains("100%", cut.Find(".zoom-level-text").TextContent);

        await cut.InvokeAsync(() => cut.Find("button.dag-fit-btn").Click());

        var percentText = cut.Find(".zoom-level-text").TextContent.Trim().TrimEnd('%');
        Assert.True(int.TryParse(percentText, out var percent));
        Assert.InRange(percent, 20, 99);
    }
}
