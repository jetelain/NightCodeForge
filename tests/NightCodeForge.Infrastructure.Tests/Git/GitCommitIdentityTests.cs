using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.GitHub;

namespace NightCodeForge.Infrastructure.Tests.Git;

/// <summary>
/// Verifies that NightCodeForge's automated Git commits and merges deterministically record
/// <c>NightCodeForge &lt;nightcodeforge@localhost&gt;</c> for both author and committer,
/// succeed in isolated repositories with zero global/system/local Git identity configured,
/// and never mutate <c>user.name</c>/<c>user.email</c> in host <c>.git/config</c>.
/// </summary>
public sealed class GitCommitIdentityTests : IDisposable
{
    private const string ExpectedIdentityFormat = "NightCodeForge|nightcodeforge@localhost|NightCodeForge|nightcodeforge@localhost";
    private readonly List<string> _tempDirs = new();
    private readonly string _emptyGlobalGitConfigPath;
    private readonly IsolatedGitConfigCliRunner _runner;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadata;
    private readonly IProcessRunner _processRunner;
    private readonly GitMirrorSyncService _mirrorSyncService;
    private readonly GitWorkspaceManager _gitWorkspaceManager;

    public GitCommitIdentityTests()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ncf_ident_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _tempDirs.Add(root);

        _emptyGlobalGitConfigPath = Path.Combine(root, "empty.gitconfig");
        File.WriteAllText(_emptyGlobalGitConfigPath, string.Empty);

        _wslMetadata = new Mock<IWslMetadataService>().Object;
        _pathResolver = new WorkspacePathResolver(_wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        _processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);

        var innerRunner = new GitCliRunner(
            _processRunner,
            _pathResolver,
            _wslMetadata,
            NullLogger<GitCliRunner>.Instance);
        _runner = new IsolatedGitConfigCliRunner(innerRunner, _emptyGlobalGitConfigPath);

        _mirrorSyncService = new GitMirrorSyncService(
            _runner,
            new Mock<IGitAlertNotifier>().Object,
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        _gitWorkspaceManager = new GitWorkspaceManager(
            _runner,
            _pathResolver,
            _wslMetadata,
            _mirrorSyncService,
            new WorkspaceLockProvider(),
            _processRunner,
            NullLogger<GitWorkspaceManager>.Instance);
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            TestGitRepository.DeleteDirectorySafe(dir);
        }
    }

    [Fact]
    public void TemplateConstants_DefaultGitIdentity_MatchesCanonicalIdentity()
    {
        Assert.Equal("NightCodeForge", GitCommitIdentityConstants.AuthorName);
        Assert.Equal("nightcodeforge@localhost", GitCommitIdentityConstants.AuthorEmail);
        Assert.Equal(GitCommitIdentityConstants.AuthorName, WorkspaceTemplateConstants.DefaultGitUserName);
        Assert.Equal(GitCommitIdentityConstants.AuthorEmail, WorkspaceTemplateConstants.DefaultGitUserEmail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomatedGitCommits_SucceedAndRecordNightCodeForgeIdentity_WithoutMutatingRepoConfig(bool configureDeveloperIdentity)
    {
        var repoDir = await CreateIsolatedRepoAsync(configureDeveloperIdentity);
        var workspace = new Workspace
        {
            Id = 501,
            Name = "Identity Test WS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };

        // 1. CreateWipCheckpointAsync (empty + non-empty)
        await _gitWorkspaceManager.CheckoutTaskBranchAsync(workspace, 10, "main");
        var worktreePath = _gitWorkspaceManager.GetWorktreePath(workspace, 10);

        var emptyWipSha = await _gitWorkspaceManager.CreateWipCheckpointAsync(workspace, 10, "impl", "empty checkpoint");
        Assert.False(string.IsNullOrWhiteSpace(emptyWipSha));
        await AssertHeadIdentityAsync(worktreePath);

        await File.WriteAllTextAsync(Path.Combine(worktreePath, "feature.cs"), "public class FeatureV1 {}\n");
        var fileWipSha = await _gitWorkspaceManager.CreateWipCheckpointAsync(workspace, 10, "impl", "added feature");
        Assert.NotEqual(emptyWipSha, fileWipSha);
        await AssertHeadIdentityAsync(worktreePath);

        // 2. SyncFromBaseBranchAsync (non-fast-forward merge commit)
        await _runner.ExecuteAsync(repoDir, ["checkout", "main"]);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "upstream.txt"), "base update\n");
        await _runner.ExecuteAsync(repoDir, ["add", "upstream.txt"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "base commit"));

        var syncResult = await _gitWorkspaceManager.SyncFromBaseBranchAsync(workspace, 10, "main");
        Assert.True(syncResult.Success);
        Assert.False(syncResult.HasConflict);
        await AssertHeadIdentityAsync(worktreePath);

        // 3. ConflictResolutionVerifier (post-conflict merge commit)
        await File.WriteAllTextAsync(Path.Combine(repoDir, "shared.txt"), "base line\n");
        await _runner.ExecuteAsync(repoDir, ["add", "shared.txt"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "add shared"));
        await _gitWorkspaceManager.SyncFromBaseBranchAsync(workspace, 10, "main");

        await File.WriteAllTextAsync(Path.Combine(repoDir, "shared.txt"), "main changed line\n");
        await _runner.ExecuteAsync(repoDir, ["add", "shared.txt"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "main conflict"));

        await File.WriteAllTextAsync(Path.Combine(worktreePath, "shared.txt"), "feature changed line\n");
        await _gitWorkspaceManager.CreateWipCheckpointAsync(workspace, 10, "impl", "feature conflict");

        var conflictSync = await _gitWorkspaceManager.SyncFromBaseBranchAsync(workspace, 10, "main");
        Assert.True(conflictSync.HasConflict);
        Assert.Contains("shared.txt", conflictSync.ConflictedFiles);

        await File.WriteAllTextAsync(Path.Combine(worktreePath, "shared.txt"), "resolved content\n");
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "Dummy.cs"), "public class Dummy {}\n");

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                worktreePath,
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded", string.Empty, TimeSpan.Zero));
        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var verifier = new ConflictResolutionVerifier(
            _runner,
            _gitWorkspaceManager,
            envProviderMock.Object,
            _pathResolver,
            NullLogger<ConflictResolutionVerifier>.Instance);

        var verifyResult = await verifier.VerifyResolutionAsync(workspace, 10, "main", ["shared.txt"]);
        Assert.True(verifyResult.IsSuccess, verifyResult.ErrorMessage);
        await AssertHeadIdentityAsync(worktreePath);

        // 4. WorkspaceGitRecoveryService.RescueUncommittedChangesAsync
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "crash_dirty.txt"), "unsaved work\n");
        var recoveryService = new WorkspaceGitRecoveryService(
            _runner,
            _gitWorkspaceManager,
            _pathResolver,
            _processRunner,
            new InMemoryTaskRepository(),
            NullLogger<WorkspaceGitRecoveryService>.Instance);

        await recoveryService.RescueUncommittedChangesAsync(worktreePath);
        var rescueSubject = (await _runner.ExecuteAsync(worktreePath, ["log", "-1", "--format=%s"])).StandardOutput.Trim();
        Assert.Contains("WIP-RECOVERY", rescueSubject);
        await AssertHeadIdentityAsync(worktreePath);

        // 5. GitWorkspaceManager.SquashAndMergeAsync
        await _gitWorkspaceManager.RemoveWorktreeAsync(workspace, 10);
        await _gitWorkspaceManager.SquashAndMergeAsync(workspace, 10, "main", "Squash task #10");
        await AssertHeadIdentityAsync(repoDir);

        // Verify host .git/config identity was never mutated
        await AssertLocalGitIdentityUnchangedAsync(repoDir, configureDeveloperIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitHubPullRequestDeliveryService_StripCommits_UseNightCodeForgeIdentity(bool configureDeveloperIdentity)
    {
        var repoDir = await CreateIsolatedRepoAsync(configureDeveloperIdentity);

        var authMock = new Mock<IGitHubDeviceAuthService>();
        authMock.Setup(a => a.GetValidAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("ghp_test");

        var tokenStoreMock = new Mock<IGitHubTokenStore>();
        tokenStoreMock.Setup(t => t.HasTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        tokenStoreMock.Setup(t => t.GetTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubOAuthTokenPayload
            {
                AccessToken = "ghp_test",
                AuthenticatedUserLogin = "octocat",
                AccessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            });

        var ghClientMock = new Mock<IGitHubClientService>();
        ghClientMock.Setup(c => c.CreatePullRequestAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CreateGitHubPullRequestRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequest { Number = 77, HtmlUrl = "https://github.com/octocat/app/pull/77", State = "open" });

        var deliveryService = new GitHubPullRequestDeliveryService(
            _runner,
            _gitWorkspaceManager,
            _mirrorSyncService,
            authMock.Object,
            tokenStoreMock.Object,
            ghClientMock.Object,
            new InMemoryTaskRepository(),
            Options.Create(new SecurityOptions()),
            NullLogger<GitHubPullRequestDeliveryService>.Instance);

        // A. Working-tree strip commit
        await _runner.ExecuteAsync(repoDir, ["checkout", "-b", "feature/task-21"]);
        var tasksDir = Path.Combine(repoDir, "docs", "tasks");
        Directory.CreateDirectory(tasksDir);
        await File.WriteAllTextAsync(Path.Combine(tasksDir, "0021-task.md"), "# Task 21\n");
        await _runner.ExecuteAsync(repoDir, ["add", "docs/tasks/0021-task.md"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "add task md"));

        await deliveryService.StripTaskMarkdownDeliverablesFromBranchAsync(repoDir, "main");
        var stripWtSubject = (await _runner.ExecuteAsync(repoDir, ["log", "-1", "--format=%s"])).StandardOutput.Trim();
        Assert.Contains("strip local task markdown", stripWtSubject);
        await AssertHeadIdentityAsync(repoDir);

        // B. Plumbing git commit-tree strip commit (when canonical HEAD is on main, not feature/task-22)
        await _runner.ExecuteAsync(repoDir, ["checkout", "main"]);
        await _runner.ExecuteAsync(repoDir, ["checkout", "-b", "feature/task-22"]);
        Directory.CreateDirectory(tasksDir);
        await File.WriteAllTextAsync(Path.Combine(tasksDir, "0022-task.md"), "# Task 22\n");
        await _runner.ExecuteAsync(repoDir, ["add", "docs/tasks/0022-task.md"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "add task 22 md"));
        await _runner.ExecuteAsync(repoDir, ["checkout", "main"]);

        // Bare remote to receive push-with-lease
        var bareRemote = Path.Combine(Path.GetTempPath(), $"ncf_bare_pr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(bareRemote);
        _tempDirs.Add(bareRemote);
        await _runner.ExecuteAsync(bareRemote, ["init", "--bare"]);

        var workspace = new Workspace
        {
            Id = 502,
            Name = "PR Identity WS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost,
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                PullRequestDeliveryEnabled = true,
                RepositoryOwner = "octocat",
                RepositoryName = "app"
            }
        };
        var task = new ForgeTask
        {
            Id = 22,
            WorkspaceId = workspace.Id,
            Title = "Task 22",
            BaseBranch = "main",
            FeatureBranch = "feature/task-22"
        };

        // DeliverPullRequestAsync pushes to https://github.com/... by default; redirect via local url.<bareRemote>.insteadOf
        await _runner.ExecuteAsync(repoDir, ["config", $"url.{bareRemote}.insteadOf", "https://github.com/octocat/app.git"]);
        await deliveryService.DeliverPullRequestAsync(task, workspace);

        var stripPlumbingIdentity = (await _runner.ExecuteAsync(repoDir, ["log", "feature/task-22", "-1", "--format=%an|%ae|%cn|%ce"])).StandardOutput.Trim();
        Assert.Equal(ExpectedIdentityFormat, stripPlumbingIdentity);
        var stripPlumbingSubject = (await _runner.ExecuteAsync(repoDir, ["log", "feature/task-22", "-1", "--format=%s"])).StandardOutput.Trim();
        Assert.Contains("strip local task markdown", stripPlumbingSubject);

        await AssertLocalGitIdentityUnchangedAsync(repoDir, configureDeveloperIdentity);
    }

    [Fact]
    public void ApplyExplicitConfigIdentityEnvironment_PopulatesAndRespectsCallerOverrides()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        GitCommitIdentityConstants.ApplyExplicitConfigIdentityEnvironment(
            GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "msg"),
            env);

        Assert.Equal(GitCommitIdentityConstants.AuthorName, env[GitCommitIdentityConstants.AuthorNameEnvVar]);
        Assert.Equal(GitCommitIdentityConstants.AuthorName, env[GitCommitIdentityConstants.CommitterNameEnvVar]);
        Assert.Equal(GitCommitIdentityConstants.AuthorEmail, env[GitCommitIdentityConstants.AuthorEmailEnvVar]);
        Assert.Equal(GitCommitIdentityConstants.AuthorEmail, env[GitCommitIdentityConstants.CommitterEmailEnvVar]);

        // Supports joined -cuser.name=... and leading global options before subcommand while preserving caller overrides
        var customEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GitCommitIdentityConstants.AuthorNameEnvVar] = "Explicit Author"
        };
        GitCommitIdentityConstants.ApplyExplicitConfigIdentityEnvironment(
            ["-C", "/repo", "-cuser.name=Joined Name", "-c", "user.email=joined@example.com", "commit", "-c", "user.name=IgnoredAfterSubcommand"],
            customEnv);

        Assert.Equal("Explicit Author", customEnv[GitCommitIdentityConstants.AuthorNameEnvVar]);
        Assert.Equal("Joined Name", customEnv[GitCommitIdentityConstants.CommitterNameEnvVar]);
        Assert.Equal("joined@example.com", customEnv[GitCommitIdentityConstants.AuthorEmailEnvVar]);
        Assert.Equal("joined@example.com", customEnv[GitCommitIdentityConstants.CommitterEmailEnvVar]);

        // Ignores options after subcommand or '--'
        var postSubcommandEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        GitCommitIdentityConstants.ApplyExplicitConfigIdentityEnvironment(
            ["status", "-c", "user.name=AfterSubcommand"],
            postSubcommandEnv);
        Assert.Empty(postSubcommandEnv);
    }

    [Fact]
    public async Task AutomatedGitCommits_WhenConflictingGitAuthorAndCommitterEnvVarsAreSet_StillRecordNightCodeForgeIdentity()
    {
        var ambientEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GitCommitIdentityConstants.AuthorNameEnvVar] = "Ambient Dev",
            [GitCommitIdentityConstants.AuthorEmailEnvVar] = "ambient@example.com",
            [GitCommitIdentityConstants.CommitterNameEnvVar] = string.Empty,
            [GitCommitIdentityConstants.CommitterEmailEnvVar] = string.Empty
        };

        var ambientProcessRunner = new AmbientEnvProcessRunner(_processRunner, ambientEnv);
        var ambientInnerRunner = new GitCliRunner(
            ambientProcessRunner,
            _pathResolver,
            _wslMetadata,
            NullLogger<GitCliRunner>.Instance);
        var ambientIsolatedRunner = new IsolatedGitConfigCliRunner(ambientInnerRunner, _emptyGlobalGitConfigPath);
        var ambientMirrorService = new GitMirrorSyncService(
            ambientIsolatedRunner,
            new Mock<IGitAlertNotifier>().Object,
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            ambientProcessRunner,
            NullLogger<GitMirrorSyncService>.Instance);
        var ambientWorkspaceManager = new GitWorkspaceManager(
            ambientIsolatedRunner,
            _pathResolver,
            _wslMetadata,
            ambientMirrorService,
            new WorkspaceLockProvider(),
            ambientProcessRunner,
            NullLogger<GitWorkspaceManager>.Instance);

        var repoDir = await CreateIsolatedRepoAsync(configureDeveloperIdentity: false);
        var workspace = new Workspace
        {
            Id = 503,
            Name = "Ambient Env Identity WS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };

        await ambientWorkspaceManager.CheckoutTaskBranchAsync(workspace, 30, "main");
        var worktreePath = ambientWorkspaceManager.GetWorktreePath(workspace, 30);

        await File.WriteAllTextAsync(Path.Combine(worktreePath, "ambient.cs"), "public class AmbientFix {}\n");
        await ambientWorkspaceManager.CreateWipCheckpointAsync(workspace, 30, "impl", "ambient env checkpoint");
        await AssertHeadIdentityAsync(worktreePath);

        await ambientWorkspaceManager.RemoveWorktreeAsync(workspace, 30);
        await ambientWorkspaceManager.SquashAndMergeAsync(workspace, 30, "main", "Squash task #30");
        await AssertHeadIdentityAsync(repoDir);
    }

    private async Task<string> CreateIsolatedRepoAsync(bool configureDeveloperIdentity)
    {
        var repoDir = Path.Combine(Path.GetTempPath(), $"ncf_iso_repo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoDir);
        _tempDirs.Add(repoDir);

        await _runner.ExecuteAsync(repoDir, ["init", "-b", "main"]);
        if (configureDeveloperIdentity)
        {
            await _runner.ExecuteAsync(repoDir, ["config", "--local", "user.name", "Jane Developer"]);
            await _runner.ExecuteAsync(repoDir, ["config", "--local", "user.email", "jane@example.com"]);
        }

        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# Seed\n");
        await _runner.ExecuteAsync(repoDir, ["add", "README.md"]);
        await _runner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "Initial commit"));
        return repoDir;
    }

    private async Task AssertHeadIdentityAsync(string repoOrWorktreePath)
    {
        var log = await _runner.ExecuteAsync(repoOrWorktreePath, ["log", "-1", "--format=%an|%ae|%cn|%ce"]);
        Assert.Equal(ExpectedIdentityFormat, log.StandardOutput.Trim());
    }

    private async Task AssertLocalGitIdentityUnchangedAsync(string repoDir, bool configuredDeveloperIdentity)
    {
        if (configuredDeveloperIdentity)
        {
            var name = (await _runner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.name"])).StandardOutput.Trim();
            var email = (await _runner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.email"])).StandardOutput.Trim();
            Assert.Equal("Jane Developer", name);
            Assert.Equal("jane@example.com", email);
        }
        else
        {
            var nameEx = await Assert.ThrowsAsync<GitCommandException>(() =>
                _runner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.name"]));
            Assert.Equal(1, nameEx.ExitCode);

            var emailEx = await Assert.ThrowsAsync<GitCommandException>(() =>
                _runner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.email"]));
            Assert.Equal(1, emailEx.ExitCode);
        }
    }

    private sealed class IsolatedGitConfigCliRunner(IGitCliRunner inner, string emptyGlobalConfigPath) : IGitCliRunner
    {
        private Dictionary<string, string> MergeIsolationEnv(IReadOnlyDictionary<string, string>? existing)
        {
            var env = existing != null
                ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            env["GIT_CONFIG_GLOBAL"] = emptyGlobalConfigPath;
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            return env;
        }

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(null), cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(environmentVariables), cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            string? wslDistribution,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(environmentVariables), wslDistribution, cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(null), cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(environmentVariables), cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            string? wslDistribution,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(workingDirectory, argumentsList, timeoutSeconds, MergeIsolationEnv(environmentVariables), wslDistribution, cancellationToken);
    }

    private sealed class AmbientEnvProcessRunner(
        IProcessRunner inner,
        IReadOnlyDictionary<string, string> ambientVariables) : IProcessRunner
    {
        private ProcessStartSpec WithAmbientEnv(ProcessStartSpec spec)
        {
            var merged = new Dictionary<string, string>(ambientVariables, StringComparer.Ordinal);
            if (spec.EnvironmentVariables != null)
            {
                foreach (var kvp in spec.EnvironmentVariables)
                {
                    merged[kvp.Key] = kvp.Value;
                }
            }

            return new ProcessStartSpec
            {
                FileName = spec.FileName,
                Arguments = spec.Arguments,
                ArgumentList = spec.ArgumentList,
                WorkingDirectory = spec.WorkingDirectory,
                TimeoutSeconds = spec.TimeoutSeconds,
                EnvironmentVariables = merged,
                StandardInput = spec.StandardInput,
                OnStandardOutput = spec.OnStandardOutput,
                OnStandardError = spec.OnStandardError
            };
        }

        public ProcessExecutionResult Run(ProcessStartSpec spec) =>
            inner.Run(WithAmbientEnv(spec));

        public Task<ProcessExecutionResult> RunAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default) =>
            inner.RunAsync(WithAmbientEnv(spec), cancellationToken);

        public Task<ProcessRawExecutionResult> RunRawAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default) =>
            inner.RunRawAsync(WithAmbientEnv(spec), cancellationToken);

        public IAsyncEnumerable<ProcessStreamChunk> RunStreamingAsync(ProcessStartSpec spec, CancellationToken cancellationToken = default) =>
            inner.RunStreamingAsync(WithAmbientEnv(spec), cancellationToken);

        public IProcessStreamSession StartSession(ProcessStartSpec spec) =>
            inner.StartSession(WithAmbientEnv(spec));
    }
}
