using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class TaskInspectorPageTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly InMemoryWorkflowRepository _workflowRepository;
    private readonly Moq.Mock<IOperationsTelemetryService> _telemetryMock;
    private readonly WorkerStateService _workerState;
    private readonly WorkspaceStateService _workspaceState;
    private readonly OrchestratorHubClientConnection _hubConnection;
    private readonly FakeDevQueueService _devQueueService;
    private readonly FakeTaskReviewService _taskReviewService;

    public TaskInspectorPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        _taskRepository = new InMemoryTaskRepository();
        _workflowRepository = new InMemoryWorkflowRepository(new[] { TestWorkflowFixtures.CreateStandardWorkflow() });
        _telemetryMock = new Moq.Mock<IOperationsTelemetryService>();
        _workerState = WorkerStateTestHelper.Create(_telemetryMock.Object);
        _workspaceState = new WorkspaceStateService();
        _hubConnection = TestHubConnectionHelper.Create(workerStateService: _workerState);
        _devQueueService = new FakeDevQueueService();
        _taskReviewService = new FakeTaskReviewService();

        var mockOrchestrator = new MockTaskOrchestrator();
        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<ITaskOrchestrator>(mockOrchestrator);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<ITaskMutationService>(new TaskMutationService(
            _taskRepository,
            new InMemoryWorkspaceRepository(),
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore(),
            new MockTaskMarkdownSyncService(),
            mockOrchestrator,
            new Mock<IOperationsTelemetryService>().Object,
            Mock.Of<NightCodeForge.Core.Interfaces.IIdeationConversationCoordinator>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskMutationService>.Instance));
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        Services.AddSingleton(_workerState);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_hubConnection);
        Services.AddSingleton<IDevQueueService>(_devQueueService);
        Services.AddSingleton<ITaskReviewService>(_taskReviewService);
        Services.AddSingleton<ITaskDiffService>(new TaskDiffService(_taskReviewService));
        Services.AddSingleton<ReviewCommentStateService>();
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        Services.AddSingleton<IOperationsTelemetryService>(_telemetryMock.Object);
    }

    [Fact]
    public void TaskInspector_WhenNoTasks_RendersEmptyState()
    {
        var cut = Render<TaskInspector>();

        Assert.Contains("Task Execution Inspector", cut.Find("h1").TextContent);
        Assert.NotNull(cut.Find("#task-inspector-empty"));
        Assert.Contains("No Executed Tasks Found", cut.Markup);
    }

    [Fact]
    public async Task TaskInspector_WhenTasksExist_RendersTaskSelectorAndInspectorWith1To7Stepper()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 101,
            WorkspaceId = 1,
            Title = "Implement OAuth2 Flow",
            Description = "Full OAuth2 authorization code flow with PKCE.",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "implementation"
        });

        var cut = Render<TaskInspector>();

        cut.WaitForState(() => cut.Markup.Contains("Implement OAuth2 Flow"));

        Assert.Contains("Task Execution Inspector", cut.Find("h1").TextContent);
        Assert.NotNull(cut.Find("#task-inspector-toolbar"));
        Assert.NotNull(cut.Find("#task-selector-dropdown"));

        // Verifies TaskExecutionInspector and 1-7 phases pipeline stepper are rendered
        Assert.NotNull(cut.Find("#task-execution-inspector"));
        Assert.NotNull(cut.Find(".pipeline-stepper-container"));

        // Stepper contains 7 steps
        for (int i = 1; i <= 7; i++)
        {
            Assert.NotNull(cut.Find($"#stage-step-{i}"));
        }
    }

    [Fact]
    public async Task TaskInspector_WhenRouteTaskIdProvided_LoadsSpecifiedTask()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 105,
            WorkspaceId = 1,
            Title = "Database Migration",
            Status = TaskOverallStatus.Reviewed,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 106,
            WorkspaceId = 1,
            Title = "Specified Route Task",
            Status = TaskOverallStatus.Implemented,
            HasExecutionRun = true
        });

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 106));

        cut.WaitForState(() => cut.Markup.Contains("Specified Route Task"));

        Assert.Contains("Specified Route Task", cut.Markup);
        Assert.Contains("Task #106", cut.Markup);
    }

    [Fact]
    public async Task TaskInspector_WhenWorkerRunningDifferentTask_ShowsSwitchButton()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 201,
            WorkspaceId = 1,
            Title = "Selected Finished Task",
            Status = TaskOverallStatus.Closed,
            HasExecutionRun = true
        });

        _workerState.HandleWorkerStatus(WorkerStatusConstants.Running, 202, "implementation", "Local GPU", "Active Running Task", "feature/task-202");

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 201));

        cut.WaitForState(() => cut.Find("#switch-to-active-task-btn") != null);

        var switchBtn = cut.Find("#switch-to-active-task-btn");
        Assert.NotNull(switchBtn);
        Assert.Contains("#202", switchBtn.TextContent);
    }

    [Fact]
    public async Task TaskInspector_WhenMultipleTasksRunning_ShowsAllInRunningOptgroup()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 501,
            WorkspaceId = 1,
            Title = "Task Five-Zero-One",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 502,
            WorkspaceId = 1,
            Title = "Task Five-Zero-Two",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 503,
            WorkspaceId = 1,
            Title = "Task Five-Zero-Three",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        });

        _telemetryMock.Setup(t => t.GetActiveTasks()).Returns(new[]
        {
            new ActiveTaskSummary(501, "Task Five-Zero-One", "implementation", 1, "test", DateTime.UtcNow, "GPU"),
            new ActiveTaskSummary(502, "Task Five-Zero-Two", "review", 2, "test", DateTime.UtcNow, "GPU")
        });

        _workerState.HandleWorkerStatus(WorkerStatusConstants.Running, 501, "implementation", "Local GPU", "Task Five-Zero-One", "feature/501");

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 503));

        cut.WaitForState(() => cut.FindAll("optgroup").Any(g => g.GetAttribute("label") == "🚀 Running"));

        var runningOptGroup = cut.FindAll("optgroup").First(g => g.GetAttribute("label") == "🚀 Running");
        Assert.Contains("501", runningOptGroup.InnerHtml);
        Assert.Contains("502", runningOptGroup.InnerHtml);
        Assert.DoesNotContain("503", runningOptGroup.InnerHtml);

        // Buttons for both running tasks to switch
        Assert.NotNull(cut.Find("#switch-to-active-task-btn"));
        Assert.NotNull(cut.Find("#switch-to-active-task-btn-502"));
    }

    [Fact]
    public async Task TaskInspector_WhenSecondaryConcurrentTaskInspected_StepperHighlightsRunningStageAndStageTransitionAddsNewTask()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 511,
            WorkspaceId = 1,
            Title = "Concurrent Task 511",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "implementation"
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 512,
            WorkspaceId = 1,
            Title = "Concurrent Task 512",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "task-review"
        });

        // Both 511 and 512 are active; 512 is the latest (so ActiveTaskId == 512), while we inspect 511
        var now = DateTime.UtcNow;
        _telemetryMock.Setup(t => t.GetActiveTasks()).Returns(new[]
        {
            new ActiveTaskSummary(511, "Concurrent Task 511", "implementation", 1, "test", now.AddSeconds(-10), "GPU"),
            new ActiveTaskSummary(512, "Concurrent Task 512", "task-review", 2, "test", now, "GPU")
        });
        _workerState.HandleWorkerStatus(WorkerStatusConstants.Running, 512, "task-review", "Local GPU", "Concurrent Task 512", "feature/512");

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 511));
        cut.WaitForState(() => cut.Markup.Contains("Concurrent Task 511"));

        // Stage 3 (implementation) on Task 511 must be marked step-active with running spinner even though WorkerState.ActiveTaskId is 512
        var implStep = cut.Find("#stage-step-3");
        Assert.Contains("step-active", implStep.ClassName);
        Assert.NotNull(implStep.QuerySelector(".spinner-pulse"));

        // Now a newly started task 513 transitions to Running and should be dynamically added to the dropdown
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 513,
            WorkspaceId = 1,
            Title = "Newly Started Task 513",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "task-review"
        });
        _hubConnection.TriggerStageTransition(513, "task-review", "Agentic", "Running");

        cut.WaitForState(() => cut.Markup.Contains("Newly Started Task 513"));
        Assert.Contains("#513 - Newly Started Task 513", cut.Markup);
    }

    [Fact]
    public async Task TaskInspector_ReusesPipelineStepper_WithStageStatusMapping()
    {
        var task = new ForgeTask
        {
            Id = 301,
            WorkspaceId = 1,
            Title = "Closed Completed Pipeline Task",
            Status = TaskOverallStatus.Closed,
            HasExecutionRun = true
        };

        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 301));

        cut.WaitForState(() => cut.Markup.Contains("Closed Completed Pipeline Task"));

        // For a closed task, all 7 stages on the reused pipeline stepper should be completed
        for (int i = 1; i <= 7; i++)
        {
            var step = cut.Find($"#stage-step-{i}");
            Assert.Contains("step-completed", step.ClassName);
        }
    }

    [Fact]
    public async Task TaskInspector_WhenStageTransitionReceived_UpdatesDropdownTaskStatus()
    {
        var task = new ForgeTask
        {
            Id = 401,
            WorkspaceId = 1,
            Title = "Live Stepper Task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        };
        await _taskRepository.CreateAsync(task);

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 401));
        cut.WaitForState(() => cut.Markup.Contains("Live Stepper Task"));

        Assert.Contains("#401 - Live Stepper Task (Open)", cut.Markup);

        // Transition task in repository
        task.Status = TaskOverallStatus.Implemented;
        await _taskRepository.UpdateAsync(task);

        // Fire SignalR stage transition event
        _hubConnection.TriggerStageTransition(401, "task-review", "Deterministic", "Completed");

        cut.WaitForState(() => cut.Markup.Contains("#401 - Live Stepper Task (Implemented)"));
        Assert.Contains("#401 - Live Stepper Task (Implemented)", cut.Markup);
    }

    [Fact]
    public async Task TaskInspector_Dropdown_ExcludesUnstartedTasks_AndIncludesExecutedAndRolledBackTasks()
    {
        // 1. Unstarted Open task (HasExecutionRun == false)
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 501,
            WorkspaceId = 1,
            Title = "Unstarted Fresh Task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false
        });

        // 2. Executed Open task that was rolled back (HasExecutionRun == true, Status == Open)
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 502,
            WorkspaceId = 1,
            Title = "Rolled Back Stage Task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            MaxExecutedStageOrder = 2
        });

        // 3. Implemented task (HasExecutionRun == true, Status == Implemented)
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 503,
            WorkspaceId = 1,
            Title = "Completed Feature Task",
            Status = TaskOverallStatus.Implemented,
            HasExecutionRun = true,
            MaxExecutedStageOrder = 4
        });

        var cut = Render<TaskInspector>();

        cut.WaitForState(() => cut.Markup.Contains("Rolled Back Stage Task"));

        var dropdown = cut.Find("#task-selector-dropdown");
        var options = dropdown.QuerySelectorAll("option").Select(o => o.TextContent).ToList();

        // Rolled back and executed tasks are selectable
        Assert.Contains(options, o => o.Contains("#502") && o.Contains("Rolled Back Stage Task (Open)"));
        Assert.Contains(options, o => o.Contains("#503") && o.Contains("Completed Feature Task (Implemented)"));

        // Unstarted task is omitted
        Assert.DoesNotContain(options, o => o.Contains("#501"));
        Assert.DoesNotContain(options, o => o.Contains("Unstarted Fresh Task"));
    }

    [Fact]
    public async Task TaskInspector_WhenWorkspaceChanged_UpdatesInspectedTaskToNewWorkspace()
    {
        var ws1 = new Workspace { Id = 1, Name = "Workspace Alpha", RepositoryPath = "/path/alpha" };
        var ws2 = new Workspace { Id = 2, Name = "Workspace Beta", RepositoryPath = "/path/beta" };

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 601,
            WorkspaceId = 1,
            Title = "Alpha Workspace Task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 602,
            WorkspaceId = 2,
            Title = "Beta Workspace Task",
            Status = TaskOverallStatus.Implemented,
            HasExecutionRun = true
        });

        _workspaceState.SetActiveWorkspace(ws1);

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 601));
        cut.WaitForState(() => cut.Markup.Contains("Alpha Workspace Task"));

        Assert.Contains("Alpha Workspace Task", cut.Markup);
        var nav = Services.GetRequiredService<NavigationManager>();

        // Switch to Workspace 2
        _workspaceState.SetActiveWorkspace(ws2);

        cut.WaitForState(() => cut.Markup.Contains("Beta Workspace Task"));

        Assert.Contains("Beta Workspace Task", cut.Markup);
        Assert.DoesNotContain("Alpha Workspace Task", cut.Markup);
        Assert.Contains("/inspector/602", nav.Uri);
    }

    [Fact]
    public async Task TaskInspector_WhenWorkspaceChangedToEmptyWorkspace_DisplaysEmptyState()
    {
        var ws1 = new Workspace { Id = 1, Name = "Workspace Alpha", RepositoryPath = "/path/alpha" };
        var ws2 = new Workspace { Id = 2, Name = "Workspace Empty", RepositoryPath = "/path/empty" };

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 701,
            WorkspaceId = 1,
            Title = "Alpha Active Task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true
        });

        _workspaceState.SetActiveWorkspace(ws1);

        var cut = Render<TaskInspector>(p => p.Add(x => x.TaskId, 701));
        cut.WaitForState(() => cut.Markup.Contains("Alpha Active Task"));

        var nav = Services.GetRequiredService<NavigationManager>();

        // Switch to Workspace 2 (which has no tasks)
        _workspaceState.SetActiveWorkspace(ws2);

        cut.WaitForState(() => cut.Find("#task-inspector-empty") != null);

        Assert.NotNull(cut.Find("#task-inspector-empty"));
        Assert.Contains("/inspector", nav.Uri);
    }

    [Fact]
    public async Task TaskInspector_WhenTaskRunningInTelemetry_GroupsUnderRunningOptgroup()
    {
        var task7 = new ForgeTask
        {
            Id = 7,
            WorkspaceId = 1,
            Title = "Autonomous Task Seven",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "impl"
        };
        await _taskRepository.CreateAsync(task7);

        // Telemetry has Task 7 active
        _telemetryMock.Setup(t => t.GetActiveTask()).Returns(new ActiveTaskSummary(
            7, "Autonomous Task Seven", "impl", 1, "llm-inference", DateTime.UtcNow));

        var cut = Render<TaskInspector>();
        cut.WaitForState(() => cut.Markup.Contains("Autonomous Task Seven"));

        var optgroup = cut.Find("optgroup");
        Assert.Equal(TaskInspectorGroupingHelper.GroupRunning, optgroup.GetAttribute("label"));
    }

    [Fact]
    public async Task TaskInspector_Dropdown_GroupsFailedTasksInDedicatedSection_AndOrdersByIdAscending()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 50,
            WorkspaceId = 1,
            Title = "Failed Task High ID",
            Status = TaskOverallStatus.Failed,
            Priority = TaskPriority.Critical,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 12,
            WorkspaceId = 1,
            Title = "Failed Task Low ID",
            Status = TaskOverallStatus.Failed,
            Priority = TaskPriority.Low,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 30,
            WorkspaceId = 1,
            Title = "Closed Task 30",
            Status = TaskOverallStatus.Closed,
            Priority = TaskPriority.Critical,
            HasExecutionRun = true
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 8,
            WorkspaceId = 1,
            Title = "Closed Task 8",
            Status = TaskOverallStatus.Closed,
            Priority = TaskPriority.Normal,
            HasExecutionRun = true
        });

        var cut = Render<TaskInspector>();
        cut.WaitForState(() => cut.Markup.Contains("Failed Task Low ID"));

        var optgroups = cut.FindAll("optgroup");
        Assert.Equal(2, optgroups.Count);

        // First optgroup: Failed, ordered by ID ascending (#12 then #50)
        Assert.Equal(TaskInspectorGroupingHelper.GroupFailed, optgroups[0].GetAttribute("label"));
        var failedOptions = optgroups[0].QuerySelectorAll("option");
        Assert.Equal(2, failedOptions.Length);
        Assert.Equal("12", failedOptions[0].GetAttribute("value"));
        Assert.Equal("50", failedOptions[1].GetAttribute("value"));

        // Second optgroup: Closed, ordered by ID ascending (#8 then #30)
        Assert.Equal(TaskInspectorGroupingHelper.GroupClosed, optgroups[1].GetAttribute("label"));
        var closedOptions = optgroups[1].QuerySelectorAll("option");
        Assert.Equal(2, closedOptions.Length);
        Assert.Equal("8", closedOptions[0].GetAttribute("value"));
        Assert.Equal("30", closedOptions[1].GetAttribute("value"));
    }

    #region Fakes

    private class FakeDevQueueService : IDevQueueService
    {
        public Task<DevQueueSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DevQueueSnapshot(
                new List<QueuedJobItem>(),
                new List<QueuedJobItem>(),
                new List<QueuedJobItem>(),
                new List<QueuedJobItem>(),
                new List<QueuedJobItem>(),
                new List<ActiveLockSnapshot>()));

        public Task<bool> PromoteToUrgentAsync(string jobId, int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> PromoteToUrgentAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> CancelJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RequeueJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> EmergencyReleaseLockAsync(int workspaceId, int? taskId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RetryCurrentStageAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RestartPipelineAsync(int taskId, TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<int> ReorderInferenceQueueByPriorityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }

    private class FakeTaskReviewService : ITaskReviewService
    {
        public Task<TaskReviewSnapshot?> GetSnapshotAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult<TaskReviewSnapshot?>(null);

        public Task<IReadOnlyList<TaskReviewSnapshot>> GetPendingReviewsAsync(int? workspaceId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TaskReviewSnapshot>>(Array.Empty<TaskReviewSnapshot>());

        public Task<TaskDiffResult> GetTaskDiffAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskDiffResult(Array.Empty<FileDiffSummary>(), DiffProvenance.LiveWorktree, "main"));

        public Task<bool> IsPullRequestDeliveryAvailableAsync(int workspaceId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new GitHubPullRequest { Number = 1, HtmlUrl = "https://github.com/owner/repo/pull/1" });

        public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new CompleteTaskResult(CompleteTaskStatus.Completed, "sha"));

        public bool IsPendingReview(TaskReviewSnapshot snapshot)
            => snapshot.HasExecutionRun && snapshot.Status == TaskOverallStatus.Ready;

        public bool ShouldDisplayConflictResolvedBanner(TaskReviewSnapshot snapshot)
            => snapshot.HasResolvedConflict && snapshot.Status == TaskOverallStatus.Ready;
    }

    #endregion
}
