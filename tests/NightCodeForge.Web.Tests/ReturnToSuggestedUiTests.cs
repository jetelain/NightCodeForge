using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Backlog;
using NightCodeForge.Web.Components.Inbox;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class ReturnToSuggestedUiTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepository = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepository = new();
    private readonly MockTaskOrchestrator _orchestrator = new();
    private readonly Mock<IIdeationConversationCoordinator> _ideationMock = new();
    private readonly ToastService _toastService;
    private readonly WorkerStateService _workerState;
    private readonly TaskMutationService _mutationService;

    public ReturnToSuggestedUiTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _toastService = TestServices.CreateToastService();
        _workerState = WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object);

        _workspaceRepository.CreateAsync(new Workspace
        {
            Id = 1,
            Name = "Test Workspace",
            RepositoryPath = Path.GetTempPath(),
            DefaultBaseBranch = "main"
        }).GetAwaiter().GetResult();

        _mutationService = new TaskMutationService(
            _taskRepository,
            _workspaceRepository,
            new InMemoryWorkflowRepository(),
            new InMemoryTaskDependencyStore(),
            new MockTaskMarkdownSyncService(),
            _orchestrator,
            new Mock<IOperationsTelemetryService>().Object,
            _ideationMock.Object,
            NullLogger<TaskMutationService>.Instance);

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<ITaskOrchestrator>(_orchestrator);
        Services.AddSingleton<ITaskMutationService>(_mutationService);
        Services.AddSingleton<ITaskHistoryDiffService>(new TaskHistoryDiffService());
        Services.AddSingleton<IDevQueueService>(new MockDevQueueService());
        Services.AddSingleton(_toastService);
        Services.AddSingleton(_workerState);
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Theory]
    [InlineData(TaskOverallStatus.Open, null, true)]
    [InlineData(TaskOverallStatus.Reviewed, null, true)]
    [InlineData(TaskOverallStatus.Implemented, null, true)]
    [InlineData(TaskOverallStatus.Ready, null, true)]
    [InlineData(TaskOverallStatus.Failed, null, true)]
    [InlineData(TaskOverallStatus.Cancelled, null, true)]
    [InlineData(TaskOverallStatus.Suggested, null, false)]
    [InlineData(TaskOverallStatus.Draft, null, false)]
    [InlineData(TaskOverallStatus.Triage, null, false)]
    [InlineData(TaskOverallStatus.Rejected, null, false)]
    [InlineData(TaskOverallStatus.Closed, null, false)]
    [InlineData(TaskOverallStatus.Ready, "deadbeef", false)]
    public void Helper_CanReturnToSuggested_MatchesSpecification(
        TaskOverallStatus status,
        string? squashCommitSha,
        bool expected)
    {
        var task = new ForgeTask
        {
            Id = 1,
            Status = status,
            SquashCommitSha = squashCommitSha
        };

        Assert.Equal(expected, ReturnToSuggestedPresentationHelper.CanReturnToSuggested(task));
    }

    [Fact]
    public async Task ReturnToSuggestedModal_ShowsAllConditionalWarnings_AndConfirmsWithDiscardFlag()
    {
        var task = new ForgeTask
        {
            Id = 10,
            WorkspaceId = 1,
            Title = "Started task with open PR",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PullRequestNumber = 77
        };
        await _taskRepository.CreateWithBaselineAsync(task, null, AuditActors.User, "baseline");

        var downstream = new ForgeTask
        {
            Id = 11,
            WorkspaceId = 1,
            Title = "Blocked downstream",
            Status = TaskOverallStatus.Open
        };
        await _taskRepository.CreateWithBaselineAsync(downstream, [task.Id], AuditActors.User, "baseline");

        ReturnToSuggestedResult? demotedResult = null;
        var closed = false;

        var cut = Render<ReturnToSuggestedModal>(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.TargetTask, task)
            .Add(m => m.OnDemoted, res => demotedResult = res)
            .Add(m => m.OnClosed, () => closed = true));

        Assert.Contains("Started Work Will Be Cleared", cut.Find("#rts-execution-warning").TextContent);
        Assert.Contains("PR #77", cut.Find("#rts-open-pr-warning").TextContent);
        Assert.Contains("#11", cut.Find("#rts-dependents-notice").TextContent);
        Assert.Empty(cut.FindAll("#rts-cancelled-restore-notice"));

        cut.Find("#return-to-suggested-reason-input").Change("Blocked on API contract");
        await cut.Find("#btn-confirm-return-to-suggested").ClickAsync(new());

        Assert.Equal((10, "Blocked on API contract", true, AuditActors.User), _orchestrator.LastReturnToSuggestedCall);
        Assert.NotNull(demotedResult);
        Assert.True(closed);
        Assert.Equal(TaskOverallStatus.Suggested, task.Status);
        Assert.True(IdeationRefinementHelper.CanRefine(task));
        _ideationMock.Verify(i => i.MarkWorkspaceContextDirty(1), Times.Once);
    }

    [Fact]
    public async Task ReturnToSuggestedModal_ForCancelledTask_ShowsRestoreNotice()
    {
        var task = new ForgeTask
        {
            Id = 15,
            WorkspaceId = 1,
            Title = "Cancelled task",
            Status = TaskOverallStatus.Cancelled,
            HasExecutionRun = false
        };
        await _taskRepository.CreateWithBaselineAsync(task, null, AuditActors.User, "baseline");

        var cut = Render<ReturnToSuggestedModal>(p => p
            .Add(m => m.IsOpen, true)
            .Add(m => m.TargetTask, task));

        Assert.NotEmpty(cut.FindAll("#rts-cancelled-restore-notice"));
        Assert.Empty(cut.FindAll("#rts-execution-warning"));
        Assert.Empty(cut.FindAll("#rts-open-pr-warning"));
    }

    [Fact]
    public async Task KanbanCard_ActionsMenu_ShowsReturnToSuggestedForEligibleTask_AndInvokesCallback()
    {
        var task = new ForgeTask
        {
            Id = 20,
            WorkspaceId = 1,
            Title = "Open card",
            Status = TaskOverallStatus.Open
        };

        ForgeTask? callbackTask = null;
        var cut = Render<KanbanCard>(p => p
            .Add(c => c.Task, task)
            .Add(c => c.OnReturnToSuggested, t => callbackTask = t));

        await cut.Find("#card-actions-trigger-20").ClickAsync(new());
        var menuItem = cut.Find("#card-menu-return-suggested-20");
        Assert.Contains("Return to Suggested", menuItem.TextContent);

        await menuItem.ClickAsync(new());
        Assert.Same(task, callbackTask);

        // Suggested card hides Return to Suggested
        var suggested = new ForgeTask { Id = 21, WorkspaceId = 1, Title = "Suggested card", Status = TaskOverallStatus.Suggested };
        var cutSuggested = Render<KanbanCard>(p => p.Add(c => c.Task, suggested));
        await cutSuggested.Find("#card-actions-trigger-21").ClickAsync(new());
        Assert.Empty(cutSuggested.FindAll("#card-menu-return-suggested-21"));
    }

    [Fact]
    public async Task TaskDetailDrawer_ShowsReturnToSuggestedButton_AndUnlocksRefineAfterDemotion()
    {
        var task = new ForgeTask
        {
            Id = 30,
            WorkspaceId = 1,
            Title = "Drawer task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true
        };
        await _taskRepository.CreateWithBaselineAsync(task, null, AuditActors.User, "baseline");

        ForgeTask? updated = null;
        var cut = Render<TaskDetailDrawer>(p => p
            .Add(d => d.IsOpen, true)
            .Add(d => d.Task, task)
            .Add(d => d.OnTaskUpdated, t => updated = t));

        Assert.Empty(cut.FindAll("#btn-drawer-refine-ideation"));
        await cut.Find("#btn-drawer-return-to-suggested").ClickAsync(new());
        await cut.Find("#btn-confirm-return-to-suggested").ClickAsync(new());

        Assert.NotNull(updated);
        Assert.Equal(TaskOverallStatus.Suggested, task.Status);
        Assert.True(IdeationRefinementHelper.CanRefine(task));
        Assert.NotEmpty(cut.FindAll("#btn-drawer-refine-ideation"));
    }

    [Fact]
    public async Task QuestionCard_AndInbox_ReturnToSuggestedRemovesPendingQuestions()
    {
        var task = new ForgeTask
        {
            Id = 40,
            WorkspaceId = 1,
            Title = "Waiting task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            IsWaitingForHuman = true,
            Questions =
            [
                new Question
                {
                    Id = 401,
                    TaskId = 40,
                    Prompt = "Which database?",
                    Status = QuestionStatus.Pending,
                    AskedAt = DateTime.UtcNow
                }
            ]
        };
        await _taskRepository.CreateWithBaselineAsync(task, null, AuditActors.User, "baseline");

        var cut = Render<Inbox>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#btn-question-return-to-suggested-40")));

        await cut.Find("#btn-question-return-to-suggested-40").ClickAsync(new());
        await cut.Find("#btn-confirm-return-to-suggested").ClickAsync(new());

        Assert.Equal((40, null, true, AuditActors.User), _orchestrator.LastReturnToSuggestedCall);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#inbox-empty-state")));
    }
}
