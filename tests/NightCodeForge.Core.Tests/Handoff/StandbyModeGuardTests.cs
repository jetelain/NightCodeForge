using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Tests.Handoff;

public class StandbyModeGuardTests : IDisposable
{
    private sealed class FakeOwnershipStore : IInstanceOwnershipStore
    {
        private InstanceOwnershipRecord _current = InstanceOwnershipRecord.CreateActive();

        public string FilePath => string.Empty;
        public event Action<InstanceOwnershipRecord>? OwnershipChanged;

        public InstanceOwnershipRecord GetCurrent() => _current;

        public void Save(InstanceOwnershipRecord record)
        {
            _current = record;
            OwnershipChanged?.Invoke(record);
        }

        public InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName)
        {
            var next = new InstanceOwnershipRecord
            {
                State = InstanceOwnershipState.Transferring,
                BundleId = bundleId,
                TargetPeerLabel = targetPeerLabel,
                SourceMachineName = sourceMachineName
            };
            Save(next);
            return next;
        }

        public InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName)
        {
            var next = new InstanceOwnershipRecord
            {
                State = InstanceOwnershipState.Standby,
                HandedOffAtUtc = handedOffAtUtc,
                BundleId = bundleId,
                TargetPeerLabel = targetPeerLabel,
                SourceMachineName = sourceMachineName
            };
            Save(next);
            return next;
        }

        public InstanceOwnershipRecord ReclaimOwnership()
        {
            var next = InstanceOwnershipRecord.CreateActive();
            Save(next);
            return next;
        }
    }

    private readonly string _tempRoot;

    public StandbyModeGuardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf_standby_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task OperationsControlService_WhenStandby_EnforcesPausedStartup_AndRejectsResumeUntilReclaimed()
    {
        var ownershipStore = new FakeOwnershipStore();
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop-node", "desktop-node");

        var persistedPaused = false;
        var stateStoreMock = new Mock<IOperationsStateStore>();
        stateStoreMock.Setup(s => s.GetIsPausedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => persistedPaused);
        stateStoreMock.Setup(s => s.SetIsPausedAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<bool, CancellationToken>((val, _) => persistedPaused = val)
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        services.AddSingleton(new Mock<NightCodeForge.Core.Dependencies.IDependencyResolutionEngine>().Object);
        services.AddSingleton(new Mock<NightCodeForge.Core.Workflow.IWorkflowPipelineProvider>().Object);
        services.AddSingleton(new Mock<ITaskJobQueue>().Object);
        await using var sp = services.BuildServiceProvider();

        var ops = new OperationsControlService(
            stateStoreMock.Object,
            new Mock<ILlmGatewayService>().Object,
            new Mock<IWorkerStateService>().Object,
            new Mock<ITaskCancellationManager>().Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OperationsControlOptions()),
            ownershipStore,
            NullLogger<OperationsControlService>.Instance);

        await ops.InitializeAsync();

        Assert.True(ops.IsPaused);
        Assert.True(persistedPaused);

        var ex = await Assert.ThrowsAsync<InstanceStandbyException>(() => ops.ResumeOperationsAsync());
        Assert.Equal("laptop-node", ex.TargetPeerLabel);
        Assert.True(ops.IsPaused);

        ownershipStore.ReclaimOwnership();
        var resumed = await ops.ResumeOperationsAsync();
        Assert.True(resumed);
        Assert.False(ops.IsPaused);
    }

    [Fact]
    public async Task TaskMarkdownSyncService_StopsWatchersOnStandby_AndSuppressesNewWatchersAndFileEvents()
    {
        var ownershipStore = new FakeOwnershipStore();
        var repoDir = Path.Combine(_tempRoot, "repo");
        var tasksDir = Path.Combine(repoDir, "docs", "tasks");
        Directory.CreateDirectory(tasksDir);

        var taskRepo = new InMemoryTaskRepository();
        var created = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Original Title",
            Description = "Original Description",
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        var depStore = new InMemoryTaskDependencyStore();
        services.AddSingleton<ITaskDependencyStore>(depStore);
        services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(depStore));
        await using var sp = services.BuildServiceProvider();

        using var syncService = new TaskMarkdownSyncService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new Mock<IWorkspacePathResolver>().Object,
            ownershipStore,
            NullLogger<TaskMarkdownSyncService>.Instance);

        syncService.StartWatching(1, repoDir);

        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");

        var mdPath = Path.Combine(tasksDir, $"task-{created.Id}.md");
        await File.WriteAllTextAsync(mdPath, $"---\nid: {created.Id}\ntitle: Tampered In Standby\n---\n\nTampered");
        await Task.Delay(500);

        var reloadedTask = await taskRepo.GetByIdAsync(created.Id);
        Assert.Equal("Original Title", reloadedTask!.Title);

        var repo2Dir = Path.Combine(_tempRoot, "repo2");
        Directory.CreateDirectory(repo2Dir);
        syncService.StartWatching(2, repo2Dir);
        Assert.False(Directory.Exists(Path.Combine(repo2Dir, "docs", "tasks")));
    }

    [Fact]
    public async Task OperationsControlService_TransitionToStandbyAtRuntime_PersistsPausedToStateStore_AndDisposeUnsubscribes()
    {
        var ownershipStore = new FakeOwnershipStore();
        var persistedPaused = false;
        var persistedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setCalls = 0;
        var stateStoreMock = new Mock<IOperationsStateStore>();
        stateStoreMock.Setup(s => s.GetIsPausedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => persistedPaused);
        stateStoreMock.Setup(s => s.SetIsPausedAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<bool, CancellationToken>((val, _) =>
            {
                persistedPaused = val;
                setCalls++;
                persistedTcs.TrySetResult();
            })
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        using var sp = services.BuildServiceProvider();

        var ops = new OperationsControlService(
            stateStoreMock.Object,
            new Mock<ILlmGatewayService>().Object,
            new Mock<IWorkerStateService>().Object,
            new Mock<ITaskCancellationManager>().Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OperationsControlOptions()),
            ownershipStore,
            NullLogger<OperationsControlService>.Instance);

        await ops.InitializeAsync();

        var stateChangedEvents = new List<bool>();
        ops.OnOperationsStateChanged += paused => stateChangedEvents.Add(paused);

        Assert.False(ops.IsPaused);
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");

        Assert.True(ops.IsPaused);
        Assert.Equal([true], stateChangedEvents);

        await persistedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(persistedPaused);
        Assert.Equal(1, setCalls);

        // Dispose unsubscribes from OwnershipChanged
        ops.Dispose();
        ownershipStore.ReclaimOwnership();
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");
        Assert.Equal(1, setCalls);
    }

    [Fact]
    public async Task OperationsControlService_ResumeRacingWithStandbyTransition_ThrowsStandbyExceptionAndRestoresPausedState()
    {
        var ownershipStore = new FakeOwnershipStore();
        var persistedPaused = true;
        var resumeWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowResumeWriteToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateStoreMock = new Mock<IOperationsStateStore>();
        stateStoreMock.Setup(s => s.GetIsPausedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => persistedPaused);
        stateStoreMock.Setup(s => s.SetIsPausedAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns<bool, CancellationToken>(async (val, _) =>
            {
                if (!val)
                {
                    resumeWriteStarted.TrySetResult();
                    await allowResumeWriteToFinish.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                persistedPaused = val;
            });

        var jobQueueMock = new Mock<ITaskJobQueue>();
        var services = new ServiceCollection();
        services.AddSingleton(jobQueueMock.Object);
        using var sp = services.BuildServiceProvider();

        using var ops = new OperationsControlService(
            stateStoreMock.Object,
            new Mock<ILlmGatewayService>().Object,
            new Mock<IWorkerStateService>().Object,
            new Mock<ITaskCancellationManager>().Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OperationsControlOptions()),
            ownershipStore,
            NullLogger<OperationsControlService>.Instance);

        await ops.InitializeAsync();

        var resumeTask = ops.ResumeOperationsAsync();
        await resumeWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");
        allowResumeWriteToFinish.SetResult();

        await Assert.ThrowsAsync<InstanceStandbyException>(() => resumeTask);
        Assert.True(ops.IsPaused);
        Assert.True(persistedPaused);
        jobQueueMock.Verify(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>()), Times.Never);
    }
}
