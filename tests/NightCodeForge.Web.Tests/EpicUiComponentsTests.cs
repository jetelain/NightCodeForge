using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Backlog;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class EpicUiComponentsTests : BunitContext
{
    private readonly WorkspaceStateService _workspaceState;
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly InMemoryWorkspaceRepository _workspaceRepository;
    private readonly InMemoryWorkflowRepository _workflowRepository;
    private readonly InMemoryTaskDependencyStore _depStore;
    private readonly Mock<ITaskOrchestrator> _orchestratorMock;
    private readonly Mock<IIdeationConversationCoordinator> _ideationMock;
    private readonly TaskMutationService _mutationService;

    public EpicUiComponentsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _workspaceState = new WorkspaceStateService();
        _taskRepository = new InMemoryTaskRepository();
        _workspaceRepository = new InMemoryWorkspaceRepository();
        _workflowRepository = new InMemoryWorkflowRepository();
        _depStore = new InMemoryTaskDependencyStore();
        _orchestratorMock = new Mock<ITaskOrchestrator>();
        _ideationMock = new Mock<IIdeationConversationCoordinator>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        _ideationMock.Setup(c => c.GetWorkspaceConversationsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
            .ReturnsAsync(Array.Empty<Conversation>());

        _mutationService = new TaskMutationService(
            _taskRepository,
            _workspaceRepository,
            _workflowRepository,
            _depStore,
            new MockTaskMarkdownSyncService(),
            _orchestratorMock.Object,
            telemetryMock.Object,
            _ideationMock.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskMutationService>.Instance);

        Services.AddSingleton(_workspaceState);
        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_depStore);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(_depStore));
        Services.AddSingleton<ITaskMarkdownSyncService>(new MockTaskMarkdownSyncService());
        Services.AddSingleton(_orchestratorMock.Object);
        Services.AddSingleton(_ideationMock.Object);
        Services.AddSingleton<ITaskMutationService>(_mutationService);
        Services.AddSingleton(TestHubConnectionHelper.Create());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<IDevQueueService>(new MockDevQueueService());
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton(Mock.Of<ITaskDiffService>());
        Services.AddSingleton<ITaskDiskSyncCoordinator>(new MockTaskDiskSyncCoordinator());
        Services.AddSingleton<IDagLayoutEngine, DagLayoutEngine>();
        Services.AddSingleton(WorkerStateTestHelper.Create(telemetryMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton(Mock.Of<ITaskReviewService>());
        Services.AddSingleton(Mock.Of<IGitHubPullRequestDeliveryService>());
        Services.AddSingleton(Options.Create(new SecurityOptions()));
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public async Task Backlog_RendersEpicsView_ExcludesEpicsFromKanban_AndSupportsEpicScope()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Name = "Epic WS", RepositoryPath = "C:\\repo" });
        _workspaceState.SetActiveWorkspace(ws);

        var docsWf = await _workflowRepository.CreateWorkflowAsync(new WorkflowDefinition
        {
            WorkspaceId = ws.Id,
            Code = StandardWorkflowDefinitions.DocsAndSkillsCode,
            Name = "Docs & Skills",
            Icon = "📚",
            ExecutionMode = WorkflowExecutionMode.BranchAndMerge,
            IsDefault = false
        });

        var epic = await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Epic, Title = "Checkout Overhaul", Description = "End-to-end checkout revamp", Status = TaskOverallStatus.Open, Priority = 1 });
        var child = await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Task, ParentTaskId = epic.Id, Title = "Cart API", Status = TaskOverallStatus.Open, WorkflowId = docsWf.Id });
        var standalone = await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Task, Title = "Fix typo", Status = TaskOverallStatus.Open });

        var cut = Render<Backlog>(p => p.Add(b => b.WorkspaceId, ws.Id));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#kanban-card-" + child.Id)));

        // Epic must NOT appear inside mergeable Kanban columns
        Assert.Empty(cut.FindAll("#kanban-card-" + epic.Id));
        Assert.NotEmpty(cut.FindAll("#kanban-card-" + standalone.Id));
        // Active Epics summary strip & clickable Epic pill & non-default workflow badge render
        Assert.NotEmpty(cut.FindAll("#epics-summary-strip"));
        Assert.NotEmpty(cut.FindAll($"[data-testid='card-epic-pill-{child.Id}']"));
        Assert.NotEmpty(cut.FindAll($"[data-testid='card-workflow-badge-{child.Id}']"));

        // Switch to Epics portfolio view
        cut.Find("#btn-view-epics").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll($"[data-testid='epic-card-{epic.Id}']")));
        Assert.Contains("Checkout Overhaul", cut.Find($"[data-testid='epic-card-{epic.Id}']").TextContent);

        // Click Kanban quick action on Epic card -> pinned Epic context header shown, standalone filtered out
        cut.Find($"#btn-epic-kanban-{epic.Id}").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='epic-context-header']")));
        Assert.NotEmpty(cut.FindAll("#kanban-card-" + child.Id));
        Assert.Empty(cut.FindAll("#kanban-card-" + standalone.Id));
    }

    [Fact]
    public void KanbanBoard_GroupByEpic_RendersSwimlanes()
    {
        var epic = new ForgeTask { Id = 10, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Billing" };
        var child = new ForgeTask { Id = 11, WorkspaceId = 1, ParentTaskId = 10, Title = "Invoices", Status = TaskOverallStatus.Open };
        var standalone = new ForgeTask { Id = 12, WorkspaceId = 1, Title = "Misc", Status = TaskOverallStatus.Open };

        var cut = Render<KanbanBoard>(p => p
            .Add(b => b.Tasks, [child, standalone])
            .Add(b => b.AllTasks, [epic, child, standalone])
            .Add(b => b.GroupByEpic, true));

        Assert.NotEmpty(cut.FindAll("[data-testid='kanban-swimlanes']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='kanban-swimlane-10']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='kanban-swimlane-standalone']"));
    }

    [Fact]
    public void DagVisualizer_EpicScoped_RendersGhostAndSinkNodes_AndInvokesCallbacks()
    {
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Search", Status = TaskOverallStatus.Ready };
        var ext = new ForgeTask { Id = 50, WorkspaceId = 1, ParentTaskId = 90, Title = "Auth Token", Status = TaskOverallStatus.Open };
        var child = new ForgeTask { Id = 101, WorkspaceId = 1, ParentTaskId = 100, Title = "Search Index", Status = TaskOverallStatus.Closed };

        ForgeTask? clickedTask = null;
        int? clickedExternalEpicId = null;

        var cut = Render<DagVisualizer>(p => p
            .Add(d => d.Tasks, [child])
            .Add(d => d.AllTasks, [epic, ext, child])
            .Add(d => d.Dependencies, [(101, 50)])
            .Add(d => d.ScopedEpic, epic)
            .Add(d => d.OnTaskSelected, t => clickedTask = t)
            .Add(d => d.OnExternalEpicSelected, id => clickedExternalEpicId = id));

        var ghost = cut.Find("[data-testid='dag-ghost-node-50']");
        var sink = cut.Find("[data-testid='dag-epic-sink-100']");
        Assert.Contains("EXTERNAL", ghost.TextContent);
        Assert.Contains("VERIFY GATE", sink.TextContent);
        Assert.Contains("Ready for Sign-Off", sink.TextContent);

        ghost.Click();
        Assert.Equal(90, clickedExternalEpicId);

        sink.Click();
        Assert.Equal(100, clickedTask?.Id);
    }

    [Fact]
    public async Task MaintainerPromotionModal_ForEpicWithSuggestedChildren_ShowsBulkPromoteCheckboxAndCallsAtomicService()
    {
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Mobile Nav", Status = TaskOverallStatus.Suggested, BaseBranch = "main", Priority = 2 };
        var child1 = new ForgeTask { Id = 101, WorkspaceId = 1, ParentTaskId = 100, Title = "Tab Bar", Status = TaskOverallStatus.Suggested };
        var child2 = new ForgeTask { Id = 102, WorkspaceId = 1, ParentTaskId = 100, Title = "Drawer", Status = TaskOverallStatus.Suggested };

        await _taskRepository.CreateAsync(epic);
        await _taskRepository.CreateAsync(child1);
        await _taskRepository.CreateAsync(child2);

        var cut = Render<MaintainerPromotionModal>(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.TargetTask, epic)
            .Add(m => m.AllTasks, [epic, child1, child2]));

        var checkbox = cut.Find("#chk-promote-suggested-children");
        checkbox.Change(true);

        _orchestratorMock.Setup(o => o.PromoteSuggestedBatchAsync(
                It.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(new[] { child1.Id, child2.Id, epic.Id })),
                2,
                It.IsAny<MergeMode>(),
                "main",
                It.IsAny<TaskDifficulty?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([child1.Id, child2.Id, epic.Id]);

        cut.Find("button.forge-btn-primary").Click();

        _orchestratorMock.Verify(o => o.PromoteSuggestedBatchAsync(
            It.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(new[] { child1.Id, child2.Id, epic.Id })),
            2,
            It.IsAny<MergeMode>(),
            "main",
            It.IsAny<TaskDifficulty?>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TaskCreationModal_PreservesSelectedKindAndParentEpic_AcrossUnrelatedReRenders()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Name = "Modal WS", RepositoryPath = "C:\\repo" });
        var epic = await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Epic, Title = "Parent Epic", Status = TaskOverallStatus.Open });
        await _workflowRepository.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.Standard3AgentCode, Name = "Std", ExecutionMode = WorkflowExecutionMode.BranchAndMerge, IsDefault = true });
        await _workflowRepository.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.EpicVerificationCode, Name = "Epic", ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch });

        var creationUi = new TaskCreationUiService(
            _taskRepository,
            _workspaceRepository,
            _workflowRepository,
            new MockTaskMarkdownSyncService(),
            Mock.Of<IGitHubTaskMirrorService>(),
            Mock.Of<IGitHubPullRequestDeliveryService>(),
            Mock.Of<ITaskJobQueue>(),
            new Mock<ITaskAttachmentRepository>().Object,
            Options.Create(new SecurityOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskCreationUiService>.Instance);
        Services.AddSingleton<ITaskCreationUiService>(creationUi);

        var cut = Render<TaskCreationModal>(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.WorkspaceId, ws.Id));

        cut.Find("#modal-parent-epic-select").Change(epic.Id.ToString());
        Assert.Equal(epic.Id.ToString(), cut.Find("#modal-parent-epic-select").GetAttribute("value"));

        // Simulate unrelated parent re-render while modal stays open
        cut.Render(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.WorkspaceId, ws.Id)
            .Add(m => m.DefaultBaseBranch, "develop"));
        Assert.Equal(epic.Id.ToString(), cut.Find("#modal-parent-epic-select").GetAttribute("value"));

        // Switch to Epic and re-render again
        cut.Find("#modal-task-kind-select").Change(TaskKind.Epic.ToString());
        cut.Render(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.WorkspaceId, ws.Id));
        Assert.Equal(TaskKind.Epic.ToString(), cut.Find("#modal-task-kind-select").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#modal-parent-epic-select"));
    }

    [Fact]
    public async Task Backlog_BookmarkedArchivedClosedEpicRoute_StillRendersEpicContextHeader()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Name = "Archive WS", RepositoryPath = "C:\\repo" });
        _workspaceState.SetActiveWorkspace(ws);

        var oldClosedEpic = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Kind = TaskKind.Epic,
            Title = "Legacy Completed Epic",
            Description = "Old closed epic beyond 7-day retention cutoff.",
            Status = TaskOverallStatus.Closed,
            UpdatedAt = DateTime.UtcNow.AddDays(-30),
            CreatedAt = DateTime.UtcNow.AddDays(-45)
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Kind = TaskKind.Task,
            Title = "Active Task",
            Status = TaskOverallStatus.Open
        });

        var cut = Render<Backlog>(p => p
            .Add(b => b.WorkspaceId, ws.Id)
            .Add(b => b.EpicId, oldClosedEpic.Id));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='epic-context-header']")));
        Assert.Contains("Legacy Completed Epic", cut.Find("[data-testid='epic-context-header']").TextContent);
        Assert.Contains("Closed", cut.Find("[data-testid='epic-context-lifecycle']").TextContent);
    }

    [Fact]
    public async Task TaskDetailDrawer_ForReadyEpic_ShowsChildrenRoundsAndApproveButton()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.EpicVerificationRounds, new List<EpicVerificationRoundRecord>
        {
            new(1, new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc), "epic-verify", "qwen3", true, 5, 5, 0, "ok", EpicVerificationVerdict.Passed, "All goals met.", [])
        });

        var epic = new ForgeTask
        {
            Id = 300,
            WorkspaceId = 1,
            Kind = TaskKind.Epic,
            Title = "Notifications",
            Status = TaskOverallStatus.Ready,
            PipelineDataJson = bag.ToJson()
        };
        await _taskRepository.CreateAsync(epic);
        var child = new ForgeTask { Id = 301, WorkspaceId = 1, ParentTaskId = 300, Title = "Email sender", Status = TaskOverallStatus.Closed };

        _orchestratorMock.Setup(o => o.ApproveAndCloseEpicAsync(300, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompleteTaskResult(CompleteTaskStatus.Completed, "Closed"));

        var cut = Render<TaskDetailDrawer>(p => p
            .Add(d => d.IsOpen, true)
            .Add(d => d.Task, epic)
            .Add(d => d.AllTasks, [epic, child]));

        Assert.NotEmpty(cut.FindAll("[data-testid='drawer-epic-children']"));
        Assert.Contains("Email sender", cut.Find("[data-testid='drawer-epic-children']").TextContent);
        Assert.NotEmpty(cut.FindAll("[data-testid='drawer-verification-round-1']"));
        Assert.Contains("All goals met.", cut.Find("[data-testid='drawer-verification-round-1']").TextContent);
        Assert.NotEmpty(cut.FindAll("#btn-drawer-approve-close-epic"));

        cut.Find("#btn-drawer-approve-close-epic").Click();
        _orchestratorMock.Verify(o => o.ApproveAndCloseEpicAsync(300, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TaskDetail_ForReadyEpic_HidesGitDiffTab_AndShowsApproveAction()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Name = "Detail WS", RepositoryPath = "C:\\repo" });
        _workspaceState.SetActiveWorkspace(ws);
        var epic = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Kind = TaskKind.Epic,
            Title = "Analytics",
            Status = TaskOverallStatus.Ready
        });
        var child = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            ParentTaskId = epic.Id,
            Title = "Event ingestion",
            Status = TaskOverallStatus.Closed
        });

        var cut = Render<TaskDetail>(p => p
            .Add(d => d.WorkspaceId, ws.Id)
            .Add(d => d.TaskId, epic.Id));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#btn-approve-close-epic")));
        Assert.Empty(cut.FindAll("#tab-btn-changes"));
        Assert.Empty(cut.FindAll("#btn-open-review-room"));
        Assert.Contains("Event ingestion", cut.Find("[data-testid='task-epic-children-card']").TextContent);
    }
}
