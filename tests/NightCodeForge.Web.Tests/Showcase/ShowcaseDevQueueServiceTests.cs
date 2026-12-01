using Hangfire;
using Hangfire.Common;
using Hangfire.MemoryStorage;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Showcase;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Showcase;
using Xunit;

namespace NightCodeForge.Web.Tests.Showcase;

[Collection("HangfireGlobalState")]
public class ShowcaseDevQueueServiceTests
{
    [Fact]
    public async Task GetSnapshotAsync_PreservesEnqueuedFailedAndProcessingJobsWithoutServersOrDeletion()
    {
        var taskRepo = new InMemoryTaskRepository();
        var task1 = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 10,
            WorkspaceId = 1,
            Title = "Frozen Processing Task",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "implementation",
            Priority = TaskPriority.High,
            LastHangfireJobId = "different-job-id"
        });
        var task2 = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 11,
            WorkspaceId = 1,
            Title = "Queued Code Review Task",
            Status = TaskOverallStatus.Implemented,
            CurrentStageId = "code-review-fix",
            Priority = TaskPriority.Normal
        });

        var job1 = Job.FromExpression<ITaskOrchestrator>(o => o.ProcessTaskAsync(task1.Id, CancellationToken.None));
        var job2 = Job.FromExpression<ITaskOrchestrator>(o => o.ProcessTaskAsync(task2.Id, CancellationToken.None));

        var monitoringMock = new Mock<IMonitoringApi>();
        monitoringMock.Setup(m => m.Servers()).Returns(new List<ServerDto>());
        monitoringMock.Setup(m => m.EnqueuedJobs(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns((string queue, int _, int _) => queue == HangfireQueues.LlmCodeReview
                ? new JobList<EnqueuedJobDto>([new KeyValuePair<string, EnqueuedJobDto>("job-q1", new EnqueuedJobDto { Job = job2, EnqueuedAt = DateTime.UtcNow.AddMinutes(-5) })])
                : new JobList<EnqueuedJobDto>(Array.Empty<KeyValuePair<string, EnqueuedJobDto>>()));
        monitoringMock.Setup(m => m.ProcessingJobs(It.IsAny<int>(), It.IsAny<int>()))
            .Returns(new JobList<ProcessingJobDto>([
                new KeyValuePair<string, ProcessingJobDto>("job-proc-1", new ProcessingJobDto
                {
                    Job = job1,
                    ServerId = "dead-server-1",
                    InProcessingState = true,
                    StartedAt = DateTime.UtcNow.AddMinutes(-2)
                })
            ]));
        monitoringMock.Setup(m => m.FailedJobs(It.IsAny<int>(), It.IsAny<int>()))
            .Returns(new JobList<FailedJobDto>(Array.Empty<KeyValuePair<string, FailedJobDto>>()));

        var storageMock = new Mock<JobStorage>();
        storageMock.Setup(s => s.GetMonitoringApi()).Returns(monitoringMock.Object);

        var overlay = new ShowcaseOverlay
        {
            DevQueue = new ShowcaseDevQueueOverlay
            {
                ProcessingJobs =
                [
                    // Duplicate of task 10 should be deduplicated; task 12 should be appended
                    new ShowcaseProcessingJobOverlay { JobId = "job-proc-1", TaskId = 10, TaskTitle = "Dup", StageId = "implementation" },
                    new ShowcaseProcessingJobOverlay { JobId = "job-proc-2", TaskId = 12, TaskTitle = "Overlay Processing Task", StageId = "task-review", StartedAt = "-90s", Priority = 1 }
                ],
                ActiveLocks =
                [
                    new ShowcaseActiveLockOverlay { WorkspaceId = 1, TaskId = 10, LockType = WorkspaceLockTypes.TaskExclusive, DurationHeldSeconds = 120 }
                ]
            }
        };

        var overlayProvider = new ShowcaseOverlayProvider(true, null, null, overlay);
        var lockProvider = new ShowcaseWorkspaceLockProvider(
            new WorkspaceLockProvider(),
            overlayProvider,
            TimeProvider.System,
            NullLogger<ShowcaseWorkspaceLockProvider>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var service = new ShowcaseDevQueueService(
            lockProvider,
            sp.GetRequiredService<IServiceScopeFactory>(),
            storageMock.Object,
            new DevQueueSkippedJobRegistry(),
            overlayProvider,
            TimeProvider.System,
            NullLogger<ShowcaseDevQueueService>.Instance);

        var snapshot = await service.GetSnapshotAsync();

        Assert.Single(snapshot.CodeReviewJobs);
        Assert.Equal(task2.Id, snapshot.CodeReviewJobs[0].TaskId);

        Assert.Equal(2, snapshot.ProcessingJobs.Count);
        Assert.Contains(snapshot.ProcessingJobs, p => p.JobId == "job-proc-1" && p.TaskId == 10 && p.TaskTitle == "Frozen Processing Task");
        Assert.Contains(snapshot.ProcessingJobs, p => p.JobId == "job-proc-2" && p.TaskId == 12 && p.TaskTitle == "Overlay Processing Task");

        Assert.Single(snapshot.ActiveLocks);
        Assert.Equal(10, snapshot.ActiveLocks[0].TaskId);

        // Verify mutations are suppressed without touching JobStorage
        Assert.False(await service.PromoteToUrgentAsync("job-q1", task2.Id));
        Assert.False(await service.PromoteToUrgentAsync(task2.Id));
        Assert.False(await service.CancelJobAsync("job-proc-1", task1.Id));
        Assert.False(await service.RequeueJobAsync("job-proc-1", task1.Id));
        Assert.False(await service.EmergencyReleaseLockAsync(1, task1.Id));
        Assert.False(await service.RetryCurrentStageAsync(task1.Id));
        Assert.False(await service.RestartPipelineAsync(task1.Id));
        Assert.Equal(0, await service.ReorderInferenceQueueByPriorityAsync());
        storageMock.Verify(s => s.GetConnection(), Times.Never);
    }

    [Fact]
    public async Task GetSnapshotAsync_WithMemoryStorage_ReadsEnqueuedAndFailedJobsReadOnly()
    {
        var storage = new MemoryStorage();
        var client = new BackgroundJobClient(storage);
        var taskRepo = new InMemoryTaskRepository();
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 25,
            WorkspaceId = 1,
            Title = "Memory Storage Task",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "task-review",
            Priority = TaskPriority.Critical
        });

        client.Create<ITaskOrchestrator>(o => o.ProcessTaskAsync(task.Id, CancellationToken.None), new EnqueuedState(HangfireQueues.LlmUrgent));
        var failedId = client.Create<ITaskOrchestrator>(o => o.ProcessTaskAsync(task.Id, CancellationToken.None), new FailedState(new InvalidOperationException("Boom")));

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var service = new ShowcaseDevQueueService(
            new WorkspaceLockProvider(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            storage,
            new DevQueueSkippedJobRegistry(),
            ShowcaseOverlayProvider.Disabled,
            TimeProvider.System,
            NullLogger<ShowcaseDevQueueService>.Instance);

        var snapshot = await service.GetSnapshotAsync();

        Assert.Single(snapshot.UrgentJobs);
        Assert.Equal(task.Id, snapshot.UrgentJobs[0].TaskId);
        Assert.Single(snapshot.FailedJobs);
        Assert.Equal(failedId, snapshot.FailedJobs[0].JobId);
    }
}
