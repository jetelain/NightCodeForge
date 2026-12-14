using Hangfire;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Tests;

public class IdeationDraftPruningServiceTests
{
    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset CurrentUtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => CurrentUtcNow;
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_DeletesStaleDrafts_PreservesRecentDraftsAndSuggested_CleansMarkdown_AndMarksDirty()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
            var timeProvider = new FakeTimeProvider(now);
            var taskRepo = new InMemoryTaskRepository();
            var depStore = new InMemoryTaskDependencyStore();
            var workspaceRepo = new InMemoryWorkspaceRepository();
            var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
            var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
            var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

            var ws = await workspaceRepo.CreateAsync(new Workspace
            {
                Id = 10,
                Name = "PruneWS",
                RepositoryPath = tempRepo,
                DefaultBaseBranch = "main"
            });

            // 1. Stale draft (>24h old on both CreatedAt and UpdatedAt, Workspace navigation null)
            var staleDraft = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Stale Draft",
                Status = TaskOverallStatus.Draft,
                CreatedAt = now.UtcDateTime.AddHours(-25),
                UpdatedAt = now.UtcDateTime.AddHours(-25)
            });

            // 2. Old draft created >24h ago, but updated 2 hours ago -> must be preserved
            var recentlyEditedDraft = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Recently Edited Draft",
                Status = TaskOverallStatus.Draft,
                CreatedAt = now.UtcDateTime.AddHours(-48),
                UpdatedAt = now.UtcDateTime.AddHours(-2)
            });

            // 3. Old Suggested task (7 days old) -> must NEVER be pruned
            var oldSuggestion = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Old Confirmed Suggestion",
                Status = TaskOverallStatus.Suggested,
                CreatedAt = now.UtcDateTime.AddDays(-7),
                UpdatedAt = now.UtcDateTime.AddDays(-7)
            });

            // 4. Old Triage / Open tasks -> must NEVER be pruned
            var oldTriage = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Old Triage",
                Status = TaskOverallStatus.Triage,
                CreatedAt = now.UtcDateTime.AddDays(-7),
                UpdatedAt = now.UtcDateTime.AddDays(-7)
            });
            var oldOpen = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Old Open",
                Status = TaskOverallStatus.Open,
                CreatedAt = now.UtcDateTime.AddDays(-7),
                UpdatedAt = now.UtcDateTime.AddDays(-7)
            });

            var service = new IdeationDraftPruningService(
                taskRepo,
                depStore,
                workspaceRepo,
                markdownSyncMock.Object,
                coordinatorMock.Object,
                Mock.Of<IOperationsControlService>(),
                StaticActiveInstanceOwnershipStore.Instance,
                timeProvider,
                loggerMock.Object);

            var prunedCount = await service.PruneExpiredDraftsAsync();

            Assert.Equal(1, prunedCount);
            Assert.Null(await taskRepo.GetByIdAsync(staleDraft.Id));
            Assert.NotNull(await taskRepo.GetByIdAsync(recentlyEditedDraft.Id));
            Assert.NotNull(await taskRepo.GetByIdAsync(oldSuggestion.Id));
            Assert.NotNull(await taskRepo.GetByIdAsync(oldTriage.Id));
            Assert.NotNull(await taskRepo.GetByIdAsync(oldOpen.Id));

            markdownSyncMock.Verify(
                m => m.ArchiveOrCleanupTaskFileAsync(
                    It.Is<ForgeTask>(t => t.Id == staleDraft.Id),
                    tempRepo,
                    false,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(ws.Id), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Open)]
    [InlineData(TaskOverallStatus.Reviewed)]
    [InlineData(TaskOverallStatus.Implemented)]
    [InlineData(TaskOverallStatus.Ready)]
    [InlineData(TaskOverallStatus.Failed)]
    [InlineData(TaskOverallStatus.Closed)]
    public async Task PruneExpiredDraftsAsync_SkipsExpiredDraft_WhenReferencedByActiveNonDraftDependent(TaskOverallStatus dependentStatus)
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var taskRepo = new InMemoryTaskRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 20, Name = "DepGuardWS", DefaultBaseBranch = "main" });
        var expiredDraft = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Referenced Draft",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-30),
            UpdatedAt = now.UtcDateTime.AddHours(-30)
        });

        var dependentTask = await taskRepo.CreateAsync(
            new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = $"Dependent ({dependentStatus})",
                Status = dependentStatus,
                CreatedAt = now.UtcDateTime.AddHours(-10),
                UpdatedAt = now.UtcDateTime.AddHours(-10)
            },
            dependsOn: [expiredDraft.Id]);
        depStore.AddTask(expiredDraft.Id, ws.Id, TaskOverallStatus.Draft);
        depStore.AddTask(dependentTask.Id, ws.Id, dependentStatus);
        depStore.AddDependency(ws.Id, dependentTask.Id, expiredDraft.Id);

        var service = new IdeationDraftPruningService(
            taskRepo,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            Mock.Of<IOperationsControlService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            timeProvider,
            loggerMock.Object);

        var prunedCount = await service.PruneExpiredDraftsAsync();

        Assert.Equal(0, prunedCount);
        Assert.NotNull(await taskRepo.GetByIdAsync(expiredDraft.Id));
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData(TaskOverallStatus.Cancelled)]
    [InlineData(TaskOverallStatus.Rejected)]
    [InlineData(TaskOverallStatus.Triage)]
    [InlineData(TaskOverallStatus.Draft)]
    public async Task PruneExpiredDraftsAsync_PrunesExpiredDraft_WhenDependentIsCancelledRejectedTriageOrDraft(TaskOverallStatus nonBlockingStatus)
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var taskRepo = new InMemoryTaskRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 21, Name = "NonBlockWS", DefaultBaseBranch = "main" });
        var expiredDraft = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Prunable Draft",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-30),
            UpdatedAt = now.UtcDateTime.AddHours(-30)
        });

        await taskRepo.CreateAsync(
            new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Non-blocking dependent",
                Status = nonBlockingStatus,
                CreatedAt = now.UtcDateTime.AddHours(-2),
                UpdatedAt = now.UtcDateTime.AddHours(-2)
            },
            dependsOn: [expiredDraft.Id]);

        var service = new IdeationDraftPruningService(
            taskRepo,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            Mock.Of<IOperationsControlService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            timeProvider,
            loggerMock.Object);

        var prunedCount = await service.PruneExpiredDraftsAsync();

        Assert.Equal(1, prunedCount);
        Assert.Null(await taskRepo.GetByIdAsync(expiredDraft.Id));
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(ws.Id), Times.Once);
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_WhenMarkdownCleanupThrows_LogsWarningAndCompletes()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-prune-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
            var timeProvider = new FakeTimeProvider(now);
            var taskRepo = new InMemoryTaskRepository();
            var depStore = new InMemoryTaskDependencyStore();
            var workspaceRepo = new InMemoryWorkspaceRepository();
            var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
            markdownSyncMock
                .Setup(m => m.ArchiveOrCleanupTaskFileAsync(It.IsAny<ForgeTask>(), tempRepo, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("File locked"));
            var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
            var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

            var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 22, Name = "ErrWS", RepositoryPath = tempRepo });
            var staleDraft = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Locked File Draft",
                Status = TaskOverallStatus.Draft,
                CreatedAt = now.UtcDateTime.AddHours(-30),
                UpdatedAt = now.UtcDateTime.AddHours(-30)
            });

            var service = new IdeationDraftPruningService(
                taskRepo,
                depStore,
                workspaceRepo,
                markdownSyncMock.Object,
                coordinatorMock.Object,
                Mock.Of<IOperationsControlService>(),
                StaticActiveInstanceOwnershipStore.Instance,
                timeProvider,
                loggerMock.Object);

            var prunedCount = await service.PruneExpiredDraftsAsync();

            Assert.Equal(1, prunedCount);
            Assert.Null(await taskRepo.GetByIdAsync(staleDraft.Id));
            coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(ws.Id), Times.Once);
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
    public async Task PruneExpiredDraftsAsync_SkipsDraftWithExecutionRun_Defensively()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var taskRepo = new InMemoryTaskRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 23, Name = "ExecRunWS" });
        var draftWithExecution = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Draft With Execution",
            Status = TaskOverallStatus.Draft,
            HasExecutionRun = true,
            CreatedAt = now.UtcDateTime.AddHours(-30),
            UpdatedAt = now.UtcDateTime.AddHours(-30)
        });

        var service = new IdeationDraftPruningService(
            taskRepo,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            Mock.Of<IOperationsControlService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            timeProvider,
            loggerMock.Object);

        var prunedCount = await service.PruneExpiredDraftsAsync();

        Assert.Equal(0, prunedCount);
        Assert.NotNull(await taskRepo.GetByIdAsync(draftWithExecution.Id));
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_WhenSecondIterationFails_StillMarksFirstPrunedWorkspaceDirty()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var draft1 = new ForgeTask
        {
            Id = 101,
            WorkspaceId = 31,
            Title = "Draft 1",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-30),
            UpdatedAt = now.UtcDateTime.AddHours(-30)
        };
        var draft2 = new ForgeTask
        {
            Id = 102,
            WorkspaceId = 32,
            Title = "Draft 2",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-30),
            UpdatedAt = now.UtcDateTime.AddHours(-30)
        };

        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Draft, It.IsAny<CancellationToken>()))
            .ReturnsAsync([draft1, draft2]);
        taskRepoMock.Setup(r => r.GetWorkspaceDependenciesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, IReadOnlyList<int>>());
        taskRepoMock.Setup(r => r.DeleteAsync(draft1.Id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        taskRepoMock.Setup(r => r.DeleteAsync(draft2.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated DB failure on second draft"));

        var service = new IdeationDraftPruningService(
            taskRepoMock.Object,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            Mock.Of<IOperationsControlService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            timeProvider,
            loggerMock.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PruneExpiredDraftsAsync());

        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(draft1.WorkspaceId), Times.Once);
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(draft2.WorkspaceId), Times.Never);
    }

    [Fact]
    public void RegisterRecurringJob_RegistersDailyJobOnDefaultQueue()
    {
        var jobManagerMock = new Mock<IRecurringJobManager>();

        IdeationDraftPruningService.RegisterRecurringJob(jobManagerMock.Object);

        jobManagerMock.Verify(
            m => m.AddOrUpdate(
                IdeationLifecycleConstants.DraftPruningRecurringJobId,
                It.Is<Hangfire.Common.Job>(j => j.Type == typeof(IIdeationDraftPruningService) && j.Method.Name == nameof(IIdeationDraftPruningService.PruneExpiredDraftsAsync)),
                IdeationLifecycleConstants.DraftPruningCronSchedule,
                It.Is<RecurringJobOptions>(o => o.TimeZone == TimeZoneInfo.Utc)),
            Times.Once);
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_WhenInstanceIsStandby_IsNoOpWithoutMutatingDbOrDisk()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var taskRepo = new InMemoryTaskRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var operationsControlMock = new Mock<IOperationsControlService>();
        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.SetupGet(o => o.IsStandby).Returns(true);
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 41, Name = "StandbyWS", RepositoryPath = Path.GetTempPath() });
        var expiredDraft = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Expired Draft On Standby",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-48),
            UpdatedAt = now.UtcDateTime.AddHours(-48)
        });

        var service = new IdeationDraftPruningService(
            taskRepo,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            operationsControlMock.Object,
            ownershipMock.Object,
            timeProvider,
            loggerMock.Object);

        var pruned = await service.PruneExpiredDraftsAsync();

        Assert.Equal(0, pruned);
        Assert.NotNull(await taskRepo.GetByIdAsync(expiredDraft.Id));
        markdownSyncMock.Verify(m => m.ArchiveOrCleanupTaskFileAsync(It.IsAny<ForgeTask>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_WhenOperationsArePaused_IsNoOpWithoutMutatingDbOrDisk()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var taskRepo = new InMemoryTaskRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
        var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
        var operationsControlMock = new Mock<IOperationsControlService>();
        operationsControlMock.SetupGet(o => o.IsPaused).Returns(true);
        var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 42, Name = "PausedWS", RepositoryPath = Path.GetTempPath() });
        var expiredDraft = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Expired Draft While Paused",
            Status = TaskOverallStatus.Draft,
            CreatedAt = now.UtcDateTime.AddHours(-48),
            UpdatedAt = now.UtcDateTime.AddHours(-48)
        });

        var service = new IdeationDraftPruningService(
            taskRepo,
            depStore,
            workspaceRepo,
            markdownSyncMock.Object,
            coordinatorMock.Object,
            operationsControlMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            timeProvider,
            loggerMock.Object);

        var pruned = await service.PruneExpiredDraftsAsync();

        Assert.Equal(0, pruned);
        Assert.NotNull(await taskRepo.GetByIdAsync(expiredDraft.Id));
        markdownSyncMock.Verify(m => m.ArchiveOrCleanupTaskFileAsync(It.IsAny<ForgeTask>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        coordinatorMock.Verify(c => c.MarkWorkspaceContextDirty(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task PruneExpiredDraftsAsync_WhenTransitioningToStandbyMidLoop_HaltsRemainingDeletes()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-prune-midloop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
            var timeProvider = new FakeTimeProvider(now);
            var taskRepo = new InMemoryTaskRepository();
            var depStore = new InMemoryTaskDependencyStore();
            var workspaceRepo = new InMemoryWorkspaceRepository();
            var markdownSyncMock = new Mock<ITaskMarkdownSyncService>();
            var coordinatorMock = new Mock<IIdeationConversationCoordinator>();
            var operationsControlMock = new Mock<IOperationsControlService>();
            bool isStandby = false;
            var ownershipMock = new Mock<IInstanceOwnershipStore>();
            ownershipMock.SetupGet(o => o.IsStandby).Returns(() => isStandby);
            var loggerMock = new Mock<ILogger<IdeationDraftPruningService>>();

            var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 43, Name = "MidLoopWS", RepositoryPath = tempRepo });
            var draft1 = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Expired Draft 1",
                Status = TaskOverallStatus.Draft,
                CreatedAt = now.UtcDateTime.AddHours(-48),
                UpdatedAt = now.UtcDateTime.AddHours(-48)
            });
            var draft2 = await taskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Expired Draft 2",
                Status = TaskOverallStatus.Draft,
                CreatedAt = now.UtcDateTime.AddHours(-48),
                UpdatedAt = now.UtcDateTime.AddHours(-48)
            });

            markdownSyncMock
                .Setup(m => m.ArchiveOrCleanupTaskFileAsync(It.IsAny<ForgeTask>(), tempRepo, false, It.IsAny<CancellationToken>()))
                .Callback(() => isStandby = true)
                .Returns(Task.CompletedTask);

            var service = new IdeationDraftPruningService(
                taskRepo,
                depStore,
                workspaceRepo,
                markdownSyncMock.Object,
                coordinatorMock.Object,
                operationsControlMock.Object,
                ownershipMock.Object,
                timeProvider,
                loggerMock.Object);

            var pruned = await service.PruneExpiredDraftsAsync();

            Assert.Equal(1, pruned);
            Assert.Null(await taskRepo.GetByIdAsync(draft1.Id));
            Assert.NotNull(await taskRepo.GetByIdAsync(draft2.Id));
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }
}
