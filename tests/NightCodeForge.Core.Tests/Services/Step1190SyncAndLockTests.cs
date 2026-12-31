using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Tests.Services;

[Collection("GitLockPurgeHelper")]
public sealed class Step1190SyncAndLockTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1190-core-{Guid.NewGuid():N}");

    public Step1190SyncAndLockTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void WslHomePathHelper_MapsRootToSlashRootAndExpandsPosixTilde()
    {
        Assert.Equal("/root", WslHomePathHelper.GetLinuxHomeDirectory("root"));
        Assert.Equal("/root", WslHomePathHelper.GetLinuxHomeDirectory("ROOT"));
        Assert.Equal("/home/dev", WslHomePathHelper.GetLinuxHomeDirectory("dev"));
        Assert.Equal("/home/", WslHomePathHelper.GetLinuxHomeDirectory(null));
        Assert.Equal("/home/", WslHomePathHelper.GetLinuxHomeDirectory("   "));

        Assert.Equal("root", WslHomePathHelper.GetWslUncHomeRelativePath("root"));
        Assert.Equal("home/dev", WslHomePathHelper.GetWslUncHomeRelativePath("dev"));
        Assert.Equal("home/", WslHomePathHelper.GetWslUncHomeRelativePath("   "));

        Assert.Equal("/root/.nightcodeforge/wks/1", WslHomePathHelper.ExpandPosixTilde(@"~\.nightcodeforge\wks\1", "root"));
        Assert.Equal("/home/alice/.cargo", WslHomePathHelper.ExpandPosixTilde("~/.cargo", "alice"));
        Assert.Equal("/root", WslHomePathHelper.ExpandPosixTilde("~", "root"));
    }

    [Fact]
    public async Task GitLockPurgeHelper_TranslatesWorktreeRepoPathAndPosixGitdirPointerWithDistro()
    {
        var previousOverride = GitLockPurgeHelper.IsWindowsOverride;
        var previousWslOverride = GitLockPurgeHelper.IsWslGitProcessActiveOverride;
        GitLockPurgeHelper.IsWindowsOverride = true;
        GitLockPurgeHelper.IsWslGitProcessActiveOverride = (_, _, _) => false;
        try
        {
            var worktreeHostDir = Path.Combine(_tempDir, "host-task-42");
            var adminHostDir = Path.Combine(_tempDir, "host-clone-git", "worktrees", "task-42");
            Directory.CreateDirectory(worktreeHostDir);
            Directory.CreateDirectory(adminHostDir);

            await File.WriteAllTextAsync(Path.Combine(worktreeHostDir, ".git"), "gitdir: /home/dev/.nightcodeforge/wks/5/clone/.git/worktrees/task-42\n");
            var indexLock = Path.Combine(adminHostDir, "index.lock");
            await File.WriteAllTextAsync(indexLock, "stale lock");
            File.SetLastWriteTimeUtc(indexLock, DateTime.UtcNow.AddMinutes(-10));

            var pathResolverMock = new Mock<IWorkspacePathResolver>();
            pathResolverMock.Setup(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/5/task-42", "Debian"))
                .Returns(worktreeHostDir);
            pathResolverMock.Setup(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/5/clone/.git/worktrees/task-42", "Debian"))
                .Returns(adminHostDir);

            GitLockPurgeHelper.PurgeDanglingLocks(
                "/home/dev/.nightcodeforge/wks/5/task-42",
                5,
                pathResolverMock.Object,
                NullLogger.Instance,
                wslDistribution: "Debian");

            Assert.False(File.Exists(indexLock));
            pathResolverMock.Verify(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/5/task-42", "Debian"), Times.Once);
            pathResolverMock.Verify(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/5/clone/.git/worktrees/task-42", "Debian"), Times.Once);

            // Extract distro from WSL UNC path when explicit wslDistribution is null
            Assert.Equal("Debian", GitLockPurgeHelper.TryExtractWslUncDistribution(@"\\wsl.localhost\Debian\home\dev\repo"));
            Assert.Equal("Ubuntu-24.04", GitLockPurgeHelper.TryExtractWslUncDistribution(@"\\wsl$\Ubuntu-24.04\home\dev\repo"));
            Assert.Null(GitLockPurgeHelper.TryExtractWslUncDistribution(@"C:\repos\my-app"));

            // Non-Windows tilde gitdir pointer translates via ToHostPath
            GitLockPurgeHelper.IsWindowsOverride = false;
            var nonWinWorktree = Path.Combine(_tempDir, "nonwin-wt");
            var nonWinAdmin = Path.Combine(_tempDir, "nonwin-admin");
            Directory.CreateDirectory(nonWinWorktree);
            Directory.CreateDirectory(nonWinAdmin);
            await File.WriteAllTextAsync(Path.Combine(nonWinWorktree, ".git"), "gitdir: ~/.nightcodeforge/wks/5/clone/.git/worktrees/task-99\n");
            var nonWinLock = Path.Combine(nonWinAdmin, "index.lock");
            await File.WriteAllTextAsync(nonWinLock, "stale lock");

            pathResolverMock.Setup(p => p.ToHostPath("~/.nightcodeforge/wks/5/clone/.git/worktrees/task-99"))
                .Returns(nonWinAdmin);

            var purgedNonWin = GitLockPurgeHelper.PurgeDanglingLocks(
                nonWinWorktree,
                5,
                pathResolverMock.Object,
                NullLogger.Instance);
            Assert.Equal(1, purgedNonWin);
            Assert.False(File.Exists(nonWinLock));
        }
        finally
        {
            GitLockPurgeHelper.IsWindowsOverride = previousOverride;
            GitLockPurgeHelper.IsWslGitProcessActiveOverride = previousWslOverride;
        }
    }

    [Fact]
    public void AttachmentAndSanitizer_HandleRootHomeAndPropagateWslDistribution()
    {
        var resolverMock = new Mock<IWorkspacePathResolver>();
        resolverMock.Setup(r => r.GetWslUserName("CustomDistro")).Returns("root");
        resolverMock.Setup(r => r.GetAttachmentsPath(33, "CustomDistro")).Returns("~/.nightcodeforge/wks/33/attachments");
        resolverMock.Setup(r => r.ToHostPath("/root/.nightcodeforge/wks/33/attachments", "CustomDistro"))
            .Returns(Path.Combine(_tempDir, "attachments"));

        var hostDir = AttachmentHostPathResolver.ResolveHostAttachmentsDirectory(33, resolverMock.Object, "CustomDistro");
        Assert.Equal(Path.Combine(_tempDir, "attachments"), hostDir);

        var expandedRoot = AttachmentHostPathResolver.ExpandLeadingTilde("~/.nightcodeforge/file.png", resolverMock.Object, "CustomDistro");
        Assert.Equal("/root/.nightcodeforge/file.png", expandedRoot);

        var intake = new AttachmentIntakeService(
            new InMemoryTaskAttachmentRepository(new InMemoryTaskRepository()),
            new InMemoryWorkspaceRepository(),
            resolverMock.Object,
            Mock.Of<IProcessRunner>(),
            Mock.Of<Pmad.Markitdown.IMarkitdown>(),
            NullLogger<AttachmentIntakeService>.Instance);
        Assert.NotNull(intake);

        var emptyRepo = Path.Combine(_tempDir, "empty-canonical");
        Directory.CreateDirectory(emptyRepo);
        var unlocked = GitWorktreeMetadataSanitizer.UnlockWorktreesForTask(emptyRepo, 1, resolverMock.Object, NullLogger.Instance, "CustomDistro");
        Assert.Equal(0, unlocked);
    }

    [Fact]
    public void TaskMarkdownSyncService_HandlesWatcherErrorRecovery_AndAtomicRenameSafely()
    {
        var taskRepo = new InMemoryTaskRepository();
        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        var depStore = new InMemoryTaskDependencyStore();
        services.AddSingleton<ITaskDependencyStore>(depStore);
        services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(depStore));
        var sp = services.BuildServiceProvider();

        var resolverMock = new Mock<IWorkspacePathResolver>();
        resolverMock.Setup(r => r.ToHostPath(It.IsAny<string>(), "Ubuntu-24.04")).Returns<string, string?>((p, _) => p);
        resolverMock.Setup(r => r.GetAgentWorkspaceRootPath(91, "Ubuntu-24.04")).Returns(Path.Combine(_tempDir, "wks-91"));

        var syncService = new TaskMarkdownSyncService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            resolverMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            NullLogger<TaskMarkdownSyncService>.Instance);

        var wksDir = Path.Combine(_tempDir, "wks-91");
        var tasksDir = Path.Combine(wksDir, "docs", "tasks");
        Directory.CreateDirectory(tasksDir);

        // Start watching, then simulate watcher error -> should replace broken watcher with a fresh one
        syncService.StartWatching(91, wksDir);
        Assert.True(syncService.TryGetWatcher(91, out var initialWatcher));
        Assert.NotNull(initialWatcher);

        syncService.HandleWatcherError(91, wksDir, tasksDir, initialWatcher!, new ErrorEventArgs(new InternalBufferOverflowException("overflow")).GetException());
        Assert.True(syncService.TryGetWatcher(91, out var recoveredWatcher));
        Assert.NotNull(recoveredWatcher);
        Assert.NotSame(initialWatcher, recoveredWatcher);

        // If StopWatching already removed the watcher, HandleWatcherError for a stale watcher must NOT resurrect it
        syncService.StopWatching(91);
        Assert.False(syncService.TryGetWatcher(91, out _));
        syncService.HandleWatcherError(91, wksDir, tasksDir, recoveredWatcher!, new ErrorEventArgs(new InternalBufferOverflowException("overflow")).GetException());
        Assert.False(syncService.TryGetWatcher(91, out _));

        // Watching a workspace directory with Renamed atomic save + rapid writes interleaved with Dispose creates no unhandled exceptions
        syncService.StartWatching(91, wksDir);
        var tmpFile = Path.Combine(tasksDir, "00001-atomic.tmp");
        var mdFile = Path.Combine(tasksDir, "00001-atomic.md");
        File.WriteAllText(tmpFile, "---\nid: 1\ntitle: Atomic\n---\n");
        File.Move(tmpFile, mdFile, overwrite: true);
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(mdFile, $"---\nid: 1\ntitle: Atomic {i}\n---\n");
        }

        syncService.Dispose();
        Assert.False(syncService.TryGetWatcher(91, out _));

        // Calling StartWatching or HandleWatcherError after Dispose must be a safe no-op
        syncService.StartWatching(91, wksDir);
        Assert.False(syncService.TryGetWatcher(91, out _));
    }

    [Fact]
    public async Task ConflictResolutionVerifier_PropagatesWorkspaceWslDistribution()
    {
        var cleanDir = Path.Combine(_tempDir, "conflict-clean");
        Directory.CreateDirectory(cleanDir);
        await File.WriteAllTextAsync(Path.Combine(cleanDir, "file.cs"), "public class Ok {}");

        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), "Debian", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "", "", TimeSpan.Zero));

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/14/clone", "Debian"))
            .Returns(cleanDir);

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "ok", "", TimeSpan.Zero));
        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var workspace = new Workspace
        {
            Id = 14,
            Name = "Debian Wks",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Debian",
            Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/14/clone",
            RepositoryPath = cleanDir
        };

        var gitWorkspaceMgrMock = new Mock<IGitWorkspaceManager>();
        gitWorkspaceMgrMock.Setup(m => m.GetWorktreePath(workspace, 9)).Returns("/home/dev/.nightcodeforge/wks/14/clone");

        var verifier = new ConflictResolutionVerifier(
            gitRunnerMock.Object,
            gitWorkspaceMgrMock.Object,
            envProviderMock.Object,
            pathResolverMock.Object,
            NullLogger<ConflictResolutionVerifier>.Instance);

        var result = await verifier.VerifyResolutionAsync(
            workspace,
            taskId: 9,
            baseBranch: "main",
            conflictedFiles: ["file.cs"]);
        Assert.True(result.IsSuccess);
        pathResolverMock.Verify(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/14/clone", "Debian"), Times.Once);
        gitRunnerMock.Verify(
            g => g.ExecuteAsync("/home/dev/.nightcodeforge/wks/14/clone", It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), "Debian", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }
}
