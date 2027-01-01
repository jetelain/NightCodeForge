using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Models;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class WorkspaceProvisioningServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly InMemoryWorkspaceRepository _workspaceRepository;
    private readonly TestGitMirrorSyncService _gitMirrorSyncService;
    private readonly TestWorkspacePathResolver _pathResolver;
    private readonly TestWslMetadataService _wslMetadataService;
    private readonly TestGitCliRunner _gitCliRunner;
    private readonly TestMarkdownSyncService _markdownSyncService;
    private readonly MockTaskDiskSyncCoordinator _diskSyncCoordinator;
    private readonly IConfiguration _configuration;
    private readonly WorkspaceProvisioningService _service;

    public WorkspaceProvisioningServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NCF_ProvTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _workspaceRepository = new InMemoryWorkspaceRepository();
        _gitMirrorSyncService = new TestGitMirrorSyncService();
        _pathResolver = new TestWorkspacePathResolver();
        _wslMetadataService = new TestWslMetadataService();
        _gitCliRunner = new TestGitCliRunner();
        _markdownSyncService = new TestMarkdownSyncService();
        _diskSyncCoordinator = new MockTaskDiskSyncCoordinator();

        var configValues = new Dictionary<string, string?>
        {
            ["LlmProvider:ModelId"] = "Qwen3.8-27B:latest"
        };
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();

        _service = new WorkspaceProvisioningService(
            _workspaceRepository,
            _gitMirrorSyncService,
            _pathResolver,
            _wslMetadataService,
            _gitCliRunner,
            _markdownSyncService,
            _diskSyncCoordinator,
            _configuration,
            NullLogger<WorkspaceProvisioningService>.Instance);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    [Fact]
    public async Task ProbeRepositoryAsync_NonExistentDirectory_ReturnsFalseWithWarning()
    {
        var nonExistentPath = Path.Combine(_tempDir, "does-not-exist");

        var result = await _service.ProbeRepositoryAsync(nonExistentPath);

        Assert.False(result.Exists);
        Assert.False(result.IsGitRepository);
        Assert.Null(result.SuggestedName);
        Assert.Empty(result.AvailableBranches);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("does not exist", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_EmptyPath_ReturnsFalseWithWarning()
    {
        var result = await _service.ProbeRepositoryAsync("   ");

        Assert.False(result.Exists);
        Assert.False(result.IsGitRepository);
        Assert.NotNull(result.WarningMessage);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_DirectoryWithoutGit_ReturnsExistsTrueAndIsGitFalse()
    {
        var repoDir = Path.Combine(_tempDir, "my-code-repo");
        Directory.CreateDirectory(repoDir);

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.Exists);
        Assert.False(result.IsGitRepository);
        Assert.Equal("my-code-repo", result.SuggestedName);
        Assert.Empty(result.AvailableBranches);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("not a Git repository", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_DotNetRepository_DetectsCSharpStackAndBranches()
    {
        var repoDir = Path.Combine(_tempDir, "dotnet-app");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "MyApp.sln"), "// sln content");

        _gitCliRunner.ExecuteHandler = (dir, args) =>
        {
            if (args.Contains("branch"))
            {
                return new GitCommandResult(0, "main\nfeature/api\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "true", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.Exists);
        Assert.True(result.IsGitRepository);
        Assert.Equal("dotnet-app", result.SuggestedName);
        Assert.Equal(".NET / C#", result.DetectedTechStack);
        Assert.Equal("main", result.DetectedBaseBranch);
        Assert.Equal(2, result.AvailableBranches.Count);
        Assert.Contains("main", result.AvailableBranches);
        Assert.Contains("feature/api", result.AvailableBranches);
        Assert.Null(result.WarningMessage);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_NodeRepository_DetectsNodeStack()
    {
        var repoDir = Path.Combine(_tempDir, "node-app");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "package.json"), "{}");

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.Exists);
        Assert.True(result.IsGitRepository);
        Assert.Equal("Node.js / TypeScript", result.DetectedTechStack);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_DetectsAgentGuidelines()
    {
        var repoDir = Path.Combine(_tempDir, "guideline-app");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "AGENTS.md"), "# Guidelines");

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.HasAgentsMarkdown);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_DetectsGitAttributes_EditorConfig_AndCoreAutoCrlf()
    {
        var repoDir = Path.Combine(_tempDir, "hygiene-app");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".gitattributes"), "* text=auto eol=lf\n");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".editorconfig"), "root = true\n[*]\nend_of_line = lf\n");

        _gitCliRunner.ExecuteHandler = (dir, args) =>
        {
            if (args.Contains("core.autocrlf"))
            {
                return new GitCommandResult(0, "false", "", TimeSpan.Zero);
            }
            if (args.Contains("branch"))
            {
                return new GitCommandResult(0, "* main\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.Exists);
        Assert.True(result.IsGitRepository);
        Assert.True(result.HasGitAttributes);
        Assert.True(result.HasLfGitAttributes);
        Assert.True(result.HasEditorConfig);
        Assert.True(result.HasLfEditorConfig);
        Assert.Equal("false", result.CoreAutoCrlf);
        Assert.Null(result.LineEndingRecommendation);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_FlagsMissingLfRules_OnWindows()
    {
        var repoDir = Path.Combine(_tempDir, "missing-hygiene-app");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));

        _gitCliRunner.ExecuteHandler = (dir, args) =>
        {
            if (args.Contains("core.autocrlf"))
            {
                return new GitCommandResult(0, "true", "", TimeSpan.Zero);
            }
            if (args.Contains("branch"))
            {
                return new GitCommandResult(0, "* main\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.False(result.HasGitAttributes);
        Assert.False(result.HasLfGitAttributes);
        Assert.False(result.HasEditorConfig);
        Assert.False(result.HasLfEditorConfig);
        Assert.Equal("true", result.CoreAutoCrlf);

        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            Assert.NotNull(result.LineEndingRecommendation);
            Assert.Contains(".gitattributes", result.LineEndingRecommendation);
            Assert.Contains(".editorconfig", result.LineEndingRecommendation);
            Assert.Contains("core.autocrlf false", result.LineEndingRecommendation);
        }
    }

    [Fact]
    public async Task InitializeGitRepositoryAsync_RunsGitInitSuccessfully()
    {
        var targetDir = Path.Combine(_tempDir, "init-target");
        var gitInitInvoked = false;

        _gitCliRunner.ExecuteHandler = (dir, args) =>
        {
            if (args.Contains("init"))
            {
                gitInitInvoked = true;
                return new GitCommandResult(0, "Initialized empty Git repository", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var success = await _service.InitializeGitRepositoryAsync(targetDir);

        Assert.True(success);
        Assert.True(gitInitInvoked);
        Assert.True(Directory.Exists(targetDir));
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_EndToEnd_CreatesRecordMirrorScaffoldingAndWatcher()
    {
        var repoDir = Path.Combine(_tempDir, "sample-repo");
        Directory.CreateDirectory(repoDir);

        var model = new WorkspaceCreationModel
        {
            Name = "Sample Workspace",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            BuildTimeoutSeconds = 120,
            TestTimeoutSeconds = 90,
            UseDedicatedAgentProfiles = false
        };

        var progressMessages = new List<string>();
        var progress = new SynchronousProgress<string>(msg => progressMessages.Add(msg));

        var workspace = await _service.ProvisionWorkspaceAsync(model, progress);

        // 1. Verify workspace entity persisted
        Assert.NotNull(workspace);
        Assert.True(workspace.Id > 0);
        Assert.Equal("Sample Workspace", workspace.Name);
        Assert.Equal(Path.GetFullPath(repoDir), workspace.RepositoryPath);
        Assert.Equal("main", workspace.DefaultBaseBranch);

        // 2. Verify Ext4 mirror initialized
        Assert.True(_gitMirrorSyncService.InitializeMirrorCalled);
        Assert.NotNull(workspace.Ext4MirrorPath);

        // 3. Verify docs/tasks/ folder scaffolded
        var tasksDir = Path.Combine(repoDir, "docs", "tasks");
        Assert.True(Directory.Exists(tasksDir));

        // 4. Verify docs/tasks sync was coordinated
        Assert.Equal(1, _diskSyncCoordinator.SyncCount);
        Assert.Equal(workspace.Id, _diskSyncCoordinator.LastSyncedWorkspace?.Id);

        // 5. Verify markdown watcher registered
        Assert.Contains(workspace.Id, _markdownSyncService.WatchedWorkspaceIds);

        // 6. Verify progress messages reported
        Assert.NotEmpty(progressMessages);
        Assert.Contains(progressMessages, m => m.Contains("database", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(progressMessages, m => m.Contains("mirror", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(progressMessages, m => m.Contains("tasks", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(progressMessages, m => m.Contains("watcher", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WhenDocsTasksIngested_ReportsImportCount()
    {
        var repoDir = Path.Combine(_tempDir, "ingest-repo");
        Directory.CreateDirectory(repoDir);

        _diskSyncCoordinator.ResultToReturn = new TaskDiskSyncResult(
            tasksIngestedOrUpdatedFromDisk: 5,
            tasksWrittenToDisk: 5,
            refreshedTasks: Array.Empty<ForgeTask>(),
            writtenPaths: new Dictionary<int, string>());

        var progressMessages = new List<string>();
        var progress = new SynchronousProgress<string>(msg => progressMessages.Add(msg));

        var model = new WorkspaceCreationModel
        {
            Name = "Ingest Workspace",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };

        await _service.ProvisionWorkspaceAsync(model, progress);

        Assert.Contains(progressMessages, m => m.Contains("Imported 5 task(s)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WithDedicatedProfiles_CreatesWorkspaceScopedProfiles()
    {
        var repoDir = Path.Combine(_tempDir, "dedicated-repo");
        Directory.CreateDirectory(repoDir);

        var model = new WorkspaceCreationModel
        {
            Name = "Dedicated Workspace",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "develop",
            ExecutionMode = ExecutionMode.WslDirect,
            UseDedicatedAgentProfiles = true,
            DedicatedModelName = "deepseek-coder:33b"
        };

        var workspace = await _service.ProvisionWorkspaceAsync(model);

        Assert.NotNull(workspace);
        Assert.NotNull(workspace.AgentProfiles);
        Assert.Equal(5, workspace.AgentProfiles.Count);
        Assert.All(workspace.AgentProfiles, p =>
        {
            Assert.Equal(workspace.Id, p.WorkspaceId);
            Assert.Equal("deepseek-coder:33b", p.ModelName);
            Assert.StartsWith($"ws-{workspace.Id}:", p.Id);
        });

        var dedicatedImpl = Assert.Single(workspace.AgentProfiles, p => p.Id == $"ws-{workspace.Id}:{StandardStageIds.Implementation}");
        Assert.NotNull(dedicatedImpl.DifficultyOverrides);
        Assert.True(dedicatedImpl.DifficultyOverrides!.ContainsKey(TaskDifficulty.Difficult));
        Assert.True(dedicatedImpl.DifficultyOverrides.ContainsKey(TaskDifficulty.Expert));
        Assert.Equal(AgentProfile.DefaultMaxTurns, dedicatedImpl.MaxTurns);
    }

    #region Test Fakes

    [Fact]
    public async Task ProvisionWorkspaceAsync_WithGitHubSettings_PersistsGitHubSettingsOnWorkspace()
    {
        var repoDir = Path.Combine(_tempDir, "remote-onboarded-app");
        Directory.CreateDirectory(repoDir);

        var model = new WorkspaceCreationModel
        {
            Name = "RemoteOnboardedApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                RepositoryOwner = "octocat",
                RepositoryName = "remote-onboarded-app"
            }
        };

        var workspace = await _service.ProvisionWorkspaceAsync(model);

        Assert.True(workspace.GitHubSettings.Enabled);
        Assert.Equal("octocat", workspace.GitHubSettings.RepositoryOwner);
        Assert.Equal("remote-onboarded-app", workspace.GitHubSettings.RepositoryName);
        Assert.NotSame(model.GitHubSettings, workspace.GitHubSettings);
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WithCustomWslDistribution_ForwardsDistroToGetAgentWorkingClonePath()
    {
        var repoDir = Path.Combine(_tempDir, "custom-distro-app");
        Directory.CreateDirectory(repoDir);
        _wslMetadataService.ProbeResult = new WslProbeResult(true, "Ubuntu", ["Ubuntu", "Debian-Dev"], null);

        var model = new WorkspaceCreationModel
        {
            Name = "CustomDistroApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = "Debian-Dev"
        };

        var workspace = await _service.ProvisionWorkspaceAsync(model);

        Assert.Equal("Debian-Dev", workspace.WslDistribution);
        Assert.Contains((workspace.Id, "Debian-Dev"), _pathResolver.ClonePathCalls);
    }

    [Fact]
    public void WorkspaceCreationModel_ConfigureCrossPlatformHygiene_DefaultsToFalse()
    {
        var model = new WorkspaceCreationModel();
        Assert.False(model.ConfigureCrossPlatformHygiene);
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WhenHygieneOptOut_SkipsApplyHostHygieneAndDoesNotMutateGitIgnore()
    {
        var repoDir = Path.Combine(_tempDir, "hygiene-optout-repo");
        Directory.CreateDirectory(repoDir);

        var model = new WorkspaceCreationModel
        {
            Name = "OptOutApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ConfigureCrossPlatformHygiene = false
        };

        await _service.ProvisionWorkspaceAsync(model);

        Assert.Equal(0, _gitMirrorSyncService.ApplyHygieneCallCount);
        Assert.False(File.Exists(Path.Combine(repoDir, ".gitignore")));
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WhenHygieneOptIn_CallsApplyHostHygieneAndForwardsWarnings()
    {
        var repoDir = Path.Combine(_tempDir, "hygiene-optin-repo");
        Directory.CreateDirectory(repoDir);
        _gitMirrorSyncService.HygieneResultToReturn = new HostGitHygieneResult(
            AutoCrlfConfigured: true,
            ModifiedFiles: [".gitignore", ".gitattributes", ".editorconfig"],
            CommitCreated: false,
            WarningMessage: "Skipped auto-commit because staged changes exist.");

        var progressMessages = new List<string>();
        var model = new WorkspaceCreationModel
        {
            Name = "OptInApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ConfigureCrossPlatformHygiene = true
        };

        await _service.ProvisionWorkspaceAsync(model, new SynchronousProgress<string>(m => progressMessages.Add(m)));

        Assert.Equal(1, _gitMirrorSyncService.ApplyHygieneCallCount);
        Assert.Contains(progressMessages, m => m.Contains("Skipped auto-commit", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(repoDir, ".gitignore")));
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_BareHost_SkipsMirrorInitialization()
    {
        var repoDir = Path.Combine(_tempDir, "barehost-repo");
        Directory.CreateDirectory(repoDir);

        var model = new WorkspaceCreationModel
        {
            Name = "BareHostApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        };

        var workspace = await _service.ProvisionWorkspaceAsync(model);

        Assert.False(_gitMirrorSyncService.InitializeMirrorCalled);
        Assert.Null(workspace.Ext4MirrorPath);
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WhenMirrorInitializationFails_ThrowsAndRollsBackDbRowWithoutDuplicatesOnRetry()
    {
        var repoDir = Path.Combine(_tempDir, "mirror-fail-repo");
        Directory.CreateDirectory(repoDir);
        _gitMirrorSyncService.ExceptionToThrow = new InvalidOperationException("wsl.exe clone timed out");

        var model = new WorkspaceCreationModel
        {
            Name = "MirrorFailApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ProvisionWorkspaceAsync(model));
        Assert.Contains("wsl.exe clone timed out", ex.Message);
        Assert.Empty(await _workspaceRepository.GetAllAsync());

        // Retry succeeds cleanly with a single DB record
        _gitMirrorSyncService.ExceptionToThrow = null;
        var retried = await _service.ProvisionWorkspaceAsync(model);
        var allWorkspaces = await _workspaceRepository.GetAllAsync();
        Assert.Single(allWorkspaces);
        Assert.Equal(retried.Id, allWorkspaces[0].Id);
        Assert.NotNull(retried.Ext4MirrorPath);
    }

    [Fact]
    public async Task ProbeAndProvision_UnbornHeadRepository_ReportsActionableErrorWithoutPersistingWorkspace()
    {
        var repoDir = Path.Combine(_tempDir, "unborn-head-repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));

        _gitCliRunner.ExecuteHandler = (_, args) =>
        {
            if (args.Contains("rev-parse") && args.Contains("HEAD"))
            {
                throw new GitCommandException(repoDir, args, 128, string.Empty, "fatal: Needed a single revision");
            }
            if (args.Contains("rev-parse"))
            {
                return new GitCommandResult(0, "true", string.Empty, TimeSpan.Zero);
            }
            return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
        };

        var probe = await _service.ProbeRepositoryAsync(repoDir);
        Assert.True(probe.IsGitRepository);
        Assert.True(probe.HasUnbornHead);
        Assert.Contains("unborn HEAD", probe.WarningMessage, StringComparison.OrdinalIgnoreCase);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ProvisionWorkspaceAsync(new WorkspaceCreationModel
            {
                Name = "UnbornApp",
                RepositoryPath = repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost
            }));
        Assert.Contains("unborn HEAD", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _workspaceRepository.GetAllAsync());
    }

    [Fact]
    public async Task InitializeGitRepositoryAsync_CreatesEmptyInitialCommitWithNightCodeForgeIdentity_WithoutStagingUntrackedSecrets()
    {
        var repoDir = Path.Combine(_tempDir, "real-init-repo");
        Directory.CreateDirectory(repoDir);
        var secretFile = Path.Combine(repoDir, ".env.secret");
        await File.WriteAllTextAsync(secretFile, "API_KEY=secret\n");

        var realRunner = new NightCodeForge.Infrastructure.Git.GitCliRunner(
            new NightCodeForge.Core.Execution.SystemProcessRunner(NullLogger<NightCodeForge.Core.Execution.SystemProcessRunner>.Instance),
            _pathResolver,
            _wslMetadataService,
            NullLogger<NightCodeForge.Infrastructure.Git.GitCliRunner>.Instance);

        var realService = new WorkspaceProvisioningService(
            _workspaceRepository,
            _gitMirrorSyncService,
            _pathResolver,
            _wslMetadataService,
            realRunner,
            _markdownSyncService,
            _diskSyncCoordinator,
            _configuration,
            NullLogger<WorkspaceProvisioningService>.Instance);

        var success = await realService.InitializeGitRepositoryAsync(repoDir);
        Assert.True(success);

        var identity = (await realRunner.ExecuteAsync(repoDir, ["log", "-1", "--format=%an|%ae|%cn|%ce"])).StandardOutput.Trim();
        Assert.Equal("NightCodeForge|nightcodeforge@localhost|NightCodeForge|nightcodeforge@localhost", identity);

        // .env.secret must remain untracked and NOT committed into initial commit
        var committedFiles = (await realRunner.ExecuteAsync(repoDir, ["ls-tree", "-r", "--name-only", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(string.Empty, committedFiles);

        // Host local .git/config must NOT have user.name / user.email written
        var localNameEx = await Assert.ThrowsAsync<GitCommandException>(() =>
            realRunner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.name"]));
        Assert.Equal(1, localNameEx.ExitCode);
    }

    [Fact]
    public async Task InitializeGitRepositoryAsync_ExistingUnbornHeadRepoWithCustomBranchAndStagedFiles_PreservesBranchAndDoesNotCommitStagedFiles()
    {
        var repoDir = Path.Combine(_tempDir, "unborn-staged-repo");
        Directory.CreateDirectory(repoDir);

        var realRunner = new NightCodeForge.Infrastructure.Git.GitCliRunner(
            new NightCodeForge.Core.Execution.SystemProcessRunner(NullLogger<NightCodeForge.Core.Execution.SystemProcessRunner>.Instance),
            _pathResolver,
            _wslMetadataService,
            NullLogger<NightCodeForge.Infrastructure.Git.GitCliRunner>.Instance);

        await realRunner.ExecuteAsync(repoDir, ["init", "-b", "develop"]);
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".env.secret"), "API_KEY=secret\n");
        await realRunner.ExecuteAsync(repoDir, ["add", ".env.secret"]);

        var realService = new WorkspaceProvisioningService(
            _workspaceRepository,
            _gitMirrorSyncService,
            _pathResolver,
            _wslMetadataService,
            realRunner,
            _markdownSyncService,
            _diskSyncCoordinator,
            _configuration,
            NullLogger<WorkspaceProvisioningService>.Instance);

        var success = await realService.InitializeGitRepositoryAsync(repoDir);
        Assert.True(success);

        // Preserves custom unborn branch name 'develop' instead of resetting to 'main'
        var currentBranch = (await realRunner.ExecuteAsync(repoDir, ["symbolic-ref", "--short", "HEAD"])).StandardOutput.Trim();
        Assert.Equal("develop", currentBranch);

        var identity = (await realRunner.ExecuteAsync(repoDir, ["log", "-1", "--format=%an|%ae|%cn|%ce"])).StandardOutput.Trim();
        Assert.Equal("NightCodeForge|nightcodeforge@localhost|NightCodeForge|nightcodeforge@localhost", identity);

        // Initial commit tree must be empty and .env.secret must remain staged in the index
        var committedFiles = (await realRunner.ExecuteAsync(repoDir, ["ls-tree", "-r", "--name-only", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(string.Empty, committedFiles);

        var stagedFiles = (await realRunner.ExecuteAsync(repoDir, ["diff", "--cached", "--name-only"])).StandardOutput.Trim();
        Assert.Equal(".env.secret", stagedFiles);

        var localNameEx = await Assert.ThrowsAsync<GitCommandException>(() =>
            realRunner.ExecuteAsync(repoDir, ["config", "--local", "--get", "user.name"]));
        Assert.Equal(1, localNameEx.ExitCode);
    }

    [Fact]
    public async Task InitializeGitRepositoryAsync_ExistingRepoWithCommits_IsIdempotentAndCreatesNoExtraCommit()
    {
        var repoDir = Path.Combine(_tempDir, "already-initialized-repo");
        Directory.CreateDirectory(repoDir);

        var realRunner = new NightCodeForge.Infrastructure.Git.GitCliRunner(
            new NightCodeForge.Core.Execution.SystemProcessRunner(NullLogger<NightCodeForge.Core.Execution.SystemProcessRunner>.Instance),
            _pathResolver,
            _wslMetadataService,
            NullLogger<NightCodeForge.Infrastructure.Git.GitCliRunner>.Instance);

        await realRunner.ExecuteAsync(repoDir, ["init", "-b", "main"]);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# Existing\n");
        await realRunner.ExecuteAsync(repoDir, ["add", "README.md"]);
        await realRunner.ExecuteAsync(repoDir, GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", "Initial commit"));

        var realService = new WorkspaceProvisioningService(
            _workspaceRepository,
            _gitMirrorSyncService,
            _pathResolver,
            _wslMetadataService,
            realRunner,
            _markdownSyncService,
            _diskSyncCoordinator,
            _configuration,
            NullLogger<WorkspaceProvisioningService>.Instance);

        var success = await realService.InitializeGitRepositoryAsync(repoDir);
        Assert.True(success);

        var commitCount = (await realRunner.ExecuteAsync(repoDir, ["rev-list", "--count", "HEAD"])).StandardOutput.Trim();
        Assert.Equal("1", commitCount);
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_WhenWslProbeFailsOnWindows_FailsFastWithoutMutatingHygieneOrPersistingWorkspace()
    {
        var repoDir = Path.Combine(_tempDir, "wsl-probe-fail-repo");
        Directory.CreateDirectory(repoDir);

        _wslMetadataService.ProbeResult = new WslProbeResult(
            IsAvailable: false,
            DefaultDistribution: null,
            AvailableDistributions: Array.Empty<string>(),
            ErrorMessage: "WSL2 virtualization is not enabled.");

        _service.IsWindowsOverride = true;

        var model = new WorkspaceCreationModel
        {
            Name = "WslFailApp",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = null,
            ConfigureCrossPlatformHygiene = true
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ProvisionWorkspaceAsync(model));
        Assert.Contains("WSL2 virtualization is not enabled", ex.Message);
        Assert.Equal(0, _gitMirrorSyncService.ApplyHygieneCallCount);
        Assert.Empty(await _workspaceRepository.GetAllAsync());
    }

    private class TestGitCliRunner : IGitCliRunner
    {
        public Func<string, IReadOnlyList<string>, GitCommandResult>? ExecuteHandler { get; set; }

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default)
        {
            var args = argumentsList.ToList();
            if (ExecuteHandler != null)
            {
                return Task.FromResult(ExecuteHandler(workingDirectory, args));
            }
            return Task.FromResult(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        }

        public async Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default)
        {
            var result = await ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, cancellationToken);
            return new GitRawCommandResult(
                result.ExitCode,
                System.Text.Encoding.UTF8.GetBytes(result.StandardOutput),
                result.StandardError,
                result.Duration);
        }
    }

    private class TestGitMirrorSyncService : IGitMirrorSyncService
    {
        public bool InitializeMirrorCalled { get; private set; }
        public int ApplyHygieneCallCount { get; private set; }
        public Exception? ExceptionToThrow { get; set; }
        public HostGitHygieneResult HygieneResultToReturn { get; set; } = new(false, Array.Empty<string>(), false, null);

        public Task ConfigureHostRepositoryAsync(string hostRepoPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<HostGitHygieneResult> ApplyHostGitHygieneAsync(string hostRepoPath, CancellationToken cancellationToken = default)
        {
            ApplyHygieneCallCount++;
            return Task.FromResult(HygieneResultToReturn);
        }

        public Task<string> InitializeMirrorAsync(Workspace workspace, string mirrorDirectory, CancellationToken cancellationToken = default)
        {
            InitializeMirrorCalled = true;
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }
            return Task.FromResult($"~/.nightcodeforge/wks/{workspace.Id}/clone");
        }

        public Task PullFromHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<GitSyncResult> PushToHostAsync(string mirrorRepoPath, int taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new GitSyncResult(true, false, $"feature/task-{taskId}", null));

        public Task<GitSyncResult> PushBaseBranchToHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default)
            => Task.FromResult(new GitSyncResult(true, false, baseBranch, null));
    }

    private class TestWorkspacePathResolver : IWorkspacePathResolver
    {
        public List<(int WorkspaceId, string? WslDistribution)> ClonePathCalls { get; } = new();

        public string GetAgentWorkingClonePath(int workspaceId)
        {
            ClonePathCalls.Add((workspaceId, null));
            return $"~/.nightcodeforge/wks/{workspaceId}/clone";
        }

        public string GetAgentWorkingClonePath(int workspaceId, string? wslDistribution)
        {
            ClonePathCalls.Add((workspaceId, wslDistribution));
            return $"~/.nightcodeforge/wks/{workspaceId}/clone";
        }

        public string GetHostRemoteUrl(string repositoryPath) => repositoryPath;
        public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath) => relativeOrContainerPath;
        public string GetWslDistributionName() => "Ubuntu";
        public string GetWslUserName() => "julien";
    }

    private class TestWslMetadataService : IWslMetadataService
    {
        public WslProbeResult ProbeResult { get; set; } = new(true, "Ubuntu", ["Ubuntu"], null);

        public WslProbeResult ProbeEnvironment() => ProbeResult;
        public string GetDefaultDistributionName() => ProbeResult.DefaultDistribution ?? "Ubuntu";
        public string GetDefaultUserName(string? distribution = null) => "julien";
        public void ClearCache() { }
    }

    private class TestMarkdownSyncService : ITaskMarkdownSyncService
    {
        public List<int> WatchedWorkspaceIds { get; } = new();

        public void StartWatching(int workspaceId, string workspacePath)
        {
            WatchedWorkspaceIds.Add(workspaceId);
        }

        public void StopWatching(int workspaceId)
        {
            WatchedWorkspaceIds.Remove(workspaceId);
        }

        public string GenerateMarkdown(ForgeTask task, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null) => string.Empty;
        public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent) => (new TaskFrontmatter(), string.Empty);
        public string ComputeContentHash(string content) => string.Empty;
        public Task<string> SyncTaskToDiskAsync(ForgeTask task, string workspacePath, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task ProcessFileContentAsync(string filePath, string content, int workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ProcessFileChangedAsync(string filePath, int workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive = true, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    #endregion

    #region Step 12.74 Submodule Probe Tests

    [Fact]
    public async Task ProbeRepositoryAsync_EmptyGitModules_ReturnsHealthyWithNoSubmoduleWarning()
    {
        var repoDir = Path.Combine(_tempDir, "empty-submodules-repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".gitmodules"), "# empty\n   \n");

        var calledSubmodule = false;
        _gitCliRunner.ExecuteHandler = (_, args) =>
        {
            var argList = args.ToList();
            if (argList.Contains("submodule"))
            {
                calledSubmodule = true;
            }
            if (argList.Contains("branch"))
            {
                return new GitCommandResult(0, "main\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.False(calledSubmodule);
        Assert.False(result.HasSubmodules);
        Assert.Equal(0, result.SubmoduleCount);
        Assert.Equal(0, result.UninitializedSubmoduleCount);
        Assert.Equal(0, result.DirtySubmoduleCount);
        Assert.Null(result.SubmoduleWarning);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_InitializedSubmodules_ReportsCountWithNoWarning_AndUsesNoFsMonitor()
    {
        var repoDir = Path.Combine(_tempDir, "init-submodules-repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".gitmodules"),
            "[submodule \"libs/core\"]\n\tpath = libs/core\n\turl = ../core.git\n");

        IReadOnlyList<string>? capturedSubmoduleArgs = null;
        _gitCliRunner.ExecuteHandler = (_, args) =>
        {
            var argList = args.ToList();
            if (argList.Contains("submodule"))
            {
                capturedSubmoduleArgs = argList;
                return new GitCommandResult(
                    0,
                    " 1111111111111111111111111111111111111111 libs/core (v1.0)\n" +
                    " 2222222222222222222222222222222222222222 libs/core/deps/nested (v1.0)\n",
                    "",
                    TimeSpan.Zero);
            }
            if (argList.Contains("branch"))
            {
                return new GitCommandResult(0, "main\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.NotNull(capturedSubmoduleArgs);
        Assert.Contains("-c", capturedSubmoduleArgs);
        Assert.Contains("core.fsmonitor=false", capturedSubmoduleArgs);
        Assert.True(result.HasSubmodules);
        Assert.Equal(2, result.SubmoduleCount);
        Assert.Equal(0, result.UninitializedSubmoduleCount);
        Assert.Equal(0, result.DirtySubmoduleCount);
        Assert.Null(result.SubmoduleWarning);
    }

    [Fact]
    public async Task ProbeRepositoryAsync_UninitializedAndDirtySubmodules_ReportsCountsAndWarning()
    {
        var repoDir = Path.Combine(_tempDir, "mixed-submodules-repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".gitmodules"),
            "[submodule \"libs/a\"]\n\tpath = libs/a\n\turl = ../a.git\n" +
            "[submodule \"libs/b\"]\n\tpath = libs/b\n\turl = ../b.git\n");

        _gitCliRunner.ExecuteHandler = (_, args) =>
        {
            var argList = args.ToList();
            if (argList.Contains("submodule"))
            {
                return new GitCommandResult(
                    0,
                    "-1111111111111111111111111111111111111111 libs/a\n" +
                    "+2222222222222222222222222222222222222222 libs/b (v2.0)\n",
                    "",
                    TimeSpan.Zero);
            }
            if (argList.Contains("branch"))
            {
                return new GitCommandResult(0, "main\n", "", TimeSpan.Zero);
            }
            return new GitCommandResult(0, "", "", TimeSpan.Zero);
        };

        var result = await _service.ProbeRepositoryAsync(repoDir);

        Assert.True(result.HasSubmodules);
        Assert.Equal(2, result.SubmoduleCount);
        Assert.Equal(1, result.UninitializedSubmoduleCount);
        Assert.Equal(1, result.DirtySubmoduleCount);
        Assert.NotNull(result.SubmoduleWarning);
        Assert.Contains("libs/a", result.SubmoduleWarning);
        Assert.Contains("libs/b", result.SubmoduleWarning);
        Assert.Contains("git submodule update --init --recursive", result.SubmoduleWarning);
    }

    #endregion
}
