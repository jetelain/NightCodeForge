using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Tests.Git;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class HandoffPreflightAndClassifierTests : IDisposable
{
    private sealed class MutablePauseProbe : IOperationsPauseProbe
    {
        public bool Paused { get; set; }
        public Task<bool> IsPausedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Paused);
    }

    private sealed class MutableHangfireProbe : IHangfireInferenceActivityProbe
    {
        public IReadOnlyList<string> Jobs { get; set; } = [];
        public Task<IReadOnlyList<string>> GetProcessingInferenceJobIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Jobs);
    }

    private sealed class MutableIdeationProbe : IIdeationActivityProbe
    {
        public bool HasActiveTurn { get; set; }
    }

    private readonly string _tempDir;

    public HandoffPreflightAndClassifierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_preflight_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            TestGitRepository.DeleteDirectorySafe(_tempDir);
        }
    }

    [Fact]
    public async Task PreflightVerifier_ReportsAllFourSignalsAndDirtyNonClosedWorktrees_WhileIgnoringClosedWorktrees()
    {
        using var repo = new TestGitRepository("main");
        repo.CreateFile("README.md", "hello\n");
        repo.CommitAll("init");

        var wksRoot = Path.Combine(_tempDir, "wks");
        var ws1Root = Path.Combine(wksRoot, "1");
        Directory.CreateDirectory(ws1Root);

        var openWt = Path.Combine(ws1Root, "task-10");
        var closedWt = Path.Combine(ws1Root, "task-11");
        repo.RunGit($"worktree add \"{openWt}\" -b feature/task-10");
        repo.RunGit($"worktree add \"{closedWt}\" -b feature/task-11");

        // Dirty open task worktree AND dirty closed task worktree (closed should be ignored)
        File.WriteAllText(Path.Combine(openWt, "uncommitted.cs"), "// dirty");
        File.WriteAllText(Path.Combine(closedWt, "stale-build.txt"), "// closed");

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Id = 1,
            Name = "Sample",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var taskRepo = new InMemoryTaskRepository();
        await taskRepo.CreateAsync(new ForgeTask { Id = 10, WorkspaceId = ws.Id, Title = "Open", Status = TaskOverallStatus.Open, BaseBranch = "main" });
        await taskRepo.CreateAsync(new ForgeTask { Id = 11, WorkspaceId = ws.Id, Title = "Closed", Status = TaskOverallStatus.Closed, BaseBranch = "main" });

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.GetAgentWorktreePath(ws.Id, 10)).Returns(openWt);
        pathResolver.Setup(p => p.GetAgentWorktreePath(ws.Id, 11)).Returns(closedWt);
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);

        var wslMeta = new Mock<IWslMetadataService>().Object;
        var gitRunner = new GitCliRunner(new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance), pathResolver.Object, wslMeta, NullLogger<GitCliRunner>.Instance);

        var pauseProbe = new MutablePauseProbe { Paused = false };
        var workerMock = new Mock<IWorkerStateService>();
        workerMock.SetupGet(w => w.ActiveTaskIds).Returns([42]);
        workerMock.SetupGet(w => w.ActiveTaskId).Returns(42);
        var hangfireProbe = new MutableHangfireProbe { Jobs = ["job-99"] };
        var ideationProbe = new MutableIdeationProbe { HasActiveTurn = true };

        var preflight = new HandoffPreflightService(
            pauseProbe,
            workerMock.Object,
            hangfireProbe,
            ideationProbe,
            wsRepo,
            taskRepo,
            pathResolver.Object,
            gitRunner,
            NullLogger<HandoffPreflightService>.Instance);

        var blockedReport = await preflight.VerifyExportReadinessAsync();
        Assert.False(blockedReport.IsReady);
        Assert.Contains(blockedReport.Blockers, b => b.Code == HandoffBlockerCode.OperationsNotPaused);
        Assert.Contains(blockedReport.Blockers, b => b.Code == HandoffBlockerCode.ActiveWorkerTasks && b.Details!.Contains("42"));
        Assert.Contains(blockedReport.Blockers, b => b.Code == HandoffBlockerCode.HangfireInferenceJobProcessing && b.Details!.Contains("job-99"));
        Assert.Contains(blockedReport.Blockers, b => b.Code == HandoffBlockerCode.ActiveIdeationTurn);
        var dirtyWorktree = Assert.Single(blockedReport.DirtyTaskWorktrees);
        Assert.Equal(10, dirtyWorktree.TaskId);

        // Clear all blockers (commit open worktree edit)
        repo.RunGit("add -A", openWt);
        repo.RunGit("commit -m \"wip\"", openWt);
        pauseProbe.Paused = true;
        workerMock.SetupGet(w => w.ActiveTaskIds).Returns([]);
        workerMock.SetupGet(w => w.ActiveTaskId).Returns((int?)null);
        hangfireProbe.Jobs = [];
        ideationProbe.HasActiveTurn = false;

        var readyReport = await preflight.VerifyExportReadinessAsync();
        Assert.True(readyReport.IsReady);
        Assert.Empty(readyReport.Blockers);
    }

    [Fact]
    public async Task TargetDatabaseClassifier_ClassifiesNoDatabase_FreshEmptyWithSeededDefaults_StandbyNonEmpty_AndActiveNonEmpty()
    {
        var ownershipStore = new FileInstanceOwnershipStore(_tempDir);
        var classifier = new TargetDatabaseClassifier(ownershipStore, NullLogger<TargetDatabaseClassifier>.Instance);

        var dbPath = Path.Combine(_tempDir, "sub", "nightcodeforge.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;

        // 1. NoDatabase
        var noDb = await classifier.ClassifyAsync(connStr);
        Assert.Equal(TargetDatabaseState.NoDatabase, noDb.State);
        Assert.False(noDb.RequiresOverwriteConfirmation);

        // 2. FreshEmptyDatabase (even with seeded default WorkflowDefinitions & AgentProfiles)
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        await using (var ctx = new AppDbContext(options))
        {
            await ctx.EnsureDatabaseCreatedAndWalAsync();
            await ctx.EnsureDefaultGlobalAgentProfilesAsync("qwen3:32b");
            await ctx.EnsureDefaultWorkflowsAsync();
        }
        SqliteConnection.ClearAllPools();

        var fresh = await classifier.ClassifyAsync(connStr);
        Assert.Equal(TargetDatabaseState.FreshEmptyDatabase, fresh.State);
        Assert.Equal(0, fresh.WorkspaceCount);
        Assert.Equal(0, fresh.TaskCount);
        Assert.False(fresh.RequiresOverwriteConfirmation);

        // 3. NonEmptyDatabase while Active -> RequiresOverwriteConfirmation = true
        await using (var ctx = new AppDbContext(options))
        {
            var ws = new Workspace { Uid = Guid.NewGuid(), Name = "WS", RepositoryPath = @"C:\r", DefaultBaseBranch = "main" };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();
            ctx.Tasks.Add(new ForgeTask { WorkspaceId = ws.Id, Title = "T1", BaseBranch = "main" });
            await ctx.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        var activeNonEmpty = await classifier.ClassifyAsync(connStr);
        Assert.Equal(TargetDatabaseState.NonEmptyDatabase, activeNonEmpty.State);
        Assert.Equal(1, activeNonEmpty.WorkspaceCount);
        Assert.Equal(1, activeNonEmpty.TaskCount);
        Assert.Equal(InstanceOwnershipState.Active, activeNonEmpty.OwnershipState);
        Assert.True(activeNonEmpty.RequiresOverwriteConfirmation);

        // 4. NonEmptyDatabase while Standby -> RequiresOverwriteConfirmation = false
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");
        var standbyNonEmpty = await classifier.ClassifyAsync(connStr);
        Assert.Equal(TargetDatabaseState.NonEmptyDatabase, standbyNonEmpty.State);
        Assert.Equal(InstanceOwnershipState.Standby, standbyNonEmpty.OwnershipState);
        Assert.False(standbyNonEmpty.RequiresOverwriteConfirmation);
    }

    [Fact]
    public async Task PreflightVerifier_ReportsRunningWorkerWithoutSentinelZero_AndHandlesCorruptTaskWorktreeGracefully()
    {
        var wksRoot = Path.Combine(_tempDir, "wks-corrupt");
        var ws1Root = Path.Combine(wksRoot, "1");
        var corruptWorktree = Path.Combine(ws1Root, "task-22");
        Directory.CreateDirectory(corruptWorktree);
        File.WriteAllText(Path.Combine(corruptWorktree, "orphan.txt"), "not a git repo");

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Id = 1,
            Name = "CorruptWtWs",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        });

        var taskRepo = new InMemoryTaskRepository();
        await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 22,
            WorkspaceId = ws.Id,
            Title = "Corrupt WT",
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.GetAgentWorktreePath(ws.Id, 22)).Returns(corruptWorktree);
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);

        var wslMeta = new Mock<IWslMetadataService>().Object;
        var gitRunner = new GitCliRunner(new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance), pathResolver.Object, wslMeta, NullLogger<GitCliRunner>.Instance);

        var pauseProbe = new MutablePauseProbe { Paused = true };
        var workerMock = new Mock<IWorkerStateService>();
        workerMock.SetupGet(w => w.IsRunning).Returns(true);
        workerMock.SetupGet(w => w.ActiveTaskIds).Returns([]);
        workerMock.SetupGet(w => w.ActiveTaskId).Returns((int?)null);

        var preflight = new HandoffPreflightService(
            pauseProbe,
            workerMock.Object,
            new MutableHangfireProbe(),
            new MutableIdeationProbe(),
            wsRepo,
            taskRepo,
            pathResolver.Object,
            gitRunner,
            NullLogger<HandoffPreflightService>.Instance);

        var report = await preflight.VerifyExportReadinessAsync();
        Assert.False(report.IsReady);
        Assert.Empty(report.ActiveWorkerTaskIds);
        var workerBlocker = Assert.Single(report.Blockers, b => b.Code == HandoffBlockerCode.ActiveWorkerTasks);
        Assert.DoesNotContain("#0", workerBlocker.Message, StringComparison.Ordinal);
        var wtBlocker = Assert.Single(report.Blockers, b => b.Code == HandoffBlockerCode.DirtyTaskWorktree);
        Assert.Contains("corrupted or non-Git", wtBlocker.Details![0], StringComparison.OrdinalIgnoreCase);
    }
}
