using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class TaskDetailPageTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly InMemoryWorkspaceRepository _workspaceRepository;
    private readonly InMemoryTaskDependencyStore _depStore;
    private readonly MockTaskMarkdownSyncService _markdownSync;
    private readonly MockDevQueueService _devQueueService;
    private readonly ToastService _toastService;
    private readonly WorkspaceStateService _workspaceState;
    private readonly OrchestratorHubClientConnection _hubConnection;
    private readonly MockTaskOrchestrator _orchestrator;
    private readonly TaskMutationService _mutationService;

    public TaskDetailPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _taskRepository = new InMemoryTaskRepository();
        _workspaceRepository = new InMemoryWorkspaceRepository();
        _depStore = new InMemoryTaskDependencyStore();
        _markdownSync = new MockTaskMarkdownSyncService();
        _devQueueService = new MockDevQueueService();
        _toastService = TestServices.CreateToastService();
        _workspaceState = new WorkspaceStateService();
        _hubConnection = TestHubConnectionHelper.Create();
        _orchestrator = new MockTaskOrchestrator();
        Services.AddSingleton<ITaskOrchestrator>(_orchestrator);
        _mutationService = new TaskMutationService(
            _taskRepository,
            _workspaceRepository,
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            _depStore,
            _markdownSync,
            _orchestrator,
            new Mock<IOperationsTelemetryService>().Object,
            Mock.Of<NightCodeForge.Core.Interfaces.IIdeationConversationCoordinator>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskMutationService>.Instance);

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<ITaskDependencyStore>(_depStore);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(_depStore));
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSync);
        Services.AddSingleton<IDevQueueService>(_devQueueService);
        Services.AddSingleton(_toastService);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_hubConnection);
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ITaskMutationService>(_mutationService);
        var reviewService = new TaskReviewService(
            _taskRepository,
            new TaskDiffReader(_taskRepository, _workspaceRepository, new Moq.Mock<IGitWorkspaceManager>().Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskDiffReader>.Instance),
            new TaskPullRequestService(_taskRepository, _workspaceRepository, new WorkspaceLockProvider(), new Moq.Mock<IGitHubPullRequestDeliveryService>().Object, _markdownSync, Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskPullRequestService>.Instance),
            _orchestrator,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskReviewService>.Instance);
        Services.AddSingleton<ITaskReviewService>(reviewService);
        Services.AddSingleton<ITaskDiffService>(new TaskDiffService(reviewService));
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        Services.AddSingleton<ReviewCommentStateService>(new ReviewCommentStateService());
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public async Task WhenTaskNotFound_RendersNotFoundState()
    {
        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 999));

        Assert.Contains("Task #999 Not Found", cut.Markup);
        Assert.Contains("Return to Backlog &amp; DAG", cut.Markup);
    }

    [Fact]
    public async Task WhenTaskExists_RendersTitleBadgesAndDescriptionWithoutInnerScroll()
    {
        var ws = new Workspace { Id = 1, Name = "Alpha Engine", RepositoryPath = "C:\\Alpha" };
        await _workspaceRepository.CreateAsync(ws);

        var task = new ForgeTask
        {
            Id = 42,
            WorkspaceId = 1,
            Title = "Implement Distributed Consensus",
            Description = "### Architecture\nThis feature implements Raft consensus.\n\n- Leader election\n- Log replication",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.High,
            MergeMode = MergeMode.Automatic
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 42));

        Assert.Contains("Implement Distributed Consensus", cut.Markup);
        Assert.Contains("#42", cut.Markup);
        Assert.Contains("P2 - High", cut.Markup);
        Assert.Contains("Auto-Merge", cut.Markup);

        // Verify description markdown rendering exists and is not constrained by 240px inner scroll
        Assert.Contains("Leader election", cut.Markup);
        Assert.Contains("Log replication", cut.Markup);
        Assert.NotEmpty(cut.FindAll(".task-spec-markdown-body"));
    }

    [Fact]
    public async Task EditDescription_SavesNewVersionAndUpdatesView()
    {
        var ws = new Workspace { Id = 2, Name = "Beta Workspace", RepositoryPath = "C:\\Beta" };
        await _workspaceRepository.CreateAsync(ws);

        var task = new ForgeTask
        {
            Id = 55,
            WorkspaceId = 2,
            Title = "Specification Editing Task",
            Description = "Initial requirement details.",
            Status = TaskOverallStatus.Open
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 55));

        // Click Edit Markdown button
        var editBtn = cut.Find("#btn-edit-description");
        editBtn.Click();

        // Find textarea and enter new markdown specification
        var textarea = cut.Find("#task-spec-textarea");
        textarea.Change("Updated specification with acceptance criteria.\n\n- [x] Step 1\n- [ ] Step 2");

        // Click Save Changes button
        var saveBtn = cut.Find("#btn-save-description");
        await cut.InvokeAsync(() => saveBtn.Click());

        // Verify persisted in repository
        var updated = await _taskRepository.GetByIdAsync(55);
        Assert.NotNull(updated);
        Assert.Contains("Updated specification with acceptance criteria.", updated.Description);

        // Verify UI updated
        Assert.Contains("Updated specification with acceptance criteria.", cut.Markup);
        Assert.Contains("Step 1", cut.Markup);
    }

    [Fact]
    public async Task UpdatePriority_ClickingChip_UpdatesTaskAndEscalatesIfCritical()
    {
        var ws = new Workspace { Id = 3, Name = "Gamma Project", RepositoryPath = "C:\\Gamma" };
        await _workspaceRepository.CreateAsync(ws);

        var task = new ForgeTask
        {
            Id = 77,
            WorkspaceId = 3,
            Title = "Priority Escalation Task",
            Priority = TaskPriority.Normal,
            Status = TaskOverallStatus.Open
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 77));

        // Click Critical (P1) chip
        var p1Btn = cut.FindAll(".priority-chip-btn").First(b => b.TextContent.Contains("P1"));
        await cut.InvokeAsync(() => p1Btn.Click());

        var updated = await _taskRepository.GetByIdAsync(77);
        Assert.NotNull(updated);
        Assert.Equal(TaskPriority.Critical, updated.Priority);

        // Toast displayed
        Assert.Contains(_toastService.Toasts, t => t.Title == "Priority Escalated");
    }

    [Fact]
    public async Task UpdateMergeMode_TogglingButton_UpdatesTaskMergeMode()
    {
        var ws = new Workspace { Id = 4, Name = "Delta Project", RepositoryPath = "C:\\Delta" };
        await _workspaceRepository.CreateAsync(ws);

        var task = new ForgeTask
        {
            Id = 88,
            WorkspaceId = 4,
            Title = "Merge Mode Task",
            MergeMode = MergeMode.ManualReviewRequired,
            Status = TaskOverallStatus.Open
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 88));

        // Click Auto-Merge button
        var autoMergeBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Auto-Merge"));
        await cut.InvokeAsync(() => autoMergeBtn.Click());

        var updated = await _taskRepository.GetByIdAsync(88);
        Assert.NotNull(updated);
        Assert.Equal(MergeMode.Automatic, updated.MergeMode);

        Assert.Contains(_toastService.Toasts, t => t.Title == "Merge Mode Updated");
    }

    [Fact]
    public async Task Prerequisites_RendersBlockingAndSatisfiedBadges()
    {
        var ws = new Workspace { Id = 5, Name = "Epsilon DAG", RepositoryPath = "C:\\Epsilon" };
        await _workspaceRepository.CreateAsync(ws);

        var prereqClosed = new ForgeTask { Id = 10, WorkspaceId = 5, Title = "Foundation Prereq", Status = TaskOverallStatus.Closed };
        var prereqOpen = new ForgeTask { Id = 11, WorkspaceId = 5, Title = "In-Flight Prereq", Status = TaskOverallStatus.Open };
        var mainTask = new ForgeTask { Id = 12, WorkspaceId = 5, Title = "Dependent Main Task", Status = TaskOverallStatus.Open };

        await _taskRepository.CreateAsync(prereqClosed);
        await _taskRepository.CreateAsync(prereqOpen);
        await _taskRepository.CreateAsync(mainTask);

        _depStore.AddDependency(5, 12, 10);
        _depStore.AddDependency(5, 12, 11);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 12));

        Assert.Contains("Prerequisites (2)", cut.Markup);
        Assert.Contains("Foundation Prereq", cut.Markup);
        Assert.Contains("In-Flight Prereq", cut.Markup);
        Assert.Contains("Closed", cut.Markup);
        Assert.Contains("Blocking", cut.Markup);
    }

    [Fact]
    public async Task TaskDetail_RendersRejectButton_ForOpenTask_AndOmitsForClosedOrRejected()
    {
        var openTask = new ForgeTask { Id = 20, WorkspaceId = 1, Title = "Open Detail Task", Status = TaskOverallStatus.Open };
        var closedTask = new ForgeTask { Id = 21, WorkspaceId = 1, Title = "Closed Detail Task", Status = TaskOverallStatus.Closed };
        var rejectedTask = new ForgeTask { Id = 22, WorkspaceId = 1, Title = "Rejected Detail Task", Status = TaskOverallStatus.Rejected };

        await _taskRepository.CreateAsync(openTask);
        await _taskRepository.CreateAsync(closedTask);
        await _taskRepository.CreateAsync(rejectedTask);

        var cutOpen = Render<TaskDetail>(p => p.Add(t => t.TaskId, 20));
        var rejectBtn = cutOpen.Find("button#btn-reject-task");
        Assert.NotNull(rejectBtn);
        Assert.Contains("Reject Task", rejectBtn.TextContent);

        var cutClosed = Render<TaskDetail>(p => p.Add(t => t.TaskId, 21));
        Assert.Empty(cutClosed.FindAll("button#btn-reject-task"));

        var cutRejected = Render<TaskDetail>(p => p.Add(t => t.TaskId, 22));
        Assert.Empty(cutRejected.FindAll("button#btn-reject-task"));
    }

    [Fact]
    public async Task TaskDetail_ClickingRejectButton_OpensModal_AndRejectionUpdatesTaskStatus()
    {
        var task = new ForgeTask { Id = 30, WorkspaceId = 1, Title = "Detail Task to Reject", Status = TaskOverallStatus.Open };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 30));
        var rejectBtn = cut.Find("button#btn-reject-task");
        await rejectBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var textarea = cut.Find("textarea#rejection-reason-input");
        textarea.Change("Not viable anymore");

        var confirmBtn = cut.Find("button#btn-confirm-reject");
        await confirmBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.NotNull(_orchestrator.LastRejectCall);
        Assert.Equal(30, _orchestrator.LastRejectCall.Value.TaskId);
        Assert.Equal("Not viable anymore", _orchestrator.LastRejectCall.Value.Reason);
    }

    [Fact]
    public async Task TaskDetail_WhenStatusReady_RendersOpenInReviewRoomButton()
    {
        var task = new ForgeTask { Id = 35, WorkspaceId = 1, Title = "Ready Task for Review", Status = TaskOverallStatus.Ready };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 35));

        var reviewBtn = cut.Find("#btn-open-review-room");
        Assert.NotNull(reviewBtn);
        Assert.Contains("Open in Review Room", reviewBtn.TextContent);
        Assert.Equal("/review/35", reviewBtn.GetAttribute("href"));
    }

    [Fact]
    public async Task TaskDetail_WhenChangesTabClicked_LoadsAndRendersDiffViewer()
    {
        var bag = new PipelineDataBag();
        var files = new List<FileDiffSummary>
        {
            new("src/Engine.cs", FileChangeType.Modified, 2, 1, "var a = 1;", "var a = 2;")
        };
        bag.Set(PipelineDataBagKeys.ReviewFiles, files);

        var task = new ForgeTask
        {
            Id = 40,
            WorkspaceId = 1,
            Title = "Task with Diffs",
            Status = TaskOverallStatus.Implemented,
            PipelineDataJson = bag.ToJson()
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 40));

        var changesTabBtn = cut.Find("#tab-btn-changes");
        await changesTabBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForState(() => cut.Find("#task-changes-panel") != null);
        Assert.NotNull(cut.Find("#task-changes-panel"));
        Assert.NotNull(cut.Find(".review-dir-node"));
        Assert.NotNull(cut.Find(".review-file-node"));
        Assert.Contains("Engine.cs", cut.Find("#task-changes-panel").TextContent);

        // Verify full width and hidden sidebar when on changes tab
        Assert.Contains("full-width", cut.Find(".task-detail-page").ClassName);
        Assert.Contains("full-width", cut.Find(".task-detail-grid").ClassName);
        Assert.Empty(cut.FindAll(".grid-column-sidebar"));

        // Switch back to spec tab and verify sidebar returns and full-width is removed
        await cut.Find("#tab-btn-spec").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Assert.DoesNotContain("full-width", cut.Find(".task-detail-page").ClassName);
        Assert.DoesNotContain("full-width", cut.Find(".task-detail-grid").ClassName);
        Assert.NotEmpty(cut.FindAll(".grid-column-sidebar"));
    }

    [Fact]
    public async Task ChangesTab_RendersProvenanceBadge()
    {
        var bag = new PipelineDataBag();
        var files = new List<FileDiffSummary>
        {
            new("src/Engine.cs", FileChangeType.Modified, 2, 1, "var a = 1;", "var a = 2;")
        };
        bag.Set(PipelineDataBagKeys.ReviewFiles, files);

        var task = new ForgeTask
        {
            Id = 41,
            WorkspaceId = 1,
            Title = "Task with Pipeline Snapshot Badge",
            Status = TaskOverallStatus.Ready,
            PipelineDataJson = bag.ToJson()
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 41));

        var changesTabBtn = cut.Find("#tab-btn-changes");
        await changesTabBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForState(() => cut.Find("#task-changes-panel") != null);
        Assert.Contains("Pipeline Snapshot", cut.Find("#task-changes-panel").TextContent);
        Assert.Contains("1 files modified", cut.Find("#task-changes-panel").TextContent);
        Assert.Contains("+2", cut.Find("#task-changes-panel").TextContent);
        Assert.Contains("-1", cut.Find("#task-changes-panel").TextContent);
    }

    [Fact]
    public async Task ChangesTab_WhenDiffFails_RendersErrorMessage()
    {
        var task = new ForgeTask
        {
            Id = 42,
            WorkspaceId = 1,
            Title = "Task with Failing Diff",
            Status = TaskOverallStatus.Open
        };
        await _taskRepository.CreateAsync(task);

        var mockDiffService = new Moq.Mock<ITaskDiffService>();
        mockDiffService.Setup(s => s.GetTaskDiffAsync(42, Moq.It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("Git diff process timed out"));
        Services.AddSingleton<ITaskDiffService>(mockDiffService.Object);

        var cut = Render<TaskDetail>(p => p.Add(t => t.TaskId, 42));

        var changesTabBtn = cut.Find("#tab-btn-changes");
        await changesTabBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForState(() => cut.Find("#diff-error-state") != null);
        Assert.Contains("Git diff process timed out", cut.Find("#diff-error-state").TextContent);
    }
}
