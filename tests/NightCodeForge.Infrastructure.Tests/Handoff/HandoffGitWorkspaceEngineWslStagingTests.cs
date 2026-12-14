using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Tests.Git;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public sealed class HandoffGitWorkspaceEngineWslStagingTests : IDisposable
{
    private readonly string _tempRoot;

    public HandoffGitWorkspaceEngineWslStagingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf_wsl_stage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        TestGitRepository.DeleteDirectorySafe(_tempRoot);
    }

    private static HandoffGitWorkspaceEngine CreateEngine(
        IGitCliRunner? gitCliRunner = null,
        IWorkspacePathResolver? pathResolver = null,
        IWslMetadataService? wslMetadataService = null)
    {
        if (wslMetadataService == null)
        {
            var wslMock = new Mock<IWslMetadataService>();
            wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
            wslMock.Setup(w => w.GetDefaultUserName()).Returns("julien");
            wslMock.Setup(w => w.GetDefaultUserName(It.IsAny<string>())).Returns("julien");
            wslMetadataService = wslMock.Object;
        }

        return new HandoffGitWorkspaceEngine(
            gitCliRunner ?? Mock.Of<IGitCliRunner>(),
            pathResolver ?? Mock.Of<IWorkspacePathResolver>(),
            wslMetadataService,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);
    }

    [Fact]
    public void ShouldStageInWsl_DetectsCrossFilesystemWindowsToWslTransfers()
    {
        var engine = CreateEngine();
        engine.IsWindowsOverride = true;

        Assert.True(engine.ShouldStageInWsl(@"\\wsl.localhost\Ubuntu-24.04\home\julien\.nightcodeforge\wks\1\clone", @"C:\Temp\clone.bundle"));
        Assert.True(engine.ShouldStageInWsl(@"\\wsl$\Debian\home\dev\repo", @"C:\Temp\staged.patch"));
        Assert.True(engine.ShouldStageInWsl("/home/julien/repo", @"C:\Temp\host.bundle"));

        Assert.False(engine.ShouldStageInWsl(@"C:\Repos\MyApp", @"C:\Temp\host.bundle"));
        Assert.False(engine.ShouldStageInWsl(@"\\wsl.localhost\Ubuntu-24.04\home\julien\repo", "/tmp/already-in-wsl.bundle"));

        engine.IsWindowsOverride = false;
        Assert.False(engine.ShouldStageInWsl("/home/julien/repo", @"C:\Temp\host.bundle"));
    }

    [Fact]
    public void ResolveWslStagingPaths_UsesRepoDistroAndUncPrefixOrDefaultDistro()
    {
        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
        var engine = CreateEngine(wslMetadataService: wslMock.Object);

        var (localhostHost, localhostArg) = engine.ResolveWslStagingPaths(
            @"\\wsl.localhost\Ubuntu-22.04\home\julien\.nightcodeforge\wks\1\clone",
            @"C:\Temp\clone.bundle");
        Assert.StartsWith(@"\\wsl.localhost\Ubuntu-22.04\tmp\ncf-handoff-", localhostHost, StringComparison.Ordinal);
        Assert.EndsWith(".bundle", localhostHost, StringComparison.Ordinal);
        Assert.StartsWith("/tmp/ncf-handoff-", localhostArg, StringComparison.Ordinal);
        Assert.EndsWith(".bundle", localhostArg, StringComparison.Ordinal);
        var localhostFileName = localhostHost[(localhostHost.LastIndexOf('\\') + 1)..];
        Assert.Equal(localhostFileName, localhostArg["/tmp/".Length..]);

        var (legacyHost, legacyArg) = engine.ResolveWslStagingPaths(
            @"\\wsl$\Debian\home\dev\repo",
            @"C:\Temp\staged.patch");
        Assert.StartsWith(@"\\wsl$\Debian\tmp\ncf-handoff-", legacyHost, StringComparison.Ordinal);
        Assert.EndsWith(".patch", legacyHost, StringComparison.Ordinal);
        Assert.StartsWith("/tmp/ncf-handoff-", legacyArg, StringComparison.Ordinal);
        Assert.EndsWith(".patch", legacyArg, StringComparison.Ordinal);

        var (posixHost, posixArg) = engine.ResolveWslStagingPaths(
            "/home/julien/repo",
            @"C:\Temp\host.bundle");
        Assert.StartsWith(@"\\wsl.localhost\Ubuntu-24.04\tmp\ncf-handoff-", posixHost, StringComparison.Ordinal);
        Assert.StartsWith("/tmp/ncf-handoff-", posixArg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteWithStagedInputFileAsync_CopiesFileForActionAndDeletesOnCompletion()
    {
        var engine = CreateEngine();
        engine.IsWindowsOverride = true;

        var stagingDir = Path.Combine(_tempRoot, "wsl-tmp");
        var stagedHostPath = Path.Combine(stagingDir, "ncf-handoff-input.bundle");
        const string expectedGitArg = "/tmp/ncf-handoff-input.bundle";
        engine.WslStagingPathFactoryOverride = (_, _) => (stagedHostPath, expectedGitArg);
        engine.ShouldStageInWslOverride = (repo, _) => WslPathConverter.IsWslPath(repo);

        var sourceBundlePath = Path.Combine(_tempRoot, "clone.bundle");
        var payload = new byte[] { 1, 2, 3, 4, 5, 42, 99 };
        await File.WriteAllBytesAsync(sourceBundlePath, payload);

        string? capturedArg = null;
        byte[]? bytesSeenDuringAction = null;

        await engine.ExecuteWithStagedInputFileAsync(
            @"\\wsl.localhost\Ubuntu-24.04\home\julien\.nightcodeforge\wks\1\clone",
            sourceBundlePath,
            async arg =>
            {
                capturedArg = arg;
                Assert.True(File.Exists(stagedHostPath));
                bytesSeenDuringAction = await File.ReadAllBytesAsync(stagedHostPath);
            },
            CancellationToken.None);

        Assert.Equal(expectedGitArg, capturedArg);
        Assert.Equal(payload, bytesSeenDuringAction);
        Assert.False(File.Exists(stagedHostPath), "Staged WSL input file should be deleted after action completes.");
    }

    [Fact]
    public async Task ExecuteWithStagedInputFileAsync_CleansUpStagingFileWhenActionThrows()
    {
        var engine = CreateEngine();
        engine.IsWindowsOverride = true;

        var stagedHostPath = Path.Combine(_tempRoot, "wsl-tmp", "ncf-handoff-fail.bundle");
        engine.WslStagingPathFactoryOverride = (_, _) => (stagedHostPath, "/tmp/ncf-handoff-fail.bundle");
        engine.ShouldStageInWslOverride = (repo, _) => WslPathConverter.IsWslPath(repo);

        var sourceBundlePath = Path.Combine(_tempRoot, "clone.bundle");
        await File.WriteAllTextAsync(sourceBundlePath, "bundle-content");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ExecuteWithStagedInputFileAsync(
                @"\\wsl.localhost\Ubuntu-24.04\home\julien\.nightcodeforge\wks\1\clone",
                sourceBundlePath,
                _ =>
                {
                    Assert.True(File.Exists(stagedHostPath));
                    throw new InvalidOperationException("Simulated git fetch failure");
                },
                CancellationToken.None));

        Assert.False(File.Exists(stagedHostPath), "Staged WSL input file must be deleted even when action throws.");
    }

    [Fact]
    public async Task TryCreateGitBundleAsync_FromWslRepo_StagesBundleInWslAndCopiesToWindowsDestination()
    {
        var gitMock = new Mock<IGitCliRunner>();
        var engine = CreateEngine(gitCliRunner: gitMock.Object);
        engine.IsWindowsOverride = true;

        const string wslRepo = @"\\wsl.localhost\Ubuntu-24.04\home\julien\.nightcodeforge\wks\1\clone";
        var stagedHostPath = Path.Combine(_tempRoot, "wsl-tmp", "ncf-handoff-export.bundle");
        const string expectedGitArg = "/tmp/ncf-handoff-export.bundle";
        engine.WslStagingPathFactoryOverride = (_, _) => (stagedHostPath, expectedGitArg);
        engine.ShouldStageInWslOverride = (repo, _) => WslPathConverter.IsWslPath(repo);

        var windowsOutputBundle = Path.Combine(_tempRoot, "staging", "clone.bundle");
        var expectedBundleBytes = new byte[] { 0x23, 0x20, 0x76, 0x32, 0x20, 0x67, 0x69, 0x74 };

        gitMock.Setup(g => g.ExecuteAsync(
                wslRepo,
                It.Is<IEnumerable<string>>(a => a.SequenceEqual(new[] { "rev-parse", "-q", "--verify", "HEAD" })),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "abc123\n", string.Empty, TimeSpan.Zero));

        string[]? capturedBundleArgs = null;
        int? capturedTimeout = null;
        gitMock.Setup(g => g.ExecuteAsync(
                wslRepo,
                It.Is<IEnumerable<string>>(a => a.FirstOrDefault() == "bundle"),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<string>, int?, CancellationToken>((_, args, timeout, _) =>
            {
                capturedBundleArgs = args.ToArray();
                capturedTimeout = timeout;
                Directory.CreateDirectory(Path.GetDirectoryName(stagedHostPath)!);
                File.WriteAllBytes(stagedHostPath, expectedBundleBytes);
            })
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var created = await engine.TryCreateGitBundleAsync(wslRepo, windowsOutputBundle, null, CancellationToken.None);

        Assert.True(created);
        Assert.NotNull(capturedBundleArgs);
        Assert.Equal(["bundle", "create", expectedGitArg, "--all", "HEAD"], capturedBundleArgs);
        Assert.Equal(HandoffConstants.GitBundleOperationTimeoutSeconds, capturedTimeout);
        Assert.True(File.Exists(windowsOutputBundle));
        Assert.Equal(expectedBundleBytes, await File.ReadAllBytesAsync(windowsOutputBundle));
        Assert.False(File.Exists(stagedHostPath), "Staged WSL output bundle must be deleted after copying to Windows.");
    }

    [Fact]
    public async Task RestoreWorkspacePayloadAsync_ReinitializesAbortedUnbornCloneWithReadOnlyTempPack()
    {
        using var sourceRepo = new TestGitRepository("main");
        sourceRepo.CreateFile("README.md", "hello\n");
        sourceRepo.CommitAll("Initial commit");
        sourceRepo.RunGit("checkout -b feature/task-1");
        sourceRepo.CreateFile("feature.txt", "wip\n");
        sourceRepo.CommitAll("WIP commit");
        sourceRepo.RunGit("checkout main");

        var wksRoot = Path.Combine(_tempRoot, "wks");
        var sourceCloneDir = Path.Combine(wksRoot, "1", "clone");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceCloneDir)!);
        sourceRepo.RunGit($"clone \"{sourceRepo.RepositoryPath}\" \"{sourceCloneDir}\"", Path.GetDirectoryName(sourceCloneDir)!);
        sourceRepo.RunGit("checkout -b feature/task-1 origin/feature/task-1", sourceCloneDir);
        sourceRepo.RunGit("checkout main", sourceCloneDir);

        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
        wslMeta.Setup(w => w.GetDefaultUserName()).Returns("julien");

        var pathResolver = new TestPathResolver(wksRoot);
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var gitRunner = new GitCliRunner(processRunner, pathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);
        var engine = new HandoffGitWorkspaceEngine(
            gitRunner,
            pathResolver,
            wslMeta.Object,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);

        var stagingDir = Path.Combine(_tempRoot, "export-ws");
        var sourceWorkspace = new Workspace
        {
            Id = 1,
            Uid = Guid.NewGuid(),
            Name = "TestRepo",
            RepositoryPath = sourceRepo.RepositoryPath,
            DefaultBaseBranch = "main"
        };

        var wsManifest = await engine.ExportWorkspacePayloadAsync(
            sourceWorkspace,
            [],
            HandoffDirtyTreePolicy.CommittedOnly,
            stagingDir,
            deltaFilter: null);

        Assert.True(wsManifest.HasHostGitBundle);
        Assert.True(wsManifest.HasCloneGitBundle);

        // Prepare target machine with an aborted/unborn clone containing a read-only tmp_pack_* file
        var targetHostRepo = Path.Combine(_tempRoot, "target-host");
        var targetWksRoot = Path.Combine(_tempRoot, "target-wks");
        var targetCloneDir = Path.Combine(targetWksRoot, "1", "clone");
        Directory.CreateDirectory(targetCloneDir);
        sourceRepo.RunGit("init", targetCloneDir);

        var leftoverPackPath = Path.Combine(targetCloneDir, ".git", "objects", "pack", "tmp_pack_leftover");
        Directory.CreateDirectory(Path.GetDirectoryName(leftoverPackPath)!);
        await File.WriteAllBytesAsync(leftoverPackPath, [1, 2, 3]);
        File.SetAttributes(leftoverPackPath, FileAttributes.ReadOnly);

        var targetPathResolver = new TestPathResolver(targetWksRoot);
        var targetGitRunner = new GitCliRunner(processRunner, targetPathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);
        var targetEngine = new HandoffGitWorkspaceEngine(
            targetGitRunner,
            targetPathResolver,
            wslMeta.Object,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);

        var binding = new WorkspaceMachineBinding
        {
            RepositoryPath = targetHostRepo,
            UseWslForContainers = false
        };

        await targetEngine.RestoreWorkspacePayloadAsync(
            wsManifest,
            binding,
            workspaceId: 1,
            extractedWorkspaceDir: stagingDir,
            allowDirtyTargetOverwrite: false);

        Assert.False(File.Exists(leftoverPackPath), "Stale read-only tmp_pack file from aborted import should be removed.");

        var branches = await targetGitRunner.ExecuteAsync(targetCloneDir, ["for-each-ref", "--format=%(refname:short)", "refs/heads"]);
        Assert.Contains("main", branches.StandardOutput);
        Assert.Contains("feature/task-1", branches.StandardOutput);
    }

    [Fact]
    public async Task RestoreWorkspacePayloadAsync_WhenBundleBranchMatchesGitInitDefaultBranch_SucceedsWithCleanWorkingTree()
    {
        using var sourceRepo = new TestGitRepository("master");
        sourceRepo.CreateFile("app/Program.cs", "Console.WriteLine(\"master\");\n");
        sourceRepo.CommitAll("Initial master commit");
        sourceRepo.RunGit("checkout -b main");
        sourceRepo.CreateFile("app/MainOnly.cs", "class MainOnly {}\n");
        sourceRepo.CommitAll("Main branch commit");
        sourceRepo.RunGit("checkout master");

        var wksRoot = Path.Combine(_tempRoot, "wks");
        var sourceCloneDir = Path.Combine(wksRoot, "1", "clone");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceCloneDir)!);
        sourceRepo.RunGit($"clone \"{sourceRepo.RepositoryPath}\" \"{sourceCloneDir}\"", Path.GetDirectoryName(sourceCloneDir)!);
        sourceRepo.RunGit("checkout -b main origin/main", sourceCloneDir);
        sourceRepo.RunGit("checkout master", sourceCloneDir);

        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
        wslMeta.Setup(w => w.GetDefaultUserName()).Returns("julien");

        var pathResolver = new TestPathResolver(wksRoot);
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var gitRunner = new GitCliRunner(processRunner, pathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);
        var engine = new HandoffGitWorkspaceEngine(
            gitRunner,
            pathResolver,
            wslMeta.Object,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);

        var stagingDir = Path.Combine(_tempRoot, "export-default-branch");
        var sourceWorkspace = new Workspace
        {
            Id = 1,
            Uid = Guid.NewGuid(),
            Name = "ComicGenCLI",
            RepositoryPath = sourceRepo.RepositoryPath,
            DefaultBaseBranch = "master"
        };

        var wsManifest = await engine.ExportWorkspacePayloadAsync(
            sourceWorkspace,
            [],
            HandoffDirtyTreePolicy.CommittedOnly,
            stagingDir,
            deltaFilter: null);

        Assert.True(wsManifest.HasHostGitBundle);
        Assert.True(wsManifest.HasCloneGitBundle);

        var targetHostRepo = Path.Combine(_tempRoot, "target-host-fresh");
        var targetWksRoot = Path.Combine(_tempRoot, "target-wks-fresh");
        var targetCloneDir = Path.Combine(targetWksRoot, "1", "clone");

        var targetPathResolver = new TestPathResolver(targetWksRoot);
        var targetGitRunner = new GitCliRunner(processRunner, targetPathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);
        var targetEngine = new HandoffGitWorkspaceEngine(
            targetGitRunner,
            targetPathResolver,
            wslMeta.Object,
            NullLogger<HandoffGitWorkspaceEngine>.Instance);

        var binding = new WorkspaceMachineBinding
        {
            RepositoryPath = targetHostRepo,
            UseWslForContainers = false
        };

        await targetEngine.RestoreWorkspacePayloadAsync(
            wsManifest,
            binding,
            workspaceId: 1,
            extractedWorkspaceDir: stagingDir,
            allowDirtyTargetOverwrite: false);

        Assert.True(File.Exists(Path.Combine(targetHostRepo, "app", "Program.cs")));
        Assert.True(File.Exists(Path.Combine(targetCloneDir, "app", "Program.cs")));

        var hostStatus = await targetGitRunner.ExecuteAsync(targetHostRepo, ["status", "--porcelain"]);
        Assert.True(string.IsNullOrWhiteSpace(hostStatus.StandardOutput), $"Expected clean target host tree, got: {hostStatus.StandardOutput}");

        var cloneStatus = await targetGitRunner.ExecuteAsync(targetCloneDir, ["status", "--porcelain"]);
        Assert.True(string.IsNullOrWhiteSpace(cloneStatus.StandardOutput), $"Expected clean target clone tree, got: {cloneStatus.StandardOutput}");

        var hostHead = await targetGitRunner.ExecuteAsync(targetHostRepo, ["symbolic-ref", "-q", "HEAD"]);
        Assert.Equal("refs/heads/master", hostHead.StandardOutput.Trim());

        var cloneHead = await targetGitRunner.ExecuteAsync(targetCloneDir, ["symbolic-ref", "-q", "HEAD"]);
        Assert.Equal("refs/heads/master", cloneHead.StandardOutput.Trim());
    }

    private sealed class TestPathResolver : IWorkspacePathResolver
    {
        private readonly string _wksRoot;

        public TestPathResolver(string wksRoot) => _wksRoot = wksRoot;

        public string GetAgentWorkspaceRootPath(int workspaceId) => Path.Combine(_wksRoot, workspaceId.ToString());
        public string GetAgentWorkingClonePath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "clone");
        public string GetAgentWorktreePath(int workspaceId, int taskId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), $"task-{taskId}");
        public string GetAttachmentsPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "attachments");
        public string GetWorkspaceMemoryPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "memory");
        public string GetHostRemoteUrl(string repositoryPath) => repositoryPath;
        public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath) => relativeOrContainerPath;
        public string GetWslDistributionName() => "Ubuntu-24.04";
        public string GetWslUserName() => "julien";
        public string ToHostPath(string path) => path;
        public string ToHostPath(string path, string? wslDistribution) => path;
    }
}
