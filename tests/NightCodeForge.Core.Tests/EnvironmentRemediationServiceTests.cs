using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Core.Tests;

[Collection("GitLockPurgeHelper")]
public sealed class EnvironmentRemediationServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public EnvironmentRemediationServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-remed-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        GitLockPurgeHelper.IsWindowsOverride = null;
        GitLockPurgeHelper.IsGitLockHeldByActiveProcessOverride = null;
        GitLockPurgeHelper.IsWslGitProcessActiveOverride = null;
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp folder.
            }
        }
    }

    [Fact]
    public void GitLockPurgeHelper_SkipsActiveGitLock_AndReturnsExactRemovedPaths()
    {
        var repoDir = Path.Combine(_tempRoot, "repo");
        var gitDir = Path.Combine(repoDir, ".git");
        var refsDir = Path.Combine(gitDir, "refs", "heads");
        Directory.CreateDirectory(refsDir);

        var staleLock = Path.Combine(gitDir, "index.lock");
        var activeLock = Path.Combine(refsDir, "main.lock");
        File.WriteAllText(staleLock, string.Empty);
        File.WriteAllText(activeLock, string.Empty);

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(s => s);

        GitLockPurgeHelper.IsGitLockHeldByActiveProcessOverride = path =>
            string.Equals(path, activeLock, StringComparison.OrdinalIgnoreCase);

        var removed = GitLockPurgeHelper.PurgeDanglingLocksWithPaths(
            repoDir,
            workspaceId: 1,
            pathResolver.Object,
            NullLogger.Instance);

        Assert.Single(removed);
        Assert.Equal(staleLock, removed[0]);
        Assert.False(File.Exists(staleLock));
        Assert.True(File.Exists(activeLock));
    }

    [Fact]
    public void GitLockPurgeHelper_SkipsLockFileHeldOpenByAnotherHandle()
    {
        var repoDir = Path.Combine(_tempRoot, "repo-open-handle");
        var gitDir = Path.Combine(repoDir, ".git");
        Directory.CreateDirectory(gitDir);

        var openLock = Path.Combine(gitDir, "index.lock");
        File.WriteAllText(openLock, "locked");

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(s => s);

        using (var held = File.Open(openLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var removed = GitLockPurgeHelper.PurgeDanglingLocksWithPaths(
                repoDir,
                workspaceId: 1,
                pathResolver.Object,
                NullLogger.Instance);

            Assert.Empty(removed);
            Assert.True(File.Exists(openLock));
        }

        var removedAfterRelease = GitLockPurgeHelper.PurgeDanglingLocksWithPaths(
            repoDir,
            workspaceId: 1,
            pathResolver.Object,
            NullLogger.Instance);

        Assert.Single(removedAfterRelease);
        Assert.False(File.Exists(openLock));
    }

    [Fact]
    public async Task PurgeGitLocksAsync_CoversHostMirrorAndTaskWorktree_AndLogsExecutionEntry()
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var gitRecovery = new Mock<IWorkspaceGitRecoveryService>();
        var pathResolver = new Mock<IWorkspacePathResolver>();
        var shell = new Mock<IEnvironmentDiagnosticShellService>();
        var gateway = new Mock<ILlmGatewayService>();

        var workspace = new Workspace
        {
            Id = 7,
            Name = "Remediated WS",
            RepositoryPath = "/host/repo",
            Ext4MirrorPath = "/ext4/clone",
            WslDistribution = "Ubuntu"
        };
        var task = new ForgeTask { Id = 42, WorkspaceId = 7, Title = "Fix lock" };

        wsRepo.Setup(r => r.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        taskRepo.Setup(r => r.GetByIdAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(task);
        pathResolver.Setup(r => r.GetAgentWorktreePath(7, 42, "Ubuntu")).Returns("/ext4/worktrees/task-42");

        gitRecovery.Setup(g => g.PurgeStaleGitLocksWithPaths("/host/repo", 7, null))
            .Returns(["/host/repo/.git/index.lock"]);
        gitRecovery.Setup(g => g.PurgeStaleGitLocksWithPaths("/ext4/clone", 7, "Ubuntu"))
            .Returns(["/ext4/clone/.git/HEAD.lock"]);
        gitRecovery.Setup(g => g.PurgeStaleGitLocksWithPaths("/ext4/worktrees/task-42", 7, "Ubuntu"))
            .Returns(["/ext4/worktrees/task-42/.git/index.lock"]);

        var sut = new EnvironmentRemediationService(
            wsRepo.Object,
            taskRepo.Object,
            gitRecovery.Object,
            pathResolver.Object,
            shell.Object,
            gateway.Object,
            NullLogger<EnvironmentRemediationService>.Instance);

        var result = await sut.PurgeGitLocksAsync(workspaceId: 7, taskId: 42);

        Assert.Equal(7, result.WorkspaceId);
        Assert.Equal(42, result.TaskId);
        Assert.Equal(3, result.RemovedLockPaths.Count);
        Assert.Contains("/host/repo/.git/index.lock", result.RemovedLockPaths);
        Assert.Contains("/ext4/clone/.git/HEAD.lock", result.RemovedLockPaths);
        Assert.Contains("/ext4/worktrees/task-42/.git/index.lock", result.RemovedLockPaths);
        taskRepo.Verify(r => r.AddExecutionLogAsync(
            It.Is<ExecutionLog>(l => l.TaskId == 42 && l.Message.Contains("3 stale Git lock", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RecreateContainerAsync_UsesRestrictedReadOnlyTier_AndReturnsPostHealthSnapshot()
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var gitRecovery = new Mock<IWorkspaceGitRecoveryService>();
        var pathResolver = new Mock<IWorkspacePathResolver>();
        var shell = new Mock<IEnvironmentDiagnosticShellService>();
        var gateway = new Mock<ILlmGatewayService>();

        var workspace = new Workspace { Id = 3, Name = "WS3", RepositoryPath = "/repo" };
        var task = new ForgeTask { Id = 19, WorkspaceId = 3, Title = "T19" };

        wsRepo.Setup(r => r.GetByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        taskRepo.Setup(r => r.GetByIdAsync(19, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        EnvironmentDiagnosticTarget? capturedTarget = null;
        shell.Setup(s => s.RecreateEnvironmentContainerAsync(It.IsAny<EnvironmentDiagnosticTarget>(), It.IsAny<CancellationToken>()))
            .Callback<EnvironmentDiagnosticTarget, CancellationToken>((t, _) => capturedTarget = t)
            .Returns(Task.CompletedTask);
        shell.Setup(s => s.InspectEnvironmentAsync(It.IsAny<EnvironmentDiagnosticTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentInspectionSnapshot(
                SandboxScopeKind.TaskWorktree, 3, "WS3", ExecutionMode.ContainerSandbox, ExecutionTier.ContainerSandbox, 19,
                SandboxSecurityTier.RestrictedReadOnly, "/workspace", "ncf-task-19", "mcr.microsoft.com/dotnet/sdk:10.0",
                IsContainerRunning: true, DriftDescription: null, UserUidGid: "1000:1000", UseWsl: false,
                WslDistribution: null, SynthesizedPath: "/usr/bin", ConfiguredMounts: Array.Empty<EnvironmentMountInfo>()));

        var sut = new EnvironmentRemediationService(
            wsRepo.Object,
            taskRepo.Object,
            gitRecovery.Object,
            pathResolver.Object,
            shell.Object,
            gateway.Object,
            NullLogger<EnvironmentRemediationService>.Instance);

        var snapshot = await sut.RecreateContainerAsync(workspaceId: 3, taskId: 19, readOnly: true);

        Assert.NotNull(capturedTarget);
        Assert.Equal(SandboxSecurityTier.RestrictedReadOnly, capturedTarget!.SecurityTier);
        Assert.Equal(SandboxScopeKind.TaskWorktree, capturedTarget.ScopeKindOverride);
        Assert.True(snapshot.IsContainerRunning);
        Assert.Equal("ncf-task-19", snapshot.ContainerName);
    }

    [Fact]
    public async Task ReleaseStageSessionAffinityAsync_UsesCanonicalLlmSessionId()
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var gitRecovery = new Mock<IWorkspaceGitRecoveryService>();
        var pathResolver = new Mock<IWorkspacePathResolver>();
        var shell = new Mock<IEnvironmentDiagnosticShellService>();
        var gateway = new Mock<ILlmGatewayService>();

        var expectedSession = LlmSessionIds.ForStage(42, "implementation");
        gateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSession, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new EnvironmentRemediationService(
            wsRepo.Object,
            taskRepo.Object,
            gitRecovery.Object,
            pathResolver.Object,
            shell.Object,
            gateway.Object,
            NullLogger<EnvironmentRemediationService>.Instance);

        var released = await sut.ReleaseStageSessionAffinityAsync(42, "implementation");

        Assert.True(released);
        gateway.Verify(g => g.ReleaseSessionAffinityAsync(expectedSession, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PurgeGitLocksAsync_ThrowsExplicitErrors_WhenTargetMissingOrMismatched()
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var sut = new EnvironmentRemediationService(
            wsRepo.Object,
            taskRepo.Object,
            Mock.Of<IWorkspaceGitRecoveryService>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IEnvironmentDiagnosticShellService>(),
            Mock.Of<ILlmGatewayService>(),
            NullLogger<EnvironmentRemediationService>.Instance);

        await Assert.ThrowsAsync<ArgumentException>(() => sut.PurgeGitLocksAsync(null, null));
        await Assert.ThrowsAsync<WorkspaceNotFoundException>(() => sut.PurgeGitLocksAsync(99, null));

        taskRepo.Setup(r => r.GetByIdAsync(5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 5, WorkspaceId = 1, Title = "T" });
        wsRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "WS1", RepositoryPath = "/r" });

        await Assert.ThrowsAsync<ArgumentException>(() => sut.PurgeGitLocksAsync(2, 5));
    }

    [Fact]
    public void GitLockPurgeHelper_UnixPathBoundaryMatching_DoesNotCollideWithSiblingPrefix()
    {
        Assert.True(GitLockPurgeHelper.IsPathWithinOrEqual("/repos/app", "/repos/app"));
        Assert.True(GitLockPurgeHelper.IsPathWithinOrEqual("/repos/app/sub", "/repos/app"));
        Assert.False(GitLockPurgeHelper.IsPathWithinOrEqual("/repos/app-other", "/repos/app"));
        Assert.False(GitLockPurgeHelper.IsPathWithinOrEqual("/repos/app2/.git", "/repos/app"));

        Assert.True(GitLockPurgeHelper.CommandLineReferencesPath("git -C /repos/app status", "/repos/app"));
        Assert.True(GitLockPurgeHelper.CommandLineReferencesPath("git --git-dir=/repos/app/.git status", "/repos/app"));
        Assert.False(GitLockPurgeHelper.CommandLineReferencesPath("git -C /repos/app-other status", "/repos/app"));
        Assert.False(GitLockPurgeHelper.CommandLineReferencesPath("git --git-dir=/repos/app-other/.git status", "/repos/app"));
    }

    [Fact]
    public void GitLockPurgeHelper_WindowsTargetingWslPath_ConsultsWslProcessProbe()
    {
        var repoDir = Path.Combine(_tempRoot, "wsl-repo");
        var gitDir = Path.Combine(repoDir, ".git");
        Directory.CreateDirectory(gitDir);
        var lockFile = Path.Combine(gitDir, "index.lock");
        File.WriteAllText(lockFile, string.Empty);

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), "Ubuntu")).Returns(repoDir);

        GitLockPurgeHelper.IsWindowsOverride = true;
        var probedDistro = string.Empty;
        GitLockPurgeHelper.IsWslGitProcessActiveOverride = (distro, _, _) =>
        {
            probedDistro = distro;
            return true;
        };

        var skipped = GitLockPurgeHelper.PurgeDanglingLocksWithPaths(
            "/home/dev/wsl-repo",
            workspaceId: 1,
            pathResolver.Object,
            NullLogger.Instance,
            wslDistribution: "Ubuntu");

        Assert.Equal("Ubuntu", probedDistro);
        Assert.Empty(skipped);
        Assert.True(File.Exists(lockFile));
    }

    [Fact]
    public async Task PurgeGitLocksAsync_AttributesExecutionLogSourceToChangedBy()
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var gitRecovery = new Mock<IWorkspaceGitRecoveryService>();
        var pathResolver = new Mock<IWorkspacePathResolver>();

        wsRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "WS", RepositoryPath = "/repo" });
        taskRepo.Setup(r => r.GetByIdAsync(9, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 9, WorkspaceId = 1, Title = "T9" });
        gitRecovery.Setup(g => g.PurgeStaleGitLocksWithPaths("/repo", 1, null))
            .Returns(["/repo/.git/index.lock"]);

        var sut = new EnvironmentRemediationService(
            wsRepo.Object,
            taskRepo.Object,
            gitRecovery.Object,
            pathResolver.Object,
            Mock.Of<IEnvironmentDiagnosticShellService>(),
            Mock.Of<ILlmGatewayService>(),
            NullLogger<EnvironmentRemediationService>.Instance);

        await sut.PurgeGitLocksAsync(1, 9, ControlPlaneActorValues.CliAgent);

        taskRepo.Verify(r => r.AddExecutionLogAsync(
            It.Is<ExecutionLog>(l => l.TaskId == 9 && l.Source == ControlPlaneActorValues.CliAgent),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
