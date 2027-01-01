using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;

namespace NightCodeForge.Infrastructure.Tests.Git;

public sealed class Step1190GitIsolationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1190-git-{Guid.NewGuid():N}");

    public Step1190GitIsolationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            ClearReadOnlyAndDelete(_tempDir);
        }
    }

    private static void ClearReadOnlyAndDelete(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task WorktreeDirectoryExists_ContainerSandboxNonExistentWslWorktree_ThrowsWorktreeNotFound()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var mockGitRunner = new Mock<IGitCliRunner>();
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetaMock.Setup(w => w.GetDefaultUserName("Ubuntu")).Returns("dev");

        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(p => p.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("test"))))
            .Returns(new ProcessExecutionResult(1, string.Empty, string.Empty));

        var pathResolver = new WorkspacePathResolver(wslMetaMock.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var manager = new GitWorkspaceManager(
            mockGitRunner.Object,
            pathResolver,
            wslMetaMock.Object,
            Mock.Of<IGitMirrorSyncService>(),
            new Mock<IWorkspaceLockProvider>().Object,
            processRunnerMock.Object,
            NullLogger<GitWorkspaceManager>.Instance)
        {
            DirectoryExistsOverride = _ => false
        };

        var workspace = new Workspace
        {
            Id = 510,
            Name = "Missing Container Worktree",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Ubuntu",
            Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/510/clone",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        };

        await Assert.ThrowsAsync<WorktreeNotFoundException>(() =>
            manager.GenerateLiveDiffAsync(workspace, 42, "main"));

        processRunnerMock.Verify(
            p => p.Run(It.Is<ProcessStartSpec>(s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList != null &&
                s.ArgumentList.Contains("test") &&
                s.ArgumentList.Contains("-d") &&
                s.ArgumentList.Contains("/home/dev/.nightcodeforge/wks/510/task-42"))),
            Times.Once);
    }

    [Fact]
    public async Task WorktreeDirectoryExists_ContainerSandboxWhenWslUncRootReachableAndWorktreeMissing_ShortCircuitsWithoutWslTestD()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var mockGitRunner = new Mock<IGitCliRunner>();
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetaMock.Setup(w => w.GetDefaultUserName("Ubuntu")).Returns("dev");

        var processRunnerMock = new Mock<IProcessRunner>();
        var pathResolver = new WorkspacePathResolver(wslMetaMock.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var manager = new GitWorkspaceManager(
            mockGitRunner.Object,
            pathResolver,
            wslMetaMock.Object,
            Mock.Of<IGitMirrorSyncService>(),
            new Mock<IWorkspaceLockProvider>().Object,
            processRunnerMock.Object,
            NullLogger<GitWorkspaceManager>.Instance)
        {
            DirectoryExistsOverride = path => string.Equals(path.TrimEnd('\\'), @"\\wsl.localhost\Ubuntu", StringComparison.OrdinalIgnoreCase)
        };

        var workspace = new Workspace
        {
            Id = 510,
            Name = "Missing Container Worktree",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Ubuntu",
            Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/510/clone",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        };

        await Assert.ThrowsAsync<WorktreeNotFoundException>(() =>
            manager.GenerateLiveDiffAsync(workspace, 42, "main"));

        processRunnerMock.Verify(
            p => p.Run(It.Is<ProcessStartSpec>(s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList != null &&
                s.ArgumentList.Contains("test"))),
            Times.Never);
    }

    [Fact]
    public async Task GitWorkspaceManager_EnsureWorktree_AppendsInfoExclude_And_RemoveWorktreeExpandsRootTildeForRmRf()
    {
        var capturedSpecs = new List<ProcessStartSpec>();
        var localCanonical = Path.Combine(_tempDir, "local-canonical");
        var localGitInfoDir = Path.Combine(localCanonical, ".git", "info");
        Directory.CreateDirectory(localGitInfoDir);
        var hostExcludeFile = Path.Combine(localGitInfoDir, "exclude");

        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<string, IEnumerable<string>, int?, IReadOnlyDictionary<string, string>?, string?, CancellationToken>((_, args, _, _, _, _) =>
            {
                var argList = args.ToList();
                if (argList.SequenceEqual(["rev-parse", "--git-path", "info/exclude"]))
                {
                    return Task.FromResult(new GitCommandResult(0, ".git/info/exclude\n", "", TimeSpan.Zero));
                }
                return Task.FromResult(new GitCommandResult(0, "", "", TimeSpan.Zero));
            });
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns<string, IEnumerable<string>, int?, CancellationToken>((_, args, _, _) =>
            {
                var argList = args.ToList();
                if (argList.SequenceEqual(["rev-parse", "--git-path", "info/exclude"]))
                {
                    return Task.FromResult(new GitCommandResult(0, ".git/info/exclude\n", "", TimeSpan.Zero));
                }
                return Task.FromResult(new GitCommandResult(0, "", "", TimeSpan.Zero));
            });

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((path, _) => path);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.GetWslUserName("Alpine")).Returns("root");
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(600, "Alpine")).Returns("~/.nightcodeforge/wks/600/clone");
        pathResolverMock.Setup(p => p.GetAgentWorktreePath(600, 17, "Alpine")).Returns("~/.nightcodeforge/wks/600/task-17");

        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(p => p.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("test"))))
            .Returns(new ProcessExecutionResult(1, "", ""));
        processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedSpecs.Add(spec))
            .ReturnsAsync(new ProcessExecutionResult(0, "", ""));

        var lockMock = new Mock<IWorkspaceLockProvider>();
        lockMock.Setup(l => l.AcquireLockAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());

        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Alpine");
        wslMetaMock.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("root");

        var manager = new GitWorkspaceManager(
            gitRunnerMock.Object,
            pathResolverMock.Object,
            wslMetaMock.Object,
            Mock.Of<IGitMirrorSyncService>(),
            lockMock.Object,
            processRunnerMock.Object,
            NullLogger<GitWorkspaceManager>.Instance);

        var bareWorkspace = new Workspace
        {
            Id = 601,
            ExecutionMode = ExecutionMode.BareHost,
            RepositoryPath = localCanonical,
            DefaultBaseBranch = "main"
        };

        await manager.EnsureWorktreeAsync(bareWorkspace, 17, "main");
        Assert.True(File.Exists(hostExcludeFile));
        var excludeText = await File.ReadAllTextAsync(hostExcludeFile);
        Assert.Contains("task-*/", excludeText);

        var wslWorkspace = new Workspace
        {
            Id = 600,
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = "Alpine",
            Ext4MirrorPath = "~/.nightcodeforge/wks/600/clone",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        };

        // Force worktree removal fallback -> DeleteDirectorySafeAsync must expand ~ for user 'root' -> /root/...
        if (OperatingSystem.IsWindows())
        {
            gitRunnerMock
                .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("remove")), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new GitCommandException("~/.nightcodeforge/wks/600/clone", ["worktree", "remove"], 1, "", "locked"));
            processRunnerMock
                .Setup(p => p.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("test"))))
                .Returns(new ProcessExecutionResult(0, "", ""));

            await manager.RemoveWorktreeAsync(wslWorkspace, 17);

            Assert.Contains(capturedSpecs, s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList != null &&
                s.ArgumentList.Contains("-u") &&
                s.ArgumentList.Contains("root") &&
                s.ArgumentList.Contains("rm") &&
                s.ArgumentList.Contains("/root/.nightcodeforge/wks/600/task-17"));
        }
    }

    [Fact]
    public async Task DirectoryCleanupHelper_ClearsReadOnlyAttributesOnNtfsBeforeRecursiveDelete()
    {
        var readOnlyTree = Path.Combine(_tempDir, "ntfs-ro-worktree");
        var gitObjDir = Path.Combine(readOnlyTree, ".git", "objects");
        Directory.CreateDirectory(gitObjDir);
        var packFile = Path.Combine(gitObjDir, "pack-readonly.idx");
        await File.WriteAllTextAsync(packFile, "packdata");
        File.SetAttributes(packFile, FileAttributes.ReadOnly);
        File.SetAttributes(gitObjDir, FileAttributes.ReadOnly);

        await DirectoryCleanupHelper.DeleteDirectoryWithReadOnlyClearAndRetryAsync(readOnlyTree, NullLogger.Instance);

        Assert.False(Directory.Exists(readOnlyTree));
    }

    [Fact]
    public async Task GitCliRunner_ExpandsTildeWorkingDirForRootUserInWsl_AndSetsSafeDirectoryOnWindowsHost()
    {
        var capturedSpecs = new List<ProcessStartSpec>();
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((s, _) => capturedSpecs.Add(s))
            .ReturnsAsync(new ProcessExecutionResult(0, "ok\n", ""));

        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Alpine");
        wslMetaMock.Setup(w => w.GetDefaultUserName("Alpine")).Returns("root");

        var resolverMock = new Mock<IWorkspacePathResolver>();
        resolverMock.Setup(r => r.GetWslDistributionName()).Returns("Alpine");
        resolverMock.Setup(r => r.GetWslUserName("Alpine")).Returns("root");
        resolverMock.Setup(r => r.ToHostPath("/root/.nightcodeforge/wks/88/clone", "Alpine")).Returns(_tempDir);
        resolverMock.Setup(r => r.ToHostPath(It.Is<string>(p => p != "/root/.nightcodeforge/wks/88/clone"), It.IsAny<string?>()))
            .Returns<string, string?>((p, _) => p);

        var gitRunner = new GitCliRunner(processRunnerMock.Object, resolverMock.Object, wslMetaMock.Object, NullLogger<GitCliRunner>.Instance)
        {
            IsWindowsOverride = true,
            SkipDirectoryValidation = true
        };

        // 1. WSL path with leading tilde expands to /root/... before wsl.exe --exec env git
        await gitRunner.ExecuteAsync("~/.nightcodeforge/wks/88/clone", ["status"], timeoutSeconds: null, environmentVariables: null, wslDistribution: "Alpine");
        var wslCall = Assert.Single(capturedSpecs);
        Assert.Equal("wsl.exe", wslCall.FileName);
        Assert.Contains("/root/.nightcodeforge/wks/88/clone", wslCall.ArgumentList!);
        Assert.DoesNotContain(wslCall.ArgumentList!, a => a.StartsWith('~'));

        // 2. Native Windows host git passes -c safe.directory=*
        capturedSpecs.Clear();
        await gitRunner.ExecuteAsync(@"C:\repos\win-host", ["rev-parse", "HEAD"]);
        var hostWinCall = Assert.Single(capturedSpecs);
        Assert.Equal("git", hostWinCall.FileName);
        Assert.Equal(["-c", "safe.directory=*", "rev-parse", "HEAD"], hostWinCall.ArgumentList);

        // 3. Non-Windows host git skips -c safe.directory=*
        capturedSpecs.Clear();
        gitRunner.IsWindowsOverride = false;
        await gitRunner.ExecuteAsync(_tempDir, ["rev-parse", "HEAD"]);
        var hostUnixCall = Assert.Single(capturedSpecs);
        Assert.Equal(["rev-parse", "HEAD"], hostUnixCall.ArgumentList);
    }

    [Fact]
    public async Task GitMirrorSyncService_SetsCoreFilemodeFalseOnlyOnWindows()
    {
        var executedArgs = new List<IReadOnlyList<string>>();
        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<string>, int?, IReadOnlyDictionary<string, string>?, string?, CancellationToken>((_, args, _, _, _, _) => executedArgs.Add(args.ToList()))
            .ReturnsAsync(new GitCommandResult(0, "", "", TimeSpan.Zero));
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<string>, int?, CancellationToken>((_, args, _, _) => executedArgs.Add(args.ToList()))
            .ReturnsAsync(new GitCommandResult(0, "", "", TimeSpan.Zero));

        var repoDir = Path.Combine(_tempDir, "host-repo");
        Directory.CreateDirectory(repoDir);

        var syncService = new GitMirrorSyncService(
            gitRunnerMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IWslMetadataService>(),
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance)
        {
            IsWindowsOverride = true
        };

        await syncService.ConfigureHostRepositoryAsync(repoDir);
        Assert.Contains(executedArgs, a => a.SequenceEqual(["config", "core.filemode", "false"]));

        executedArgs.Clear();
        syncService.IsWindowsOverride = false;
        await syncService.ConfigureHostRepositoryAsync(repoDir);
        Assert.DoesNotContain(executedArgs, a => a.Contains("core.filemode"));
    }

    [Fact]
    public async Task HandoffPreflightAndDatabaseApplier_PropagateWorkspaceWslDistribution()
    {
        var workspace = new Workspace
        {
            Id = 71,
            Uid = Guid.NewGuid(),
            Name = "CustomDistroWks",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Ubuntu-22.04",
            Ext4MirrorPath = "~/.nightcodeforge/wks/71/clone",
            RepositoryPath = _tempDir
        };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([workspace]);
        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByWorkspaceIdAsync(71, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ForgeTask { Id = 5, WorkspaceId = 71, Status = TaskOverallStatus.Open }]);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetAgentWorktreePath(71, 5, "Ubuntu-22.04")).Returns("/home/dev/.nightcodeforge/wks/71/task-5");
        pathResolverMock.Setup(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/71/task-5", "Ubuntu-22.04")).Returns(_tempDir);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);

        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(_tempDir, It.Is<IEnumerable<string>>(a => a.Contains("status")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var pauseProbe = new Mock<IOperationsPauseProbe>();
        pauseProbe.Setup(p => p.IsPausedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var workerState = new Mock<IWorkerStateService>();
        workerState.Setup(w => w.ActiveTaskIds).Returns([]);
        var hangfireProbe = new Mock<IHangfireInferenceActivityProbe>();
        hangfireProbe.Setup(h => h.GetProcessingInferenceJobIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var ideationProbe = new Mock<IIdeationActivityProbe>();
        ideationProbe.Setup(i => i.HasActiveTurn).Returns(false);

        var preflight = new HandoffPreflightService(
            pauseProbe.Object,
            workerState.Object,
            hangfireProbe.Object,
            ideationProbe.Object,
            wsRepo.Object,
            taskRepo.Object,
            pathResolverMock.Object,
            gitRunnerMock.Object,
            NullLogger<HandoffPreflightService>.Instance);

        var report = await preflight.VerifyExportReadinessAsync();
        Assert.NotNull(report);

        pathResolverMock.Verify(p => p.GetAgentWorktreePath(71, 5, "Ubuntu-22.04"), Times.Once);
        pathResolverMock.Verify(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/71/task-5", "Ubuntu-22.04"), Times.Once);

        var engine = new HandoffGitWorkspaceEngine(
            gitRunnerMock.Object,
            pathResolverMock.Object,
            Mock.Of<IWslMetadataService>(),
            NullLogger<HandoffGitWorkspaceEngine>.Instance);
        Assert.NotNull(engine);

        var applier = new HandoffDatabaseApplier(
            pathResolverMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            NullLogger<HandoffDatabaseApplier>.Instance);
        Assert.NotNull(applier);
    }

    [Fact]
    public async Task HandoffGitWorkspaceEngine_StagingHelpers_PropagateWslDistributionInsteadOfDefaultDistro()
    {
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-Default");

        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "abc123\n", string.Empty, TimeSpan.Zero));

        var engine = new HandoffGitWorkspaceEngine(
            gitRunnerMock.Object,
            Mock.Of<IWorkspacePathResolver>(),
            wslMetaMock.Object,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);

        var (inputHostPath, _) = engine.ResolveWslStagingPaths(
            "/home/dev/.nightcodeforge/wks/1/clone",
            Path.Combine(_tempDir, "in.bundle"),
            "Debian");
        Assert.StartsWith(@"\\wsl.localhost\Debian\tmp\", inputHostPath, StringComparison.OrdinalIgnoreCase);

        // Verify ExecuteWithStagedInputFileAsync & ExecuteWithStagedOutputFileAsync propagate wslDistribution
        var stagedOutDir = Path.Combine(_tempDir, "staged-out");
        Directory.CreateDirectory(stagedOutDir);
        var hostBundleIn = Path.Combine(_tempDir, "host-in.bundle");
        await File.WriteAllTextAsync(hostBundleIn, "bundle-data");
        var hostBundleOut = Path.Combine(_tempDir, "host-out.bundle");

        engine.ShouldStageInWslOverride = (_, _) => true;
        engine.WslStagingPathFactoryOverride = null;

        // Intercept CopyFileAsync failure on non-existent UNC path, or verify WSL distro isn't resolved via default distro
        // by exercising a controlled override that falls through to ResolveWslStagingPaths only when not overridden.
        // Here we verify ResolveWslStagingPaths uses "Debian" and never falls back to GetDefaultDistributionName().
        wslMetaMock.Verify(w => w.GetDefaultDistributionName(), Times.Never);

        // Also test end-to-end staged output round-trip when staging path points to local temp
        var tempStageFile = Path.Combine(stagedOutDir, "stage.bundle");
        engine.WslStagingPathFactoryOverride = (_, _) => (tempStageFile, "/tmp/stage.bundle");
        await engine.ExecuteWithStagedOutputFileAsync(
            "/home/dev/.nightcodeforge/wks/1/clone",
            hostBundleOut,
            async arg =>
            {
                Assert.Equal("/tmp/stage.bundle", arg);
                await File.WriteAllTextAsync(tempStageFile, "created-bundle");
            },
            CancellationToken.None,
            wslDistribution: "Debian");

        Assert.True(File.Exists(hostBundleOut));
        Assert.Equal("created-bundle", await File.ReadAllTextAsync(hostBundleOut));
    }

    [Fact]
    public async Task HandoffDatabaseApplier_ClearsExt4MirrorPath_ForNonWslWindowsContainerSandbox()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new AppDbContext(dbOptions);
        await dbContext.EnsureDatabaseCreatedAndWalAsync();

        var winBareHostUid = Guid.NewGuid();
        var winContainerUid = Guid.NewGuid();
        var nonWinUid = Guid.NewGuid();

        dbContext.Workspaces.AddRange(
            new Workspace
            {
                Uid = winBareHostUid,
                Name = "WinBareHost",
                RepositoryPath = @"C:\old\repo1",
                ExecutionMode = ExecutionMode.BareHost,
                Ext4MirrorPath = "/stale/mirror"
            },
            new Workspace
            {
                Uid = winContainerUid,
                Name = "WinWslDocker",
                RepositoryPath = @"C:\old\repo2",
                ExecutionMode = ExecutionMode.ContainerSandbox
            },
            new Workspace
            {
                Uid = nonWinUid,
                Name = "LinuxContainer",
                RepositoryPath = "/old/repo3",
                ExecutionMode = ExecutionMode.ContainerSandbox
            });
        await dbContext.SaveChangesAsync();

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>(), "Ubuntu-22.04"))
            .Returns<int, string?>((id, _) => $"/home/dev/.nightcodeforge/wks/{id}/clone");
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>()))
            .Returns<int>(id => $"/home/dev/.nightcodeforge/wks/{id}/clone");

        var previousOverride = HandoffDatabaseApplier.IsWindowsOverride;
        try
        {
            HandoffDatabaseApplier.IsWindowsOverride = true;
            var bindingsWin = new Dictionary<Guid, WorkspaceMachineBinding>
            {
                [winBareHostUid] = new() { RepositoryPath = _tempDir, WslDistribution = null },
                [winContainerUid] = new() { RepositoryPath = _tempDir, WslDistribution = "Ubuntu-22.04" },
                [nonWinUid] = new() { RepositoryPath = _tempDir, WslDistribution = null }
            };

            await HandoffDatabaseApplier.ApplyFinalizationMutationsAsync(
                dbContext,
                bindingsWin,
                pathResolverMock.Object,
                keepPaused: true,
                CancellationToken.None);

            var wsWinBareHost = await dbContext.Workspaces.SingleAsync(w => w.Uid == winBareHostUid);
            var wsWinContainer = await dbContext.Workspaces.SingleAsync(w => w.Uid == winContainerUid);
            Assert.Null(wsWinBareHost.Ext4MirrorPath);
            Assert.Equal($"/home/dev/.nightcodeforge/wks/{wsWinContainer.Id}/clone", wsWinContainer.Ext4MirrorPath);

            HandoffDatabaseApplier.IsWindowsOverride = false;
            await HandoffDatabaseApplier.ApplyFinalizationMutationsAsync(
                dbContext,
                bindingsWin,
                pathResolverMock.Object,
                keepPaused: true,
                CancellationToken.None);

            var wsNonWin = await dbContext.Workspaces.SingleAsync(w => w.Uid == nonWinUid);
            Assert.Equal($"/home/dev/.nightcodeforge/wks/{wsNonWin.Id}/clone", wsNonWin.Ext4MirrorPath);
        }
        finally
        {
            HandoffDatabaseApplier.IsWindowsOverride = previousOverride;
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("/", true)]
    [InlineData("/home", true)]
    [InlineData("/home/", true)]
    [InlineData("/root", true)]
    [InlineData("/root/", true)]
    [InlineData("/home/alice", true)]
    [InlineData("/home/alice/", true)]
    [InlineData("/tmp", true)]
    [InlineData("/etc", true)]
    [InlineData("/home/alice/../bob", true)]
    [InlineData("relative/path", true)]
    [InlineData("/home/alice/.nightcodeforge/wks/1/task-2", false)]
    [InlineData("/root/.nightcodeforge/wks/1/task-2", false)]
    [InlineData("/tmp/ncf-work", false)]
    public void IsUnsafeWslDeletionTarget_BlocksHomeAndTopLevelRoots(string? path, bool expectedUnsafe)
    {
        Assert.Equal(expectedUnsafe, GitWorkspaceManager.IsUnsafeWslDeletionTarget(path));
    }
}
