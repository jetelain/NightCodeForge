using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class WorkerStatusCardTests : BunitContext
{
    private readonly Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService> _telemetryMock;
    private readonly WorkerStateService _workerState;
    private readonly WorkspaceStateService _workspaceState;

    public WorkerStatusCardTests()
    {
        _telemetryMock = new Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService>();
        _workerState = WorkerStateTestHelper.Create(_telemetryMock.Object);
        _workspaceState = new WorkspaceStateService();

        Services.AddSingleton(_workerState);
        Services.AddSingleton(_workspaceState);
    }

    [Fact]
    public void WorkerStatusCard_WhenIdle_RendersIdleStateAndStandbyGauge()
    {
        var cut = Render<WorkerStatusCard>();

        var statusPill = cut.Find(".worker-status-pill");
        Assert.Equal("DIV", statusPill.TagName);
        Assert.Empty(cut.FindAll("#worker-status-running-link"));
        Assert.Contains("● IDLE", statusPill.TextContent);
        Assert.Contains("No active task running", cut.Markup);
        Assert.Contains("Engine Standby", cut.Markup);
    }

    [Fact]
    public void WorkerStatusCard_WhenRunning_RendersTaskDetailsAndRoutingGauge()
    {
        var snapshot = new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            42,
            "Implement SignalR Telemetry Hub",
            "ImplementationStage",
            "Agentic",
            "Fast Local GPU",
            0,
            "feature/task-42-telemetry",
            "Crucible",
            "qwen2.5-coder:32b",
            DateTime.UtcNow.AddMinutes(-3));

        _workerState.UpdateStatus(snapshot);

        var cut = Render<WorkerStatusCard>();

        var statusPill = cut.Find("#worker-status-running-link");
        Assert.Equal("A", statusPill.TagName);
        Assert.Equal("/inspector/42", statusPill.GetAttribute("href"));
        Assert.Contains("RUNNING", statusPill.TextContent);
        Assert.Contains("#42", cut.Markup);
        Assert.Contains("Implement SignalR Telemetry Hub", cut.Markup);
        Assert.Contains("feature/task-42-telemetry", cut.Markup);
        Assert.Contains("Fast Local GPU", cut.Markup);
        Assert.Contains("Crucible", cut.Markup);
        Assert.Contains("qwen2.5-coder:32b", cut.Markup);
        Assert.Contains("GPU Inference Active", cut.Markup);
    }

    [Fact]
    public void WorkerStatusCard_WhenDeterministicGateActive_RendersDeterministicGauge()
    {
        var snapshot = new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            42,
            "Run Verification Gates",
            "PostImplementation",
            "Deterministic",
            "Local CPU",
            0,
            "feature/task-42",
            "Crucible",
            "qwen2.5-coder:32b",
            DateTime.UtcNow.AddSeconds(-30));

        _workerState.UpdateStatus(snapshot);

        var cut = Render<WorkerStatusCard>();

        Assert.Contains("Deterministic CPU (0 GPU)", cut.Markup);
        Assert.NotEmpty(cut.FindAll(".hardware-gauge-fill.cpu"));
    }

    [Fact]
    public void WorkerStatusCard_WhenWaitingForHuman_RendersAlertBanner()
    {
        var snapshot = new WorkerStatusSnapshot(
            WorkerExecutionStatus.WaitingForHuman,
            99,
            "Schema Migration Discrepancy",
            "TaskReview",
            "Agentic",
            "Local GPU",
            2,
            "feature/task-99");

        _workerState.UpdateStatus(snapshot);

        var cut = Render<WorkerStatusCard>();

        Assert.Contains("WAITING FOR HUMAN", cut.Find(".worker-status-pill").TextContent);
        Assert.Contains("Worker paused: 2 pending questions awaiting developer input.", cut.Markup);
        Assert.NotEmpty(cut.FindAll("a[href='/inbox']"));
    }

    [Fact]
    public void WorkerStatusCard_WhenWorkspaceSet_RendersWorkspaceName()
    {
        _workspaceState.SetActiveWorkspace(new Workspace { Id = 1, Name = "NightCodeForge Core" });

        var cut = Render<WorkerStatusCard>();

        Assert.Contains("NightCodeForge Core", cut.Markup);
    }

    [Fact]
    public void WorkerStatusCard_WhenPreloadActive_RendersJitWarmupBadgeAndSummary()
    {
        var preloadRecord = new NightCodeForge.Core.Interfaces.ModelPreloadTelemetryRecord(
            Model: "qwen2.5-coder:32b",
            SelectedTarget: "Server-Rack-1",
            Success: true,
            NumCtx: 65536,
            KeepAliveSeconds: -1,
            DurationMs: 1420,
            Reason: "Preload complete",
            Timestamp: DateTime.UtcNow,
            IsActive: false);

        _telemetryMock.Setup(t => t.GetLatestModelPreload()).Returns(preloadRecord);

        var cut = Render<WorkerStatusCard>();

        Assert.Contains("JIT Warmup &amp; Model Residency", cut.Markup);
        Assert.Contains("● Resident", cut.Markup);
        Assert.Contains("qwen2.5-coder:32b", cut.Markup);
        Assert.Contains("Server-Rack-1", cut.Markup);
    }

    [Fact]
    public void WorkerStatusCard_WhenRunningWithActiveWorkspace_LinksRunningBadgeToWorkspaceInspector()
    {
        _workspaceState.SetActiveWorkspace(new Workspace { Id = 7, Name = "Scoped Repo" });
        _workerState.UpdateStatus(new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            42,
            "Implement Feature",
            "ImplementationStage",
            "Agentic",
            "Fast Local GPU",
            0,
            "feature/task-42",
            "Crucible",
            "qwen2.5-coder:32b",
            DateTime.UtcNow.AddMinutes(-1)));

        var cut = Render<WorkerStatusCard>();

        var runningLink = cut.Find("#worker-status-running-link");
        Assert.Equal("A", runningLink.TagName);
        Assert.Equal("/w/7/inspector/42", runningLink.GetAttribute("href"));
    }

    [Fact]
    public void WorkerStatusCard_WhenRunningWithoutActiveTaskId_FallsBackToActiveTasksList()
    {
        _workspaceState.SetActiveWorkspace(new Workspace { Id = 7, Name = "Scoped Repo" });
        _workerState.UpdateStatus(new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            null,
            null,
            null,
            "Agentic",
            "Fast Local GPU",
            0,
            ActiveTasks: new[]
            {
                new ActiveTaskSummary(55, "Fallback Active Task", "ImplementationStage", 1, "default", DateTime.UtcNow)
            }));

        var cut = Render<WorkerStatusCard>();

        var runningLink = cut.Find("#worker-status-running-link");
        Assert.Equal("A", runningLink.TagName);
        Assert.Equal("/w/7/inspector/55", runningLink.GetAttribute("href"));
    }

    [Fact]
    public void WorkerStatusCard_WhenRunningWithNoValidTaskIds_FallsBackToInspectorRoot()
    {
        _workerState.UpdateStatus(new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            null,
            null,
            null,
            "Agentic",
            "Fast Local GPU",
            0,
            ActiveTasks: Array.Empty<ActiveTaskSummary>()));

        var cut = Render<WorkerStatusCard>();
        var runningLink = cut.Find("#worker-status-running-link");
        Assert.Equal("A", runningLink.TagName);
        Assert.Equal("/inspector", runningLink.GetAttribute("href"));

        _workspaceState.SetActiveWorkspace(new Workspace { Id = 7, Name = "Scoped Repo" });
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("/w/7/inspector", cut.Find("#worker-status-running-link").GetAttribute("href"));
        });
    }

    [Theory]
    [InlineData(WorkerExecutionStatus.WaitingForHuman)]
    [InlineData(WorkerExecutionStatus.Blocked)]
    public void WorkerStatusCard_WhenWaitingForHumanOrBlocked_DoesNotRenderRunningLink(WorkerExecutionStatus status)
    {
        _workerState.UpdateStatus(new WorkerStatusSnapshot(
            status,
            42,
            "Paused Task",
            "TaskReview",
            "Agentic",
            "Local GPU",
            status == WorkerExecutionStatus.WaitingForHuman ? 1 : 0));

        var cut = Render<WorkerStatusCard>();

        var statusPill = cut.Find(".worker-status-pill");
        Assert.Equal("DIV", statusPill.TagName);
        Assert.Empty(cut.FindAll("#worker-status-running-link"));
    }

    [Fact]
    public void WorkerStateService_GetRunningInspectorUrl_PrioritizesActiveTaskIdThenActiveTasksAndRespectsWorkspace()
    {
        var withBoth = new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running,
            42,
            "Primary",
            "Impl",
            "Agentic",
            "GPU",
            0,
            ActiveTasks: new[]
            {
                new ActiveTaskSummary(10, "Secondary", "Impl", 1, "default", DateTime.UtcNow)
            });

        Assert.Equal("/inspector/42", WorkerStateService.GetRunningInspectorUrl(withBoth));
        Assert.Equal("/w/5/inspector/42", WorkerStateService.GetRunningInspectorUrl(withBoth, 5));

        var withOnlyList = withBoth with { ActiveTaskId = 0 };
        Assert.Equal("/inspector/10", WorkerStateService.GetRunningInspectorUrl(withOnlyList));
        Assert.Equal("/w/5/inspector/10", WorkerStateService.GetRunningInspectorUrl(withOnlyList, 5));

        var withNone = withBoth with { ActiveTaskId = null, ActiveTasks = Array.Empty<ActiveTaskSummary>() };
        Assert.Equal("/inspector", WorkerStateService.GetRunningInspectorUrl(withNone));
        Assert.Equal("/w/5/inspector", WorkerStateService.GetRunningInspectorUrl(withNone, 5));
    }
}
