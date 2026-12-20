using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class HomeDashboardTests : BunitContext
{
    [Fact]
    public async Task BuildSnapshotAsync_OrdersWorkspacesByActivity_LimitsTasksToFive_AndCountsPendingQuestions()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws1 = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Older Repo",
            RepositoryPath = "/repos/older",
            CreatedAt = DateTime.UtcNow.AddDays(-5)
        });
        var ws2 = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Active Repo",
            RepositoryPath = "/repos/active",
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        });

        var runningTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws2.Id,
            Title = "Running Task 1",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "implementation",
            Priority = TaskPriority.High,
            UpdatedAt = DateTime.UtcNow
        });

        for (int i = 2; i <= 7; i++)
        {
            await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws1.Id,
                Title = $"Queued Task {i}",
                Status = TaskOverallStatus.Open,
                CurrentStageId = "task-review",
                Priority = TaskPriority.Normal,
                UpdatedAt = DateTime.UtcNow.AddMinutes(-i)
            });
        }

        taskRepo.AddQuestion(new Question
        {
            TaskId = runningTask.Id,
            ForgeTask = runningTask,
            Prompt = "Should we use async streaming?",
            Status = QuestionStatus.Pending
        });
        taskRepo.AddQuestion(new Question
        {
            TaskId = runningTask.Id,
            ForgeTask = runningTask,
            Prompt = "Which serializer should be used?",
            Status = QuestionStatus.Pending
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                UrgentJobs: new[]
                {
                    new QueuedJobItem("job-2", HangfireQueues.LlmUrgent, 2, "Queued Task 2", "task-review", DateTime.UtcNow.AddMinutes(-5), "Urgent", TaskPriority.Critical)
                },
                CodeReviewJobs: new[]
                {
                    new QueuedJobItem("job-3", HangfireQueues.LlmCodeReview, 3, "Queued Task 3", "code-review", DateTime.UtcNow.AddMinutes(-4), "Code Review", TaskPriority.High)
                },
                ImplementationJobs: new[]
                {
                    new QueuedJobItem("job-4", HangfireQueues.LlmImplementation, 4, "Queued Task 4", "implementation", DateTime.UtcNow.AddMinutes(-3), "Implementation", TaskPriority.Normal),
                    new QueuedJobItem("job-5", HangfireQueues.LlmImplementation, 5, "Queued Task 5", "implementation", DateTime.UtcNow.AddMinutes(-2), "Implementation", TaskPriority.Normal),
                    new QueuedJobItem("job-6", HangfireQueues.LlmImplementation, 6, "Queued Task 6", "implementation", DateTime.UtcNow.AddMinutes(-1), "Implementation", TaskPriority.Low)
                },
                TaskReviewJobs: Array.Empty<QueuedJobItem>(),
                InferenceJobs: Array.Empty<QueuedJobItem>(),
                UtilityJobs: Array.Empty<QueuedJobItem>(),
                ProcessingJobs: new[]
                {
                    new QueuedJobItem("job-1", HangfireQueues.LlmImplementation, runningTask.Id, runningTask.Title, "implementation", DateTime.UtcNow.AddMinutes(-6), "Running", TaskPriority.High)
                },
                FailedJobs: Array.Empty<QueuedJobItem>(),
                ActiveLocks: Array.Empty<ActiveLockSnapshot>(),
                SkippedJobs: Array.Empty<SkippedJobItem>()));

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        Assert.Equal(2, snapshot.RecentWorkspaces.Count);
        Assert.Equal(ws2.Id, snapshot.RecentWorkspaces[0].Workspace.Id);
        Assert.Equal($"/w/{ws2.Id}/backlog", snapshot.RecentWorkspaces[0].BacklogUrl);
        Assert.Equal($"/w/{ws2.Id}/ideation", snapshot.RecentWorkspaces[0].IdeationUrl);
        Assert.Equal($"/w/{ws2.Id}/inbox", snapshot.RecentWorkspaces[0].InboxUrl);
        Assert.Equal($"/w/{ws2.Id}/inspector/{runningTask.Id}", snapshot.RecentWorkspaces[0].InspectorUrl);
        Assert.Equal($"/w/{ws1.Id}/inspector", snapshot.RecentWorkspaces[1].InspectorUrl);
        Assert.Equal(2, snapshot.RecentWorkspaces[0].PendingQuestionCount);
        Assert.Equal(2, snapshot.PendingQuestionCount);

        Assert.Equal(HomeDashboardBuilder.MaxScheduledTasks, snapshot.RunningAndNextTasks.Count);
        Assert.True(snapshot.RunningAndNextTasks[0].IsRunning);
        Assert.Equal(runningTask.Id, snapshot.RunningAndNextTasks[0].TaskId);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, snapshot.RunningAndNextTasks.Select(t => t.TaskId).ToArray());
    }

    [Fact]
    public async Task HomePage_RendersWorkspaces_QuestionInboxCount_ScheduledTasks_Telemetry_AndSetupButton()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Core Engine Repo",
            RepositoryPath = "/repos/core-engine",
            DefaultBaseBranch = "main"
        });

        var task1 = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Implement Vector Index",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "implementation",
            Priority = TaskPriority.Critical
        });

        var task2 = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Add Unit Tests",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "task-review",
            Priority = TaskPriority.Normal
        });

        taskRepo.AddQuestion(new Question
        {
            TaskId = task1.Id,
            ForgeTask = task1,
            Prompt = "Confirm vector dimension size?",
            Status = QuestionStatus.Pending
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                UrgentJobs: Array.Empty<QueuedJobItem>(),
                CodeReviewJobs: Array.Empty<QueuedJobItem>(),
                ImplementationJobs: Array.Empty<QueuedJobItem>(),
                TaskReviewJobs: new[]
                {
                    new QueuedJobItem("job-2", HangfireQueues.LlmTaskReview, task2.Id, task2.Title, "task-review", DateTime.UtcNow, "Task Review", TaskPriority.Normal)
                },
                InferenceJobs: Array.Empty<QueuedJobItem>(),
                UtilityJobs: Array.Empty<QueuedJobItem>(),
                ProcessingJobs: new[]
                {
                    new QueuedJobItem("job-1", HangfireQueues.LlmImplementation, task1.Id, task1.Title, "implementation", DateTime.UtcNow, "Running", TaskPriority.Critical)
                },
                FailedJobs: Array.Empty<QueuedJobItem>(),
                ActiveLocks: Array.Empty<ActiveLockSnapshot>(),
                SkippedJobs: Array.Empty<SkippedJobItem>()));

        var workspaceState = new WorkspaceStateService();
        var telemetryServiceMock = new Mock<IOperationsTelemetryService>();
        telemetryServiceMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryServiceMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());

        var workerState = WorkerStateTestHelper.Create(telemetryServiceMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryServiceMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        // 1. Recent workspace card with Backlog, Ideation & clickable Running badge links
        Assert.Contains("Core Engine Repo", cut.Markup);
        Assert.Equal($"/w/{ws.Id}/backlog", cut.Find($"#home-ws-backlog-{ws.Id}").GetAttribute("href"));
        Assert.Equal($"/w/{ws.Id}/ideation", cut.Find($"#home-ws-ideation-{ws.Id}").GetAttribute("href"));
        var wsRunningBadge = cut.Find($"#home-ws-running-{ws.Id}");
        Assert.Equal("A", wsRunningBadge.TagName);
        Assert.Equal($"/w/{ws.Id}/inspector/{task1.Id}", wsRunningBadge.GetAttribute("href"));

        // 2. Question Inbox access + count badge + alert banner
        var inboxBtn = cut.Find("#home-inbox-btn");
        Assert.Equal("/inbox", inboxBtn.GetAttribute("href"));
        Assert.Equal("1", cut.Find("#home-inbox-count-badge").TextContent.Trim());
        Assert.NotNull(cut.Find("#home-pending-questions-banner"));

        // 3. Running & next tasks
        Assert.Contains("Implement Vector Index", cut.Find($"#home-scheduled-task-{task1.Id}").TextContent);
        Assert.Contains("Add Unit Tests", cut.Find($"#home-scheduled-task-{task2.Id}").TextContent);
        var scheduledRunningBadge = cut.Find($"#home-scheduled-running-{task1.Id}");
        Assert.Equal("A", scheduledRunningBadge.TagName);
        Assert.Equal($"/w/{ws.Id}/inspector/{task1.Id}", scheduledRunningBadge.GetAttribute("href"));
        Assert.Empty(cut.FindAll($"#home-scheduled-running-{task2.Id}"));

        // 4. Live telemetry access
        Assert.Equal("/monitoring", cut.Find("#home-live-telemetry-btn").GetAttribute("href"));
        Assert.NotNull(cut.Find("#active-operations-hero"));

        // 5. Setup new workspace button triggers wizard
        bool wizardRequested = false;
        workspaceState.OnOpenWizardRequested += () => wizardRequested = true;
        await cut.Find("#home-setup-workspace-btn").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Assert.True(wizardRequested);
    }

    [Fact]
    public async Task BuildSnapshotAsync_WhenDevQueueThrows_FallsBackToRepositoryTasksOrderedByPriority()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Fallback Repo",
            RepositoryPath = "/repos/fallback"
        });

        var lowPriorityTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Low Priority Open",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.Low,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10)
        });
        var criticalTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Critical Reviewed",
            Status = TaskOverallStatus.Reviewed,
            Priority = TaskPriority.Critical,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        });
        await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Waiting Task Should Be Excluded",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.Critical,
            IsWaitingForHuman = true
        });
        await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Suggested Task Should Be Excluded",
            Status = TaskOverallStatus.Suggested,
            Priority = TaskPriority.Critical
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Queue storage offline"));

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        Assert.Single(snapshot.RecentWorkspaces);
        Assert.Equal(3, snapshot.RecentWorkspaces[0].OpenTaskCount);
        Assert.Equal(1, snapshot.RecentWorkspaces[0].SuggestedTaskCount);
        Assert.Equal(1, snapshot.RecentWorkspaces[0].WaitingOrReviewTaskCount);

        Assert.Equal(2, snapshot.RunningAndNextTasks.Count);
        Assert.Equal(criticalTask.Id, snapshot.RunningAndNextTasks[0].TaskId);
        Assert.False(snapshot.RunningAndNextTasks[0].IsRunning);
        Assert.Equal(lowPriorityTask.Id, snapshot.RunningAndNextTasks[1].TaskId);
    }

    [Fact]
    public void BuildRunningAndNextTasks_IncludesActiveLockTasks_AndHandlesUnmappedJobTasks()
    {
        var ws = new Workspace { Id = 3, Name = "Locked Repo", RepositoryPath = "/repos/locked" };
        var lockedTask = new ForgeTask
        {
            Id = 10,
            WorkspaceId = ws.Id,
            Title = "Locked Execution Task",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "code-review",
            Priority = TaskPriority.High
        };

        var queueSnapshot = new DevQueueSnapshot(
            UrgentJobs: new[]
            {
                new QueuedJobItem("job-orphan", HangfireQueues.LlmUrgent, 999, "Orphan Queued Task", "triage", DateTime.UtcNow, "Urgent", TaskPriority.Critical)
            },
            CodeReviewJobs: Array.Empty<QueuedJobItem>(),
            ImplementationJobs: Array.Empty<QueuedJobItem>(),
            TaskReviewJobs: Array.Empty<QueuedJobItem>(),
            InferenceJobs: Array.Empty<QueuedJobItem>(),
            UtilityJobs: Array.Empty<QueuedJobItem>(),
            ProcessingJobs: Array.Empty<QueuedJobItem>(),
            FailedJobs: Array.Empty<QueuedJobItem>(),
            ActiveLocks: new[]
            {
                new ActiveLockSnapshot(WorkspaceId: ws.Id, TaskId: lockedTask.Id, LockType: "TaskExclusive", AcquiredAt: DateTime.UtcNow.AddMinutes(-1), DurationHeld: TimeSpan.FromMinutes(1))
            },
            SkippedJobs: Array.Empty<SkippedJobItem>());

        var items = HomeDashboardBuilder.BuildRunningAndNextTasks(
            queueSnapshot,
            new Dictionary<int, ForgeTask> { [lockedTask.Id] = lockedTask },
            new Dictionary<int, Workspace> { [ws.Id] = ws },
            out var totalQueued);

        Assert.Equal(1, totalQueued);
        Assert.Equal(2, items.Count);

        Assert.Equal(lockedTask.Id, items[0].TaskId);
        Assert.True(items[0].IsRunning);
        Assert.Equal($"/w/{ws.Id}/inspector/{lockedTask.Id}", items[0].InspectorUrl);

        Assert.Equal(999, items[1].TaskId);
        Assert.False(items[1].IsRunning);
        Assert.Equal("Unknown Workspace", items[1].WorkspaceName);
        Assert.Equal("/inspector/999", items[1].InspectorUrl);
        Assert.Equal("/tasks/999", items[1].TaskDetailUrl);
    }

    [Fact]
    public async Task BuildSnapshotAsync_IgnoresStaleProcessingJobsForClosedAndSupersededTasks()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws1 = await workspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "OllamaRouter", RepositoryPath = "/repos/router" });
        var ws2 = await workspaceRepo.CreateAsync(new Workspace { Id = 2, Name = "ComicGenCLI", RepositoryPath = "/repos/comic" });

        // Task #30: genuinely running on job 302 (also has stale processing job 299)
        var task30 = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 30,
            WorkspaceId = ws2.Id,
            Title = "Support external LLM provider via OpenAI-compatible API",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            Priority = TaskPriority.High,
            LastHangfireJobId = "302"
        });

        // Task #38: already closed on job 298, but stale job 295 remained in Processing state
        var task38 = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 38,
            WorkspaceId = ws2.Id,
            Title = "Externalize hardcoded strings and magic numbers",
            Status = TaskOverallStatus.Closed,
            CurrentStageId = string.Empty,
            Priority = TaskPriority.High,
            LastHangfireJobId = "298"
        });

        // Task #40: waiting for a worker slot in llm-task-review
        var task40 = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 40,
            WorkspaceId = ws1.Id,
            Title = "Extract Razor @code logic into dedicated presentation services",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.TaskReview,
            Priority = TaskPriority.High,
            LastHangfireJobId = "301"
        });

        var queueSnapshot = new DevQueueSnapshot(
            UrgentJobs: Array.Empty<QueuedJobItem>(),
            CodeReviewJobs: Array.Empty<QueuedJobItem>(),
            ImplementationJobs: Array.Empty<QueuedJobItem>(),
            TaskReviewJobs: new[]
            {
                new QueuedJobItem("301", HangfireQueues.LlmTaskReview, task40.Id, task40.Title, StandardStageIds.TaskReview, DateTime.UtcNow, "Task Review", TaskPriority.High)
            },
            InferenceJobs: Array.Empty<QueuedJobItem>(),
            UtilityJobs: Array.Empty<QueuedJobItem>(),
            ProcessingJobs: new[]
            {
                new QueuedJobItem("295", "processing", task38.Id, task38.Title, "Processing", DateTime.UtcNow.AddHours(-1), "Running", TaskPriority.High),
                new QueuedJobItem("299", "processing", task30.Id, task30.Title, StandardStageIds.Implementation, DateTime.UtcNow.AddMinutes(-20), "Running", TaskPriority.High),
                new QueuedJobItem("302", "processing", task30.Id, task30.Title, StandardStageIds.Implementation, DateTime.UtcNow.AddMinutes(-2), "Running", TaskPriority.High)
            },
            FailedJobs: Array.Empty<QueuedJobItem>(),
            ActiveLocks: Array.Empty<ActiveLockSnapshot>(),
            SkippedJobs: Array.Empty<SkippedJobItem>());

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock.Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>())).ReturnsAsync(queueSnapshot);

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        var comicSummary = Assert.Single(snapshot.RecentWorkspaces, w => w.Workspace.Id == ws2.Id);
        Assert.Equal(1, comicSummary.RunningTaskCount);

        var routerSummary = Assert.Single(snapshot.RecentWorkspaces, w => w.Workspace.Id == ws1.Id);
        Assert.Equal(0, routerSummary.RunningTaskCount);

        Assert.Equal(2, snapshot.RunningAndNextTasks.Count);
        Assert.Equal(task30.Id, snapshot.RunningAndNextTasks[0].TaskId);
        Assert.True(snapshot.RunningAndNextTasks[0].IsRunning);

        Assert.Equal(task40.Id, snapshot.RunningAndNextTasks[1].TaskId);
        Assert.False(snapshot.RunningAndNextTasks[1].IsRunning);
        Assert.DoesNotContain(snapshot.RunningAndNextTasks, t => t.TaskId == task38.Id);
    }

    [Fact]
    public void HomePage_WhenEmpty_RendersWorkspaceEmptyHero_NoScheduledTasksMessage_AndHidesQuestionsBanner()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();
        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<ActiveLockSnapshot>(),
                Array.Empty<SkippedJobItem>()));

        var workspaceState = new WorkspaceStateService();
        var telemetryServiceMock = new Mock<IOperationsTelemetryService>();
        telemetryServiceMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryServiceMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());

        var workerState = WorkerStateTestHelper.Create(telemetryServiceMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryServiceMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        Assert.NotEmpty(cut.FindAll(".workspace-empty-hero"));
        Assert.NotNull(cut.Find("#home-no-scheduled-tasks"));
        Assert.Equal("0", cut.Find("#home-inbox-count-badge").TextContent.Trim());
        Assert.Empty(cut.FindAll("#home-pending-questions-banner"));
    }

    [Fact]
    public void WorkerStateService_UpdatePendingQuestions_OnlyFiresEventWhenCountChanges()
    {
        var telemetryServiceMock = new Mock<IOperationsTelemetryService>();
        var workerState = WorkerStateTestHelper.Create(telemetryServiceMock.Object);

        int eventCount = 0;
        workerState.OnWorkerStateChanged += () => eventCount++;

        workerState.UpdatePendingQuestions(0);
        Assert.Equal(0, eventCount);

        workerState.UpdatePendingQuestions(3);
        Assert.Equal(1, eventCount);
        Assert.Equal(3, workerState.Current.PendingQuestionCount);

        workerState.UpdatePendingQuestions(3);
        Assert.Equal(1, eventCount);
    }

    [Fact]
    public async Task HomeStateChangeDebouncer_CoalescesBurstNotifications_AndCancelsOnDispose()
    {
        int refreshCount = 0;
        var refreshTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var debouncer = new HomeStateChangeDebouncer(
            TimeSpan.FromMilliseconds(80),
            ct =>
            {
                Interlocked.Increment(ref refreshCount);
                refreshTcs.TrySetResult();
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        for (int i = 0; i < 10; i++)
        {
            debouncer.NotifyStateChanged();
        }

        Assert.Equal(0, Volatile.Read(ref refreshCount));

        await refreshTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, Volatile.Read(ref refreshCount));

        debouncer.NotifyStateChanged();
        debouncer.Dispose();

        var tokenAfterDispose = Record.Exception(() => debouncer.DisposalToken);
        Assert.Null(tokenAfterDispose);
        Assert.True(debouncer.DisposalToken.IsCancellationRequested);

        await Task.Delay(120);
        Assert.Equal(1, Volatile.Read(ref refreshCount));
    }

    [Fact]
    public async Task HomeStateChangeDebouncer_RapidNotifyAndCancelPending_NeverLogsErrorOrThrowsObjectDisposed()
    {
        var loggerMock = new Mock<ILogger>();
        var debouncer = new HomeStateChangeDebouncer(
            TimeSpan.FromMilliseconds(5),
            _ => Task.CompletedTask,
            loggerMock.Object);

        for (int i = 0; i < 50; i++)
        {
            debouncer.NotifyStateChanged();
            debouncer.CancelPending();
        }

        debouncer.NotifyStateChanged();
        debouncer.Dispose();

        await Task.Delay(50);

        Assert.True(debouncer.DisposalToken.IsCancellationRequested);
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task HomePage_WhenStateChangeExpiresDuringInFlightRefresh_ReQueuesFollowUpRefreshAfterLoadCompletes()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();
        var firstLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLoadCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int snapshotCallCount = 0;

        var emptyQueueSnapshot = new DevQueueSnapshot(
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<QueuedJobItem>(),
            Array.Empty<ActiveLockSnapshot>(),
            Array.Empty<SkippedJobItem>());

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                var call = Interlocked.Increment(ref snapshotCallCount);
                if (call == 1)
                {
                    await firstLoadGate.Task.WaitAsync(ct);
                }
                else if (call >= 2)
                {
                    secondLoadCompleted.TrySetResult();
                }

                return emptyQueueSnapshot;
            });

        var workspaceState = new WorkspaceStateService();
        var telemetryServiceMock = new Mock<IOperationsTelemetryService>();
        telemetryServiceMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryServiceMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());

        var workerState = WorkerStateTestHelper.Create(telemetryServiceMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryServiceMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>(parameters => parameters
            .Add(p => p.StateChangeDebounceInterval, TimeSpan.FromMilliseconds(20)));

        // While initial RefreshDashboardAsync is still in-flight (_isLoading == true),
        // fire a state change and wait long enough for its debounce timer to expire during _isLoading.
        await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Added During In-Flight Load",
            RepositoryPath = "/repo/inflight",
            DefaultBaseBranch = "main"
        });
        workerState.HandleWorkerStatus(WorkerStatusConstants.Running, 42, StandardStageIds.Implementation, "Local GPU", "In-Flight Task");
        await Task.Delay(60);

        // Now allow the first load to complete; the follow-up refresh must be re-queued and executed.
        firstLoadGate.TrySetResult();
        await secondLoadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Added During In-Flight Load", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task BuildSnapshotAsync_PopulatesRecentFailedAndClosedTasks_Within24h_FailedFirst_ThenUpdatedAtDesc()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Forge Core",
            RepositoryPath = "/repos/core",
            CreatedAt = DateTime.UtcNow.AddDays(-10)
        });

        // 1. Failed task within 24h
        var failedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Syntax error in parser",
            Status = TaskOverallStatus.Failed,
            Priority = TaskPriority.Critical,
            UpdatedAt = DateTime.UtcNow.AddHours(-2)
        });

        // 2. Closed task within 24h (newer than failed task)
        var closedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Refactor logging facade",
            Status = TaskOverallStatus.Closed,
            Priority = TaskPriority.Normal,
            SquashCommitSha = "abcdef123456",
            UpdatedAt = DateTime.UtcNow.AddHours(-1)
        });

        // 3. Closed task older than 24h (should be excluded)
        await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Historical closed task",
            Status = TaskOverallStatus.Closed,
            Priority = TaskPriority.Normal,
            UpdatedAt = DateTime.UtcNow.AddHours(-26)
        });

        // 4. Open task within 24h (should be excluded)
        await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Open task",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.High,
            UpdatedAt = DateTime.UtcNow.AddMinutes(-30)
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<ActiveLockSnapshot>(),
                Array.Empty<SkippedJobItem>()));

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        Assert.Equal(2, snapshot.RecentFailedAndClosedTasks.Count);

        // Failed task must be ordered first, even though Closed task is newer
        var first = snapshot.RecentFailedAndClosedTasks[0];
        Assert.Equal(failedTask.Id, first.TaskId);
        Assert.Equal(TaskOverallStatus.Failed, first.Status);
        Assert.Equal(failedTask.Title, first.Title);
        Assert.Equal("Forge Core", first.WorkspaceName);
        Assert.Contains($"/inspector/{failedTask.Id}", first.InspectorUrl);
        Assert.Contains($"/tasks/{failedTask.Id}", first.TaskDetailUrl);

        var second = snapshot.RecentFailedAndClosedTasks[1];
        Assert.Equal(closedTask.Id, second.TaskId);
        Assert.Equal(TaskOverallStatus.Closed, second.Status);
        Assert.Equal("abcdef123456", second.SquashCommitSha);
    }

    [Fact]
    public async Task Home_RendersRecentTerminalTasksSection_WithInspectorAndDetailLinks()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Web Dashboard",
            RepositoryPath = "/repos/web",
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        });

        var failedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Build compilation broke",
            Status = TaskOverallStatus.Failed,
            Priority = TaskPriority.Critical,
            UpdatedAt = DateTime.UtcNow.AddHours(-1)
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<ActiveLockSnapshot>(),
                Array.Empty<SkippedJobItem>()));

        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());

        var workspaceState = new WorkspaceStateService();
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        cut.WaitForState(() => cut.FindAll("#home-recent-terminal-tasks-section").Count > 0);

        var section = cut.Find("#home-recent-terminal-tasks-section");
        Assert.NotNull(section);
        Assert.Contains("Recent Failed & Closed Tasks (Last 24h)", section.TextContent);

        var taskRow = cut.Find($"#home-recent-terminal-task-{failedTask.Id}");
        Assert.NotNull(taskRow);
        Assert.Contains("Build compilation broke", taskRow.TextContent);
        Assert.Contains("❌ Failed", taskRow.TextContent);

        var inspectorLink = cut.Find($"#home-recent-inspector-{failedTask.Id}");
        Assert.Contains($"/inspector/{failedTask.Id}", inspectorLink.GetAttribute("href"));

        var detailsLink = cut.Find($"#home-recent-details-{failedTask.Id}");
        Assert.Contains($"/tasks/{failedTask.Id}", detailsLink.GetAttribute("href"));
    }

    [Fact]
    public void FormatRunningDuration_Formats_Seconds_Minutes_And_Hours_Correctly()
    {
        Assert.Equal("0s", HomeDashboardBuilder.FormatRunningDuration(TimeSpan.Zero));
        Assert.Equal("35s", HomeDashboardBuilder.FormatRunningDuration(TimeSpan.FromSeconds(35)));
        Assert.Equal("4m 12s", HomeDashboardBuilder.FormatRunningDuration(TimeSpan.FromSeconds(252)));
        Assert.Equal("1h 15m", HomeDashboardBuilder.FormatRunningDuration(TimeSpan.FromMinutes(75)));
    }

    [Fact]
    public async Task HomePage_RendersActivitySectionHeader_AndUsesWorkspaceEmojiInTaskRows()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Rocket Core",
            Emoji = "🚀",
            RepositoryPath = "/repos/rocket"
        });

        var runningTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Orbital Launch Engine",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "implementation",
            Priority = TaskPriority.Critical,
            UpdatedAt = DateTime.UtcNow.AddMinutes(-5)
        });

        var pausedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Telemetry Calibration",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "task-review",
            Priority = TaskPriority.Normal,
            IsDeferredByPause = true,
            UpdatedAt = DateTime.UtcNow.AddMinutes(-10)
        });

        var failedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Nozzle Seal Rupture",
            Status = TaskOverallStatus.Failed,
            Priority = TaskPriority.High,
            UpdatedAt = DateTime.UtcNow.AddHours(-2)
        });

        var reviewTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Heat Shield Review",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            CurrentStageId = "code-review",
            Priority = TaskPriority.Critical,
            FeatureBranch = "feat/shield",
            BaseBranch = "main",
            UpdatedAt = DateTime.UtcNow.AddMinutes(-15)
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                UrgentJobs: Array.Empty<QueuedJobItem>(),
                CodeReviewJobs: Array.Empty<QueuedJobItem>(),
                ImplementationJobs: Array.Empty<QueuedJobItem>(),
                TaskReviewJobs: new[]
                {
                    new QueuedJobItem("job-paused", HangfireQueues.LlmTaskReview, pausedTask.Id, pausedTask.Title, "task-review", DateTime.UtcNow.AddMinutes(-10), "Queued", TaskPriority.Normal)
                },
                InferenceJobs: Array.Empty<QueuedJobItem>(),
                UtilityJobs: Array.Empty<QueuedJobItem>(),
                ProcessingJobs: new[]
                {
                    new QueuedJobItem("job-run", HangfireQueues.LlmImplementation, runningTask.Id, runningTask.Title, "implementation", DateTime.UtcNow.AddMinutes(-5), "Running", TaskPriority.Critical)
                },
                FailedJobs: Array.Empty<QueuedJobItem>(),
                ActiveLocks: new[]
                {
                    new ActiveLockSnapshot(ws.Id, runningTask.Id, "TaskExclusive", DateTime.UtcNow.AddMinutes(-5), TimeSpan.FromMinutes(5))
                },
                SkippedJobs: Array.Empty<SkippedJobItem>()));

        var workspaceState = new WorkspaceStateService();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        cut.WaitForState(() => cut.FindAll("#home-activity-section").Count > 0);

        // 1. Verify Activity Section exists with title
        var activitySection = cut.Find("#home-activity-section");
        Assert.NotNull(activitySection);
        Assert.Contains("Activity", activitySection.QuerySelector("h2")?.TextContent);

        // 2. Verify Review task row uses workspace emoji (🚀) and displays priority & branches
        var reviewRow = cut.Find($"#home-pending-review-{reviewTask.Id}");
        Assert.NotNull(reviewRow);
        Assert.Contains("🚀", reviewRow.TextContent);
        Assert.DoesNotContain("🏢", reviewRow.TextContent);
        Assert.Contains("Rocket Core", reviewRow.TextContent);
        Assert.Contains("P1", reviewRow.TextContent);
        Assert.Contains("feat/shield ➔ main", reviewRow.TextContent);
        Assert.NotNull(cut.Find($"#home-review-task-btn-{reviewTask.Id}"));

        // 3. Verify Running task displays workspace emoji (🚀), priority, Running status, and elapsed duration
        var runningRow = cut.Find($"#home-scheduled-task-{runningTask.Id}");
        Assert.NotNull(runningRow);
        Assert.Contains("🚀", runningRow.TextContent);
        Assert.DoesNotContain("🏢", runningRow.TextContent);
        Assert.Contains("P1", runningRow.TextContent);
        Assert.Contains("Running", runningRow.TextContent);
        Assert.Contains("5m 0s", runningRow.TextContent);

        // 4. Verify Paused task displays "Queued" status and "⏸️ Paused" stage
        var pausedRow = cut.Find($"#home-scheduled-task-{pausedTask.Id}");
        Assert.NotNull(pausedRow);
        Assert.Contains("🚀", pausedRow.TextContent);
        Assert.Contains("Queued", pausedRow.TextContent);
        Assert.Contains("⏸️ Paused", pausedRow.TextContent);
        Assert.DoesNotContain("5m", pausedRow.TextContent); // Queued task does not display running duration

        // 5. Verify Recent terminal task row uses workspace emoji (🚀), status ❌ Failed, and relative age
        var failedRow = cut.Find($"#home-recent-terminal-task-{failedTask.Id}");
        Assert.NotNull(failedRow);
        Assert.Contains("🚀", failedRow.TextContent);
        Assert.DoesNotContain("🏢", failedRow.TextContent);
        Assert.Contains("P2", failedRow.TextContent);
        Assert.Contains("❌ Failed", failedRow.TextContent);
        Assert.Contains("2h ago", failedRow.TextContent);

        // 6. Verify responsive classes on all rows
        Assert.Contains("dashboard-task-row", reviewRow.ClassName);
        Assert.Contains("dashboard-task-row", runningRow.ClassName);
        Assert.Contains("dashboard-task-row", failedRow.ClassName);
        Assert.NotNull(reviewRow.QuerySelector(".dashboard-task-actions"));
        Assert.NotNull(runningRow.QuerySelector(".dashboard-task-actions"));
        Assert.NotNull(failedRow.QuerySelector(".dashboard-task-actions"));
    }

    [Fact]
    public async Task BuildSnapshotAsync_WhenWorkspaceHasMultipleRunningTasks_SelectsHighestPriorityThenLowestIdForInspectorUrl()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var busyWs = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Busy Repo",
            RepositoryPath = "/repos/busy",
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        });
        var idleWs = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Idle Repo",
            RepositoryPath = "/repos/idle",
            CreatedAt = DateTime.UtcNow.AddDays(-1)
        });

        var p3LowId = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 1,
            WorkspaceId = busyWs.Id,
            Title = "Normal Priority Task",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.Normal
        });
        var p1HighId = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 5,
            WorkspaceId = busyWs.Id,
            Title = "Critical Higher Id",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.Critical
        });
        var p1LowId = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 3,
            WorkspaceId = busyWs.Id,
            Title = "Critical Lower Id",
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.Critical
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                UrgentJobs: Array.Empty<QueuedJobItem>(),
                CodeReviewJobs: Array.Empty<QueuedJobItem>(),
                ImplementationJobs: Array.Empty<QueuedJobItem>(),
                TaskReviewJobs: Array.Empty<QueuedJobItem>(),
                InferenceJobs: Array.Empty<QueuedJobItem>(),
                UtilityJobs: Array.Empty<QueuedJobItem>(),
                ProcessingJobs: new[]
                {
                    new QueuedJobItem("j1", HangfireQueues.LlmImplementation, p3LowId.Id, p3LowId.Title, "implementation", DateTime.UtcNow, "Running", p3LowId.Priority),
                    new QueuedJobItem("j5", HangfireQueues.LlmUrgent, p1HighId.Id, p1HighId.Title, "implementation", DateTime.UtcNow, "Running", p1HighId.Priority),
                    new QueuedJobItem("j3", HangfireQueues.LlmUrgent, p1LowId.Id, p1LowId.Title, "implementation", DateTime.UtcNow, "Running", p1LowId.Priority)
                },
                FailedJobs: Array.Empty<QueuedJobItem>(),
                ActiveLocks: Array.Empty<ActiveLockSnapshot>(),
                SkippedJobs: Array.Empty<SkippedJobItem>()));

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        var busySummary = Assert.Single(snapshot.RecentWorkspaces, w => w.Workspace.Id == busyWs.Id);
        Assert.Equal(3, busySummary.RunningTaskCount);
        Assert.Equal($"/w/{busyWs.Id}/inspector/{p1LowId.Id}", busySummary.InspectorUrl);

        var idleSummary = Assert.Single(snapshot.RecentWorkspaces, w => w.Workspace.Id == idleWs.Id);
        Assert.Equal(0, idleSummary.RunningTaskCount);
        Assert.Equal($"/w/{idleWs.Id}/inspector", idleSummary.InspectorUrl);
    }

    [Fact]
    public async Task HomePage_WhenWorkspaceIsIdle_DoesNotRenderWorkspaceRunningBadge()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var idleWs = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Idle Workspace",
            RepositoryPath = "/repos/idle",
            DefaultBaseBranch = "main"
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<ActiveLockSnapshot>(),
                Array.Empty<SkippedJobItem>()));

        var workspaceState = new WorkspaceStateService();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        cut.WaitForState(() => cut.FindAll($"#home-workspace-card-{idleWs.Id}").Count > 0);
        Assert.Empty(cut.FindAll($"#home-ws-running-{idleWs.Id}"));
    }

    [Fact]
    public async Task BuildSnapshotAsync_FallbackExcludesDagBlockedTasks_AndMarksUnblockedTasksAsAwaitingQueue()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DAG Fallback Repo",
            RepositoryPath = "/repos/dag-fallback"
        });

        var closedPrereq = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Closed Prereq",
            Status = TaskOverallStatus.Closed,
            Priority = TaskPriority.Normal
        });

        var suggestedPrereq = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Suggested Prereq",
            Status = TaskOverallStatus.Suggested,
            Priority = TaskPriority.Normal
        });

        var unblockedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Unblocked Task Awaiting Queue",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            Priority = TaskPriority.Normal
        }, dependsOn: new[] { closedPrereq.Id });

        var blockedBySuggested = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Blocked By Suggested Prereq",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.TaskReview,
            Priority = TaskPriority.Critical
        }, dependsOn: new[] { suggestedPrereq.Id });

        var blockedByMissing = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Blocked By Missing Prereq",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.TaskReview,
            Priority = TaskPriority.High
        }, dependsOn: new[] { 99999 });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                UrgentJobs: Array.Empty<QueuedJobItem>(),
                CodeReviewJobs: Array.Empty<QueuedJobItem>(),
                ImplementationJobs: Array.Empty<QueuedJobItem>(),
                TaskReviewJobs: Array.Empty<QueuedJobItem>(),
                InferenceJobs: Array.Empty<QueuedJobItem>(),
                UtilityJobs: Array.Empty<QueuedJobItem>(),
                ProcessingJobs: Array.Empty<QueuedJobItem>(),
                FailedJobs: Array.Empty<QueuedJobItem>(),
                ActiveLocks: Array.Empty<ActiveLockSnapshot>(),
                SkippedJobs: Array.Empty<SkippedJobItem>()));

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            workspaceRepo,
            taskRepo,
            devQueueMock.Object,
            NullLogger.Instance);

        Assert.Equal(0, snapshot.TotalQueuedCount);
        var item = Assert.Single(snapshot.RunningAndNextTasks);
        Assert.Equal(unblockedTask.Id, item.TaskId);
        Assert.True(item.IsUnqueuedFallback);
        Assert.Equal("Awaiting Queue", item.QueueLabel);
        Assert.DoesNotContain(snapshot.RunningAndNextTasks, t => t.TaskId == blockedBySuggested.Id);
        Assert.DoesNotContain(snapshot.RunningAndNextTasks, t => t.TaskId == blockedByMissing.Id);
    }

    [Fact]
    public async Task HomePage_RendersAwaitingQueueBadgeDistinctFromQueuedBadge()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "Fallback UI Repo",
            RepositoryPath = "/repos/fallback-ui"
        });

        var unqueuedTask = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Orphaned Task Awaiting Reconciliation",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            Priority = TaskPriority.Normal
        });

        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock
            .Setup(s => s.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot(
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<QueuedJobItem>(),
                Array.Empty<ActiveLockSnapshot>(),
                Array.Empty<SkippedJobItem>()));

        var workspaceState = new WorkspaceStateService();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(new List<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(new List<ShellCommandRecord>());
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton(devQueueMock.Object);
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(new OperationsTelemetryUiService(hubConnection, telemetryMock.Object));
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(TestServices.CreateGatewayReadinessUiService());
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<Home>.Instance);
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<Home>();

        var row = cut.Find($"#home-scheduled-task-{unqueuedTask.Id}");
        Assert.Contains("Awaiting Queue", row.TextContent);
        Assert.DoesNotContain(">Queued<", row.InnerHtml);
    }
}
