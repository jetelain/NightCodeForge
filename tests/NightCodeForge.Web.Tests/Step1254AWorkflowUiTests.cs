using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Backlog;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class Step1254AWorkflowUiTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepo = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepo = new();
    private readonly InMemoryWorkflowRepository _workflowRepo = new();
    private readonly TaskMutationService _mutationService;
    private readonly Workspace _workspace;
    private readonly WorkflowDefinition _standardWorkflow;
    private readonly WorkflowDefinition _docsWorkflow;

    public Step1254AWorkflowUiTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        _workspace = _workspaceRepo.CreateAsync(new Workspace { Name = "UiWS", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" }).GetAwaiter().GetResult();
        _standardWorkflow = _workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateStandard3AgentWorkflow()).GetAwaiter().GetResult();
        _docsWorkflow = _workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateDocsAndSkillsWorkflow()).GetAwaiter().GetResult();

        _mutationService = new TaskMutationService(
            _taskRepo,
            _workspaceRepo,
            _workflowRepo,
            new InMemoryTaskDependencyStore(),
            Mock.Of<ITaskMarkdownSyncService>(),
            Mock.Of<ITaskOrchestrator>(),
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<IIdeationConversationCoordinator>(),
            NullLogger<TaskMutationService>.Instance);

        Services.AddSingleton<ITaskRepository>(_taskRepo);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepo);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepo);
        Services.AddSingleton<ITaskMutationService>(_mutationService);
        Services.AddSingleton(Mock.Of<IIdeationConversationCoordinator>());
        Services.AddSingleton(Mock.Of<IDevQueueService>());
        Services.AddSingleton(Mock.Of<ITaskReviewService>());
        Services.AddSingleton(Mock.Of<IGitHubPullRequestDeliveryService>());
        var attachmentUiMock = new Mock<IAttachmentUiService>();
        attachmentUiMock
            .Setup(s => s.LoadTaskAttachmentsAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TaskAttachment>());
        Services.AddSingleton(attachmentUiMock.Object);
        Services.AddSingleton(Mock.Of<NightCodeForge.Core.Execution.IBackgroundTaskRunner>());
        Services.AddSingleton<IOptions<SecurityOptions>>(Options.Create(new SecurityOptions()));
        Services.AddSingleton<ToastService>();
        Services.AddSingleton<WorkspaceStateService>();
    }

    [Theory]
    [InlineData(TaskOverallStatus.Draft, false, true)]
    [InlineData(TaskOverallStatus.Suggested, false, true)]
    [InlineData(TaskOverallStatus.Open, false, true)]
    [InlineData(TaskOverallStatus.Open, true, false)]
    [InlineData(TaskOverallStatus.Reviewed, false, false)]
    [InlineData(TaskOverallStatus.Implemented, false, false)]
    [InlineData(TaskOverallStatus.Ready, false, false)]
    [InlineData(TaskOverallStatus.Closed, false, false)]
    public void TaskWorkflowPresentationHelper_CanEditWorkflow_EnforcesEligibility(
        TaskOverallStatus status,
        bool hasExecutionRun,
        bool expected)
    {
        var task = new ForgeTask { Status = status, HasExecutionRun = hasExecutionRun };
        Assert.Equal(expected, TaskWorkflowPresentationHelper.CanEditWorkflow(task));
    }

    [Fact]
    public async Task TaskMutationService_UpdateWorkflowAsync_UpdatesUnstartedTaskAndRejectsLockedOrForeignWorkflow()
    {
        var task = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Docs task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            WorkflowId = _standardWorkflow.Id
        });

        await _mutationService.UpdateWorkflowAsync(task, _docsWorkflow.Id);
        Assert.Equal(_docsWorkflow.Id, task.WorkflowId);

        var history = await _taskRepo.GetHistoryAsync(task.Id);
        Assert.Contains(history, h => h.ChangeReason != null && h.ChangeReason.Contains("docs-and-skills"));

        // Foreign workspace workflow rejected
        var foreignWorkflow = await _workflowRepo.CreateWorkflowAsync(new WorkflowDefinition
        {
            Name = "Foreign",
            Code = "foreign-wf",
            WorkspaceId = _workspace.Id + 999
        });
        await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            _mutationService.UpdateWorkflowAsync(task, foreignWorkflow.Id));

        // Started task rejected
        task.HasExecutionRun = true;
        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() =>
            _mutationService.UpdateWorkflowAsync(task, _standardWorkflow.Id));
    }

    [Fact]
    public void TaskDetailDrawer_ShowsWorkflowBadgeAndEditableSelectOnlyWhileUnstarted()
    {
        var editableTask = new ForgeTask
        {
            Id = 10,
            WorkspaceId = _workspace.Id,
            Title = "Update docs",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            WorkflowId = _docsWorkflow.Id,
            Workflow = _docsWorkflow
        };

        var cutEditable = Render<TaskDetailDrawer>(p => p
            .Add(x => x.IsOpen, true)
            .Add(x => x.Task, editableTask));

        Assert.Contains("Docs & Skills", cutEditable.Find("[data-testid='drawer-workflow-badge']").TextContent);
        var select = cutEditable.Find("#drawer-workflow-select");
        Assert.Contains("docs-and-skills", select.InnerHtml);

        var lockedTask = new ForgeTask
        {
            Id = 11,
            WorkspaceId = _workspace.Id,
            Title = "Running docs task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            WorkflowId = _docsWorkflow.Id,
            Workflow = _docsWorkflow
        };

        var cutLocked = Render<TaskDetailDrawer>(p => p
            .Add(x => x.IsOpen, true)
            .Add(x => x.Task, lockedTask));

        Assert.Contains("Docs & Skills", cutLocked.Find("[data-testid='drawer-workflow-badge']").TextContent);
        Assert.Empty(cutLocked.FindAll("#drawer-workflow-select"));
    }

    [Fact]
    public void TaskWorkflowPresentationHelper_MissingExplicitWorkflowId_DoesNotFallbackToDefault()
    {
        var task = new ForgeTask { WorkflowId = 9999, Workflow = null };
        var resolved = TaskWorkflowPresentationHelper.ResolveAssignedWorkflow(task, [_standardWorkflow, _docsWorkflow]);
        Assert.Null(resolved);
        Assert.Contains("Missing Workflow (#9999)", TaskWorkflowPresentationHelper.GetBadgeLabel(resolved, task));
    }

    [Fact]
    public async Task TaskDetailPage_ShowsWorkflowBadgeAndEditableSelectOnlyWhileUnstarted()
    {
        var depStore = new InMemoryTaskDependencyStore();
        var markdownSync = new MockTaskMarkdownSyncService();
        var orchestrator = new MockTaskOrchestrator();
        var reviewService = new TaskReviewService(
            _taskRepo,
            new TaskDiffReader(_taskRepo, _workspaceRepo, Mock.Of<IGitWorkspaceManager>(), NullLogger<TaskDiffReader>.Instance),
            new TaskPullRequestService(_taskRepo, _workspaceRepo, new NightCodeForge.Core.Concurrency.WorkspaceLockProvider(), Mock.Of<IGitHubPullRequestDeliveryService>(), markdownSync, NullLogger<TaskPullRequestService>.Instance),
            orchestrator,
            NullLogger<TaskReviewService>.Instance);

        Services.AddSingleton<ITaskDependencyStore>(depStore);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(depStore));
        Services.AddSingleton<ITaskMarkdownSyncService>(markdownSync);
        Services.AddSingleton<ITaskOrchestrator>(orchestrator);
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ITaskReviewService>(reviewService);
        Services.AddSingleton<ITaskDiffService>(new TaskDiffService(reviewService));
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        Services.AddSingleton(new ReviewCommentStateService());
        Services.AddSingleton(TestHubConnectionHelper.Create());
        TestServices.AddDefaultWebUiServices(Services);

        var editableTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Page editable docs task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            WorkflowId = _docsWorkflow.Id,
            Workflow = _docsWorkflow
        });

        var cutEditable = Render<NightCodeForge.Web.Components.Pages.TaskDetail>(p => p.Add(x => x.TaskId, editableTask.Id));
        Assert.Contains("Docs & Skills", cutEditable.Find("[data-testid='task-workflow-badge']").TextContent);
        Assert.NotNull(cutEditable.Find("#task-detail-workflow-select"));

        var lockedTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Page locked docs task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            WorkflowId = _docsWorkflow.Id,
            Workflow = _docsWorkflow
        });

        var cutLocked = Render<NightCodeForge.Web.Components.Pages.TaskDetail>(p => p.Add(x => x.TaskId, lockedTask.Id));
        Assert.Contains("Docs & Skills", cutLocked.Find("[data-testid='task-workflow-badge']").TextContent);
        Assert.Empty(cutLocked.FindAll("#task-detail-workflow-select"));
    }
}
