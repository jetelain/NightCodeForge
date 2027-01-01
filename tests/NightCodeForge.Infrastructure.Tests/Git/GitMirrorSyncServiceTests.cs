using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Tests.Git;

public class GitMirrorSyncServiceTests : IDisposable
{
    private readonly TestGitRepository _hostRepo;
    private readonly string _mirrorDir;
    private readonly GitCliRunner _runner;
    private readonly TestAlertNotifier _alertNotifier;
    private readonly GitMirrorSyncService _syncService;
    private readonly Workspace _workspace;

    public GitMirrorSyncServiceTests()
    {
        _hostRepo = new TestGitRepository("main");
        _hostRepo.CreateFile("README.md", "# Host Repository");
        _hostRepo.CommitAll("Initial commit on host");

        _mirrorDir = Path.Combine(Path.GetTempPath(), "ncf_mirror_" + Guid.NewGuid().ToString("N"));
        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var envOptions = Options.Create(new ExecutionEnvironmentProviderOptions());
        var pathResolver = new WorkspacePathResolver(wslMetadata, envOptions);
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        _runner = new GitCliRunner(
            processRunner,
            pathResolver,
            wslMetadata,
            NullLogger<GitCliRunner>.Instance);
        _alertNotifier = new TestAlertNotifier();
        _syncService = new GitMirrorSyncService(
            _runner,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        _workspace = new Workspace
        {
            Id = 99,
            Name = "Mirror Test Workspace",
            RepositoryPath = _hostRepo.RepositoryPath,
            DefaultBaseBranch = "main"
        };
    }

    [Fact]
    public async Task ConfigureHostRepositoryAsync_SetsUpdateInsteadConfig_WithoutMutatingHygieneFilesOrAutoCrlf()
    {
        // Act
        await _syncService.ConfigureHostRepositoryAsync(_hostRepo.RepositoryPath);

        // Assert
        var configResult = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["config", "receive.denyCurrentBranch"]);
        Assert.Equal("updateInstead", configResult.StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".gitattributes")));
        Assert.False(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".editorconfig")));
        Assert.False(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".gitignore")));

        var autoCrlfEx = await Assert.ThrowsAsync<GitCommandException>(() =>
            _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["config", "--local", "--get", "core.autocrlf"]));
        Assert.Equal(1, autoCrlfEx.ExitCode);
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_ScaffoldsEditorConfig_GitAttributes_AndSetsCoreAutoCrlfFalse_InSingleBatchCommit()
    {
        // Act
        var result = await _syncService.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);

        // Assert: core.autocrlf is false
        var autoCrlf = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["config", "--local", "core.autocrlf"]);
        Assert.Equal("false", autoCrlf.StandardOutput.Trim());
        Assert.True(result.AutoCrlfConfigured);
        Assert.True(result.CommitCreated);
        Assert.Null(result.WarningMessage);
        Assert.Equal(3, result.ModifiedFiles.Count);

        // Assert: .gitattributes was created with eol=lf
        var gitattributesPath = Path.Combine(_hostRepo.RepositoryPath, ".gitattributes");
        Assert.True(File.Exists(gitattributesPath));
        var gitattrContent = await File.ReadAllTextAsync(gitattributesPath);
        Assert.Contains("* text=auto eol=lf", gitattrContent);

        // Assert: .editorconfig was created with end_of_line = lf
        var editorconfigPath = Path.Combine(_hostRepo.RepositoryPath, ".editorconfig");
        Assert.True(File.Exists(editorconfigPath));
        var editorConfigContent = await File.ReadAllTextAsync(editorconfigPath);
        Assert.Contains("end_of_line = lf", editorConfigContent);

        // Assert: single batch commit created with NCF deterministic identity
        var logCount = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["rev-list", "--count", "HEAD"]);
        Assert.Equal("2", logCount.StandardOutput.Trim());
        var identity = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["log", "-1", "--format=%an|%ae|%cn|%ce"]);
        Assert.Equal("NightCodeForge|nightcodeforge@localhost|NightCodeForge|nightcodeforge@localhost", identity.StandardOutput.Trim());
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_AppendsMissingRules_WhenFilesExistWithoutLf()
    {
        // Arrange: preexisting files without LF rules
        var gitattributesPath = Path.Combine(_hostRepo.RepositoryPath, ".gitattributes");
        await File.WriteAllTextAsync(gitattributesPath, "*.txt text\n");

        var editorconfigPath = Path.Combine(_hostRepo.RepositoryPath, ".editorconfig");
        await File.WriteAllTextAsync(editorconfigPath, "[*]\nindent_size = 4\n");

        // Act
        var result = await _syncService.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);

        // Assert: appended rules
        Assert.True(result.CommitCreated);
        var gitattrContent = await File.ReadAllTextAsync(gitattributesPath);
        Assert.Contains("*.txt text", gitattrContent);
        Assert.Contains("* text=auto eol=lf", gitattrContent);

        var editorConfigContent = await File.ReadAllTextAsync(editorconfigPath);
        Assert.Contains("indent_size = 4", editorConfigContent);
        Assert.Contains("end_of_line = lf", editorConfigContent);
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_AppliesManagedBlocks_Idempotently()
    {
        // Act 1
        var r1 = await _syncService.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);
        var ec1 = await File.ReadAllTextAsync(Path.Combine(_hostRepo.RepositoryPath, ".editorconfig"));
        var gi1 = await File.ReadAllTextAsync(Path.Combine(_hostRepo.RepositoryPath, ".gitignore"));

        Assert.True(r1.CommitCreated);
        Assert.Contains(ManagedBlockConstants.Header, ec1);
        Assert.Contains(ManagedBlockConstants.Footer, ec1);
        Assert.Contains(ManagedBlockConstants.Header, gi1);
        Assert.Contains(ManagedBlockConstants.Footer, gi1);

        // Act 2 (Idempotent run)
        var r2 = await _syncService.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);
        var ec2 = await File.ReadAllTextAsync(Path.Combine(_hostRepo.RepositoryPath, ".editorconfig"));
        var gi2 = await File.ReadAllTextAsync(Path.Combine(_hostRepo.RepositoryPath, ".gitignore"));

        Assert.False(r2.CommitCreated);
        Assert.Empty(r2.ModifiedFiles);
        Assert.Equal(ec1, ec2);
        Assert.Equal(gi1, gi2);
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_WhenUnrelatedStagedChangesExist_SkipsCommitAndLeavesHygieneUnstaged()
    {
        _hostRepo.CreateFile("user_feature.cs", "public class Feature {}");
        await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["add", "user_feature.cs"]);
        var headBefore = (await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        var result = await _syncService.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);

        Assert.False(result.CommitCreated);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("skipped auto-commit", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".gitattributes")));
        Assert.True(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".editorconfig")));
        Assert.True(File.Exists(Path.Combine(_hostRepo.RepositoryPath, ".gitignore")));

        // User's staged file remains the only staged entry; HEAD is unchanged
        var headAfter = (await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(headBefore, headAfter);
        var staged = (await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["diff", "--cached", "--name-only"])).StandardOutput.Trim();
        Assert.Equal("user_feature.cs", staged);
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_WhenCommitFails_SurfacesWarningAndUnstagesHygieneFiles()
    {
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("--cached")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("core.autocrlf") || a.Contains("add") || a.Contains("reset")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("commit")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitCommandException(
                _hostRepo.RepositoryPath,
                ["commit"],
                128,
                string.Empty,
                "error: gpg failed to sign the data"));

        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance);

        var result = await sut.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);

        Assert.False(result.CommitCreated);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("gpg failed to sign the data", result.WarningMessage);
        cliMock.Verify(c => c.ExecuteAsync(
            _hostRepo.RepositoryPath,
            It.Is<IEnumerable<string>>(a => a.Contains("reset")),
            It.IsAny<int?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ApplyHostGitHygieneAsync_WhenAutoCrlfFails_SurfacesWarningInResult()
    {
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("--cached")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("core.autocrlf")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitCommandException(
                _hostRepo.RepositoryPath,
                ["config", "--local", "core.autocrlf", "false"],
                128,
                string.Empty,
                "could not lock config file"));
        cliMock.Setup(c => c.ExecuteAsync(
                _hostRepo.RepositoryPath,
                It.Is<IEnumerable<string>>(a => a.Contains("add") || a.Contains("commit")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance);

        var result = await sut.ApplyHostGitHygieneAsync(_hostRepo.RepositoryPath);

        Assert.False(result.AutoCrlfConfigured);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("core.autocrlf", result.WarningMessage);
        Assert.Contains("could not lock config file", result.WarningMessage);
    }

    [Fact]
    public async Task InitializeMirrorAsync_AndPullFromHostAsync_HonorGitMirrorOptionsTimeouts()
    {
        var cliMock = new Mock<IGitCliRunner>();
        int? cloneTimeout = null;
        int? fetchTimeout = null;

        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string dir, IEnumerable<string> args, int? timeout, CancellationToken _) =>
            {
                var argList = args.ToList();
                if (argList.Contains("clone"))
                {
                    cloneTimeout = timeout;
                }
                else if (argList.Contains("fetch"))
                {
                    fetchTimeout = timeout;
                }
                else if (argList.SequenceEqual(["remote"]))
                {
                    return new GitCommandResult(0, "host-origin\n", string.Empty, TimeSpan.Zero);
                }
                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var customOptions = Options.Create(new GitMirrorOptions
        {
            CloneTimeoutSeconds = 900,
            FetchTimeoutSeconds = 750,
            PushTimeoutSeconds = 240
        });
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            customOptions,
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance);

        await sut.InitializeMirrorAsync(_workspace, _mirrorDir);
        await sut.PullFromHostAsync(_mirrorDir, "main");

        Assert.Equal(900, cloneTimeout);
        Assert.Equal(750, fetchTimeout);
        Assert.Equal(600, GitMirrorOptions.DefaultCloneTimeoutSeconds);
        Assert.Equal(600, GitMirrorOptions.DefaultFetchTimeoutSeconds);
    }

    [Fact]
    public async Task InitializeMirrorAsync_ClonesRepo_AndConfiguresHostOriginRemote()
    {
        // Act
        var mirrorPath = await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Assert
        Assert.Equal(_mirrorDir, mirrorPath);
        Assert.Equal(_mirrorDir, _workspace.Ext4MirrorPath);
        Assert.True(Directory.Exists(_mirrorDir));

        // Verify host-origin remote is configured
        var remoteResult = await _runner.ExecuteAsync(_mirrorDir, ["remote", "get-url", "host-origin"]);
        Assert.Equal(_hostRepo.RepositoryPath, remoteResult.StandardOutput.Trim());

        // Verify host config was applied
        var configResult = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["config", "receive.denyCurrentBranch"]);
        Assert.Equal("updateInstead", configResult.StandardOutput.Trim());
    }

    [Fact]
    public async Task FetchFromHostAsync_FetchesNewCommitsFromHostOrigin()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Host makes a new commit
        _hostRepo.CreateFile("host_update.txt", "New commit on host");
        _hostRepo.CommitAll("Host update commit");

        // Act: Fetch from host
        await _syncService.PullFromHostAsync(_mirrorDir, "main");

        // Assert: host-origin/main on mirror contains the new commit
        var logResult = await _runner.ExecuteAsync(_mirrorDir, ["log", "host-origin/main", "-1", "--pretty=%B"]);
        Assert.Contains("Host update commit", logResult.StandardOutput);
    }

    [Fact]
    public async Task PushToHostAsync_CleanHostWorkingTree_PushesSuccessfullyToCheckedOutBranch()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Host creates and checks out feature/task-301
        await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["checkout", "-B", "feature/task-301", "main"]);

        // Mirror also creates feature/task-301 and makes a commit
        await _runner.ExecuteAsync(_mirrorDir, ["checkout", "-B", "feature/task-301"]);
        File.WriteAllText(Path.Combine(_mirrorDir, "agent_solution.cs"), "public class Solution {}");
        await _runner.ExecuteAsync(_mirrorDir, ["add", "-A"]);
        await CommitMirrorAsync("Agent commit from mirror");

        // Act: Push to host
        var result = await _syncService.PushToHostAsync(_mirrorDir, 301);

        // Assert
        Assert.True(result.Success);
        Assert.False(result.FallbackUsed);
        Assert.Equal("feature/task-301", result.BranchPushed);
        Assert.Null(result.WarningMessage);
        Assert.Empty(_alertNotifier.Alerts);

        // Host working tree should have been updated via updateInstead
        Assert.True(File.Exists(Path.Combine(_hostRepo.RepositoryPath, "agent_solution.cs")));
        var hostLog = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["log", "-1", "--pretty=%B"]);
        Assert.Contains("Agent commit from mirror", hostLog.StandardOutput);
    }

    [Fact]
    public async Task PushToHostAsync_DirtyHostWorkingTree_TriggersFallbackToNcfBranchAndAlert()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Host creates tracked file and branch
        _hostRepo.CreateFile("shared_model.cs", "public class Model { public int V1; }");
        _hostRepo.CommitAll("Add shared model");

        // Host checks out feature/task-302
        await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["checkout", "-B", "feature/task-302"]);

        // Mirror checks out feature/task-302 and commits changes to shared_model.cs
        await _runner.ExecuteAsync(_mirrorDir, ["fetch", "host-origin", "feature/task-302"]);
        await _runner.ExecuteAsync(_mirrorDir, ["checkout", "-B", "feature/task-302", "host-origin/feature/task-302"]);
        File.WriteAllText(Path.Combine(_mirrorDir, "shared_model.cs"), "public class Model { public int V1; public int V2; }");
        await _runner.ExecuteAsync(_mirrorDir, ["add", "-A"]);
        await CommitMirrorAsync("Agent modified shared_model");

        // NOW developer introduces UNCOMMITTED changes to shared_model.cs on host (dirty working tree!)
        File.WriteAllText(Path.Combine(_hostRepo.RepositoryPath, "shared_model.cs"), "public class Model { /* DIRTY DEVELOPER EDITS */ }");

        // Act: Mirror attempts to push to host
        var result = await _syncService.PushToHostAsync(_mirrorDir, 302);

        // Assert: Push must catch updateInstead rejection and fallback to feature/task-302-ncf
        Assert.True(result.Success);
        Assert.True(result.FallbackUsed);
        Assert.Equal("feature/task-302-ncf", result.BranchPushed);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("feature/task-302-ncf", result.WarningMessage);

        // Verify alert was raised
        Assert.Single(_alertNotifier.Alerts);
        Assert.Contains("feature/task-302-ncf", _alertNotifier.Alerts[0].Message);

        // Verify that host now has the fallback branch refs/heads/feature/task-302-ncf with agent's commit
        var hostBranchLog = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["log", "feature/task-302-ncf", "-1", "--pretty=%B"]);
        Assert.Contains("Agent modified shared_model", hostBranchLog.StandardOutput);

        // Developer's uncommitted edits on host remain intact and were NOT overwritten
        Assert.Contains("DIRTY DEVELOPER EDITS", File.ReadAllText(Path.Combine(_hostRepo.RepositoryPath, "shared_model.cs")));
    }

    [Fact]
    public async Task PushToHostAsync_WhenLocalBranchDoesNotExist_SkipsCleanlyWithoutFallbackAlertOrWarningLogs()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);
        var recordingLogger = new RecordingLogger<GitMirrorSyncService>();
        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var sut = new GitMirrorSyncService(
            _runner,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance),
            recordingLogger);

        // Act: branch feature/task-323 does not exist locally yet
        var result = await sut.PushToHostAsync(_mirrorDir, 323);

        // Assert
        Assert.True(result.Success);
        Assert.False(result.FallbackUsed);
        Assert.Equal(string.Empty, result.BranchPushed);
        Assert.Null(result.WarningMessage);
        Assert.Empty(_alertNotifier.Alerts);
        Assert.DoesNotContain(recordingLogger.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Contains(recordingLogger.Entries, e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Debug &&
            e.Message.Contains("feature/task-323", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PushToHostAsync_WhenBranchExistenceCheckThrowsUnexpectedError_PropagatesException()
    {
        // Arrange
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                _mirrorDir,
                It.Is<IEnumerable<string>>(a => a.Contains("for-each-ref")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitCommandException(
                _mirrorDir,
                ["for-each-ref", "--format=%(refname:short)", "refs/heads/feature/task-404"],
                128,
                string.Empty,
                "fatal: not a git repository"));

        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance);

        // Act & Assert
        var ex = await Assert.ThrowsAsync<GitCommandException>(() => sut.PushToHostAsync(_mirrorDir, 404));
        Assert.Contains("not a git repository", ex.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_alertNotifier.Alerts);
    }

    [Fact]
    public async Task PushToHostAsync_WhenBranchExistenceCheckReturnsNonZeroExitCode_ThrowsGitCommandException()
    {
        // Arrange
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                _mirrorDir,
                It.Is<IEnumerable<string>>(a => a.Contains("for-each-ref")),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(128, string.Empty, "fatal: corrupt refs", TimeSpan.Zero));

        var wslMetadata = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            _alertNotifier,
            pathResolver,
            wslMetadata,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            Mock.Of<IProcessRunner>(),
            NullLogger<GitMirrorSyncService>.Instance);

        // Act & Assert
        var ex = await Assert.ThrowsAsync<GitCommandException>(() => sut.PushToHostAsync(_mirrorDir, 405));
        Assert.Equal(128, ex.ExitCode);
        Assert.Contains("corrupt refs", ex.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_alertNotifier.Alerts);
    }

    [Fact]
    public async Task PushBaseBranchToHostAsync_CleanWorkingTree_PushesBaseBranchDirectly()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Mirror commits a new squash change on main
        await _runner.ExecuteAsync(_mirrorDir, ["checkout", "main"]);
        var featureFile = Path.Combine(_mirrorDir, "squash_feature.txt");
        await File.WriteAllTextAsync(featureFile, "Squashed feature implementation");
        await _runner.ExecuteAsync(_mirrorDir, ["add", "-A"]);
        await CommitMirrorAsync("Squash: ForgeTask #500 feature complete");

        // Act
        var result = await _syncService.PushBaseBranchToHostAsync(_mirrorDir, "main");

        // Assert
        Assert.True(result.Success);
        Assert.False(result.FallbackUsed);
        Assert.Equal("main", result.BranchPushed);
        Assert.Null(result.WarningMessage);

        // Verify host repo main branch received commit
        var hostLog = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["log", "main", "-1", "--pretty=%B"]);
        Assert.Contains("Squash: ForgeTask #500 feature complete", hostLog.StandardOutput);
    }

    [Fact]
    public async Task PushBaseBranchToHostAsync_DirtyWorkingTreeOnHost_FallsBackToNcfBranchAndAlerts()
    {
        // Arrange
        await _syncService.InitializeMirrorAsync(_workspace, _mirrorDir);

        // Create tracked file on host and mirror
        _hostRepo.CreateFile("base_tracked.txt", "Original base line");
        _hostRepo.CommitAll("Add base tracked file");

        // Fetch to mirror and make commit
        await _runner.ExecuteAsync(_mirrorDir, ["fetch", "host-origin", "main"]);
        await _runner.ExecuteAsync(_mirrorDir, ["checkout", "main"]);
        await _runner.ExecuteAsync(_mirrorDir, ["reset", "--hard", "host-origin/main"]);
        await File.AppendAllTextAsync(Path.Combine(_mirrorDir, "base_tracked.txt"), "\nAgent added line");
        await _runner.ExecuteAsync(_mirrorDir, ["add", "-A"]);
        await CommitMirrorAsync("Agent base branch update");

        // Introduce uncommitted edits on host main
        await File.AppendAllTextAsync(Path.Combine(_hostRepo.RepositoryPath, "base_tracked.txt"), "\nDeveloper dirty edit on main");

        // Act
        var result = await _syncService.PushBaseBranchToHostAsync(_mirrorDir, "main");

        // Assert
        Assert.True(result.Success);
        Assert.True(result.FallbackUsed);
        Assert.Equal("main-ncf", result.BranchPushed);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("main-ncf", result.WarningMessage);

        // Verify alert was sent
        Assert.Single(_alertNotifier.Alerts);
        Assert.Contains("main-ncf", _alertNotifier.Alerts[0].Message);

        // Verify fallback branch exists on host with agent's commit
        var hostBranchLog = await _runner.ExecuteAsync(_hostRepo.RepositoryPath, ["log", "main-ncf", "-1", "--pretty=%B"]);
        Assert.Contains("Agent base branch update", hostBranchLog.StandardOutput);
    }

    [Fact]
    public async Task PullFromHostAsync_WhenWorktreeMetadataContainsContainerPaths_RepairsMetadataAndFetchesSuccessfully()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_mirror_sanitize_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var worktreeDir = Path.Combine(tempRoot, "task-171");

        try
        {
            await _syncService.InitializeMirrorAsync(_workspace, cloneDir);
            await _runner.ExecuteAsync(cloneDir, ["worktree", "add", "-b", "feature/task-171", worktreeDir, "main"]);

            var adminDir = Path.Combine(cloneDir, ".git", "worktrees", "task-171");
            var gitDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.GitDirFileName);
            var commonDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.CommonDirFileName);
            var lockedFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.LockedFileName);

            await File.WriteAllTextAsync(gitDirFile, "/workspace/task-171/.git\n");
            await File.WriteAllTextAsync(commonDirFile, "/workspace/clone/.git\n");
            if (File.Exists(lockedFile))
            {
                File.Delete(lockedFile);
            }

            _hostRepo.CreateFile("after_poison.txt", "new commit");
            _hostRepo.CommitAll("Host commit after poison");

            await _syncService.PullFromHostAsync(cloneDir, "main");

            var logResult = await _runner.ExecuteAsync(cloneDir, ["log", "host-origin/main", "-1", "--pretty=%B"]);
            Assert.Contains("Host commit after poison", logResult.StandardOutput);
            Assert.Equal("../..", (await File.ReadAllTextAsync(commonDirFile)).Trim());
            Assert.False(GitWorktreeMetadataSanitizer.IsContainerVirtualPath(await File.ReadAllTextAsync(gitDirFile)));
            Assert.True(File.Exists(lockedFile));
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(tempRoot);
        }
    }

    private Task CommitMirrorAsync(string message) =>
        _runner.ExecuteAsync(_mirrorDir, ["-c", "user.name=Test Agent", "-c", "user.email=agent@test.local", "commit", "-m", message, "--no-verify"]);

    public void Dispose()
    {
        _hostRepo.Dispose();
        TestGitRepository.DeleteDirectorySafe(_mirrorDir);
    }

    private class TestAlertNotifier : IGitAlertNotifier
    {
        public List<(string Title, string Message)> Alerts { get; } = new();

        public Task NotifyAlertAsync(string title, string message, CancellationToken cancellationToken = default)
        {
            Alerts.Add((title, message));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
