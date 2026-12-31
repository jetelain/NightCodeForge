using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Tests.Fixtures;

namespace NightCodeForge.Core.Tests;

public sealed class TaskMarkdownSyncConcurrencyTests : IDisposable
{
    private readonly string _tempRoot;

    public TaskMarkdownSyncConcurrencyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-md-sync-conc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "docs", "tasks"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    private (TaskMarkdownSyncService Service, InMemoryTaskRepository Repo, Mock<ITaskDependencyStore> DepStore) CreateService(
        ITaskRepository? customRepo = null)
    {
        var repo = customRepo as InMemoryTaskRepository ?? new InMemoryTaskRepository();
        var depStore = new Mock<ITaskDependencyStore>();
        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(customRepo ?? repo);
        services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(depStore.Object));
        services.AddSingleton<ITaskDependencyStore>(depStore.Object);
        services.AddSingleton<ITaskAttachmentRepository>(new InMemoryTaskAttachmentRepository(repo));
        var sp = services.BuildServiceProvider();

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(s => s);

        var ownership = new Mock<IInstanceOwnershipStore>();
        ownership.Setup(o => o.IsStandby).Returns(false);

        var service = new TaskMarkdownSyncService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            pathResolver.Object,
            ownership.Object,
            NullLogger<TaskMarkdownSyncService>.Instance);

        return (service, repo, depStore);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskWithReportAsync_DistinguishesCreatedUpdatedAndUnchanged()
    {
        var (service, repo, _) = CreateService();
        var ws = new Workspace { Id = 1, Name = "SyncWS", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" };

        var existingUnchanged = await repo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Existing Unchanged",
            Description = "Same description",
            Status = TaskOverallStatus.Suggested,
            BaseBranch = "main",
            Priority = TaskPriority.Normal
        });
        var existingUpdated = await repo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Existing Updated",
            Description = "Original description",
            Status = TaskOverallStatus.Suggested,
            BaseBranch = "main",
            Priority = TaskPriority.Normal
        });

        await service.SyncTaskToDiskAsync(existingUnchanged, _tempRoot);
        var updatedPath = await service.SyncTaskToDiskAsync(existingUpdated, _tempRoot);

        // Modify one existing task on disk and add one brand new task file
        var updatedContent = (await File.ReadAllTextAsync(updatedPath)).Replace("Original description", "Edited description", StringComparison.Ordinal);
        await File.WriteAllTextAsync(updatedPath, updatedContent);

        var newFilePath = Path.Combine(_tempRoot, "docs", "tasks", "brand-new-task.md");
        await File.WriteAllTextAsync(newFilePath, """
            ---
            title: Brand New Task
            priority: 2
            merge_mode: manual
            ---

            # Brand New Task

            ## Requirements & Description
            Implement new endpoint.
            """);

        var report = await service.SyncAllTasksFromDiskWithReportAsync(
            ws,
            _tempRoot,
            _tempRoot,
            baselineSnapshot: null,
            changeActor: ControlPlaneActorValues.CliAgent,
            changeReason: "CLI sync");

        Assert.Single(report.Created);
        Assert.Equal("Brand New Task", report.Created[0].Task.Title);
        Assert.True(File.Exists(report.Created[0].MarkdownPath));

        Assert.Single(report.Updated);
        Assert.Equal(existingUpdated.Id, report.Updated[0].Task.Id);
        Assert.Contains("Edited description", report.Updated[0].Task.Description, StringComparison.Ordinal);

        Assert.Equal(1, report.UnchangedCount);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskWithReportAsync_SerializesAgainstWatcher_AndCancelsPendingDebounce()
    {
        var firstReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstReadToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrentCount = 0;
        var maxConcurrency = 0;

        var innerRepo = new InMemoryTaskRepository();
        var existingTask = await innerRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Race Guard Task",
            Description = "Initial body.",
            Status = TaskOverallStatus.Suggested,
            BaseBranch = "main",
            Priority = TaskPriority.Normal
        });

        var gatedRepo = new Mock<ITaskRepository>();
        gatedRepo.Setup(r => r.GetByIdAsync(existingTask.Id, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var current = Interlocked.Increment(ref concurrentCount);
                maxConcurrency = Math.Max(maxConcurrency, current);
                firstReadEntered.TrySetResult();
                await allowFirstReadToFinish.Task;
                Interlocked.Decrement(ref concurrentCount);
                return await innerRepo.GetByIdAsync(existingTask.Id);
            });
        gatedRepo.Setup(r => r.GetByWorkspaceIdAsync(1, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var current = Interlocked.Increment(ref concurrentCount);
                maxConcurrency = Math.Max(maxConcurrency, current);
                await Task.Yield();
                Interlocked.Decrement(ref concurrentCount);
                return await innerRepo.GetByWorkspaceIdAsync(1);
            });
        gatedRepo.Setup(r => r.GetWorkspaceDependenciesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, IReadOnlyList<int>>());
        gatedRepo.Setup(r => r.GetDependenciesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<int>());
        gatedRepo.Setup(r => r.UpdateWithHistoryAsync(
                It.IsAny<ForgeTask>(), It.IsAny<IEnumerable<int>?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((ForgeTask t, IEnumerable<int>? deps, string actor, string? reason, CancellationToken ct) =>
                innerRepo.UpdateWithHistoryAsync(t, deps, actor, reason, ct));

        var (service, _, _) = CreateService(gatedRepo.Object);
        var ws = new Workspace { Id = 1, Name = "RaceWS", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" };

        var taskFile = Path.Combine(_tempRoot, "docs", "tasks", "race-task.md");
        await File.WriteAllTextAsync(taskFile, $"""
            ---
            id: {existingTask.Id}
            title: Race Guard Task
            status: Suggested
            priority: 3
            ---

            # Race Guard Task

            Updated body from watcher.
            """);

        // Trigger watcher debounce and verify CancelPendingDebounceForWorkspace clears it before sync runs
        service.StartWatching(1, _tempRoot);
        var watcherTask = service.ProcessFileChangedAsync(taskFile, 1);

        await firstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var syncTask = service.SyncAllTasksFromDiskWithReportAsync(
            ws,
            _tempRoot,
            _tempRoot,
            baselineSnapshot: null,
            changeActor: AuditActors.Cli,
            changeReason: "concurrent sync");

        // Give syncTask a moment to hit the semaphore while watcherTask holds it
        await Task.Delay(50);
        Assert.False(syncTask.IsCompleted);

        allowFirstReadToFinish.SetResult();
        await Task.WhenAll(watcherTask, syncTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, maxConcurrency);
        Assert.Equal(0, service.GetPendingDebounceCount(1));

        var allTasks = await innerRepo.GetByWorkspaceIdAsync(1);
        Assert.Single(allTasks);
        service.StopAllWatching();
    }

    [Fact]
    public async Task SyncAllTasksFromDiskWithReportAsync_AbortsAtomically_OnInvalidYaml()
    {
        var (service, repo, _) = CreateService();
        var ws = new Workspace { Id = 1, Name = "InvalidWS", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" };

        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "docs", "tasks", "valid-task.md"), """
            ---
            title: Valid Task
            ---

            Valid body.
            """);

        var brokenFile = Path.Combine(_tempRoot, "docs", "tasks", "broken-task.md");
        await File.WriteAllTextAsync(brokenFile, """
            ---
            title: [unterminated yaml
            ---

            Broken body.
            """);

        var ex = await Assert.ThrowsAsync<TaskMarkdownSyncException>(() =>
            service.SyncAllTasksFromDiskWithReportAsync(
                ws,
                _tempRoot,
                _tempRoot,
                baselineSnapshot: null,
                changeActor: AuditActors.Cli,
                changeReason: "sync"));

        Assert.NotNull(ex.FilePath);
        Assert.Contains("broken-task.md", ex.FilePath, StringComparison.OrdinalIgnoreCase);

        // Atomic abort: no partial task ingestion occurred
        var tasks = await repo.GetByWorkspaceIdAsync(1);
        Assert.Empty(tasks);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskWithReportAsync_CancelsQueuedDebouncedWatcherEvent_SoItNeverFiresAfterwards()
    {
        var watcherCalls = 0;
        var innerRepo = new InMemoryTaskRepository();
        var countingRepo = new Mock<ITaskRepository>();
        countingRepo.Setup(r => r.GetByWorkspaceIdAsync(1, It.IsAny<CancellationToken>()))
            .Returns(() => innerRepo.GetByWorkspaceIdAsync(1));
        countingRepo.Setup(r => r.GetWorkspaceDependenciesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, IReadOnlyList<int>>());
        countingRepo.Setup(r => r.CreateWithBaselineAsync(
                It.IsAny<ForgeTask>(), It.IsAny<IEnumerable<int>?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((ForgeTask t, IEnumerable<int>? deps, string actor, string? reason, CancellationToken ct) =>
                innerRepo.CreateWithBaselineAsync(t, deps, actor, reason, ct));
        countingRepo.Setup(r => r.UpdateWithHistoryAsync(
                It.IsAny<ForgeTask>(), It.IsAny<IEnumerable<int>?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref watcherCalls))
            .Returns((ForgeTask t, IEnumerable<int>? deps, string actor, string? reason, CancellationToken ct) =>
                innerRepo.UpdateWithHistoryAsync(t, deps, actor, reason, ct));

        var (service, _, _) = CreateService(countingRepo.Object);
        var ws = new Workspace { Id = 1, Name = "DebounceWS", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" };

        service.StartWatching(1, _tempRoot);
        try
        {
            var taskFile = Path.Combine(_tempRoot, "docs", "tasks", "debounce-cancel.md");
            await File.WriteAllTextAsync(taskFile, """
                ---
                title: Debounce Cancel Task
                priority: 3
                ---

                # Debounce Cancel Task

                First version.
                """);

            // Give FileSystemWatcher a brief moment to enqueue the debounce timer (window is 300ms).
            await Task.Delay(50);

            var report = await service.SyncAllTasksFromDiskWithReportAsync(
                ws,
                _tempRoot,
                _tempRoot,
                baselineSnapshot: null,
                changeActor: AuditActors.Cli,
                changeReason: "sync cancels debounce");

            Assert.Single(report.Created);
            var callsImmediatelyAfterSync = Volatile.Read(ref watcherCalls);

            // Wait longer than the 300ms debounce window to confirm the cancelled watcher event never fires.
            await Task.Delay(450);

            Assert.Equal(callsImmediatelyAfterSync, Volatile.Read(ref watcherCalls));
            Assert.Single(await innerRepo.GetByWorkspaceIdAsync(1));
        }
        finally
        {
            service.StopAllWatching();
        }
    }
}
