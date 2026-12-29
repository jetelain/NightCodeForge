using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Tests.Git;

public class GitWorkspaceManagerTests : IDisposable
{
    private readonly TestGitRepository _repo;
    private readonly GitCliRunner _runner;
    private readonly GitWorkspaceManager _manager;
    private readonly Workspace _workspace;

    public GitWorkspaceManagerTests()
    {
        var wslMeta = new Mock<IWslMetadataService>().Object;
        var pathResolver = new WorkspacePathResolver(wslMeta, Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        _repo = new TestGitRepository("main");
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        _runner = new GitCliRunner(
            processRunner,
            pathResolver,
            wslMeta,
            NullLogger<GitCliRunner>.Instance);
        _manager = new GitWorkspaceManager(
            _runner,
            pathResolver,
            wslMeta,
            new Mock<IGitMirrorSyncService>().Object,
            new Mock<IWorkspaceLockProvider>().Object,
            processRunner,
            NullLogger<GitWorkspaceManager>.Instance);

        // Initial base commit on main
        _repo.CreateFile("README.md", "# Test Project\nInitial commit.");
        _repo.CommitAll("Initial commit on main");

        _workspace = new Workspace
        {
            Id = 42,
            Name = "Test Workspace",
            RepositoryPath = _repo.RepositoryPath,
            DefaultBaseBranch = "main"
        };
    }

    [Fact]
    public async Task EnsureRepositoryValidAsync_WithValidRepo_Succeeds()
    {
        await _manager.EnsureRepositoryValidAsync(_repo.RepositoryPath);
    }

    [Fact]
    public async Task EnsureRepositoryValidAsync_WithNonExistentPath_ThrowsDirectoryNotFoundException()
    {
        var nonExistentPath = Path.Combine(Path.GetTempPath(), "non_existent_" + Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await _manager.EnsureRepositoryValidAsync(nonExistentPath);
        });
    }

    [Fact]
    public async Task EnsureRepositoryValidAsync_WithNonGitDirectory_ThrowsInvalidOperationException()
    {
        var nonGitDir = Path.Combine(Path.GetTempPath(), "non_git_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(nonGitDir);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await _manager.EnsureRepositoryValidAsync(nonGitDir);
            });
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(nonGitDir);
        }
    }

    [Fact]
    public async Task CheckoutTaskBranchAsync_CreatesAndChecksOutTaskBranch()
    {
        // Act
        await _manager.CheckoutTaskBranchAsync(_workspace, 101, "main");
        var wtPath = _manager.GetWorktreePath(_workspace, 101);

        // Assert: canonical repo remains on "main" for ideation and triage
        var canonicalBranch = await _runner.ExecuteAsync(_repo.RepositoryPath, ["branch", "--show-current"]);
        Assert.Equal("main", canonicalBranch.StandardOutput.Trim());

        // Worktree directory is on feature/task-101
        var wtBranch = await _runner.ExecuteAsync(wtPath, ["branch", "--show-current"]);
        Assert.Equal("feature/task-101", wtBranch.StandardOutput.Trim());
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WithInvalidBaseBranch_FallsBackToWorkspaceDefaultBaseBranch()
    {
        // Arrange: Workspace default base branch is "main", but task specifies "nonexistent-branch" (e.g. "master" when repo uses "main" or vice versa)
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 991, "nonexistent-branch");

        // Assert: Worktree was successfully created by falling back to DefaultBaseBranch ("main")
        Assert.True(Directory.Exists(wtPath));
        var wtBranch = await _runner.ExecuteAsync(wtPath, ["branch", "--show-current"]);
        Assert.Equal("feature/task-991", wtBranch.StandardOutput.Trim());

        var resolvedBase = await _manager.ResolveEffectiveBaseBranchAsync(_workspace, 991, "nonexistent-branch");
        Assert.Equal("main", resolvedBase);

        // Verify downstream diff, sync, and reset operations also resolve the effective base branch cleanly
        _repo.CreateFile("fallback_test.txt", "Fallback content", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 991, "Stage1", "WIP on fallback branch");

        var diff = await _manager.GenerateDiffAsync(_workspace, 991, "nonexistent-branch");
        Assert.Contains("fallback_test.txt", diff);

        var liveDiff = await _manager.GenerateLiveDiffAsync(_workspace, 991, "nonexistent-branch");
        Assert.Contains("fallback_test.txt", liveDiff);

        var syncResult = await _manager.SyncFromBaseBranchAsync(_workspace, 991, "nonexistent-branch");
        Assert.True(syncResult.Success);

        await _manager.ResetTaskBranchToBaseAsync(_workspace, 991, "nonexistent-branch");
        Assert.False(File.Exists(Path.Combine(wtPath, "fallback_test.txt")));
    }

    [Fact]
    public async Task CheckoutTaskBranchAsync_WhenBranchAlreadyExists_DoesNotResetCommits()
    {
        // Arrange: Create branch worktree and commit a file in the worktree
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 102, "main");
        _repo.CreateFile("file_on_branch.txt", "Some work on branch", wtPath);
        var sha1 = await _manager.CreateWipCheckpointAsync(_workspace, 102, "Stage1", "Checkpoint 1");

        // Act: Re-checkout / ensure task branch worktree
        var wtPath2 = await _manager.EnsureWorktreeAsync(_workspace, 102, "main");
        Assert.Equal(wtPath, wtPath2);

        // Assert: file and commit should still be preserved in the worktree
        var revParse = await _runner.ExecuteAsync(wtPath, ["rev-parse", "HEAD"]);
        Assert.Equal(sha1, revParse.StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(wtPath, "file_on_branch.txt")));

        // Canonical repo still remains on main
        var canonicalBranch = await _runner.ExecuteAsync(_repo.RepositoryPath, ["branch", "--show-current"]);
        Assert.Equal("main", canonicalBranch.StandardOutput.Trim());
    }

    [Fact]
    public async Task CreateWipCheckpointAsync_StagesAllFilesAndCreatesNoVerifyCommit()
    {
        // Arrange
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 103, "main");
        _repo.CreateFile("src/App.cs", "public class App {}", wtPath);
        _repo.CreateFile("docs/notes.md", "WIP notes", wtPath);

        // Act
        var sha = await _manager.CreateWipCheckpointAsync(_workspace, 103, "Implementation", "Added App.cs and notes");

        // Assert
        Assert.NotNull(sha);
        Assert.Equal(40, sha.Length);

        // Verify commit log message format in the worktree
        var logResult = await _runner.ExecuteAsync(wtPath, ["log", "-1", "--pretty=%B"]);
        Assert.Contains("WIP: [ForgeTask #103][Stage: Implementation] Added App.cs and notes", logResult.StandardOutput);

        // Verify status in worktree is clean
        var status = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.Empty(status.StandardOutput.Trim());
    }

    [Fact]
    public async Task CreateWipCheckpointAsync_WhenClean_CreatesEmptyCheckpointCommit()
    {
        // Arrange: clean repository worktree
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 104, "main");

        // Act
        var sha = await _manager.CreateWipCheckpointAsync(_workspace, 104, "Review", "Clean checkpoint");

        // Assert
        Assert.NotNull(sha);
        Assert.Equal(40, sha.Length);

        var logResult = await _runner.ExecuteAsync(wtPath, ["log", "-1", "--pretty=%B"]);
        Assert.Contains("WIP: [ForgeTask #104][Stage: Review] Clean checkpoint", logResult.StandardOutput);
    }

    [Fact]
    public async Task SquashAndMergeAsync_SquashesWipCommitsIntoBaseBranch()
    {
        // Arrange: create branch with multiple WIP commits in its worktree
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 105, "main");

        _repo.CreateFile("feature1.txt", "Part 1", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 105, "Stage1", "WIP 1");

        _repo.CreateFile("feature2.txt", "Part 2", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 105, "Stage2", "WIP 2");

        // Act: Squash and merge into main
        var finalMessage = "feat: Completed task #105 with multi-part feature";
        var squashSha = await _manager.SquashAndMergeAsync(_workspace, 105, "main", finalMessage);

        // Assert: on main branch
        Assert.False(string.IsNullOrWhiteSpace(squashSha));
        Assert.Equal(40, squashSha.Length);

        var currentBranch = await _runner.ExecuteAsync(_repo.RepositoryPath, ["branch", "--show-current"]);
        Assert.Equal("main", currentBranch.StandardOutput.Trim());

        // Both files exist on main
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "feature1.txt")));
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "feature2.txt")));

        // Last commit message matches approved final message
        var log = await _runner.ExecuteAsync(_repo.RepositoryPath, ["log", "-1", "--pretty=%B"]);
        Assert.Contains(finalMessage, log.StandardOutput);

        // Commit diff via GetCommitDiffAsync matches squashed files
        var commitDiff = await _manager.GetCommitDiffAsync(_workspace, squashSha);
        Assert.Contains("feature1.txt", commitDiff);
        Assert.Contains("feature2.txt", commitDiff);

        // Task worktree preserved per Step 11.25 worktree preservation rule (until Closed transition)
        Assert.True(Directory.Exists(wtPath));
    }

    [Fact]
    public async Task SquashAndMergeAsync_WithDirtyCanonicalClone_CleansAndMergesSuccessfully()
    {
        // Arrange: create branch with WIP commit in worktree
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 107, "main");
        _repo.CreateFile("feature_clean.txt", "Clean content", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 107, "Stage1", "WIP on feature");

        // Make canonical repository dirty (modified tracked file and untracked file)
        File.WriteAllText(Path.Combine(_repo.RepositoryPath, "README.md"), "Corrupted canonical README");
        _repo.CreateFile("canonical_trash.tmp", "Dirty trash", _repo.RepositoryPath);

        // Act: Squash merge with commit message containing double quotes
        var messageWithQuotes = "feat: added \"awesome\" capability to task #107";
        var squashSha = await _manager.SquashAndMergeAsync(_workspace, 107, "main", messageWithQuotes);

        // Assert: Squash succeeded, dirty changes removed, and quotes are NOT escaped with backslashes
        Assert.False(string.IsNullOrWhiteSpace(squashSha));
        Assert.Equal(40, squashSha.Length);
        // Step 11.25: clean -fd is forbidden, untracked files are preserved while tracked files are reset
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "canonical_trash.tmp")));
        Assert.Contains("# Test Project", File.ReadAllText(Path.Combine(_repo.RepositoryPath, "README.md")));

        var log = await _runner.ExecuteAsync(_repo.RepositoryPath, ["log", "-1", "--pretty=%B"]);
        Assert.Contains(messageWithQuotes, log.StandardOutput);
        Assert.DoesNotContain("\\\"", log.StandardOutput);
    }

    [Fact]
    public async Task SquashAndMergeAsync_WithMissingBaseBranch_ThrowsBaseBranchNotFoundException()
    {
        // Arrange
        await _manager.EnsureWorktreeAsync(_workspace, 108, "main");
        _repo.CreateFile("feature_base.txt", "Some work", _manager.GetWorktreePath(_workspace, 108));
        await _manager.CreateWipCheckpointAsync(_workspace, 108, "Stage1", "WIP");

        // Act & Assert: Target missing base branch without allowCreateBaseBranch
        var ex = await Assert.ThrowsAsync<BaseBranchNotFoundException>(() =>
            _manager.SquashAndMergeAsync(_workspace, 108, "nonexistent-base-branch", "Commit message"));

        Assert.Equal("nonexistent-base-branch", ex.BranchName);
        Assert.Contains("nonexistent-base-branch", ex.Message);
    }

    [Fact]
    public async Task SquashAndMergeAsync_WithMissingFeatureBranch_ThrowsFeatureBranchNotFoundException()
    {
        // Act & Assert: Attempting to squash merge a nonexistent task (no local or remote branch)
        var ex = await Assert.ThrowsAsync<FeatureBranchNotFoundException>(() =>
            _manager.SquashAndMergeAsync(_workspace, 999, "main", "Commit message"));

        Assert.Equal("feature/task-999", ex.BranchName);
        Assert.Contains("feature/task-999", ex.Message);
    }

    [Fact]
    public async Task RevertOrCleanAsync_WithTaskId_RestoresDirtyWorktreeToCleanState()
    {
        // Arrange
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 106, "main");
        _repo.CreateFile("dirty_tracked.txt", "Original content", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 106, "Stage1", "Committed file");

        // Introduce dirty changes and untracked file into the worktree
        File.WriteAllText(Path.Combine(wtPath, "dirty_tracked.txt"), "Dirty modified content");
        _repo.CreateFile("untracked_file.tmp", "Untracked trash", wtPath);

        var statusBefore = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.NotEmpty(statusBefore.StandardOutput.Trim());

        // Act: Revert worktree for task 106
        await _manager.RevertOrCleanAsync(_workspace, 106);

        // Assert: task worktree is clean
        var statusAfter = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.Empty(statusAfter.StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(wtPath, "untracked_file.tmp")));
        Assert.Equal("Original content", File.ReadAllText(Path.Combine(wtPath, "dirty_tracked.txt")));
    }

    [Fact]
    public async Task RevertOrCleanAsync_CanonicalRepo_RestoresDirtyWorkingTreeToCleanState()
    {
        // Arrange
        _repo.CreateFile("dirty_canonical.txt", "Original canonical");
        _repo.CommitAll("Commit canonical file");

        File.WriteAllText(Path.Combine(_repo.RepositoryPath, "dirty_canonical.txt"), "Dirty canonical content");
        _repo.CreateFile("untracked_canonical.tmp", "Untracked trash");

        var statusBefore = await _runner.ExecuteAsync(_repo.RepositoryPath, ["status", "--porcelain"]);
        Assert.NotEmpty(statusBefore.StandardOutput.Trim());

        // Act
        await _manager.RevertOrCleanAsync(_workspace);

        // Assert: canonical repo is clean
        var statusAfter = await _runner.ExecuteAsync(_repo.RepositoryPath, ["status", "--porcelain"]);
        Assert.Empty(statusAfter.StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(_repo.RepositoryPath, "untracked_canonical.tmp")));
        Assert.Equal("Original canonical", File.ReadAllText(Path.Combine(_repo.RepositoryPath, "dirty_canonical.txt")));
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WritesRelativeForwardGitdir()
    {
        // Act
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 201, "main");

        // Assert
        var gitFile = Path.Combine(wtPath, ".git");
        Assert.True(File.Exists(gitFile));

        var content = (await File.ReadAllTextAsync(gitFile)).Trim();
        Assert.StartsWith("gitdir: ../", content);
        Assert.DoesNotContain(":\\", content);
        Assert.DoesNotContain(":/", content);
        Assert.EndsWith(".git/worktrees/task-201", content);
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WritesRelativeReverseGitdir()
    {
        // Act
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 202, "main");

        // Assert
        var reverseGitDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-202", "gitdir");
        Assert.True(File.Exists(reverseGitDir));

        var content = (await File.ReadAllTextAsync(reverseGitDir)).Trim();
        Assert.StartsWith("../", content);
        Assert.DoesNotContain(":\\", content);
        Assert.DoesNotContain(":/", content);
        Assert.Equal("../../../task-202/.git", content);

        // Git commands from both worktree and canonical repo succeed
        var wtBranch = await _runner.ExecuteAsync(wtPath, ["branch", "--show-current"]);
        Assert.Equal("feature/task-202", wtBranch.StandardOutput.Trim());

        var wtList = await _runner.ExecuteAsync(_repo.RepositoryPath, ["worktree", "list", "--porcelain"]);
        Assert.Contains("task-202", wtList.StandardOutput);
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WhenAlreadyRegisteredWithAbsolutePointer_MigratesToRelative()
    {
        // Arrange
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 203, "main");
        var gitFile = Path.Combine(wtPath, ".git");
        var reverseGitDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-203", "gitdir");

        // Overwrite both with synthetic absolute paths
        var fakeAbsForward = "gitdir: C:/synthetic/abs/path/clone/.git/worktrees/task-203\n";
        var fakeAbsReverse = "C:/synthetic/abs/path/wks/task-203/.git\n";
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.SetAttributes(reverseGitDir, FileAttributes.Normal);
        await File.WriteAllTextAsync(gitFile, fakeAbsForward);
        await File.WriteAllTextAsync(reverseGitDir, fakeAbsReverse);

        // Act: Re-run EnsureWorktreeAsync (simulating already-registered worktree check)
        var resultPath = await _manager.EnsureWorktreeAsync(_workspace, 203, "main");
        Assert.Equal(wtPath, resultPath);

        // Assert: Both forward and reverse pointers were migrated to relative
        var migratedForward = (await File.ReadAllTextAsync(gitFile)).Trim();
        Assert.StartsWith("gitdir: ../", migratedForward);
        Assert.DoesNotContain("synthetic", migratedForward);

        var migratedReverse = (await File.ReadAllTextAsync(reverseGitDir)).Trim();
        Assert.Equal("../../../task-203/.git", migratedReverse);
        Assert.DoesNotContain("synthetic", migratedReverse);
    }

    [Fact]
    public async Task EnsureWorktreeRelativePathsAsync_HandlesWslUncPathsOnWindows()
    {
        // Arrange: Workspace configured with a POSIX WSL-like Ext4MirrorPath
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetaMock.Setup(w => w.GetDefaultUserName()).Returns("testuser");

        var pathResolver = new WorkspacePathResolver(wslMetaMock.Object, Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var customManager = new GitWorkspaceManager(
            _runner,
            pathResolver,
            wslMetaMock.Object,
            new Mock<IGitMirrorSyncService>().Object,
            new Mock<IWorkspaceLockProvider>().Object,
            new Mock<IProcessRunner>().Object,
            NullLogger<GitWorkspaceManager>.Instance);

        var wslWorkspace = new Workspace
        {
            Id = 99,
            Name = "WSL Test",
            Ext4MirrorPath = "/home/testuser/.nightcodeforge/wks/99/clone",
            RepositoryPath = _repo.RepositoryPath
        };

        // Act & Assert: Calling EnsureWorktreeRelativePathsAsync with nonexistent paths returns gracefully without throwing
        var ex = await Record.ExceptionAsync(() => customManager.EnsureWorktreeRelativePathsAsync(wslWorkspace, 999));
        Assert.Null(ex);
    }

    [Fact]
    public void GetWorktreePath_WhenExt4MirrorPathEndsWithClone_DerivesSiblingWorktreeFromExt4MirrorPath()
    {
        // Arrange: Simulate a mismatch between WslMetadataService fallback user ("julien") and Ext4MirrorPath user ("gruearbre")
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetaMock.Setup(w => w.GetDefaultUserName()).Returns("julien");

        var pathResolver = new WorkspacePathResolver(
            wslMetaMock.Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true);

        var customManager = new GitWorkspaceManager(
            _runner,
            pathResolver,
            wslMetaMock.Object,
            new Mock<IGitMirrorSyncService>().Object,
            new Mock<IWorkspaceLockProvider>().Object,
            new Mock<IProcessRunner>().Object,
            NullLogger<GitWorkspaceManager>.Instance);

        var wslWorkspace = new Workspace
        {
            Id = 1,
            Name = "OllamaRouter",
            Ext4MirrorPath = "/home/gruearbre/.nightcodeforge/wks/1/clone",
            RepositoryPath = _repo.RepositoryPath
        };

        // Act
        var wtPath = customManager.GetWorktreePath(wslWorkspace, 60);

        // Assert: Must derive sibling path under /home/gruearbre, not /home/julien
        Assert.Equal("/home/gruearbre/.nightcodeforge/wks/1/task-60", wtPath);
    }

    [Fact]
    public async Task GitCommands_SucceedInWorktreeWithRelativePointers()
    {
        // Arrange
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 205, "main");

        // Act & Assert: Git status, branch, and log commands succeed without "fatal: not a git repository"
        var status = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.Equal(0, status.ExitCode);
        Assert.DoesNotContain("fatal", status.StandardError, StringComparison.OrdinalIgnoreCase);

        var branch = await _runner.ExecuteAsync(wtPath, ["branch", "-a"]);
        Assert.Equal(0, branch.ExitCode);
        Assert.Contains("feature/task-205", branch.StandardOutput);

        var log = await _runner.ExecuteAsync(wtPath, ["log", "-1", "--oneline"]);
        Assert.Equal(0, log.ExitCode);
        Assert.Contains("Initial commit", log.StandardOutput);
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WithSiblingLayout_WritesFourDotDotsReverseGitdir()
    {
        // Arrange a repo in a folder named "clone" so GetWorktreePath uses sibling layout
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_sibling_test_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        Directory.CreateDirectory(cloneDir);

        try
        {
            await _runner.ExecuteAsync(cloneDir, ["init", "-b", "main"]);
            await _runner.ExecuteAsync(cloneDir, ["-c", "user.name=Test User", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "init", "--no-verify"]);

            var siblingWorkspace = new Workspace
            {
                Id = 88,
                Name = "Sibling Workspace",
                RepositoryPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            // Act
            var wtPath = await _manager.EnsureWorktreeAsync(siblingWorkspace, 206, "main");

            // Assert
            var forwardContent = (await File.ReadAllTextAsync(Path.Combine(wtPath, ".git"))).Trim();
            Assert.Equal("gitdir: ../clone/.git/worktrees/task-206", forwardContent);

            var reverseGitDir = Path.Combine(cloneDir, ".git", "worktrees", "task-206", "gitdir");
            Assert.True(File.Exists(reverseGitDir));
            var reverseContent = (await File.ReadAllTextAsync(reverseGitDir)).Trim();
            Assert.Equal("../../../../task-206/.git", reverseContent);

            // Git operations succeed in both
            var status = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
            Assert.Equal(0, status.ExitCode);
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public async Task EnsureWorktreeRelativePathsAsync_WithGitOlderThan2_45_WritesAbsoluteReversePointer()
    {
        // Arrange: Workspace configured with sibling clone and task worktree
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_legacy_git_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var wtDir = Path.Combine(tempRoot, "task-207");
        Directory.CreateDirectory(Path.Combine(cloneDir, ".git", "worktrees", "task-207"));
        Directory.CreateDirectory(wtDir);

        var forwardFile = Path.Combine(wtDir, ".git");
        var reverseFile = Path.Combine(cloneDir, ".git", "worktrees", "task-207", "gitdir");
        await File.WriteAllTextAsync(forwardFile, "gitdir: dummy\n");
        await File.WriteAllTextAsync(reverseFile, "../../../../task-207/.git\n"); // Previously corrupted

        try
        {
            var mockRunner = new Mock<IGitCliRunner>();
            mockRunner.Setup(r => r.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(args => args.Contains("--version")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(0, "git version 2.43.0", "", TimeSpan.FromMilliseconds(10)));

            var wslMeta = new Mock<IWslMetadataService>().Object;
            var pathResolver = new WorkspacePathResolver(wslMeta, Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
            var manager = new GitWorkspaceManager(
                mockRunner.Object,
                pathResolver,
                wslMeta,
                new Mock<IGitMirrorSyncService>().Object,
                new Mock<IWorkspaceLockProvider>().Object,
                new Mock<IProcessRunner>().Object,
                NullLogger<GitWorkspaceManager>.Instance);

            var siblingWorkspace = new Workspace
            {
                Id = 89,
                Name = "Legacy Git Workspace",
                RepositoryPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            // Act: Run pointer normalization on an environment with Git 2.43
            await manager.EnsureWorktreeRelativePathsAsync(siblingWorkspace, 207);

            // Assert: Reverse pointer is rewritten to absolute path, not relative 4-dot-dots
            var reverseContent = (await File.ReadAllTextAsync(reverseFile)).Trim();
            Assert.DoesNotContain("../../../../", reverseContent);
            Assert.EndsWith("task-207/.git", reverseContent.Replace('\\', '/'));
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public async Task EnsureWorktreeRelativePathsAsync_WhenGitVersionUnknown_WritesAbsoluteReversePointer()
    {
        // Arrange: Workspace configured with sibling clone and corrupted relative reverse pointer
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_unknown_git_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var wtDir = Path.Combine(tempRoot, "task-208");
        Directory.CreateDirectory(Path.Combine(cloneDir, ".git", "worktrees", "task-208"));
        Directory.CreateDirectory(wtDir);

        var forwardFile = Path.Combine(wtDir, ".git");
        var reverseFile = Path.Combine(cloneDir, ".git", "worktrees", "task-208", "gitdir");
        await File.WriteAllTextAsync(forwardFile, "gitdir: dummy\n");
        await File.WriteAllTextAsync(reverseFile, "../../../../task-208/.git\n");

        try
        {
            var mockRunner = new Mock<IGitCliRunner>();
            // Git --version throws or returns unparseable output
            mockRunner.Setup(r => r.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(args => args.Contains("--version")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new GitCommandException(cloneDir, ["--version"], 1, "", "git --version failed"));

            var wslMeta = new Mock<IWslMetadataService>().Object;
            var pathResolver = new WorkspacePathResolver(wslMeta, Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
            var manager = new GitWorkspaceManager(
                mockRunner.Object,
                pathResolver,
                wslMeta,
                new Mock<IGitMirrorSyncService>().Object,
                new Mock<IWorkspaceLockProvider>().Object,
                new Mock<IProcessRunner>().Object,
                NullLogger<GitWorkspaceManager>.Instance);

            var siblingWorkspace = new Workspace
            {
                Id = 90,
                Name = "Unknown Git Workspace",
                RepositoryPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            // Act: Run pointer normalization when git version is unknown
            await manager.EnsureWorktreeRelativePathsAsync(siblingWorkspace, 208);

            // Assert: Safe default is absolute path, not relative
            var reverseContent = (await File.ReadAllTextAsync(reverseFile)).Trim();
            Assert.DoesNotContain("../../../../", reverseContent);
            Assert.EndsWith("task-208/.git", reverseContent.Replace('\\', '/'));
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public async Task EnsureWorktreeRelativePathsAsync_CachesResolvedGitVersion_InvokingCliOnlyOnce()
    {
        // Arrange
        var tempRoot = Path.Combine(Path.GetTempPath(), "ncf_cached_git_" + Guid.NewGuid().ToString("N"));
        var cloneDir = Path.Combine(tempRoot, "clone");
        var wtDir = Path.Combine(tempRoot, "task-209");
        Directory.CreateDirectory(Path.Combine(cloneDir, ".git", "worktrees", "task-209"));
        Directory.CreateDirectory(wtDir);

        var forwardFile = Path.Combine(wtDir, ".git");
        var reverseFile = Path.Combine(cloneDir, ".git", "worktrees", "task-209", "gitdir");
        await File.WriteAllTextAsync(forwardFile, "gitdir: dummy\n");
        await File.WriteAllTextAsync(reverseFile, "dummy\n");

        try
        {
            var mockRunner = new Mock<IGitCliRunner>();
            mockRunner.Setup(r => r.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(args => args.Contains("--version")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(0, "git version 2.47.0", "", TimeSpan.FromMilliseconds(10)));

            var wslMeta = new Mock<IWslMetadataService>().Object;
            var pathResolver = new WorkspacePathResolver(wslMeta, Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
            var manager = new GitWorkspaceManager(
                mockRunner.Object,
                pathResolver,
                wslMeta,
                new Mock<IGitMirrorSyncService>().Object,
                new Mock<IWorkspaceLockProvider>().Object,
                new Mock<IProcessRunner>().Object,
                NullLogger<GitWorkspaceManager>.Instance);

            var siblingWorkspace = new Workspace
            {
                Id = 91,
                Name = "Cached Git Workspace",
                RepositoryPath = cloneDir,
                DefaultBaseBranch = "main"
            };

            // Act: Call twice
            await manager.EnsureWorktreeRelativePathsAsync(siblingWorkspace, 209);
            await manager.EnsureWorktreeRelativePathsAsync(siblingWorkspace, 209);

            // Assert: git --version should be invoked only once due to cache
            mockRunner.Verify(r => r.ExecuteAsync(cloneDir, It.Is<IEnumerable<string>>(args => args.Contains("--version")), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            TestGitRepository.DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public async Task ResetTaskBranchToBaseAsync_WhenBranchHasCommits_ResetsHeadToBaseBranchCommit()

    {
        // Arrange: Create worktree on feature/task-201 and commit a file
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 201, "main");
        _repo.CreateFile("task201_work.txt", "Some work on feature branch", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 201, "Stage1", "WIP Checkpoint");

        // Advance main with a new commit
        _repo.CreateFile("main_update.txt", "New update on main");
        _repo.CommitAll("Advance main with new commit");
        var mainRev = await _runner.ExecuteAsync(_repo.RepositoryPath, ["rev-parse", "HEAD"]);
        var expectedMainSha = mainRev.StandardOutput.Trim();

        // Act
        await _manager.ResetTaskBranchToBaseAsync(_workspace, 201, "main");

        // Assert
        var wtRev = await _runner.ExecuteAsync(wtPath, ["rev-parse", "HEAD"]);
        Assert.Equal(expectedMainSha, wtRev.StandardOutput.Trim());

        // Previous branch file should be gone, and main_update.txt should be present
        Assert.False(File.Exists(Path.Combine(wtPath, "task201_work.txt")));
        Assert.True(File.Exists(Path.Combine(wtPath, "main_update.txt")));
    }

    [Fact]
    public async Task ResetTaskBranchToBaseAsync_WithUntrackedAndDirtyFiles_CleansWorkingTree()
    {
        // Arrange
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 202, "main");
        _repo.CreateFile("README.md", "# Modified in worktree", wtPath);
        _repo.CreateFile("untracked.txt", "dirty untracked file", wtPath);
        var subDir = Path.Combine(wtPath, "bin", "Debug");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "app.dll"), "fake binary");

        // Act
        await _manager.ResetTaskBranchToBaseAsync(_workspace, 202, "main");

        // Assert
        var status = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.True(string.IsNullOrWhiteSpace(status.StandardOutput.Trim()), $"Expected clean status but got: {status.StandardOutput}");
        Assert.False(File.Exists(Path.Combine(wtPath, "untracked.txt")));
        Assert.False(Directory.Exists(Path.Combine(wtPath, "bin")));
    }

    [Fact]
    public async Task ResetTaskBranchToBaseAsync_StandaloneLocalRepoWithoutRemote_SucceedsWithoutThrowing()
    {
        // Arrange: _repo is a standalone local repository with no host-origin or origin remotes configured
        var remotes = await _runner.ExecuteAsync(_repo.RepositoryPath, ["remote"]);
        Assert.Empty(remotes.StandardOutput.Trim());

        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 203, "main");
        _repo.CreateFile("wip.txt", "local wip", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 203, "Stage1", "Local WIP");

        // Act & Assert (must not throw even with no remote configured)
        await _manager.ResetTaskBranchToBaseAsync(_workspace, 203, "main");

        var status = await _runner.ExecuteAsync(wtPath, ["status", "--porcelain"]);
        Assert.True(string.IsNullOrWhiteSpace(status.StandardOutput.Trim()));
    }

    [Fact]
    public async Task ResetTaskBranchToBaseAsync_WithRemoteOrigin_FetchesAndResetsToLatestRemoteCommit()
    {
        // 1. Arrange: create an upstream origin repo
        using var upstreamRepo = new TestGitRepository("main");
        upstreamRepo.CreateFile("readme.txt", "upstream version 1");
        upstreamRepo.CommitAll("initial upstream commit");

        // 2. Configure origin in _repo pointing to upstreamRepo.RepositoryPath
        var upstreamUrl = upstreamRepo.RepositoryPath.Replace('\\', '/');
        await _runner.ExecuteAsync(_repo.RepositoryPath, ["remote", "add", "origin", upstreamUrl]);

        // 3. Create a worktree for task 204 based on main
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 204, "main");
        _repo.CreateFile("wip.txt", "wip code", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 204, "Stage1", "WIP on old main");

        // 4. Advance main on upstream origin with a new commit
        upstreamRepo.CreateFile("new_feature.txt", "fresh upstream code");
        upstreamRepo.CommitAll("advance upstream main commit");
        var upstreamHead = (await _runner.ExecuteAsync(upstreamRepo.RepositoryPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        // 5. Act: ResetTaskBranchToBaseAsync
        await _manager.ResetTaskBranchToBaseAsync(_workspace, 204, "main");

        // 6. Assert: task worktree is now reset directly to the fresh upstream HEAD
        var wtHead = (await _runner.ExecuteAsync(wtPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(upstreamHead, wtHead);
        Assert.True(File.Exists(Path.Combine(wtPath, "new_feature.txt")));
        Assert.False(File.Exists(Path.Combine(wtPath, "wip.txt")));
    }

    [Fact]
    public async Task EnsureWorktreeAsync_LocksManagedWorktree_SurvivesWorktreePruneAndRemovesCleanly()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 210, "main");
        var adminDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-210");
        var lockedFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.LockedFileName);
        var gitDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.GitDirFileName);

        Assert.True(File.Exists(lockedFile));
        Assert.Equal(GitWorktreeMetadataSanitizer.ManagedWorktreeLockReason, (await File.ReadAllTextAsync(lockedFile)).Trim());

        await File.WriteAllTextAsync(gitDirFile, Path.Combine(_repo.RepositoryPath, "nonexistent-task-210", ".git") + "\n");

        await _runner.ExecuteAsync(_repo.RepositoryPath, ["worktree", "prune"]);
        Assert.True(Directory.Exists(adminDir));

        await _manager.EnsureWorktreeRelativePathsAsync(_workspace, 210);
        await _manager.RemoveWorktreeAsync(_workspace, 210);

        Assert.False(Directory.Exists(wtPath));
        Assert.False(Directory.Exists(adminDir));
    }

    [Fact]
    public async Task EnsureWorktreeRelativePathsAsync_RepairsPoisonedCommonDirAndBackfillsLock()
    {
        await _manager.EnsureWorktreeAsync(_workspace, 211, "main");
        var adminDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-211");
        var commonDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.CommonDirFileName);
        var lockedFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.LockedFileName);

        if (File.Exists(lockedFile))
        {
            File.Delete(lockedFile);
        }
        await File.WriteAllTextAsync(commonDirFile, "/workspace/clone/.git\n");

        await _manager.EnsureWorktreeRelativePathsAsync(_workspace, 211);

        Assert.Equal("../..", (await File.ReadAllTextAsync(commonDirFile)).Trim());
        Assert.True(File.Exists(lockedFile));
        Assert.Equal(GitWorktreeMetadataSanitizer.ManagedWorktreeLockReason, (await File.ReadAllTextAsync(lockedFile)).Trim());
    }

    [Fact]
    public async Task EnsureWorktreeAsync_WhenLockedWorktreeDirectoryDeletedFromDisk_UnlocksPrunesAndRecreatesWorktree()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 212, "main");
        Assert.True(Directory.Exists(wtPath));

        TestGitRepository.DeleteDirectorySafe(wtPath);
        Assert.False(Directory.Exists(wtPath));

        var recreatedPath = await _manager.EnsureWorktreeAsync(_workspace, 212, "main");

        Assert.Equal(wtPath, recreatedPath);
        Assert.True(Directory.Exists(recreatedPath));
        var wtBranch = await _runner.ExecuteAsync(recreatedPath, ["branch", "--show-current"]);
        Assert.Equal("feature/task-212", wtBranch.StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-212", GitWorktreeMetadataSanitizer.LockedFileName)));
    }

    [Fact]
    public async Task ResetTaskBranchToBaseAsync_WhenLockedWorktreeDirectoryDeletedFromDisk_UnlocksPrunesResetsAndRecreatesWorktree()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 213, "main");
        _repo.CreateFile("stale_wip.txt", "wip content", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 213, "Stage1", "WIP before delete");

        TestGitRepository.DeleteDirectorySafe(wtPath);
        Assert.False(Directory.Exists(wtPath));

        await _manager.ResetTaskBranchToBaseAsync(_workspace, 213, "main");

        Assert.True(Directory.Exists(wtPath));
        Assert.False(File.Exists(Path.Combine(wtPath, "stale_wip.txt")));
        var mainHead = (await _runner.ExecuteAsync(_repo.RepositoryPath, ["rev-parse", "main"])).StandardOutput.Trim();
        var wtHead = (await _runner.ExecuteAsync(wtPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(mainHead, wtHead);
    }

    [Fact]
    public async Task RemoveWorktreeAsync_WhenWorktreeGitPointerCorruptedAndRemoveFails_DeletesDirectoryUnlocksAndPrunesMetadata()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 214, "main");
        var adminDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-214");

        // Corrupt the forward .git file so `git worktree remove` fails while the directory still exists
        var forwardGitFile = Path.Combine(wtPath, ".git");
        File.SetAttributes(forwardGitFile, FileAttributes.Normal);
        await File.WriteAllTextAsync(forwardGitFile, "gitdir: /nonexistent/broken/worktree\n");

        await _manager.RemoveWorktreeAsync(_workspace, 214);

        Assert.False(Directory.Exists(wtPath));
        Assert.False(Directory.Exists(adminDir));
    }

    [Fact]
    public async Task RemoveWorktreeAsync_WhenLockedWorktreeDirectoryAlreadyMissing_UnlocksAndPrunesMetadata()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 215, "main");
        var adminDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-215");

        TestGitRepository.DeleteDirectorySafe(wtPath);
        Assert.False(Directory.Exists(wtPath));
        Assert.True(Directory.Exists(adminDir));

        await _manager.RemoveWorktreeAsync(_workspace, 215);

        Assert.False(Directory.Exists(adminDir));
    }

    [Fact]
    public async Task SquashAndMergeAsync_AndDeleteTaskBranchAsync_RepairPoisonedWorktreeMetadataBeforeGitCommands()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 216, "main");
        _repo.CreateFile("feature_216.txt", "content 216", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 216, "Stage1", "Task 216 WIP");

        var adminDir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-216");
        var gitDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.GitDirFileName);
        var commonDirFile = Path.Combine(adminDir, GitWorktreeMetadataSanitizer.CommonDirFileName);

        await File.WriteAllTextAsync(gitDirFile, "/workspace/task-216/.git\n");
        await File.WriteAllTextAsync(commonDirFile, "/workspace/clone/.git\n");

        var squashSha = await _manager.SquashAndMergeAsync(_workspace, 216, "main", "feat: task 216");
        Assert.False(string.IsNullOrWhiteSpace(squashSha));
        Assert.Equal("../..", (await File.ReadAllTextAsync(commonDirFile)).Trim());
        Assert.False(GitWorktreeMetadataSanitizer.IsContainerVirtualPath(await File.ReadAllTextAsync(gitDirFile)));

        await _manager.RemoveWorktreeAsync(_workspace, 216);

        // Create a second worktree (task 217), poison it, and verify DeleteTaskBranchAsync also sanitizes
        var wt217Path = await _manager.EnsureWorktreeAsync(_workspace, 217, "main");
        var admin217Dir = Path.Combine(_repo.RepositoryPath, ".git", "worktrees", "task-217");
        var gitDir217File = Path.Combine(admin217Dir, GitWorktreeMetadataSanitizer.GitDirFileName);
        var commonDir217File = Path.Combine(admin217Dir, GitWorktreeMetadataSanitizer.CommonDirFileName);

        await File.WriteAllTextAsync(gitDir217File, "/workspace/task-217/.git\n");
        await File.WriteAllTextAsync(commonDir217File, "/workspace/clone/.git\n");

        await _manager.DeleteTaskBranchAsync(_workspace, 216);
        Assert.Equal("../..", (await File.ReadAllTextAsync(commonDir217File)).Trim());
        Assert.False(GitWorktreeMetadataSanitizer.IsContainerVirtualPath(await File.ReadAllTextAsync(gitDir217File)));
        Assert.True(Directory.Exists(wt217Path));
    }

    [Fact]
    public async Task SquashAndMergeAsync_WithCollidingUntrackedDocsTasksFiles_CleansOnlyCollidingBranchPathsAndPreservesOtherUntrackedFiles()
    {
        // Bug 5 (UAT-T8-07): repositories without docs/tasks/ in .gitignore accumulate untracked markdown sync
        // files in clone/. SquashAndMergeAsync must clean only paths carried by the merged branch under docs/tasks
        // and preserve unrelated untracked draft task markdown files as well as other untracked files.
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 218, "main");
        const string activeTaskRelPath = "docs/tasks/2026-12-29-add-power-method.md";
        const string archivedTaskRelPath = "docs/tasks/archive/2026-12-29-add-divide-method.md";
        const string unrelatedDraftRelPath = "docs/tasks/unrelated-draft.md";

        _repo.CreateFile("feature_218.txt", "power implementation", wtPath);
        _repo.CreateFile(activeTaskRelPath, "# committed task", wtPath);
        _repo.CreateFile(archivedTaskRelPath, "# committed archived task", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 218, "Stage2", "Add power method and synced task docs");

        // Place colliding untracked files under docs/tasks/, an unrelated untracked draft under docs/tasks/,
        // and an unrelated untracked file at repo root.
        _repo.CreateFile(activeTaskRelPath, "# stale untracked task");
        _repo.CreateFile(archivedTaskRelPath, "# stale untracked archived task");
        _repo.CreateFile(unrelatedDraftRelPath, "# keep this unrelated draft");
        _repo.CreateFile("keep-me.txt", "do not delete");

        var squashSha = await _manager.SquashAndMergeAsync(_workspace, 218, "main", "feat: add power method");

        Assert.False(string.IsNullOrWhiteSpace(squashSha));
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "feature_218.txt")));
        Assert.Equal("# committed task", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, activeTaskRelPath)));
        Assert.Equal("# committed archived task", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, archivedTaskRelPath)));
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, unrelatedDraftRelPath)));
        Assert.Equal("# keep this unrelated draft", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, unrelatedDraftRelPath)));
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "keep-me.txt")));
        Assert.Equal("do not delete", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, "keep-me.txt")));
    }

    [Fact]
    public async Task SquashAndMergeAsync_WhenBranchHasNoDocsTasksFiles_PreservesUntrackedDocsTasksDrafts()
    {
        var wtPath = await _manager.EnsureWorktreeAsync(_workspace, 219, "main");
        const string unrelatedDraftRelPath = "docs/tasks/unrelated-draft-219.md";

        _repo.CreateFile("feature_219.txt", "implementation without docs/tasks", wtPath);
        await _manager.CreateWipCheckpointAsync(_workspace, 219, "Stage2", "Add feature 219");

        _repo.CreateFile(unrelatedDraftRelPath, "# preserve when branch has no docs/tasks");
        _repo.CreateFile("keep-me-219.txt", "keep");

        var squashSha = await _manager.SquashAndMergeAsync(_workspace, 219, "main", "feat: task 219");

        Assert.False(string.IsNullOrWhiteSpace(squashSha));
        Assert.True(File.Exists(Path.Combine(_repo.RepositoryPath, "feature_219.txt")));
        Assert.Equal("# preserve when branch has no docs/tasks", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, unrelatedDraftRelPath)));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(_repo.RepositoryPath, "keep-me-219.txt")));
    }

    public void Dispose()
    {
        _repo.Dispose();
    }
}
