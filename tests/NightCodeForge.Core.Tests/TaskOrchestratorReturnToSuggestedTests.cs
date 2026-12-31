using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Tests.Fixtures;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests;

public class TaskOrchestratorReturnToSuggestedTests
{
    private readonly InMemoryTaskRepository _taskRepo = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepo = new();
    private readonly InMemoryTaskDependencyStore _depStore = new();
    private readonly DependencyResolutionEngine _depEngine;
    private readonly WorkspaceLockProvider _lockProvider = new();
    private readonly FakeGitWorkspaceManager _gitManager = new();
    private readonly FakeTaskJobQueue _jobQueue = new();
    private readonly TaskCancellationManager _cancellationManager = new(NullLogger<TaskCancellationManager>.Instance);
    private readonly Mock<IAgentActivityStreamer> _streamerMock = new();
    private readonly List<AgentActivityEvent> _broadcastEvents = [];
    private readonly Mock<IGitHubTaskMirrorService> _mirrorMock = new();
    private readonly Mock<ITaskMarkdownSyncService> _markdownSyncMock = new();
    private readonly Mock<IExecutionEnvironmentProvider> _envProviderMock = new();
    private readonly Workspace _workspace;

    public TaskOrchestratorReturnToSuggestedTests()
    {
        _depEngine = new DependencyResolutionEngine(_depStore);
        _workspace = new Workspace
        {
            Id = 1,
            Name = "Suspend Test Workspace",
            RepositoryPath = "C:/test/repo",
            DefaultBaseBranch = "main"
        };
        _workspaceRepo.CreateAsync(_workspace).GetAwaiter().GetResult();

        _markdownSyncMock
            .Setup(m => m.SyncTaskToDiskAsync(
                It.IsAny<ForgeTask>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<int>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("docs/tasks/task.md");

        _streamerMock
            .Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((evt, _) => _broadcastEvents.Add(evt))
            .Returns(Task.CompletedTask);
    }

    private TaskOrchestrator CreateOrchestrator(
        ITaskWorkspacePreparer? workspacePreparer = null,
        ITaskMergeAndCascadeCoordinator? mergeAndCascadeCoordinator = null)
    {
        var builder = new TestOrchestratorBuilder
        {
            TaskRepository = _taskRepo,
            WorkspaceRepository = _workspaceRepo,
            DependencyEngine = _depEngine,
            DependencyStore = _depStore,
            LockProvider = _lockProvider,
            GitWorkspaceManager = _gitManager,
            JobQueue = _jobQueue,
            CancellationManager = _cancellationManager,
            Streamer = _streamerMock.Object,
            GitHubTaskMirrorService = _mirrorMock.Object,
            MarkdownSyncService = _markdownSyncMock.Object,
            EnvironmentProvider = _envProviderMock.Object,
            WorkspacePreparer = workspacePreparer
        };

        return builder.Build();
    }

    [Theory]
    [InlineData(TaskOverallStatus.Open)]
    [InlineData(TaskOverallStatus.Reviewed)]
    [InlineData(TaskOverallStatus.Implemented)]
    [InlineData(TaskOverallStatus.Ready)]
    [InlineData(TaskOverallStatus.Failed)]
    [InlineData(TaskOverallStatus.Cancelled)]
    public async Task ReturnToSuggestedAsync_PermittedStatuses_TransitionsToSuggested(TaskOverallStatus sourceStatus)
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = $"Task in {sourceStatus}",
            Description = "Original spec",
            Status = sourceStatus,
            Priority = TaskPriority.High,
            MergeMode = MergeMode.Automatic,
            BaseBranch = "develop",
            Difficulty = TaskDifficulty.Difficult,
            WorkflowId = 7,
            CurrentStageId = StandardStageIds.Implementation,
            HasExecutionRun = sourceStatus != TaskOverallStatus.Open,
            MaxExecutedStageOrder = 3,
            PipelineDataJson = "{\"key\":\"value\"}",
            IsWaitingForHuman = true,
            InterruptedStageId = StandardStageIds.Implementation,
            InterruptedAgentProfileId = "impl-profile",
            IsDeferredByPause = true,
            LastHangfireJobId = "job-123"
        }, null, AuditActors.User, "baseline");

        _depStore.AddTask(task.Id, _workspace.Id, sourceStatus);
        var orchestrator = CreateOrchestrator();

        var result = await orchestrator.ReturnToSuggestedAsync(
            task.Id,
            "Spec needs rework",
            confirmDiscardWork: true,
            AuditActors.User);

        Assert.Equal(task.Id, result.TaskId);
        Assert.Equal(TaskOverallStatus.Suggested, result.Status);
        Assert.Equal(sourceStatus != TaskOverallStatus.Open, result.HadExecutionRun);
        Assert.Equal(sourceStatus != TaskOverallStatus.Open, result.DiscardedWork);
        Assert.Contains("job-123", _jobQueue.DeletedJobs);

        var updated = await _taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(updated);
        Assert.Equal(TaskOverallStatus.Suggested, updated!.Status);
        Assert.Equal(string.Empty, updated.CurrentStageId);
        Assert.False(updated.HasExecutionRun);
        Assert.Equal(0, updated.MaxExecutedStageOrder);
        Assert.Equal("{}", updated.PipelineDataJson);
        Assert.False(updated.IsWaitingForHuman);
        Assert.Null(updated.InterruptedStageId);
        Assert.Null(updated.InterruptedAgentProfileId);
        Assert.False(updated.IsDeferredByPause);
        Assert.Null(updated.LastHangfireJobId);
        Assert.Null(updated.SquashCommitSha);
        Assert.Null(updated.PullRequestNumber);
        Assert.Null(updated.PullRequestUrl);

        // Preserved backlog metadata
        Assert.Equal($"Task in {sourceStatus}", updated.Title);
        Assert.Equal("Original spec", updated.Description);
        Assert.Equal(TaskPriority.High, updated.Priority);
        Assert.Equal(MergeMode.Automatic, updated.MergeMode);
        Assert.Equal("develop", updated.BaseBranch);
        Assert.Equal(TaskDifficulty.Difficult, updated.Difficulty);
        Assert.Equal(7, updated.WorkflowId);

        Assert.Equal(TaskOverallStatus.Suggested, await _depStore.GetTaskStatusAsync(task.Id));
        _mirrorMock.Verify(m => m.MirrorTaskDemotedAsync(
            It.Is<ForgeTask>(t => t.Id == task.Id && t.Status == TaskOverallStatus.Suggested),
            _workspace,
            "Spec needs rework",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(TaskOverallStatus.Closed, null)]
    [InlineData(TaskOverallStatus.Ready, "abc1234")]
    [InlineData(TaskOverallStatus.Triage, null)]
    [InlineData(TaskOverallStatus.Draft, null)]
    [InlineData(TaskOverallStatus.Rejected, null)]
    [InlineData(TaskOverallStatus.Suggested, null)]
    public async Task ReturnToSuggestedAsync_ForbiddenStatuses_ThrowsTaskCannotBeModifiedException(
        TaskOverallStatus sourceStatus,
        string? squashCommitSha)
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Forbidden task",
            Status = sourceStatus,
            SquashCommitSha = squashCommitSha
        }, null, AuditActors.User, "baseline");

        var orchestrator = CreateOrchestrator();

        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() =>
            orchestrator.ReturnToSuggestedAsync(task.Id, "Nope", confirmDiscardWork: true, AuditActors.User));
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_UnconfirmedWithStartedRun_DoesNotCancelOrMutate()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Active started task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            LastHangfireJobId = "active-job-42"
        }, null, AuditActors.User, "baseline");

        var depTask = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Dependent task",
            Status = TaskOverallStatus.Open
        }, [task.Id], AuditActors.User, "baseline");

        using var cts = _cancellationManager.Register(task.Id);
        try
        {
            var orchestrator = CreateOrchestrator();
            var ex = await Assert.ThrowsAsync<ReturnToSuggestedConfirmationRequiredException>(() =>
                orchestrator.ReturnToSuggestedAsync(task.Id, "Pause", confirmDiscardWork: false, AuditActors.User));

            Assert.Equal(task.Id, ex.TaskId);
            Assert.True(ex.HasExecutionRun);
            Assert.False(ex.HasOpenPullRequest);
            Assert.Equal([depTask.Id], ex.DependentTaskIds);
            Assert.False(cts.IsCancellationRequested);
            Assert.Empty(_jobQueue.DeletedJobs);
            Assert.Equal(TaskOverallStatus.Open, (await _taskRepo.GetByIdAsync(task.Id))!.Status);
        }
        finally
        {
            _cancellationManager.Unregister(task.Id, cts);
        }
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_UnconfirmedWithOpenPr_DoesNotCancelOrClearPr()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Task with open PR",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = false,
            PullRequestNumber = 77,
            PullRequestUrl = "https://github.com/acme/repo/pull/77",
            LastHangfireJobId = "job-pr-77"
        }, null, AuditActors.User, "baseline");

        var orchestrator = CreateOrchestrator();
        var ex = await Assert.ThrowsAsync<ReturnToSuggestedConfirmationRequiredException>(() =>
            orchestrator.ReturnToSuggestedAsync(task.Id, "Hold", confirmDiscardWork: false, AuditActors.User));

        Assert.False(ex.HasExecutionRun);
        Assert.True(ex.HasOpenPullRequest);
        Assert.Empty(_jobQueue.DeletedJobs);
        var untouched = await _taskRepo.GetByIdAsync(task.Id);
        Assert.Equal(77, untouched!.PullRequestNumber);
        Assert.Equal(TaskOverallStatus.Ready, untouched.Status);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_AtomicUnderLockCheck_ThrowsIfStartedWhileWaitingForLock()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Racy unstarted task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            LastHangfireJobId = "race-job"
        }, null, AuditActors.User, "baseline");

        var orchestrator = CreateOrchestrator();

        // Hold the task lock and mutate HasExecutionRun=true before releasing it.
        var heldLock = await _lockProvider.AcquireTaskLockAsync(_workspace.Id, task.Id);
        var demoteTask = orchestrator.ReturnToSuggestedAsync(task.Id, "Race", confirmDiscardWork: false, AuditActors.User);

        // Give ReturnToSuggestedAsync a moment to reach AcquireTaskLockAsync.
        await Task.Delay(50);
        task.HasExecutionRun = true;
        await _taskRepo.UpdateAsync(task);
        heldLock.Dispose();

        var ex = await Assert.ThrowsAsync<ReturnToSuggestedConfirmationRequiredException>(() => demoteTask);
        Assert.True(ex.HasExecutionRun);
        Assert.Empty(_jobQueue.DeletedJobs);
        Assert.Equal(TaskOverallStatus.Open, (await _taskRepo.GetByIdAsync(task.Id))!.Status);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_WhenStarted_ExecutesTeardownOrder_AndDoesNotResetToBase()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Started teardown task",
            Status = TaskOverallStatus.Failed,
            HasExecutionRun = true,
            FeatureBranch = "feature/task-1"
        }, null, AuditActors.User, "baseline");

        var calls = new List<string>();
        var prepMock = new Mock<ITaskWorkspacePreparer>();
        prepMock.Setup(p => p.AcquireTaskLockAsync(_workspace.Id, task.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        prepMock.Setup(p => p.GetWorkspaceAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_workspace);
        prepMock.Setup(p => p.CleanupTaskContainerSafeAsync(_workspace, task.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("container"))
            .Returns(Task.CompletedTask);
        prepMock.Setup(p => p.RemoveWorktreeSafeAsync(_workspace, task.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("worktree"))
            .Returns(Task.CompletedTask);
        prepMock.Setup(p => p.DeleteTaskBranchSafeAsync(_workspace, task.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("branch"))
            .Returns(Task.CompletedTask);
        prepMock.Setup(p => p.SyncMarkdownTaskSafeAsync(_workspace, It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("sync-md"))
            .Returns(Task.CompletedTask);
        prepMock.Setup(p => p.MirrorTaskDemotedAsync(It.IsAny<ForgeTask>(), _workspace, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("mirror-demote"))
            .Returns(Task.CompletedTask);

        var orchestrator = CreateOrchestrator(workspacePreparer: prepMock.Object);
        await orchestrator.ReturnToSuggestedAsync(task.Id, "Tear down", confirmDiscardWork: true, AuditActors.User);

        Assert.Equal(["container", "worktree", "branch", "sync-md", "mirror-demote"], calls);
        Assert.Equal(string.Empty, (await _taskRepo.GetByIdAsync(task.Id))!.FeatureBranch);
        prepMock.Verify(p => p.ResetTaskWorkspaceToBaseAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        prepMock.Verify(p => p.SyncTaskMarkdownAndMirrorAsync(It.IsAny<ForgeTask>(), It.IsAny<Workspace>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_WhenUnstarted_SkipsTeardown()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Unstarted task",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            FeatureBranch = "feature/task-1"
        }, null, AuditActors.User, "baseline");

        var prepMock = new Mock<ITaskWorkspacePreparer>();
        prepMock.Setup(p => p.AcquireTaskLockAsync(_workspace.Id, task.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        prepMock.Setup(p => p.GetWorkspaceAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_workspace);

        var orchestrator = CreateOrchestrator(workspacePreparer: prepMock.Object);
        await orchestrator.ReturnToSuggestedAsync(task.Id, null, confirmDiscardWork: false, AuditActors.User);

        prepMock.Verify(p => p.CleanupTaskContainerSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        prepMock.Verify(p => p.RemoveWorktreeSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        prepMock.Verify(p => p.DeleteTaskBranchSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        prepMock.Verify(p => p.SyncMarkdownTaskSafeAsync(_workspace, It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_SkipsPendingAndClaimConflictAnswered_ClearsCheckpoints_SupersedesOnlyStageRun_BroadcastsSuspended()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Full state cleanup task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PullRequestNumber = 55,
            PullRequestUrl = "https://github.com/acme/repo/pull/55",
            Questions =
            [
                new Question { Id = 1, TaskId = 1, Prompt = "Pending?", Status = QuestionStatus.Pending },
                new Question
                {
                    Id = 2,
                    TaskId = 1,
                    BatchId = $"{GitHubClaimConflictConstants.ClaimConflictBatchPrefix}42",
                    Prompt = "Conflict?",
                    Answer = GitHubClaimConflictConstants.CancelTaskOption,
                    Status = QuestionStatus.Answered
                },
                new Question { Id = 3, TaskId = 1, Prompt = "Normal answered?", Answer = "Yes", Status = QuestionStatus.Answered }
            ],
            Checkpoints =
            [
                new StageCheckpoint { Id = 1, TaskId = 1, StageId = StandardStageIds.Implementation, SerializedMemory = "secret-memory" }
            ],
            ExecutionRecords =
            [
                new StageExecutionRecord { Id = 1, TaskId = 1, StageId = StandardStageIds.Implementation, Status = StageExecutionStatus.Completed, TotalTokens = 500 }
            ]
        }, null, AuditActors.User, "baseline");

        var runningStage = await _taskRepo.StartConversationAsync(task.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        var ideationConv = await _taskRepo.StartConversationAsync(task.Id, "ideation", WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.Ideation);
        var completedStage = await _taskRepo.StartConversationAsync(task.Id, StandardStageIds.TaskReview, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        await _taskRepo.CompleteConversationAsync(completedStage.Id, StageExecutionStatus.Completed);

        var orchestrator = CreateOrchestrator();
        var result = await orchestrator.ReturnToSuggestedAsync(task.Id, "Rework", confirmDiscardWork: true, ControlPlaneActorValues.CliAgent);

        Assert.Equal(55, result.ClearedPullRequestNumber);
        Assert.Equal(2, result.SkippedQuestionCount);
        Assert.Equal(QuestionStatus.Skipped, task.Questions.Single(q => q.Id == 1).Status);
        Assert.Equal(QuestionStatus.Skipped, task.Questions.Single(q => q.Id == 2).Status);
        Assert.Equal(QuestionStatus.Answered, task.Questions.Single(q => q.Id == 3).Status);
        Assert.Equal(string.Empty, task.Checkpoints.Single().SerializedMemory);
        Assert.Single(task.ExecutionRecords);

        var convs = await _taskRepo.GetConversationsAsync(task.Id);
        Assert.Equal(StageExecutionStatus.Superseded, convs.Single(c => c.Id == runningStage.Id).Status);
        Assert.Equal(StageExecutionStatus.Completed, convs.Single(c => c.Id == completedStage.Id).Status);
        var loadedIdeation = await _taskRepo.GetConversationWithTurnsAsync(ideationConv.Id);
        Assert.NotNull(loadedIdeation);
        Assert.Equal(StageExecutionStatus.Running, loadedIdeation!.Status);

        var suspendedEvt = Assert.Single(_broadcastEvents, e =>
            e.Kind == AgentActivityKind.Notice &&
            e.Metadata != null &&
            Equals(e.Metadata[AgentActivityMetadataKeys.ActionType], AgentActivityConstants.ActionTypeTaskSuspended));
        Assert.Equal(_workspace.Id, suspendedEvt.Metadata![AgentActivityMetadataKeys.WorkspaceId]);

        var logs = _taskRepo.GetAllLogs();
        Assert.Contains(logs, l => l.Source == ControlPlaneActorValues.CliAgent && l.Message.Contains("Suggested"));
    }

    [Fact]
    public async Task InMemoryTaskRepository_UpdateAsync_AllowsClearingPullRequestFieldsToNull()
    {
        var original = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "PR clear test",
            Status = TaskOverallStatus.Ready,
            PullRequestNumber = 99,
            PullRequestUrl = "https://github.com/acme/repo/pull/99"
        }, null, AuditActors.User, "baseline");

        var detachedClone = new ForgeTask
        {
            Id = original.Id,
            WorkspaceId = original.WorkspaceId,
            Version = original.Version,
            Title = original.Title,
            Status = TaskOverallStatus.Suggested,
            PullRequestNumber = null,
            PullRequestUrl = null
        };

        await _taskRepo.UpdateAsync(detachedClone);

        var stored = await _taskRepo.GetByIdAsync(original.Id);
        Assert.NotNull(stored);
        Assert.Null(stored!.PullRequestNumber);
        Assert.Null(stored.PullRequestUrl);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_EpicAndChildCompatibility_AndDependentRemainsBlocked()
    {
        var epic = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Parent Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            ExecutionRecords =
            [
                new StageExecutionRecord { Id = 1, TaskId = 1, StageId = StandardStageIds.TaskReview, Status = StageExecutionStatus.Completed, TotalTokens = 250 }
            ]
        }, null, AuditActors.User, "baseline");

        var child = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Child Task",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Open
        }, null, AuditActors.User, "baseline");

        var downstream = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Downstream",
            Status = TaskOverallStatus.Open
        }, [child.Id], AuditActors.User, "baseline");

        _depStore.AddTask(epic.Id, _workspace.Id, TaskOverallStatus.Open, kind: TaskKind.Epic);
        _depStore.AddTask(child.Id, _workspace.Id, TaskOverallStatus.Open, parentTaskId: epic.Id);
        _depStore.AddTask(downstream.Id, _workspace.Id, TaskOverallStatus.Open);
        await _depStore.SetTaskDependenciesAsync(_workspace.Id, downstream.Id, [child.Id]);

        var orchestrator = CreateOrchestrator();
        var childResult = await orchestrator.ReturnToSuggestedAsync(child.Id, "Rework child", confirmDiscardWork: false, AuditActors.User);
        Assert.Equal([downstream.Id], childResult.DependentTaskIds);
        Assert.False(await _depEngine.IsReadyForExecutionAsync(downstream.Id));
        Assert.False(await _depEngine.IsReadyForExecutionAsync(epic.Id));

        // Demoting the Epic preserves child ParentTaskId links and prior ExecutionRecords.
        await orchestrator.ReturnToSuggestedAsync(epic.Id, "Hold epic", confirmDiscardWork: false, AuditActors.User);
        var demotedEpic = await _taskRepo.GetByIdAsync(epic.Id);
        Assert.Equal(TaskOverallStatus.Suggested, demotedEpic!.Status);
        Assert.Equal(epic.Id, (await _taskRepo.GetByIdAsync(child.Id))!.ParentTaskId);
        Assert.Single(demotedEpic.ExecutionRecords);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_ReleasesChildTaskLock_BeforeReevaluatingParentEpic()
    {
        var epic = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Parent Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open
        }, null, AuditActors.User, "baseline");

        var child = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Child Task",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Open
        }, null, AuditActors.User, "baseline");

        var childLockHeld = false;
        var lockHeldDuringReevaluation = true;

        var prepMock = new Mock<ITaskWorkspacePreparer>();
        prepMock.Setup(p => p.AcquireTaskLockAsync(_workspace.Id, child.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                childLockHeld = true;
                var d = new Mock<IDisposable>();
                d.Setup(x => x.Dispose()).Callback(() => childLockHeld = false);
                return d.Object;
            });
        prepMock.Setup(p => p.GetWorkspaceAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_workspace);

        var mergeMock = new Mock<ITaskMergeAndCascadeCoordinator>();
        mergeMock.Setup(m => m.TryReevaluateParentEpicAsync(epic.Id, It.IsAny<CancellationToken>()))
            .Callback(() => lockHeldDuringReevaluation = childLockHeld)
            .ReturnsAsync(false);

        var lifecycle = new TaskLifecycleMutationCoordinator(
            _taskRepo,
            prepMock.Object,
            mergeMock.Object,
            new DefaultWorkflowPipelineProvider(),
            _jobQueue,
            _cancellationManager,
            _streamerMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            new Mock<IEnvironmentRemediationService>().Object,
            NullLogger<TaskLifecycleMutationCoordinator>.Instance);

        await lifecycle.ReturnToSuggestedAsync(child.Id, "Rework child", confirmDiscardWork: false, AuditActors.User);

        Assert.False(childLockHeld);
        Assert.False(lockHeldDuringReevaluation);
        mergeMock.Verify(m => m.TryReevaluateParentEpicAsync(epic.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_CancelledTask_UnarchivesMarkdownFileToDocsTasks()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-unarchive-test-{Guid.NewGuid():N}");
        var tasksDir = Path.Combine(tempRepo, "docs", "tasks");
        var archiveDir = Path.Combine(tasksDir, "archive");
        Directory.CreateDirectory(archiveDir);
        try
        {
            var archivedWs = new Workspace
            {
                Id = 99,
                Name = "Unarchive WS",
                RepositoryPath = tempRepo,
                DefaultBaseBranch = "main"
            };
            await _workspaceRepo.CreateAsync(archivedWs);

            var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
            {
                WorkspaceId = archivedWs.Id,
                Title = "Previously Cancelled Task",
                Description = "Restore me",
                Status = TaskOverallStatus.Cancelled
            }, null, AuditActors.User, "baseline");

            var archivedFile = Path.Combine(archiveDir, $"2026-01-01-previously-cancelled-task.md");
            await File.WriteAllTextAsync(archivedFile, $"""
                ---
                id: {task.Id}
                title: Previously Cancelled Task
                status: Cancelled
                ---
                Restore me
                """);

            var scopeFactory = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
            var emptyProvider = new Mock<IServiceProvider>();
            var scope = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(emptyProvider.Object);
            scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

            var realMarkdownSync = new TaskMarkdownSyncService(
                scopeFactory.Object,
                new Mock<IWorkspacePathResolver>().Object,
                NightCodeForge.Core.Handoff.StaticActiveInstanceOwnershipStore.Instance,
                NullLogger<TaskMarkdownSyncService>.Instance);

            var orchestrator = new TestOrchestratorBuilder
            {
                TaskRepository = _taskRepo,
                WorkspaceRepository = _workspaceRepo,
                DependencyEngine = _depEngine,
                DependencyStore = _depStore,
                LockProvider = _lockProvider,
                GitWorkspaceManager = _gitManager,
                JobQueue = _jobQueue,
                CancellationManager = _cancellationManager,
                Streamer = _streamerMock.Object,
                GitHubTaskMirrorService = _mirrorMock.Object,
                MarkdownSyncService = realMarkdownSync,
                EnvironmentProvider = _envProviderMock.Object
            }.Build();

            await orchestrator.ReturnToSuggestedAsync(task.Id, "Restore for rework", confirmDiscardWork: false, AuditActors.User);

            Assert.False(File.Exists(archivedFile));
            var activeFiles = Directory.GetFiles(tasksDir, "*.md", SearchOption.TopDirectoryOnly);
            var restoredFile = Assert.Single(activeFiles);
            var content = await File.ReadAllTextAsync(restoredFile);
            Assert.Contains("status: Suggested", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_AbortsCleanly_AtAllThreeSuggestedCheckpoints()
    {
        // 1. Pre-lock checkpoint
        var preLockTask = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Pre-lock Suggested",
            Status = TaskOverallStatus.Suggested
        }, null, AuditActors.User, "baseline");
        var orchestrator = CreateOrchestrator();
        await orchestrator.ProcessTaskAsync(preLockTask.Id);
        Assert.Equal(TaskOverallStatus.Suggested, (await _taskRepo.GetByIdAsync(preLockTask.Id))!.Status);
        Assert.False((await _taskRepo.GetByIdAsync(preLockTask.Id))!.HasExecutionRun);

        // 2. Post-task-lock checkpoint
        var postLockTask = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Post-lock Suggested",
            Status = TaskOverallStatus.Open,
            LastHangfireJobId = "queued-job"
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(postLockTask.Id, _workspace.Id, TaskOverallStatus.Open);

        var heldTaskLock = await _lockProvider.AcquireTaskLockAsync(_workspace.Id, postLockTask.Id);
        var processTask2 = orchestrator.ProcessTaskAsync(postLockTask.Id);
        await Task.Delay(50);
        postLockTask.Status = TaskOverallStatus.Suggested;
        await _taskRepo.UpdateAsync(postLockTask);
        heldTaskLock.Dispose();
        await processTask2;
        Assert.Equal(TaskOverallStatus.Suggested, (await _taskRepo.GetByIdAsync(postLockTask.Id))!.Status);
        Assert.False((await _taskRepo.GetByIdAsync(postLockTask.Id))!.HasExecutionRun);

        // 3. Post-BareHost-sentinel-lock checkpoint
        var bareWorkspace = new Workspace
        {
            Id = 2,
            Name = "BareHost WS",
            RepositoryPath = "C:/test/bare",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };
        await _workspaceRepo.CreateAsync(bareWorkspace);
        var bareTask = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = bareWorkspace.Id,
            Title = "BareHost Suggested",
            Status = TaskOverallStatus.Open,
            LastHangfireJobId = "bare-job"
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(bareTask.Id, bareWorkspace.Id, TaskOverallStatus.Open);

        var heldSentinelLock = await _lockProvider.AcquireTaskLockAsync(
            bareWorkspace.Id,
            WorkspaceLockProvider.WorkspaceExecutionSentinelTaskId);
        var processTask3 = orchestrator.ProcessTaskAsync(bareTask.Id);
        await Task.Delay(50);
        bareTask.Status = TaskOverallStatus.Suggested;
        await _taskRepo.UpdateAsync(bareTask);
        heldSentinelLock.Dispose();
        await processTask3;
        Assert.Equal(TaskOverallStatus.Suggested, (await _taskRepo.GetByIdAsync(bareTask.Id))!.Status);
        Assert.False((await _taskRepo.GetByIdAsync(bareTask.Id))!.HasExecutionRun);
    }

    [Fact]
    public async Task CancelTaskAsync_AcquiresTaskLockAndRevalidatesRacingClosedTransition()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Racing cancel vs close",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(task.Id, _workspace.Id, TaskOverallStatus.Open);

        var orchestrator = CreateOrchestrator();
        using var heldLock = await _lockProvider.AcquireTaskLockAsync(_workspace.Id, task.Id);

        var cancelTask = orchestrator.CancelTaskAsync(task.Id, "stop", AuditActors.User);
        await Task.Delay(50);

        Assert.False(cancelTask.IsCompleted);

        task.Status = TaskOverallStatus.Closed;
        task.SquashCommitSha = "deadbeef";
        await _taskRepo.UpdateAsync(task);

        heldLock.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() => cancelTask);

        var reloaded = await _taskRepo.GetByIdAsync(task.Id);
        Assert.Equal(TaskOverallStatus.Closed, reloaded!.Status);
        Assert.Equal("deadbeef", reloaded.SquashCommitSha);
    }

    [Fact]
    public async Task RejectTaskAsync_PreservesActiveEpicIdeationConversation()
    {
        var epic = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Epic reject",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(epic.Id, _workspace.Id, TaskOverallStatus.Open);

        var stageConv = await _taskRepo.StartConversationAsync(epic.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        var ideationConv = await _taskRepo.StartConversationAsync(epic.Id, "ideation", WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.Ideation);

        var orchestrator = CreateOrchestrator();
        await orchestrator.RejectTaskAsync(epic.Id, "not needed", AuditActors.User);

        var loadedStage = await _taskRepo.GetConversationWithTurnsAsync(stageConv.Id);
        var loadedIdeation = await _taskRepo.GetConversationWithTurnsAsync(ideationConv.Id);
        Assert.Equal(StageExecutionStatus.Cancelled, loadedStage!.Status);
        Assert.Equal(StageExecutionStatus.Running, loadedIdeation!.Status);
    }

    [Fact]
    public async Task CancelTaskAsync_PreservesActiveEpicIdeationConversation()
    {
        var epic = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Epic cancel",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(epic.Id, _workspace.Id, TaskOverallStatus.Open);

        var stageConv = await _taskRepo.StartConversationAsync(epic.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        var ideationConv = await _taskRepo.StartConversationAsync(epic.Id, "ideation", WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.Ideation);

        var orchestrator = CreateOrchestrator();
        await orchestrator.CancelTaskAsync(epic.Id, "cancelled", AuditActors.User);

        var loadedStage = await _taskRepo.GetConversationWithTurnsAsync(stageConv.Id);
        var loadedIdeation = await _taskRepo.GetConversationWithTurnsAsync(ideationConv.Id);
        Assert.Equal(StageExecutionStatus.Cancelled, loadedStage!.Status);
        Assert.Equal(StageExecutionStatus.Running, loadedIdeation!.Status);
    }

    [Fact]
    public async Task RestartCurrentStageAsync_AndRestartPipelineAsync_PreserveActiveEpicIdeationConversation()
    {
        var epic1 = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Epic restart stage",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(epic1.Id, _workspace.Id, TaskOverallStatus.Open);

        var stageConv1 = await _taskRepo.StartConversationAsync(epic1.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        var ideationConv1 = await _taskRepo.StartConversationAsync(epic1.Id, "ideation", WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.Ideation);

        var epic2 = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Epic restart pipeline",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(epic2.Id, _workspace.Id, TaskOverallStatus.Open);

        var stageConv2 = await _taskRepo.StartConversationAsync(epic2.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.StageRun);
        var ideationConv2 = await _taskRepo.StartConversationAsync(epic2.Id, "ideation", WorkflowStageKind.Agentic, 1, workspaceId: _workspace.Id, conversationType: ConversationType.Ideation);

        var orchestrator = CreateOrchestrator();
        await orchestrator.RestartCurrentStageAsync(epic1.Id, new StageRestartOptions(AuditActors.User));
        await orchestrator.RestartTaskPipelineAsync(epic2.Id, TaskRestartGitMode.PreserveWork, AuditActors.User, recoveryHint: null);

        Assert.Equal(StageExecutionStatus.Superseded, (await _taskRepo.GetConversationWithTurnsAsync(stageConv1.Id))!.Status);
        Assert.Equal(StageExecutionStatus.Running, (await _taskRepo.GetConversationWithTurnsAsync(ideationConv1.Id))!.Status);
        Assert.Equal(StageExecutionStatus.Superseded, (await _taskRepo.GetConversationWithTurnsAsync(stageConv2.Id))!.Status);
        Assert.Equal(StageExecutionStatus.Running, (await _taskRepo.GetConversationWithTurnsAsync(ideationConv2.Id))!.Status);
    }

    [Fact]
    public async Task ReturnToSuggestedAsync_UnconfirmedWithLiveRegisteredRun_ThrowsWithoutCancelling()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Live registered run without HasExecutionRun",
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            PullRequestNumber = null
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(task.Id, _workspace.Id, TaskOverallStatus.Open);

        using var liveCts = _cancellationManager.Register(task.Id);
        try
        {
            var orchestrator = CreateOrchestrator();
            var ex = await Assert.ThrowsAsync<ReturnToSuggestedConfirmationRequiredException>(() =>
                orchestrator.ReturnToSuggestedAsync(task.Id, "hold on", confirmDiscardWork: false, AuditActors.User));

            Assert.Equal(task.Id, ex.TaskId);
            Assert.True(ex.HasExecutionRun);
            Assert.False(liveCts.IsCancellationRequested);
            Assert.Equal(TaskOverallStatus.Open, (await _taskRepo.GetByIdAsync(task.Id))!.Status);
        }
        finally
        {
            _cancellationManager.Unregister(task.Id, liveCts);
        }
    }

    [Theory]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Draft)]
    [InlineData(TaskOverallStatus.Rejected)]
    [InlineData(TaskOverallStatus.Triage)]
    [InlineData(TaskOverallStatus.Closed)]
    public async Task RestartCurrentStageAsync_IneligibleStatuses_ThrowsTaskCannotBeModifiedException(
        TaskOverallStatus status)
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = $"Cannot retry {status}",
            Status = status
        }, null, AuditActors.User, "baseline");

        var orchestrator = CreateOrchestrator();
        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() =>
            orchestrator.RestartCurrentStageAsync(task.Id, new StageRestartOptions(AuditActors.User)));
    }

    [Fact]
    public async Task RestartCurrentStageAsync_FailedTaskWithSquashCommitSha_SucceedsAndPreservesSha()
    {
        var task = await _taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = _workspace.Id,
            Title = "Retry failed task with squash SHA",
            Status = TaskOverallStatus.Failed,
            CurrentStageId = StandardStageIds.Implementation,
            SquashCommitSha = "abc1234"
        }, null, AuditActors.User, "baseline");
        _depStore.AddTask(task.Id, _workspace.Id, TaskOverallStatus.Failed);

        var orchestrator = CreateOrchestrator();
        var restarted = await orchestrator.RestartCurrentStageAsync(task.Id, new StageRestartOptions(AuditActors.User));

        Assert.True(restarted);
        var reloaded = await _taskRepo.GetByIdAsync(task.Id);
        Assert.Equal(TaskOverallStatus.Open, reloaded!.Status);
        Assert.Equal("abc1234", reloaded.SquashCommitSha);
    }
}
