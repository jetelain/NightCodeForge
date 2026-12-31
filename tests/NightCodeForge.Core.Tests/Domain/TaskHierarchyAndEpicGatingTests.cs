using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Tests;

public class TaskHierarchyAndEpicGatingTests
{
    private static WorkflowDefinition CreateEpicVerificationWorkflow(int id = 99)
    {
        var wf = new WorkflowDefinition
        {
            Id = id,
            Code = StandardWorkflowDefinitions.EpicVerificationCode,
            Name = "Epic Verification",
            ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch,
            IsDefault = false
        };
        wf.Stages.Add(new StageDefinition
        {
            Id = 1,
            WorkflowId = id,
            StageId = "epic-verify",
            DisplayName = "Epic Verify",
            SequenceOrder = 1,
            QueueTier = StageQueueTier.TaskReview,
            Kind = WorkflowStageKind.Deterministic,
            CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
            ConfigurationJson = """{"Action":"CompositeVerification","FailOnError":true,"TimeoutSeconds":60,"ExtraParameters":{"Stages":"build"}}"""
        });
        return wf;
    }

    private static WorkflowDefinition CreateStandardWorkflow(int id = 1)
    {
        var wf = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
        wf.Id = id;
        return wf;
    }

    [Theory]
    [InlineData("task", TaskKind.Task)]
    [InlineData("EPIC", TaskKind.Epic)]
    [InlineData(" epic ", TaskKind.Epic)]
    public void ParseKind_ValidTokens_ReturnsExpectedEnum(string raw, TaskKind expected)
    {
        Assert.Equal(expected, TaskHierarchyValidator.ParseKind(raw));
    }

    [Theory]
    [InlineData("subtask")]
    [InlineData("story")]
    [InlineData("0")]
    public void ParseKind_InvalidToken_ThrowsTaskHierarchyValidationException(string raw)
    {
        Assert.Throws<TaskHierarchyValidationException>(() => TaskHierarchyValidator.ParseKind(raw, taskId: 42));
    }

    [Fact]
    public void ValidateParentAssignment_RejectsMissingCrossWorkspaceSelfNonEpicAndNestedEpic()
    {
        var epic = new ForgeTask { Id = 10, WorkspaceId = 1, Kind = TaskKind.Epic };
        var regularTask = new ForgeTask { Id = 11, WorkspaceId = 1, Kind = TaskKind.Task };
        var otherWorkspaceEpic = new ForgeTask { Id = 12, WorkspaceId = 2, Kind = TaskKind.Epic };

        // Valid assignment
        TaskHierarchyValidator.ValidateParentAssignment(20, 1, TaskKind.Task, 10, epic);

        // Missing parent
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateParentAssignment(20, 1, TaskKind.Task, 999, null));

        // Cross-workspace parent
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateParentAssignment(20, 1, TaskKind.Task, 12, otherWorkspaceEpic));

        // Self-parenting
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateParentAssignment(10, 1, TaskKind.Task, 10, epic));

        // Non-Epic parent
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateParentAssignment(20, 1, TaskKind.Task, 11, regularTask));

        // Nested Epic
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateParentAssignment(20, 1, TaskKind.Epic, 10, epic));
    }

    [Fact]
    public void ValidateKindTransition_BlocksChildToEpicAndDemotingEpicWithChildren()
    {
        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateKindTransition(20, TaskKind.Task, TaskKind.Epic, effectiveParentTaskId: 10, existingChildCount: 0));

        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateKindTransition(10, TaskKind.Epic, TaskKind.Task, effectiveParentTaskId: null, existingChildCount: 1));

        // Allowed when parent is cleared or Epic has zero children
        TaskHierarchyValidator.ValidateKindTransition(20, TaskKind.Task, TaskKind.Epic, effectiveParentTaskId: null, existingChildCount: 0);
        TaskHierarchyValidator.ValidateKindTransition(10, TaskKind.Epic, TaskKind.Task, effectiveParentTaskId: null, existingChildCount: 0);
    }

    [Fact]
    public void ValidateWorkflowCompatibility_EnforcesExecutionModeMatch()
    {
        var branchAndMerge = CreateStandardWorkflow();
        var verifyOnBase = CreateEpicVerificationWorkflow();

        TaskHierarchyValidator.ValidateWorkflowCompatibility(TaskKind.Task, branchAndMerge);
        TaskHierarchyValidator.ValidateWorkflowCompatibility(TaskKind.Epic, verifyOnBase);

        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateWorkflowCompatibility(TaskKind.Epic, branchAndMerge, taskId: 100));

        Assert.Throws<TaskHierarchyValidationException>(() =>
            TaskHierarchyValidator.ValidateWorkflowCompatibility(TaskKind.Task, verifyOnBase, taskId: 101));
    }

    [Fact]
    public async Task DatabaseWorkflowPipelineProvider_ResolvesEpicVerificationWorkflow_AndThrowsWhenMissing()
    {
        var workflowRepo = new Mock<IWorkflowRepository>();
        var stageFactory = new Mock<IWorkflowStageFactory>();
        stageFactory.Setup(f => f.CreateStage(It.IsAny<StageDefinition>()))
            .Returns((StageDefinition sd) =>
            {
                var st = new Mock<IWorkflowStage>();
                st.SetupGet(s => s.StageId).Returns(sd.StageId);
                st.SetupGet(s => s.QueueTier).Returns(sd.QueueTier);
                return st.Object;
            });

        var epicTask = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic };
        workflowRepo.Setup(r => r.GetWorkflowsAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<WorkflowDefinition>());

        var provider = new DatabaseWorkflowPipelineProvider(workflowRepo.Object, stageFactory.Object);

        // Must throw WorkflowNotFoundException (never fall back to standard-3-agent)
        await Assert.ThrowsAsync<WorkflowNotFoundException>(() => provider.GetPipelineAsync(epicTask));

        // When seeded, resolves epic-verification and sets WorkflowId
        var epicWorkflow = CreateEpicVerificationWorkflow(77);
        workflowRepo.Setup(r => r.GetWorkflowsAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { epicWorkflow });
        workflowRepo.Setup(r => r.GetByIdWithStagesAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(epicWorkflow);

        var pipeline = await provider.GetPipelineAsync(epicTask);
        Assert.Equal(WorkflowExecutionMode.VerifyOnBaseBranch, pipeline.ExecutionMode);
        Assert.Equal(77, epicTask.WorkflowId);

        // Mismatched explicit workflow fails fast
        var standardWf = CreateStandardWorkflow(1);
        workflowRepo.Setup(r => r.GetByIdWithStagesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(standardWf);
        epicTask.WorkflowId = 1;
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() => provider.GetPipelineAsync(epicTask));
    }

    [Theory]
    [InlineData(TaskOverallStatus.Draft)]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Open)]
    [InlineData(TaskOverallStatus.Reviewed)]
    [InlineData(TaskOverallStatus.Implemented)]
    [InlineData(TaskOverallStatus.Ready)]
    [InlineData(TaskOverallStatus.Failed)]
    public async Task DependencyResolutionEngine_EpicBlockedByAnyNonClosedActiveChild(TaskOverallStatus childStatus)
    {
        var store = new InMemoryTaskDependencyStore();
        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        store.AddTask(101, 1, TaskOverallStatus.Closed, kind: TaskKind.Task, parentTaskId: 100);
        store.AddTask(102, 1, childStatus, kind: TaskKind.Task, parentTaskId: 100);

        var engine = new DependencyResolutionEngine(store);
        var eval = await engine.EvaluateReadinessAsync(100);

        Assert.False(eval.IsReady);
        Assert.False(eval.HasNoActiveChildren);
        Assert.Equal(new[] { 102 }, eval.BlockingChildTaskIds);
        Assert.Contains("#102", eval.DescribeBlockReason());
    }

    [Fact]
    public async Task DependencyResolutionEngine_EpicGating_HandlesZeroChildrenAndIgnoredCancelledOrRejected()
    {
        var store = new InMemoryTaskDependencyStore();
        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        var engine = new DependencyResolutionEngine(store);

        // 0 children -> blocked
        var emptyEval = await engine.EvaluateReadinessAsync(100);
        Assert.False(emptyEval.IsReady);
        Assert.True(emptyEval.HasNoActiveChildren);
        Assert.Contains("no active child tasks", emptyEval.DescribeBlockReason());

        // Only Rejected/Cancelled children -> 0 active children -> still blocked
        store.AddTask(101, 1, TaskOverallStatus.Rejected, kind: TaskKind.Task, parentTaskId: 100);
        store.AddTask(102, 1, TaskOverallStatus.Cancelled, kind: TaskKind.Task, parentTaskId: 100);
        var allIgnoredEval = await engine.EvaluateReadinessAsync(100);
        Assert.False(allIgnoredEval.IsReady);
        Assert.True(allIgnoredEval.HasNoActiveChildren);

        // Once >= 1 active child exists and is Closed (with Rejected/Cancelled ignored) -> ready
        store.AddTask(103, 1, TaskOverallStatus.Closed, kind: TaskKind.Task, parentTaskId: 100);
        var readyEval = await engine.EvaluateReadinessAsync(100);
        Assert.True(readyEval.IsReady);
        Assert.Empty(readyEval.BlockingChildTaskIds);
        Assert.False(readyEval.HasNoActiveChildren);
    }

    [Fact]
    public async Task TaskMergeAndCascadeCoordinator_TryReevaluateParentEpicAsync_EnqueuesOnlyWhenReadyAndEligible()
    {
        var store = new InMemoryTaskDependencyStore();
        var epic = new ForgeTask
        {
            Id = 100,
            WorkspaceId = 1,
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            Priority = TaskPriority.High
        };
        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        store.AddTask(101, 1, TaskOverallStatus.Closed, kind: TaskKind.Task, parentTaskId: 100);
        store.AddTask(102, 1, TaskOverallStatus.Rejected, kind: TaskKind.Task, parentTaskId: 100);

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(epic);

        var jobQueue = new Mock<ITaskJobQueue>();
        jobQueue.Setup(q => q.IsJobActive(It.IsAny<string?>())).Returns(false);
        jobQueue.Setup(q => q.EnqueueStage(100, StageQueueTier.TaskReview, TaskPriority.High, null)).Returns("job-epic-100");

        var initialStage = new Mock<IWorkflowStage>();
        initialStage.SetupGet(s => s.StageId).Returns("epic-verify");
        initialStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.TaskReview);

        var pipeline = new WorkflowPipeline(new[] { initialStage.Object }, WorkflowExecutionMode.VerifyOnBaseBranch);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(epic, It.IsAny<CancellationToken>())).ReturnsAsync(pipeline);

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());

        var coordinator = new TaskMergeAndCascadeCoordinator(
            taskRepo.Object,
            workspacePreparer.Object,
            new DependencyResolutionEngine(store),
            store,
            jobQueue.Object,
            pipelineProvider.Object,
            new Mock<IConflictResolutionVerifier>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

        // WaitingForHuman -> skip
        epic.IsWaitingForHuman = true;
        Assert.False(await coordinator.TryReevaluateParentEpicAsync(100));
        epic.IsWaitingForHuman = false;

        // HasExecutionRun -> skip
        epic.HasExecutionRun = true;
        Assert.False(await coordinator.TryReevaluateParentEpicAsync(100));
        epic.HasExecutionRun = false;

        // Active Hangfire job -> skip
        epic.LastHangfireJobId = "active-job";
        jobQueue.Setup(q => q.IsJobActive("active-job")).Returns(true);
        Assert.False(await coordinator.TryReevaluateParentEpicAsync(100));
        jobQueue.Setup(q => q.IsJobActive("active-job")).Returns(false);

        // Stale job ID cleared & newly enqueued!
        Assert.True(await coordinator.TryReevaluateParentEpicAsync(100));
        workspacePreparer.Verify(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        taskRepo.Verify(r => r.UpdateLastHangfireJobIdAsync(100, null, It.IsAny<CancellationToken>()), Times.Once);
        jobQueue.Verify(q => q.EnqueueStage(100, StageQueueTier.TaskReview, TaskPriority.High, null), Times.Once);
        taskRepo.Verify(r => r.UpdateSchedulingStateAsync(100, "job-epic-100", false, It.IsAny<CancellationToken>()), Times.Once);

        // Attaching a new non-Closed child causes lock-time EnsureReadyForExecutionAsync to defer cleanly
        store.AddTask(103, 1, TaskOverallStatus.Open, kind: TaskKind.Task, parentTaskId: 100);
        Assert.False(await coordinator.EnsureReadyForExecutionAsync(epic));
    }

    [Fact]
    public async Task TaskMergeAndCascadeCoordinator_TryReevaluateParentEpicAsync_ReReadsStateInsideLock()
    {
        var store = new InMemoryTaskDependencyStore();
        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        store.AddTask(101, 1, TaskOverallStatus.Closed, kind: TaskKind.Task, parentTaskId: 100);

        var initialEpic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open };
        var lockedEpic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open, HasExecutionRun = true };

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.SetupSequence(r => r.GetByIdAsync(100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(initialEpic)
            .ReturnsAsync(lockedEpic);

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());

        var jobQueue = new Mock<ITaskJobQueue>();
        var coordinator = new TaskMergeAndCascadeCoordinator(
            taskRepo.Object,
            workspacePreparer.Object,
            new DependencyResolutionEngine(store),
            store,
            jobQueue.Object,
            new Mock<IWorkflowPipelineProvider>().Object,
            new Mock<IConflictResolutionVerifier>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

        Assert.False(await coordinator.TryReevaluateParentEpicAsync(100));
        workspacePreparer.Verify(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()), Times.Once);
        jobQueue.Verify(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public async Task TaskMergeAndCascadeCoordinator_CloseExternallyMergedTaskAsync_AutoEnqueuesReadyParentEpic()
    {
        var store = new InMemoryTaskDependencyStore();
        var workspace = new Workspace { Id = 1, Name = "TestWs", RepositoryPath = "/repo", DefaultBaseBranch = "main" };
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open, Priority = TaskPriority.Normal };
        var finalChild = new ForgeTask { Id = 101, WorkspaceId = 1, Kind = TaskKind.Task, ParentTaskId = 100, Status = TaskOverallStatus.Ready, PullRequestNumber = 7 };

        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        store.AddTask(101, 1, TaskOverallStatus.Ready, kind: TaskKind.Task, parentTaskId: 100);

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByIdAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(finalChild);
        taskRepo.Setup(r => r.GetByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(epic);
        taskRepo.Setup(r => r.GetConversationsAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Conversation>());

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.AcquireWorkspaceLockAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(Mock.Of<IDisposable>());
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>())).ReturnsAsync(Mock.Of<IDisposable>());
        workspacePreparer.Setup(w => w.GetWorkspaceAsync(finalChild, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        workspacePreparer.Setup(w => w.VerifyAndSyncExternallyMergedPullRequestAsync(finalChild, workspace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequest
            {
                Number = 7,
                HtmlUrl = "https://example/pr/7",
                State = "closed",
                Merged = true,
                MergeCommitSha = "abc123",
                MergedAt = DateTimeOffset.UtcNow
            });

        var jobQueue = new Mock<ITaskJobQueue>();
        jobQueue.Setup(q => q.EnqueueStage(100, StageQueueTier.TaskReview, TaskPriority.Normal, null)).Returns("epic-job-pr-sync");

        var initialStage = new Mock<IWorkflowStage>();
        initialStage.SetupGet(s => s.StageId).Returns("epic-verify");
        initialStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.TaskReview);

        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(epic, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPipeline(new[] { initialStage.Object }, WorkflowExecutionMode.VerifyOnBaseBranch));

        var coordinator = new TaskMergeAndCascadeCoordinator(
            taskRepo.Object,
            workspacePreparer.Object,
            new DependencyResolutionEngine(store),
            store,
            jobQueue.Object,
            pipelineProvider.Object,
            new Mock<IConflictResolutionVerifier>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

        var result = await coordinator.CloseExternallyMergedTaskAsync(101);

        Assert.Equal(CompleteTaskStatus.Completed, result.Status);
        jobQueue.Verify(q => q.EnqueueStage(100, StageQueueTier.TaskReview, TaskPriority.Normal, null), Times.Once);
        taskRepo.Verify(r => r.UpdateSchedulingStateAsync(100, "epic-job-pr-sync", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TaskMergeAndCascadeCoordinator_ReleasesWorkspaceLock_BeforeAcquiringParentEpicTaskLock()
    {
        var store = new InMemoryTaskDependencyStore();
        var workspace = new Workspace { Id = 1, Name = "LockOrderWs", RepositoryPath = "/repo", DefaultBaseBranch = "main" };
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open, Priority = TaskPriority.Normal };
        var finalChild = new ForgeTask { Id = 101, WorkspaceId = 1, Kind = TaskKind.Task, ParentTaskId = 100, Status = TaskOverallStatus.Ready, PullRequestNumber = 9 };

        store.AddTask(100, 1, TaskOverallStatus.Open, kind: TaskKind.Epic);
        store.AddTask(101, 1, TaskOverallStatus.Ready, kind: TaskKind.Task, parentTaskId: 100);

        bool workspaceLockHeld = false;
        bool workspaceLockHeldWhenEpicTaskLockAcquired = false;

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByIdAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(finalChild);
        taskRepo.Setup(r => r.GetByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(epic);
        taskRepo.Setup(r => r.GetConversationsAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Conversation>());

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.AcquireWorkspaceLockAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                workspaceLockHeld = true;
                return new ActionDisposable(() => workspaceLockHeld = false);
            });
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                workspaceLockHeldWhenEpicTaskLockAcquired = workspaceLockHeld;
                return Mock.Of<IDisposable>();
            });
        workspacePreparer.Setup(w => w.GetWorkspaceAsync(finalChild, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        workspacePreparer.Setup(w => w.VerifyAndSyncExternallyMergedPullRequestAsync(finalChild, workspace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequest { Number = 9, HtmlUrl = "https://example/pr/9", State = "closed", Merged = true, MergeCommitSha = "sha9" });

        var jobQueue = new Mock<ITaskJobQueue>();
        jobQueue.Setup(q => q.EnqueueStage(100, StageQueueTier.TaskReview, TaskPriority.Normal, null)).Returns("job-100");
        var initialStage = new Mock<IWorkflowStage>();
        initialStage.SetupGet(s => s.StageId).Returns("epic-verify");
        initialStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.TaskReview);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(epic, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPipeline(new[] { initialStage.Object }, WorkflowExecutionMode.VerifyOnBaseBranch));

        var coordinator = new TaskMergeAndCascadeCoordinator(
            taskRepo.Object,
            workspacePreparer.Object,
            new DependencyResolutionEngine(store),
            store,
            jobQueue.Object,
            pipelineProvider.Object,
            new Mock<IConflictResolutionVerifier>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

        await coordinator.CloseExternallyMergedTaskAsync(101);
        Assert.False(workspaceLockHeldWhenEpicTaskLockAcquired);

        // Also test CompleteTaskAndCascadeAsync lock release order
        finalChild.Status = TaskOverallStatus.Ready;
        await store.UpdateTaskStatusAsync(101, TaskOverallStatus.Ready);
        workspacePreparer.Setup(w => w.SquashAndMergeAsync(workspace, 101, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("squash-sha");
        workspaceLockHeldWhenEpicTaskLockAcquired = true;

        await coordinator.CompleteTaskAndCascadeAsync(101, "Merge child #101");
        Assert.False(workspaceLockHeldWhenEpicTaskLockAcquired);
    }

    [Theory]
    [InlineData("42", true, 42)]
    [InlineData("#42", true, 42)]
    [InlineData(" #7 ", true, 7)]
    [InlineData("##42", false, 0)]
    [InlineData("-5", false, 0)]
    [InlineData("0", false, 0)]
    [InlineData("abc", false, 0)]
    public void TryParseNumericTaskId_AcceptsAtMostOneLeadingHash(string raw, bool expectedOk, int expectedId)
    {
        var ok = TaskHierarchyValidator.TryParseNumericTaskId(raw, out var id);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedId, id);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    [Fact]
    public async Task TaskOrchestrator_BareHostCancelPath_ReleasesAllLocksBeforeReevaluatingParentEpic()
    {
        var workspace = new Workspace
        {
            Id = 1,
            Name = "BareHostWs",
            RepositoryPath = "/repo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };
        var child = new ForgeTask
        {
            Id = 101,
            WorkspaceId = 1,
            Kind = TaskKind.Task,
            ParentTaskId = 100,
            Status = TaskOverallStatus.Open,
            Title = "Child Task",
            BaseBranch = "main",
            MergeMode = MergeMode.Automatic
        };

        bool childTaskLockHeld = false;
        bool bareHostSentinelLockHeld = false;
        bool workspaceLockHeld = false;
        bool anyLockHeldDuringEpicReeval = true;
        bool epicReevalCalled = false;

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByIdAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(child);
        taskRepo.Setup(r => r.GetConversationsAsync(101, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Conversation>());

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.GetWorkspaceAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 101, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                childTaskLockHeld = true;
                return new ActionDisposable(() => childTaskLockHeld = false);
            });
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, NightCodeForge.Core.Concurrency.WorkspaceLockProvider.WorkspaceExecutionSentinelTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                bareHostSentinelLockHeld = true;
                return new ActionDisposable(() => bareHostSentinelLockHeld = false);
            });
        workspacePreparer.Setup(w => w.AcquireWorkspaceLockAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                workspaceLockHeld = true;
                return new ActionDisposable(() => workspaceLockHeld = false);
            });
        workspacePreparer.Setup(w => w.PrepareTaskBranchAndMirrorAsync(workspace, It.IsAny<ForgeTask>(), It.IsAny<Func<string, string, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("Simulated user cancel"));

        var cascadeCoordinator = new Mock<ITaskMergeAndCascadeCoordinator>();
        cascadeCoordinator.Setup(c => c.EnsureReadyForExecutionAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        cascadeCoordinator.Setup(c => c.GetPipelineAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPipeline(Array.Empty<IWorkflowStage>(), WorkflowExecutionMode.BranchAndMerge));
        cascadeCoordinator.Setup(c => c.TryReevaluateParentEpicAsync(100, CancellationToken.None))
            .ReturnsAsync(() =>
            {
                epicReevalCalled = true;
                anyLockHeldDuringEpicReeval = childTaskLockHeld || bareHostSentinelLockHeld || workspaceLockHeld;
                return true;
            });

        var lifecycleCoordinator = new Mock<ITaskLifecycleMutationCoordinator>();
        lifecycleCoordinator.Setup(l => l.RegisterExecutionCancellation(101, It.IsAny<CancellationToken>()))
            .Returns(() => new CancellationTokenSource());
        lifecycleCoordinator.Setup(l => l.IsCancelRequested(101)).Returns(true);

        var orchestrator = new TaskOrchestrator(
            taskRepo.Object,
            workspacePreparer.Object,
            cascadeCoordinator.Object,
            lifecycleCoordinator.Object,
            new Mock<IHarnessRegistry>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsControlService>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            new Mock<ITaskAttachmentRepository>().Object,
            NullLogger<TaskOrchestrator>.Instance);

        await orchestrator.ProcessTaskAsync(101);

        Assert.True(epicReevalCalled);
        Assert.False(anyLockHeldDuringEpicReeval);
    }

    [Fact]
    public async Task TaskLifecycleMutationCoordinator_TryScheduleOpenTaskIfReady_DoesNotEnqueueGatedEpic_AndRejectReevaluatesParent()
    {
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open };
        var child = new ForgeTask { Id = 102, WorkspaceId = 1, Kind = TaskKind.Task, ParentTaskId = 100, Status = TaskOverallStatus.Open };

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(epic);
        taskRepo.Setup(r => r.GetByIdAsync(102, It.IsAny<CancellationToken>())).ReturnsAsync(child);
        taskRepo.Setup(r => r.GetConversationsAsync(102, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Conversation>());

        var workspacePreparer = new Mock<ITaskWorkspacePreparer>();
        workspacePreparer.Setup(w => w.AcquireTaskLockAsync(1, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());

        var cascadeCoordinator = new Mock<ITaskMergeAndCascadeCoordinator>();
        cascadeCoordinator.Setup(c => c.GetUnclosedPrerequisiteIdsAsync(100, It.IsAny<IEnumerable<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<int>());
        cascadeCoordinator.Setup(c => c.IsReadyForExecutionAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var jobQueue = new Mock<ITaskJobQueue>();
        var coordinator = new TaskLifecycleMutationCoordinator(
            taskRepo.Object,
            workspacePreparer.Object,
            cascadeCoordinator.Object,
            new Mock<IWorkflowPipelineProvider>().Object,
            jobQueue.Object,
            new Mock<ITaskCancellationManager>().Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            new Mock<NightCodeForge.Core.Services.IEnvironmentRemediationService>().Object,
            NullLogger<TaskLifecycleMutationCoordinator>.Instance);

        var scheduled = await coordinator.TryScheduleOpenTaskIfReadyAsync(100);
        Assert.False(scheduled);
        jobQueue.Verify(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>(), It.IsAny<DateTime?>()), Times.Never);

        await coordinator.RejectTaskAsync(102, "Out of scope");
        cascadeCoordinator.Verify(c => c.TryReevaluateParentEpicAsync(100, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void CopyTaskMetadata_CopiesKindAndParentTaskId_AndClearsStaleParentNavigation()
    {
        var oldParent = new ForgeTask { Id = 10, Kind = TaskKind.Epic };
        var target = new ForgeTask { Id = 20, Kind = TaskKind.Task, ParentTaskId = 10, ParentTask = oldParent };
        var source = new ForgeTask { Id = 20, Kind = TaskKind.Task, ParentTaskId = 99 };

        TaskWorkspacePreparer.CopyTaskMetadata(target, source);

        Assert.Equal(TaskKind.Task, target.Kind);
        Assert.Equal(99, target.ParentTaskId);
        Assert.Null(target.ParentTask);
    }
}
