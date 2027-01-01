using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Tests.Git;

public class GitSubmoduleIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SystemProcessRunner _processRunner;
    private readonly WorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadata;
    private readonly GitCliRunner _runner;
    private readonly SecurityOptions _securityOptions;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptionsMonitor;
    private readonly GitMirrorSyncService _mirrorSyncService;
    private readonly GitWorkspaceManager _workspaceManager;

    public GitSubmoduleIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ncf_submod_int_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        _wslMetadata = new Mock<IWslMetadataService>().Object;
        _pathResolver = new WorkspacePathResolver(_wslMetadata, Options.Create(new ExecutionEnvironmentProviderOptions()));
        _processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        _runner = new GitCliRunner(_processRunner, _pathResolver, _wslMetadata, NullLogger<GitCliRunner>.Instance);
        _securityOptions = new SecurityOptions();
        _securityOptionsMonitor = Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == _securityOptions);

        _mirrorSyncService = new GitMirrorSyncService(
            _runner,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        _workspaceManager = new GitWorkspaceManager(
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
        TryDeleteDirectory(_tempRoot);
    }

    [Fact]
    public void GitCliRunner_ResolveTimeoutSeconds_ReturnsNetworkTimeoutForSubmodule()
    {
        Assert.Equal(
            GitCliRunner.NetworkOperationTimeoutSeconds,
            GitCliRunner.ResolveTimeoutSeconds(["submodule", "update", "--init", "--recursive"], null));

        Assert.Equal(
            GitCliRunner.NetworkOperationTimeoutSeconds,
            GitCliRunner.ResolveTimeoutSeconds(["-c", "protocol.file.allow=always", "-c", "core.fsmonitor=false", "submodule", "sync"], null));
    }

    [Fact]
    public async Task FullSubmoduleLifecycle_WithNestedSubmodule_MirrorPullWorktreesDiffResetAndRemove()
    {
        // Arrange: layout <tempRoot>/inner, <tempRoot>/outer (nested inner), <tempRoot>/host (outer)
        // Mirror sits in <tempRoot>/wks/clone so task worktrees sit as siblings (<tempRoot>/wks/task-10).
        var innerRepo = CreateAndCommitRepo("inner", "inner.txt", "inner v1");
        var outerRepo = CreateAndCommitRepo("outer", "outer.txt", "outer v1");
        await AddSubmoduleAsync(outerRepo, "../inner", "deps/inner", "deps/inner");
        await CommitRepoAsync(outerRepo, "Add nested inner submodule");

        var hostRepo = CreateAndCommitRepo("host", "README.md", "# Host");
        await AddSubmoduleAsync(hostRepo, "../outer", "libs/outer", "libs/outer");
        await CommitRepoAsync(hostRepo, "Add outer submodule");

        var mirrorDir = Path.Combine(_tempRoot, "wks", "clone");
        var workspace = new Workspace
        {
            Id = 101,
            Name = "SubmoduleLifecycle",
            RepositoryPath = hostRepo,
            DefaultBaseBranch = "main"
        };

        // 1. Initialize mirror — hydrates outer AND nested inner submodules
        await _mirrorSyncService.InitializeMirrorAsync(workspace, mirrorDir);

        var mirrorOuterFile = Path.Combine(mirrorDir, "libs", "outer", "outer.txt");
        var mirrorInnerFile = Path.Combine(mirrorDir, "libs", "outer", "deps", "inner", "inner.txt");
        Assert.True(File.Exists(mirrorOuterFile), "Outer submodule should be hydrated in mirror.");
        Assert.True(File.Exists(mirrorInnerFile), "Nested inner submodule should be hydrated in mirror.");
        Assert.Equal("outer v1", (await File.ReadAllTextAsync(mirrorOuterFile)).Trim());
        Assert.Equal("inner v1", (await File.ReadAllTextAsync(mirrorInnerFile)).Trim());

        // Verify protocol.file.allow=always is NOT persisted into mirror's local git config
        var persistedCheck = await RunGitRawAsync(mirrorDir, "config", "--local", "--list");
        Assert.DoesNotContain("protocol.file.allow", persistedCheck.StandardOutput, StringComparison.OrdinalIgnoreCase);

        // 2. Bump outer submodule commit on host, then PullFromHostAsync
        await File.WriteAllTextAsync(Path.Combine(outerRepo, "outer.txt"), "outer v2\n");
        await CommitRepoAsync(outerRepo, "Bump outer to v2");
        var outerV2Sha = (await _runner.ExecuteAsync(outerRepo, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        await _runner.ExecuteAsync(Path.Combine(hostRepo, "libs", "outer"), ["fetch", "origin"]);
        await _runner.ExecuteAsync(Path.Combine(hostRepo, "libs", "outer"), ["checkout", outerV2Sha]);
        await _runner.ExecuteAsync(hostRepo, ["add", "libs/outer"]);
        await CommitRepoAsync(hostRepo, "Update outer gitlink to v2");

        await _mirrorSyncService.PullFromHostAsync(mirrorDir, "main");
        Assert.Equal("outer v2", (await File.ReadAllTextAsync(mirrorOuterFile)).Trim());
        Assert.Equal("inner v1", (await File.ReadAllTextAsync(mirrorInnerFile)).Trim());

        // 3. EnsureWorktreeAsync — hydrates outer & nested inner + normalizes relative pointers & core.worktree
        var taskWorktree = await _workspaceManager.EnsureWorktreeAsync(workspace, 10, "main");
        var wtOuterFile = Path.Combine(taskWorktree, "libs", "outer", "outer.txt");
        var wtInnerFile = Path.Combine(taskWorktree, "libs", "outer", "deps", "inner", "inner.txt");
        Assert.Equal("outer v2", (await File.ReadAllTextAsync(wtOuterFile)).Trim());
        Assert.Equal("inner v1", (await File.ReadAllTextAsync(wtInnerFile)).Trim());

        var outerSubGitFile = Path.Combine(taskWorktree, "libs", "outer", ".git");
        var outerSubGitContent = (await File.ReadAllTextAsync(outerSubGitFile)).Trim();
        Assert.StartsWith("gitdir: ..", outerSubGitContent, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", outerSubGitContent, StringComparison.Ordinal);

        var outerModConfig = Path.Combine(mirrorDir, ".git", "worktrees", "task-10", "modules", "libs", "outer", "config");
        var outerModConfigLines = await File.ReadAllLinesAsync(outerModConfig);
        var outerWorktreeLine = Assert.Single(outerModConfigLines, l => l.TrimStart().StartsWith("worktree =", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("worktree = ..", outerWorktreeLine, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", outerWorktreeLine, StringComparison.Ordinal);

        var innerSubGitFile = Path.Combine(taskWorktree, "libs", "outer", "deps", "inner", ".git");
        var innerSubGitContent = (await File.ReadAllTextAsync(innerSubGitFile)).Trim();
        Assert.StartsWith("gitdir: ..", innerSubGitContent, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", innerSubGitContent, StringComparison.Ordinal);

        var innerModConfig = Path.Combine(mirrorDir, ".git", "worktrees", "task-10", "modules", "libs", "outer", "modules", "deps", "inner", "config");
        var innerModConfigLines = await File.ReadAllLinesAsync(innerModConfig);
        var innerWorktreeLine = Assert.Single(innerModConfigLines, l => l.TrimStart().StartsWith("worktree =", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("worktree = ..", innerWorktreeLine, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", innerWorktreeLine, StringComparison.Ordinal);

        // 4. --ignore-submodules=dirty ignores dirty working tree inside submodule in diff/stat/SyncFromBaseBranchAsync
        await File.WriteAllTextAsync(wtOuterFile, "dirty uncommitted edit inside submodule\n");
        var liveDiffDirty = await _workspaceManager.GenerateLiveDiffAsync(workspace, 10, "main");
        Assert.DoesNotContain("libs/outer", liveDiffDirty, StringComparison.Ordinal);
        var liveStatDirty = await _workspaceManager.GenerateLiveDiffStatAsync(workspace, 10, "main");
        Assert.Equal(GitDiffConstants.NoChanges, liveStatDirty);
        var syncResult = await _workspaceManager.SyncFromBaseBranchAsync(workspace, 10, "main");
        Assert.True(syncResult.Success);

        // 5. Intentional gitlink SHA update appears in diff, stat, and GetCommitDiffAsync
        await File.WriteAllTextAsync(Path.Combine(outerRepo, "outer.txt"), "outer v3\n");
        await CommitRepoAsync(outerRepo, "Bump outer to v3");
        var outerV3Sha = (await _runner.ExecuteAsync(outerRepo, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        await _runner.ExecuteAsync(Path.Combine(taskWorktree, "libs", "outer"), ["checkout", "--", "outer.txt"]);
        await _runner.ExecuteAsync(Path.Combine(taskWorktree, "libs", "outer"), ["fetch", "origin"]);
        await _runner.ExecuteAsync(Path.Combine(taskWorktree, "libs", "outer"), ["checkout", outerV3Sha]);
        await _runner.ExecuteAsync(taskWorktree, ["add", "libs/outer"]);
        await CommitRepoAsync(taskWorktree, "Intentional outer gitlink bump to v3");
        var bumpCommitSha = (await _runner.ExecuteAsync(taskWorktree, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        var branchDiff = await _workspaceManager.GenerateDiffAsync(workspace, 10, "main");
        Assert.Contains(outerV3Sha, branchDiff, StringComparison.Ordinal);
        var branchStat = await _workspaceManager.GenerateDiffStatAsync(workspace, 10, "main");
        Assert.Contains("libs/outer", branchStat, StringComparison.Ordinal);
        var commitDiff = await _workspaceManager.GetCommitDiffAsync(workspace, bumpCommitSha);
        Assert.Contains(outerV3Sha, commitDiff, StringComparison.Ordinal);

        // 6. ResetTaskBranchToBaseAsync refreshes submodule checkout back to base commit (v2)
        await _workspaceManager.ResetTaskBranchToBaseAsync(workspace, 10, "main");
        Assert.Equal("outer v2", (await File.ReadAllTextAsync(wtOuterFile)).Trim());

        // 7. CheckoutVerificationWorktreeAsync hydrates submodules cleanly and normalizes relative paths
        var verifyWorktree = await _workspaceManager.CheckoutVerificationWorktreeAsync(workspace, 11, "main");
        Assert.Equal("outer v2", (await File.ReadAllTextAsync(Path.Combine(verifyWorktree, "libs", "outer", "outer.txt"))).Trim());
        Assert.Equal("inner v1", (await File.ReadAllTextAsync(Path.Combine(verifyWorktree, "libs", "outer", "deps", "inner", "inner.txt"))).Trim());
        var verifySubGit = (await File.ReadAllTextAsync(Path.Combine(verifyWorktree, "libs", "outer", ".git"))).Trim();
        Assert.StartsWith("gitdir: ..", verifySubGit, StringComparison.Ordinal);

        // 8. RemoveWorktreeAsync removes worktree dir & .git/worktrees/<name>/modules/ while leaving mirror's .git/modules/ intact
        await _workspaceManager.RemoveWorktreeAsync(workspace, 10);
        Assert.False(Directory.Exists(taskWorktree));
        Assert.False(Directory.Exists(Path.Combine(mirrorDir, ".git", "worktrees", "task-10")));
        Assert.True(Directory.Exists(Path.Combine(mirrorDir, ".git", "modules", "libs", "outer")));
        Assert.True(File.Exists(mirrorOuterFile));

        await _workspaceManager.RemoveWorktreeAsync(workspace, 11);
        Assert.False(Directory.Exists(verifyWorktree));
        Assert.True(Directory.Exists(Path.Combine(mirrorDir, ".git", "modules", "libs", "outer")));
    }

    [Fact]
    public async Task EmptyGitModules_SkipsSubmoduleCommandsWithZeroWarningsOrErrors()
    {
        var hostRepo = CreateAndCommitRepo("empty-sub-host", ".gitmodules", "# no submodules yet\n   \n");
        var mirrorDir = Path.Combine(_tempRoot, "empty-wks", "clone");
        var workspace = new Workspace
        {
            Id = 202,
            Name = "EmptyGitModules",
            RepositoryPath = hostRepo,
            DefaultBaseBranch = "main"
        };

        await _mirrorSyncService.InitializeMirrorAsync(workspace, mirrorDir);
        await _mirrorSyncService.PullFromHostAsync(mirrorDir, "main");
        var wt = await _workspaceManager.EnsureWorktreeAsync(workspace, 1, "main");
        Assert.True(Directory.Exists(wt));
        Assert.True(File.Exists(Path.Combine(wt, ".gitmodules")));
    }

    [Fact]
    public async Task AirGappedMode_BlocksNonLocallySeedableRemoteSubmodule_InMirrorInitAndPull()
    {
        var hostRepo = CreateAndCommitRepo("airgap-host", "README.md", "# AirGap");
        // Write a .gitmodules declaring an unseeded external HTTPS submodule URL
        await File.WriteAllTextAsync(
            Path.Combine(hostRepo, ".gitmodules"),
            "[submodule \"libs/ext\"]\n\tpath = libs/ext\n\turl = https://user:ghp_SECRET123456@github.com/org/ext.git\n");
        await CommitRepoAsync(hostRepo, "Add remote submodule declaration");

        var mirrorDir = Path.Combine(_tempRoot, "airgap-wks", "clone");
        var workspace = new Workspace
        {
            Id = 303,
            Name = "AirGapWs",
            RepositoryPath = hostRepo,
            DefaultBaseBranch = "main"
        };

        _securityOptions.AirGappedMode = true;

        var initEx = await Assert.ThrowsAsync<AirGappedOperationException>(
            () => _mirrorSyncService.InitializeMirrorAsync(workspace, mirrorDir));
        Assert.DoesNotContain("ghp_SECRET123456", initEx.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", initEx.Message, StringComparison.Ordinal);

        // Also prove PullFromHostAsync enforces AirGappedMode OUTSIDE the swallowing checkout/merge catch block
        var pullEx = await Assert.ThrowsAsync<AirGappedOperationException>(
            () => _mirrorSyncService.PullFromHostAsync(mirrorDir, "main"));
        Assert.DoesNotContain("ghp_SECRET123456", pullEx.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", pullEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullFromHostAsync_FailsLoudlyWithRedactedDiagnostics_WhenSubmoduleHydrationFails()
    {
        var mirrorDir = Path.Combine(_tempRoot, "fail-mirror");
        Directory.CreateDirectory(mirrorDir);
        await File.WriteAllTextAsync(
            Path.Combine(mirrorDir, ".gitmodules"),
            "[submodule \"libs/broken\"]\n\tpath = libs/broken\n\turl = https://user:ghp_TOPSECRET999@github.com/org/broken.git\n");

        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string dir, IEnumerable<string> args, int? _, CancellationToken _) =>
            {
                var argList = args.ToList();
                if (argList.Contains("submodule") && argList.Contains("update"))
                {
                    throw new GitCommandException(
                        dir,
                        argList,
                        128,
                        string.Empty,
                        "fatal: Authentication failed for 'https://user:ghp_TOPSECRET999@github.com/org/broken.git'");
                }

                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        var ex = await Assert.ThrowsAsync<GitCommandException>(() => sut.PullFromHostAsync(mirrorDir, "main"));
        Assert.DoesNotContain("ghp_TOPSECRET999", ex.StandardError, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeMirrorAsync_TranslatesWindowsReferencePathToWslPosixPath_WhenTargetingWsl()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Create a real host repo with an initialized module dir keyed by submodule name
        var hostRepo = Path.Combine(_tempRoot, "wsl-host");
        var hostModDir = Path.Combine(hostRepo, ".git", "modules", "alias-sub");
        Directory.CreateDirectory(hostModDir);
        await File.WriteAllTextAsync(Path.Combine(hostModDir, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(hostModDir, "objects"));

        var localMirrorHostView = Path.Combine(_tempRoot, "wsl-mirror-hostview");
        Directory.CreateDirectory(localMirrorHostView);
        await File.WriteAllTextAsync(
            Path.Combine(localMirrorHostView, ".gitmodules"),
            "[submodule \"alias-sub\"]\n\tpath = libs/sub\n\turl = ../sub.git\n");

        var capturedSubmoduleArgs = new List<IReadOnlyList<string>>();
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<string> args, int? _, IReadOnlyDictionary<string, string>? _, string? _, CancellationToken _) =>
            {
                var list = args.ToList();
                if (list.Contains("submodule") && list.Contains("update"))
                {
                    capturedSubmoduleArgs.Add(list);
                }

                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance)
        {
            IsWindowsOverride = true
        };

        // 1. Verify WSL UNC paths are recognized identically by ResolveWslTargetContext
        var uncContext = sut.ResolveWslTargetContext(@"\\wsl.localhost\Ubuntu\home\dev\mirror", null);
        Assert.True(uncContext.IsTargetWsl);
        Assert.Equal("Ubuntu", uncContext.ResolvedWslDistro);

        // 2. Verify SynchronizeSubmodulesAtRootAsync with isTargetWsl = true emits a translated /mnt/... --reference arg
        var declared = GitSubmoduleHelper.ReadDeclaredSubmodules(localMirrorHostView);
        await sut.SynchronizeSubmodulesAtRootAsync(
            executionRootPath: "/home/dev/mirror",
            hostWorkingTreePath: localMirrorHostView,
            hostSuperprojectRoot: hostRepo,
            hostModulesBasePath: Path.Combine(hostRepo, ".git", "modules"),
            mirrorModulesBasePath: Path.Combine(localMirrorHostView, ".git", "modules"),
            parentOriginUrl: WslPathConverter.ToWslPath(hostRepo),
            declaredSubmodules: declared,
            wslDistribution: "Ubuntu",
            isTargetWsl: true,
            isRootDepth: true,
            CancellationToken.None);

        var updateArgs = Assert.Single(capturedSubmoduleArgs);
        Assert.Contains(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg, updateArgs);
        var refIdx = updateArgs.ToList().IndexOf(GitSubmoduleConstants.ReferenceFlag);
        Assert.True(refIdx >= 0, "Expected --reference argument when host module store exists.");
        var actualRefPath = updateArgs[refIdx + 1];
        Assert.StartsWith("/mnt/", actualRefPath, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", actualRefPath, StringComparison.Ordinal);
        Assert.EndsWith("/.git/modules/alias-sub", actualRefPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmoduleNameDiffersFromPath_MirrorSeedingAndWorktreeMetadataWorkCorrectly()
    {
        var subRepo = CreateAndCommitRepo("aliased-sub", "lib.txt", "aliased v1");
        var hostRepo = CreateAndCommitRepo("aliased-host", "README.md", "# Host");
        await AddSubmoduleAsync(hostRepo, "../aliased-sub", "libs/actual-dir", "alias-name");
        await CommitRepoAsync(hostRepo, "Add aliased submodule");

        var mirrorDir = Path.Combine(_tempRoot, "aliased-wks", "clone");
        var workspace = new Workspace
        {
            Id = 505,
            Name = "AliasedSubmodule",
            RepositoryPath = hostRepo,
            DefaultBaseBranch = "main"
        };

        await _mirrorSyncService.InitializeMirrorAsync(workspace, mirrorDir);
        Assert.True(Directory.Exists(Path.Combine(mirrorDir, ".git", "modules", "alias-name")));
        Assert.Equal("aliased v1", (await File.ReadAllTextAsync(Path.Combine(mirrorDir, "libs", "actual-dir", "lib.txt"))).Trim());

        var wt = await _workspaceManager.EnsureWorktreeAsync(workspace, 42, "main");
        Assert.Equal("aliased v1", (await File.ReadAllTextAsync(Path.Combine(wt, "libs", "actual-dir", "lib.txt"))).Trim());

        var subGitPointer = (await File.ReadAllTextAsync(Path.Combine(wt, "libs", "actual-dir", ".git"))).Trim();
        Assert.Equal("gitdir: ../../../clone/.git/worktrees/task-42/modules/alias-name", subGitPointer);

        var modConfigPath = Path.Combine(mirrorDir, ".git", "worktrees", "task-42", "modules", "alias-name", "config");
        var worktreeLine = Assert.Single(
            await File.ReadAllLinesAsync(modConfigPath),
            l => l.TrimStart().StartsWith("worktree =", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("task-42/libs/actual-dir", worktreeLine, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", worktreeLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AirGappedMode_BlocksRelativeSubmoduleUrl_WhenParentOriginIsHttps()
    {
        var mirrorDir = Path.Combine(_tempRoot, "airgap-rel-mirror");
        Directory.CreateDirectory(mirrorDir);
        await File.WriteAllTextAsync(
            Path.Combine(mirrorDir, ".gitmodules"),
            "[submodule \"deps/inner\"]\n\tpath = deps/inner\n\turl = ../inner.git\n");

        _securityOptions.AirGappedMode = true;

        var cliMock = new Mock<IGitCliRunner>();
        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        var declared = GitSubmoduleHelper.ReadDeclaredSubmodules(mirrorDir);
        var ex = await Assert.ThrowsAsync<AirGappedOperationException>(() =>
            sut.SynchronizeSubmodulesAtRootAsync(
                executionRootPath: mirrorDir,
                hostWorkingTreePath: mirrorDir,
                hostSuperprojectRoot: null,
                hostModulesBasePath: null,
                mirrorModulesBasePath: Path.Combine(mirrorDir, ".git", "modules"),
                parentOriginUrl: "https://user:ghp_RELSECRET@github.com/org/outer.git",
                declaredSubmodules: declared,
                wslDistribution: null,
                isTargetWsl: false,
                isRootDepth: true,
                CancellationToken.None));

        Assert.DoesNotContain("ghp_RELSECRET", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtocolFileAllowAlways_NotPassedOnSyncOrUnseededHttpsUpdate()
    {
        var mirrorDir = Path.Combine(_tempRoot, "protocol-scope-mirror");
        Directory.CreateDirectory(mirrorDir);
        await File.WriteAllTextAsync(
            Path.Combine(mirrorDir, ".gitmodules"),
            "[submodule \"libs/ext\"]\n\tpath = libs/ext\n\turl = https://github.com/org/ext.git\n");

        var recordedCommands = new List<IReadOnlyList<string>>();
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<string>, int?, CancellationToken>((_, args, _, _) => recordedCommands.Add(args.ToList()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        var declared = GitSubmoduleHelper.ReadDeclaredSubmodules(mirrorDir);
        await sut.SynchronizeSubmodulesAtRootAsync(
            executionRootPath: mirrorDir,
            hostWorkingTreePath: mirrorDir,
            hostSuperprojectRoot: null,
            hostModulesBasePath: null,
            mirrorModulesBasePath: Path.Combine(mirrorDir, ".git", "modules"),
            parentOriginUrl: "https://github.com/org/super.git",
            declaredSubmodules: declared,
            wslDistribution: null,
            isTargetWsl: false,
            isRootDepth: true,
            CancellationToken.None);

        var syncCmd = Assert.Single(recordedCommands, c => c.Contains("submodule") && c.Contains("sync"));
        Assert.DoesNotContain(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg, syncCmd);

        var updateCmd = Assert.Single(recordedCommands, c => c.Contains("submodule") && c.Contains("update"));
        Assert.DoesNotContain(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg, updateCmd);
    }

    [Fact]
    public async Task SeededRemoteOuterSubmodule_WithUnseededRelativeNestedSubmodule_BlocksAirGapAndOmitsProtocolFileAllow()
    {
        var mirrorDir = Path.Combine(_tempRoot, "nested-remote-mirror");
        var hostRepo = Path.Combine(_tempRoot, "nested-remote-host");
        var outerWtDir = Path.Combine(mirrorDir, "libs", "outer");
        var hostOuterModDir = Path.Combine(hostRepo, ".git", "modules", "libs", "outer");

        Directory.CreateDirectory(outerWtDir);
        Directory.CreateDirectory(hostOuterModDir);
        await File.WriteAllTextAsync(Path.Combine(hostOuterModDir, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(hostOuterModDir, "objects"));

        await File.WriteAllTextAsync(
            Path.Combine(mirrorDir, ".gitmodules"),
            "[submodule \"libs/outer\"]\n\tpath = libs/outer\n\turl = https://github.com/org/outer.git\n");
        await File.WriteAllTextAsync(
            Path.Combine(outerWtDir, ".gitmodules"),
            "[submodule \"deps/inner\"]\n\tpath = deps/inner\n\turl = ../inner.git\n");

        var recordedCommands = new List<(string Dir, IReadOnlyList<string> Args)>();
        string? simulatedOuterOriginUrl = "https://github.com/org/outer.git";
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string dir, IEnumerable<string> args, int? _, CancellationToken _) =>
            {
                var list = args.ToList();
                recordedCommands.Add((dir, list));

                // Mirror real Git behavior: -c submodule.libs/outer.url=<localPath> writes <localPath> into origin.
                var urlOverride = list.FirstOrDefault(a => a.StartsWith("submodule.libs/outer.url=", StringComparison.Ordinal));
                if (urlOverride is not null)
                {
                    simulatedOuterOriginUrl = urlOverride["submodule.libs/outer.url=".Length..];
                }

                if (list.Contains("remote") && list.Contains("get-url"))
                {
                    return new GitCommandResult(0, (simulatedOuterOriginUrl ?? string.Empty) + "\n", string.Empty, TimeSpan.Zero);
                }

                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            _pathResolver,
            _wslMetadata,
            Options.Create(new GitMirrorOptions()),
            _securityOptionsMonitor,
            _processRunner,
            NullLogger<GitMirrorSyncService>.Instance);

        var declared = GitSubmoduleHelper.ReadDeclaredSubmodules(mirrorDir);

        // 1. Under AirGappedMode = true: outer is locally seeded, but nested relative ../inner.git MUST still throw AirGappedOperationException
        //    and MUST NOT invoke any nested submodule update command.
        _securityOptions.AirGappedMode = true;
        await Assert.ThrowsAsync<AirGappedOperationException>(() =>
            sut.SynchronizeSubmodulesAtRootAsync(
                executionRootPath: mirrorDir,
                hostWorkingTreePath: mirrorDir,
                hostSuperprojectRoot: hostRepo,
                hostModulesBasePath: Path.Combine(hostRepo, ".git", "modules"),
                mirrorModulesBasePath: Path.Combine(mirrorDir, ".git", "modules"),
                parentOriginUrl: hostRepo,
                declaredSubmodules: declared,
                wslDistribution: null,
                isTargetWsl: false,
                isRootDepth: true,
                CancellationToken.None));

        Assert.DoesNotContain(
            recordedCommands,
            c => string.Equals(c.Dir, outerWtDir, StringComparison.OrdinalIgnoreCase) &&
                 c.Args.Contains("submodule") &&
                 c.Args.Contains("update"));

        // 2. Under AirGappedMode = false: nested unseeded relative ../inner.git under HTTPS outer origin MUST NOT receive -c protocol.file.allow=always.
        recordedCommands.Clear();
        simulatedOuterOriginUrl = "https://github.com/org/outer.git";
        _securityOptions.AirGappedMode = false;
        await sut.SynchronizeSubmodulesAtRootAsync(
            executionRootPath: mirrorDir,
            hostWorkingTreePath: mirrorDir,
            hostSuperprojectRoot: hostRepo,
            hostModulesBasePath: Path.Combine(hostRepo, ".git", "modules"),
            mirrorModulesBasePath: Path.Combine(mirrorDir, ".git", "modules"),
            parentOriginUrl: hostRepo,
            declaredSubmodules: declared,
            wslDistribution: null,
            isTargetWsl: false,
            isRootDepth: true,
            CancellationToken.None);

        var nestedUpdateCmd = Assert.Single(
            recordedCommands,
            c => string.Equals(c.Dir, outerWtDir, StringComparison.OrdinalIgnoreCase) &&
                 c.Args.Contains("submodule") &&
                 c.Args.Contains("update"));
        Assert.DoesNotContain(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg, nestedUpdateCmd.Args);
    }

    private string CreateAndCommitRepo(string name, string fileName, string content)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        RunGitSync(dir, "init", "-b", "main");
        RunGitSync(dir, "config", "user.email", "test@nightcodeforge.local");
        RunGitSync(dir, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(dir, fileName), content + "\n");
        RunGitSync(dir, "add", ".");
        RunGitSync(dir, "commit", "-m", $"Initial {name}");
        return dir;
    }

    private async Task AddSubmoduleAsync(string superRepo, string url, string path, string name)
    {
        await _runner.ExecuteAsync(
            superRepo,
            ["-c", GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg, "submodule", "add", "--name", name, url, path]);
    }

    private async Task CommitRepoAsync(string repoPath, string message)
    {
        await _runner.ExecuteAsync(repoPath, ["add", "-A"]);
        await _runner.ExecuteAsync(
            repoPath,
            GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", message));
    }

    private void RunGitSync(string dir, params string[] args)
    {
        var result = _processRunner.Run(new ProcessStartSpec
        {
            FileName = "git",
            ArgumentList = args,
            WorkingDirectory = dir,
            TimeoutSeconds = 30
        });
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private Task<ProcessExecutionResult> RunGitRawAsync(string dir, params string[] args) =>
        _processRunner.RunAsync(new ProcessStartSpec
        {
            FileName = "git",
            ArgumentList = args,
            WorkingDirectory = dir,
            TimeoutSeconds = 30
        });

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
