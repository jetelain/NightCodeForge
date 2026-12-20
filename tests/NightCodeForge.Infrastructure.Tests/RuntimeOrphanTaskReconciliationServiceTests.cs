using Hangfire;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Tests;

public class RuntimeOrphanTaskReconciliationServiceTests
{
    private readonly InMemoryTaskRepository _taskRepo = new();
    private readonly WorkspaceLockProvider _lockProvider = new();
    private readonly Mock<IOperationsControlService> _opsControl = new();
    private readonly Mock<IInstanceOwnershipStore> _ownershipStore = new();
    private readonly List<(int TaskId, StageQueueTier Tier, int Priority)> _enqueued = new();
    private readonly List<string> _deletedJobs = new();
    private readonly HashSet<string> _activeJobIds = new(StringComparer.Ordinal);
    private readonly Mock<ITaskJobQueue> _jobQueue = new();

    public RuntimeOrphanTaskReconciliationServiceTests()
    {
        _opsControl.Setup(o => o.IsPaused).Returns(false);
        _ownershipStore.Setup(o => o.IsStandby).Returns(false);

        _jobQueue.Setup(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>(), It.IsAny<DateTime?>()))
            .Returns((int taskId, StageQueueTier tier, int priority, DateTime? _) =>
            {
                _enqueued.Add((taskId, tier, priority));
                var id = $"job-{taskId}-{_enqueued.Count}";
                _activeJobIds.Add(id);
                return id;
            });

        _jobQueue.Setup(q => q.Delete(It.IsAny<string>()))
            .Returns((string jobId) =>
            {
                _deletedJobs.Add(jobId);
                _activeJobIds.Remove(jobId);
                return true;
            });

        _jobQueue.Setup(q => q.IsJobActive(It.IsAny<string?>()))
            .Returns((string? jobId) => !string.IsNullOrWhiteSpace(jobId) && _activeJobIds.Contains(jobId));
    }

    private RuntimeOrphanTaskReconciliationService CreateService(IWorkflowPipelineProvider? pipelineProvider = null)
    {
        if (pipelineProvider == null)
        {
            var implStage = new Mock<IWorkflowStage>();
            implStage.SetupGet(s => s.StageId).Returns(StandardStageIds.Implementation);
            implStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Agentic);
            implStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.Implementation);

            var reviewStage = new Mock<IWorkflowStage>();
            reviewStage.SetupGet(s => s.StageId).Returns(StandardStageIds.TaskReview);
            reviewStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Agentic);
            reviewStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.TaskReview);

            pipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline(new[] { reviewStage.Object, implStage.Object }));
        }

        var activeRecovery = new ActiveTaskRecoveryService(
            _taskRepo,
            pipelineProvider,
            _jobQueue.Object,
            _opsControl.Object,
            NullLogger<ActiveTaskRecoveryService>.Instance);

        return new RuntimeOrphanTaskReconciliationService(
            _taskRepo,
            activeRecovery,
            _lockProvider,
            _jobQueue.Object,
            _opsControl.Object,
            _ownershipStore.Object,
            NullLogger<RuntimeOrphanTaskReconciliationService>.Instance);
    }

    [Fact]
    public async Task ReconcileOrphanedTasksAsync_ReEnqueuesUnstartedAndMidPipelineOrphans_AndRehydratesInterruptedTurns()
    {
        var unstarted = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 10,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.TaskReview,
            Priority = TaskPriority.Normal,
            HasExecutionRun = false,
            LastHangfireJobId = null
        });

        var midPipeline = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 11,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            Priority = TaskPriority.High,
            HasExecutionRun = true,
            LastHangfireJobId = "expired-job-11"
        });

        var conv = await _taskRepo.StartConversationAsync(midPipeline.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1);
        await _taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "Resume this work");
        await _taskRepo.CompleteConversationAsync(conv.Id, StageExecutionStatus.Interrupted, "Worker restarted");

        var service = CreateService();

        var count = await service.ReconcileOrphanedTasksAsync();

        Assert.Equal(2, count);
        Assert.Contains((midPipeline.Id, StageQueueTier.Implementation, TaskPriority.High), _enqueued);
        Assert.Contains((unstarted.Id, StageQueueTier.TaskReview, TaskPriority.Normal), _enqueued);

        var updatedMid = await _taskRepo.GetByIdAsync(midPipeline.Id);
        Assert.NotNull(updatedMid);
        Assert.NotEqual("expired-job-11", updatedMid.LastHangfireJobId);
        Assert.Contains(updatedMid.LastHangfireJobId!, _activeJobIds);
        Assert.True(PipelineDataBag.FromJson(updatedMid.PipelineDataJson).ContainsKey(PipelineDataBagKeys.RecoveredSerializedMemory));

        var logs = _taskRepo.GetAllLogs().Where(l => l.TaskId == midPipeline.Id).ToList();
        Assert.Contains(logs, l => l.Message.Contains(RuntimeOrphanTaskReconciliationService.RecoverySourceLabel));
    }

    [Fact]
    public async Task ReconcileOrphanedTasksAsync_SkipsWhenStandbyOrPaused()
    {
        await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 20,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            HasExecutionRun = true,
            LastHangfireJobId = null
        });

        var service = CreateService();

        _ownershipStore.Setup(o => o.IsStandby).Returns(true);
        Assert.Equal(0, await service.ReconcileOrphanedTasksAsync());
        Assert.Empty(_enqueued);

        _ownershipStore.Setup(o => o.IsStandby).Returns(false);
        _opsControl.Setup(o => o.IsPaused).Returns(true);
        Assert.Equal(0, await service.ReconcileOrphanedTasksAsync());
        Assert.Empty(_enqueued);
    }

    [Fact]
    public async Task ReconcileOrphanedTasksAsync_SkipsActiveJobsAndLockedTasks_AndCleansUpDagBlockedTasks()
    {
        var activeTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 30,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            LastHangfireJobId = "active-job-30"
        });
        _activeJobIds.Add("active-job-30");

        var lockedTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 31,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            LastHangfireJobId = null
        });

        var openPrereq = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 32,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Suggested
        });

        var blockedTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            Id = 33,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.Implementation,
            LastHangfireJobId = "stale-blocked-job-33",
            IsDeferredByPause = false
        }, dependsOn: new[] { openPrereq.Id });

        var runningConv = await _taskRepo.StartConversationAsync(blockedTask.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1);

        var service = CreateService();

        using var lockHandle = await _lockProvider.AcquireTaskLockAsync(1, lockedTask.Id);
        var count = await service.ReconcileOrphanedTasksAsync();

        Assert.Equal(0, count);
        Assert.Empty(_enqueued);
        Assert.Contains("stale-blocked-job-33", _deletedJobs);

        var updatedBlocked = await _taskRepo.GetByIdAsync(blockedTask.Id);
        Assert.NotNull(updatedBlocked);
        Assert.Null(updatedBlocked.LastHangfireJobId);
        Assert.False(updatedBlocked.IsDeferredByPause);

        var convs = await _taskRepo.GetConversationsAsync(blockedTask.Id);
        Assert.Equal(StageExecutionStatus.Interrupted, Assert.Single(convs).Status);
        Assert.Equal(runningConv.Id, convs[0].Id);
        Assert.Equal("active-job-30", (await _taskRepo.GetByIdAsync(activeTask.Id))!.LastHangfireJobId);
    }

    [Fact]
    public void RegisterRecurringJob_RegistersOnDefaultQueue()
    {
        var recurringJobManager = new Mock<IRecurringJobManager>();

        RuntimeOrphanTaskReconciliationService.RegisterRecurringJob(recurringJobManager.Object);

        recurringJobManager.Verify(
            m => m.AddOrUpdate(
                RuntimeOrphanTaskReconciliationService.RecurringJobId,
                It.Is<Hangfire.Common.Job>(j =>
                    j.Type == typeof(IRuntimeOrphanTaskReconciliationService) &&
                    j.Queue == HangfireQueues.Default),
                RuntimeOrphanTaskReconciliationService.CronSchedule,
                It.Is<RecurringJobOptions>(o => o.TimeZone == TimeZoneInfo.Utc)),
            Times.Once);
    }
}
