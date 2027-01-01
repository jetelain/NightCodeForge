using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class GitSyncServiceTests
{
    private readonly MockGitCliRunner _gitCliRunner;
    private readonly MockGitWorkspaceManager _gitWorkspaceManager;
    private readonly MockGitMirrorSyncService _mirrorSyncService;
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly NightCodeForge.Core.Concurrency.WorkspaceLockProvider _lockProvider;
    private readonly GitSyncService _service;

    public GitSyncServiceTests()
    {
        _gitCliRunner = new MockGitCliRunner();
        _gitWorkspaceManager = new MockGitWorkspaceManager();
        _mirrorSyncService = new MockGitMirrorSyncService();
        _taskRepository = new InMemoryTaskRepository();
        _lockProvider = new NightCodeForge.Core.Concurrency.WorkspaceLockProvider();

        _service = new GitSyncService(
            _gitCliRunner,
            _gitWorkspaceManager,
            _mirrorSyncService,
            _taskRepository,
            new Mock<IWorkspacePathResolver>().Object,
            new Mock<IWslMetadataService>().Object,
            new NightCodeForge.Core.Execution.SingleExecutionEnvironmentProvider(new Mock<IExecutionEnvironment>().Object),
            _lockProvider,
            NullLogger<GitSyncService>.Instance);
    }

    [Fact]
    public async Task GetMirrorStatusAsync_ReturnsSnapshotWithAheadBehindAndDirtyState()
    {
        var tempHost = Path.Combine(Path.GetTempPath(), "ncf_test_host_" + Guid.NewGuid().ToString("N"));
        var tempMirror = Path.Combine(Path.GetTempPath(), "ncf_test_mirror_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHost);
        Directory.CreateDirectory(tempMirror);

        try
        {
            var ws = new Workspace
            {
                Id = 11,
                Name = "Test Workspace",
                RepositoryPath = tempHost,
                Ext4MirrorPath = tempMirror,
                DefaultBaseBranch = "main"
            };

            _gitCliRunner.Outputs[("status", "--porcelain")] = " M modified.txt\n";
            _gitCliRunner.Outputs[("remote", "get-url")] = "file://" + tempHost;
            _gitCliRunner.Outputs[("rev-list", "ahead")] = "4\n";
            _gitCliRunner.Outputs[("rev-list", "behind")] = "2\n";

            _service.RecordFetch(ws.Id);

            var status = await _service.GetMirrorStatusAsync(ws);

            Assert.Equal(11, status.WorkspaceId);
            Assert.Equal(tempMirror, status.MirrorPath);
            Assert.Equal(tempHost, status.HostRepoPath);
            Assert.Equal("main", status.BaseBranch);
            Assert.True(status.IsHostDirty);
            Assert.Equal(4, status.CommitsAhead);
            Assert.Equal(2, status.CommitsBehind);
            Assert.NotNull(status.LastFetchedAt);
        }
        finally
        {
            try { Directory.Delete(tempHost, true); } catch { }
            try { Directory.Delete(tempMirror, true); } catch { }
        }
    }

    [Fact]
    public async Task GetWorktreesAsync_ParsesPorcelainOutputAndMatchesTaskStatus()
    {
        var tempMirror = Path.Combine(Path.GetTempPath(), "ncf_test_wt_mirror_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempMirror);

        try
        {
            var ws = new Workspace
            {
                Id = 12,
                Name = "Test WS",
                RepositoryPath = tempMirror,
                Ext4MirrorPath = tempMirror,
                DefaultBaseBranch = "main"
            };

            await _taskRepository.CreateAsync(new ForgeTask
            {
                Id = 301,
                WorkspaceId = 12,
                Title = "Active Task",
                Status = TaskOverallStatus.Open
            });

            await _taskRepository.CreateAsync(new ForgeTask
            {
                Id = 302,
                WorkspaceId = 12,
                Title = "Closed Task",
                Status = TaskOverallStatus.Closed
            });

            var porcelain = string.Join("\n",
                "worktree /home/user/.nightcodeforge/wks/12/clone",
                "HEAD abcdef",
                "branch refs/heads/main",
                "",
                "worktree /home/user/.nightcodeforge/wks/12/task-301",
                "HEAD 111111",
                "branch refs/heads/feature/task-301",
                "",
                "worktree /home/user/.nightcodeforge/wks/12/task-302",
                "HEAD 222222",
                "branch refs/heads/feature/task-302",
                "");

            _gitCliRunner.Outputs[("worktree", "list")] = porcelain;

            var worktrees = await _service.GetWorktreesAsync(ws);

            Assert.Equal(2, worktrees.Count);

            var wt1 = worktrees.FirstOrDefault(w => w.TaskId == 301);
            Assert.NotNull(wt1);
            Assert.Equal("feature/task-301", wt1.BranchName);
            Assert.True(wt1.IsActive);

            var wt2 = worktrees.FirstOrDefault(w => w.TaskId == 302);
            Assert.NotNull(wt2);
            Assert.Equal("feature/task-302", wt2.BranchName);
            Assert.False(wt2.IsActive);
        }
        finally
        {
            try { Directory.Delete(tempMirror, true); } catch { }
        }
    }

    [Fact]
    public async Task ReconcileHostBranchAsync_StashAndMerge_ExecutesStashCheckoutAndMerge()
    {
        var tempHost = Path.Combine(Path.GetTempPath(), "ncf_test_reconcile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHost);

        try
        {
            var ws = new Workspace
            {
                Id = 13,
                Name = "Reconcile WS",
                RepositoryPath = tempHost
            };

            var result = await _service.ReconcileHostBranchAsync(ws, 401, "feature/task-401", "stash-and-merge");

            Assert.True(result.Success);
            Assert.False(result.FallbackUsed);
            Assert.Equal("feature/task-401", result.BranchPushed);

            // Verify CLI invocations
            Assert.Contains(_gitCliRunner.ExecutedCommands, cmd => cmd.Args.Contains("stash"));
            Assert.Contains(_gitCliRunner.ExecutedCommands, cmd => cmd.Args.Contains("checkout") && cmd.Args.Contains("feature/task-401"));
            Assert.Contains(_gitCliRunner.ExecutedCommands, cmd => cmd.Args.Contains("merge") && cmd.Args.Contains("feature/task-401-ncf"));
        }
        finally
        {
            try { Directory.Delete(tempHost, true); } catch { }
        }
    }

    [Fact]
    public async Task ReconcileHostBranchAsync_ForceSync_ExecutesResetHard()
    {
        var tempHost = Path.Combine(Path.GetTempPath(), "ncf_test_forcesync_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHost);

        try
        {
            var ws = new Workspace
            {
                Id = 14,
                Name = "ForceSync WS",
                RepositoryPath = tempHost
            };

            var result = await _service.ReconcileHostBranchAsync(ws, 402, "feature/task-402", "force-sync");

            Assert.True(result.Success);
            Assert.Contains(_gitCliRunner.ExecutedCommands, cmd => cmd.Args.Contains("reset") && cmd.Args.Contains("--hard") && cmd.Args.Contains("feature/task-402-ncf"));
        }
        finally
        {
            try { Directory.Delete(tempHost, true); } catch { }
        }
    }

    [Fact]
    public async Task GetWorktreesAsync_WhenWorkspaceLockHeld_SkipsSanitizeWithoutBlocking_AndSanitizesOnceUnlocked()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_test_sync_lock_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var wtDir = Path.Combine(tempRoot, "task-303");
        var adminDir = Path.Combine(cloneDir, ".git", "worktrees", "task-303");
        Directory.CreateDirectory(adminDir);
        Directory.CreateDirectory(wtDir);

        var commonDirFile = Path.Combine(adminDir, NightCodeForge.Core.Services.GitWorktreeMetadataSanitizer.CommonDirFileName);
        var gitDirFile = Path.Combine(adminDir, NightCodeForge.Core.Services.GitWorktreeMetadataSanitizer.GitDirFileName);
        await File.WriteAllTextAsync(commonDirFile, "/workspace/clone/.git\n");
        await File.WriteAllTextAsync(gitDirFile, "/workspace/task-303/.git\n");

        try
        {
            var ws = new Workspace
            {
                Id = 15,
                Name = "Locked Sanitize WS",
                RepositoryPath = cloneDir,
                Ext4MirrorPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            _gitCliRunner.Outputs[("worktree", "list")] = $"worktree {cloneDir}\nHEAD abcdef\n\nworktree {wtDir}\nbranch refs/heads/feature/task-303\n\n";

            using (await _lockProvider.AcquireLockAsync(ws.Id))
            {
                var whileLocked = await _service.GetWorktreesAsync(ws);
                Assert.Single(whileLocked);
                Assert.Equal("/workspace/clone/.git", (await File.ReadAllTextAsync(commonDirFile)).Trim());
            }

            var afterUnlock = await _service.GetWorktreesAsync(ws);
            Assert.Single(afterUnlock);
            Assert.Equal("../..", (await File.ReadAllTextAsync(commonDirFile)).Trim());
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task PruneWorktreesAsync_AcquiresLockAndSanitizesWithoutDeadlock()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_test_prune_lock_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var wtDir = Path.Combine(tempRoot, "task-304");
        var adminDir = Path.Combine(cloneDir, ".git", "worktrees", "task-304");
        Directory.CreateDirectory(adminDir);
        Directory.CreateDirectory(wtDir);

        var commonDirFile = Path.Combine(adminDir, NightCodeForge.Core.Services.GitWorktreeMetadataSanitizer.CommonDirFileName);
        var gitDirFile = Path.Combine(adminDir, NightCodeForge.Core.Services.GitWorktreeMetadataSanitizer.GitDirFileName);
        await File.WriteAllTextAsync(commonDirFile, "/workspace/clone/.git\n");
        await File.WriteAllTextAsync(gitDirFile, "/workspace/task-304/.git\n");

        try
        {
            var ws = new Workspace
            {
                Id = 16,
                Name = "Prune Lock WS",
                RepositoryPath = cloneDir,
                Ext4MirrorPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            await _taskRepository.CreateAsync(new ForgeTask
            {
                Id = 304,
                WorkspaceId = ws.Id,
                Title = "Closed Task 304",
                Status = TaskOverallStatus.Closed
            });

            _gitCliRunner.Outputs[("worktree", "list")] = $"worktree {cloneDir}\nHEAD abcdef\n\nworktree {wtDir}\nbranch refs/heads/feature/task-304\n\n";

            await _service.PruneWorktreesAsync(ws);

            Assert.Equal("../..", (await File.ReadAllTextAsync(commonDirFile)).Trim());
            Assert.False(NightCodeForge.Core.Services.GitWorktreeMetadataSanitizer.IsContainerVirtualPath(await File.ReadAllTextAsync(gitDirFile)));
            Assert.Contains(_gitCliRunner.ExecutedCommands, cmd => cmd.Args.SequenceEqual(new[] { "worktree", "prune" }));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task GetMirrorStatusAsync_WhenExt4MirrorMissingAndRepositoryPathIsWslPosix_ForwardsWslDistribution()
    {
        var wslMetadataMock = new Mock<IWslMetadataService>();
        wslMetadataMock.Setup(w => w.GetDefaultUserName("Debian-Dev")).Returns("devuser");
        var gitRunner = new MockGitCliRunner();
        var service = new GitSyncService(
            gitRunner,
            _gitWorkspaceManager,
            _mirrorSyncService,
            _taskRepository,
            new Mock<IWorkspacePathResolver>().Object,
            wslMetadataMock.Object,
            new NightCodeForge.Core.Execution.SingleExecutionEnvironmentProvider(new Mock<IExecutionEnvironment>().Object),
            _lockProvider,
            NullLogger<GitSyncService>.Instance)
        {
            DirectoryExistsCheck = path =>
                string.Equals(path, "/home/devuser/repo", StringComparison.Ordinal) ||
                path.Contains("Debian-Dev", StringComparison.OrdinalIgnoreCase)
        };

        var ws = new Workspace
        {
            Id = 22,
            Name = "Posix Repo WS",
            RepositoryPath = "/home/devuser/repo",
            Ext4MirrorPath = null,
            DefaultBaseBranch = "main",
            WslDistribution = "  Debian-Dev  "
        };

        gitRunner.Outputs[("remote", "get-url")] = "/mnt/c/host/repo";
        gitRunner.Outputs[("rev-list", "ahead")] = "1\n";
        gitRunner.Outputs[("rev-list", "behind")] = "0\n";

        var snapshot = await service.GetMirrorStatusAsync(ws);

        Assert.Equal(1, snapshot.CommitsAhead);
        Assert.NotEmpty(gitRunner.ExecutedCommands);
        Assert.All(gitRunner.ExecutedCommands, cmd => Assert.Equal("Debian-Dev", cmd.WslDistribution));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileHostBranchAsync_StashAndMerge_SucceedsWithoutHostGitIdentityAndDoesNotMutateHostConfig(bool configureDeveloperIdentity)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_reconcile_ident_" + Guid.NewGuid().ToString("N"));
        var hostRepo = Path.Combine(tempRoot, "host");
        Directory.CreateDirectory(hostRepo);
        var emptyGlobalConfig = Path.Combine(tempRoot, "empty.gitconfig");
        await File.WriteAllTextAsync(emptyGlobalConfig, string.Empty);

        try
        {
            var pathResolver = new Mock<IWorkspacePathResolver>().Object;
            var wslMetadata = new MockWslMetadataService();
            var innerRunner = new NightCodeForge.Infrastructure.Git.GitCliRunner(
                new NightCodeForge.Core.Execution.SystemProcessRunner(NullLogger<NightCodeForge.Core.Execution.SystemProcessRunner>.Instance),
                pathResolver,
                wslMetadata,
                NullLogger<NightCodeForge.Infrastructure.Git.GitCliRunner>.Instance);
            var isolatedRunner = new IsolatedGitConfigRunner(innerRunner, emptyGlobalConfig);

            await isolatedRunner.ExecuteAsync(hostRepo, ["init", "-b", "main"]);
            if (configureDeveloperIdentity)
            {
                await isolatedRunner.ExecuteAsync(hostRepo, ["config", "--local", "user.name", "Jane Developer"]);
                await isolatedRunner.ExecuteAsync(hostRepo, ["config", "--local", "user.email", "jane@example.com"]);
            }

            await File.WriteAllTextAsync(Path.Combine(hostRepo, "app.txt"), "base\n");
            await isolatedRunner.ExecuteAsync(hostRepo, ["add", "app.txt"]);
            await isolatedRunner.ExecuteAsync(hostRepo, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "initial"));

            // Create rescue branch with diverged commit so merge produces a real merge commit
            await isolatedRunner.ExecuteAsync(hostRepo, ["checkout", "-b", "main-ncf"]);
            await File.WriteAllTextAsync(Path.Combine(hostRepo, "agent.txt"), "agent work\n");
            await isolatedRunner.ExecuteAsync(hostRepo, ["add", "agent.txt"]);
            await isolatedRunner.ExecuteAsync(hostRepo, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "agent commit"));

            await isolatedRunner.ExecuteAsync(hostRepo, ["checkout", "main"]);
            await File.WriteAllTextAsync(Path.Combine(hostRepo, "host.txt"), "host work\n");
            await isolatedRunner.ExecuteAsync(hostRepo, ["add", "host.txt"]);
            await isolatedRunner.ExecuteAsync(hostRepo, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "host commit"));

            // Dirty tracked file on host
            await File.WriteAllTextAsync(Path.Combine(hostRepo, "app.txt"), "dirty edit\n");

            var realService = new GitSyncService(
                isolatedRunner,
                _gitWorkspaceManager,
                _mirrorSyncService,
                _taskRepository,
                pathResolver,
                wslMetadata,
                new NightCodeForge.Core.Execution.SingleExecutionEnvironmentProvider(new Mock<IExecutionEnvironment>().Object),
                _lockProvider,
                NullLogger<GitSyncService>.Instance);

            var ws = new Workspace { Id = 88, Name = "ReconcileIdentity", RepositoryPath = hostRepo, DefaultBaseBranch = "main" };
            var result = await realService.ReconcileHostBranchAsync(ws, 1, "main", "stash-and-merge");

            Assert.True(result.Success, result.WarningMessage);
            var mergeIdent = (await isolatedRunner.ExecuteAsync(hostRepo, ["log", "-1", "--format=%an|%ae|%cn|%ce"])).StandardOutput.Trim();
            Assert.Equal("NightCodeForge|nightcodeforge@localhost|NightCodeForge|nightcodeforge@localhost", mergeIdent);

            if (configureDeveloperIdentity)
            {
                var name = (await isolatedRunner.ExecuteAsync(hostRepo, ["config", "--local", "--get", "user.name"])).StandardOutput.Trim();
                Assert.Equal("Jane Developer", name);
            }
            else
            {
                var nameEx = await Assert.ThrowsAsync<GitCommandException>(() =>
                    isolatedRunner.ExecuteAsync(hostRepo, ["config", "--local", "--get", "user.name"]));
                Assert.Equal(1, nameEx.ExitCode);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private sealed class MockWslMetadataService : IWslMetadataService
    {
        public WslProbeResult ProbeEnvironment() => new(true, "Ubuntu", ["Ubuntu"], null);
        public string GetDefaultDistributionName() => "Ubuntu";
        public string GetDefaultUserName(string? distribution = null) => "julien";
        public void ClearCache() { }
    }

    private sealed class IsolatedGitConfigRunner(IGitCliRunner inner, string emptyGlobalConfig) : IGitCliRunner
    {
        private Dictionary<string, string> MergeEnv(IReadOnlyDictionary<string, string>? existing)
        {
            var env = existing != null
                ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            env["GIT_CONFIG_GLOBAL"] = emptyGlobalConfig;
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            return env;
        }

        public Task<GitCommandResult> ExecuteAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(null), cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds, IReadOnlyDictionary<string, string>? environmentVariables, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(environmentVariables), cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds, IReadOnlyDictionary<string, string>? environmentVariables, string? wslDistribution, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(environmentVariables), wslDistribution, cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(null), cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds, IReadOnlyDictionary<string, string>? environmentVariables, CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(environmentVariables), cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds, IReadOnlyDictionary<string, string>? environmentVariables, string? wslDistribution, CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeEnv(environmentVariables), wslDistribution, cancellationToken);
    }

    private class MockGitCliRunner : IGitCliRunner
    {
        public List<(string WorkingDirectory, List<string> Args, string? WslDistribution)> ExecutedCommands { get; } = new();
        public Dictionary<(string, string), string> Outputs { get; } = new();

        public Task<GitCommandResult> ExecuteAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, null, null, cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            string? wslDistribution,
            CancellationToken cancellationToken = default)
        {
            var arguments = argumentsList.ToList();
            ExecutedCommands.Add((workingDirectory, arguments, wslDistribution));

            var stdout = "";

            if (arguments.Count == 1 && arguments[0] == "remote")
            {
                stdout = "host-origin\norigin\n";
            }
            else if (arguments.Contains("branch") && arguments.Contains("-r"))
            {
                stdout = "host-origin/main\n";
            }
            else if (arguments.Count >= 2 && Outputs.TryGetValue((arguments[0], arguments[1]), out var specificOutput))
            {
                stdout = specificOutput;
            }
            else if (arguments.Contains("rev-list") && arguments.Any(a => a.Contains("host-origin") && a.StartsWith("host-origin")))
            {
                stdout = Outputs.TryGetValue(("rev-list", "ahead"), out var a) ? a : "0\n";
            }
            else if (arguments.Contains("rev-list") && arguments.Any(a => a.Contains("host-origin") && a.EndsWith("..host-origin/main")))
            {
                stdout = Outputs.TryGetValue(("rev-list", "behind"), out var b) ? b : "0\n";
            }

            return Task.FromResult(new GitCommandResult(0, stdout, "", TimeSpan.Zero));
        }

        public async Task<GitRawCommandResult> ExecuteRawAsync(string workingDirectory, IEnumerable<string> argumentsList, int? timeoutSeconds = null, CancellationToken cancellationToken = default)
        {
            var result = await ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, cancellationToken);
            return new GitRawCommandResult(result.ExitCode, System.Text.Encoding.UTF8.GetBytes(result.StandardOutput), result.StandardError, result.Duration);
        }
    }

    private class MockGitWorkspaceManager : IGitWorkspaceManager
    {
        public Task EnsureRepositoryValidAsync(string repoPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CheckoutTaskBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> CreateWipCheckpointAsync(Workspace workspace, int taskId, string stageName, string summary, CancellationToken cancellationToken = default) => Task.FromResult("abcdef1234567890abcdef1234567890abcdef12");
        public Task<string> GenerateDiffAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<string> GenerateDiffStatAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<string> GenerateLiveDiffAsync(Workspace workspace, int taskId, string baseBranch = "main", CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<string> GenerateLiveDiffStatAsync(Workspace workspace, int taskId, string baseBranch = "main", CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<string> GetCommitDiffAsync(Workspace workspace, string commitSha, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<string> SquashAndMergeAsync(Workspace workspace, int taskId, string baseBranch, string commitMessage, CancellationToken cancellationToken = default) => Task.FromResult("abcdef1234567890abcdef1234567890abcdef12");
        public Task<string> SquashAndMergeAsync(Workspace workspace, int taskId, string baseBranch, string commitMessage, bool allowCreateBaseBranch, CancellationToken cancellationToken = default) => Task.FromResult("abcdef1234567890abcdef1234567890abcdef12");
        public Task<string> EnsureWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult($"/wks/task-{taskId}");
        public Task<string> CheckoutVerificationWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult($"/wks/task-{taskId}");
        public Task<string> CheckoutWorkspaceVerificationWorktreeAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult("/wks/verify");
        public Task RemoveWorkspaceVerificationWorktreeAsync(Workspace workspace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public string GetWorkspaceVerificationWorktreePath(Workspace workspace) => "/wks/verify";
        public Task<string?> GetWorkspaceVerificationWorktreeHeadShaAsync(Workspace workspace, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetBaseBranchHeadShaAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string> ResolveEffectiveBaseBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult(baseBranch);
        public Task EnsureWorktreeRelativePathsAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveWorktreeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public string GetWorktreePath(Workspace workspace, int taskId) => $"/wks/task-{taskId}";
        public Task RevertOrCleanAsync(Workspace workspace, int? taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ValidateGitVersionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<MergeSyncResult> SyncFromBaseBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult(new MergeSyncResult(true, false, Array.Empty<string>(), "sha"));
        public Task<MergeabilityCheckResult> CheckMergeableAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult(new MergeabilityCheckResult(true, Array.Empty<string>(), "base", "feat"));
        public Task AbortMergeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> GetBranchShaAsync(Workspace workspace, string branchName, CancellationToken cancellationToken = default) => Task.FromResult("sha");
        public Task ResetCanonicalBranchAsync(Workspace workspace, string branchName, string targetSha, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetTaskBranchToBaseAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTaskBranchAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private class MockGitMirrorSyncService : IGitMirrorSyncService
    {
        public Task ConfigureHostRepositoryAsync(string hostRepoPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<HostGitHygieneResult> ApplyHostGitHygieneAsync(string hostRepoPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HostGitHygieneResult(false, Array.Empty<string>(), false, null));
        public Task<string> InitializeMirrorAsync(Workspace workspace, string mirrorDirectory, CancellationToken cancellationToken = default) => Task.FromResult(mirrorDirectory);
        public Task PullFromHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<GitSyncResult> PushToHostAsync(string mirrorRepoPath, int taskId, CancellationToken cancellationToken = default) => Task.FromResult(new GitSyncResult(true, false, $"feature/task-{taskId}", null));
        public Task<GitSyncResult> PushBaseBranchToHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult(new GitSyncResult(true, false, baseBranch, null));
    }
}
