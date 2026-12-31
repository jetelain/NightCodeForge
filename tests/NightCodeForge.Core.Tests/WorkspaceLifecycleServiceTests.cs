using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Core.Tests;

public sealed class WorkspaceLifecycleServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public WorkspaceLifecycleServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-ws-life-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task UpdateWorkspaceAsync_RejectsDuplicateName_CaseInsensitive()
    {
        var dirA = CreateSubDir("repo-a");
        var dirB = CreateSubDir("repo-b");
        var wsA = new Workspace { Id = 1, Name = "Alpha", RepositoryPath = dirA };
        var wsB = new Workspace { Id = 2, Name = "Beta", RepositoryPath = dirB };

        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(wsB);
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([wsA, wsB]);

        var service = CreateService(repo.Object);

        var ex = await Assert.ThrowsAsync<WorkspaceConflictException>(() =>
            service.UpdateWorkspaceAsync(2, new WorkspaceUpdateRequest(Name: "alpha")));

        Assert.Equal(ControlPlaneErrorCodes.WorkspaceConflict, ex.ErrorCode);
        repo.Verify(r => r.UpdateAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateWorkspaceAsync_RejectsDuplicateCanonicalRepositoryPath()
    {
        var dirA = CreateSubDir("repo-a");
        var dirB = CreateSubDir("repo-b");
        var wsA = new Workspace { Id = 1, Name = "Alpha", RepositoryPath = dirA };
        var wsB = new Workspace { Id = 2, Name = "Beta", RepositoryPath = dirB };

        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(wsB);
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([wsA, wsB]);

        var service = CreateService(repo.Object);

        var ex = await Assert.ThrowsAsync<WorkspaceConflictException>(() =>
            service.UpdateWorkspaceAsync(2, new WorkspaceUpdateRequest(RepositoryPath: dirA + Path.DirectorySeparatorChar)));

        Assert.Equal(ControlPlaneErrorCodes.WorkspaceConflict, ex.ErrorCode);
        repo.Verify(r => r.UpdateAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateWorkspaceAsync_RestartsWatcher_WhenRepositoryPathChanges()
    {
        var dirA = CreateSubDir("repo-a");
        var dirNew = CreateSubDir("repo-new");
        var ws = new Workspace { Id = 7, Name = "Alpha", RepositoryPath = dirA, DefaultBaseBranch = "main" };

        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(ws);
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([ws]);

        var watcher = new Mock<ITaskMarkdownSyncService>();
        var service = CreateService(repo.Object, markdownSync: watcher.Object);

        var updated = await service.UpdateWorkspaceAsync(7, new WorkspaceUpdateRequest(RepositoryPath: dirNew, DefaultBaseBranch: "develop"));

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirNew)), updated.RepositoryPath);
        Assert.Equal("develop", updated.DefaultBaseBranch);
        repo.Verify(r => r.UpdateAsync(ws, It.IsAny<CancellationToken>()), Times.Once);
        watcher.Verify(w => w.StopWatching(7), Times.Once);
        watcher.Verify(w => w.StartWatching(7, updated.RepositoryPath), Times.Once);
    }

    [Fact]
    public async Task UpdateWorkspaceAsync_ThrowsNotFound_WhenWorkspaceMissing()
    {
        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(99, It.IsAny<CancellationToken>())).ReturnsAsync((Workspace?)null);

        var service = CreateService(repo.Object);

        await Assert.ThrowsAsync<WorkspaceNotFoundException>(() =>
            service.UpdateWorkspaceAsync(99, new WorkspaceUpdateRequest(Name: "NewName")));
    }

    [Fact]
    public async Task RemoveWorkspaceAsync_ThrowsWorkspaceInUse_WhenGuardBlocks()
    {
        var dir = CreateSubDir("repo-active");
        var ws = new Workspace { Id = 5, Name = "Active", RepositoryPath = dir };

        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(ws);

        var guard = new Mock<IWorkspaceDeletionGuard>();
        guard.Setup(g => g.CheckDeletionBlockedAsync(ws, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceDeletionBlockReason("active task(s) [#12]", [12], [], false));

        var watcher = new Mock<ITaskMarkdownSyncService>();
        var service = CreateService(repo.Object, guard.Object, watcher.Object);

        var ex = await Assert.ThrowsAsync<WorkspaceConflictException>(() => service.RemoveWorkspaceAsync(5));

        Assert.Equal(ControlPlaneErrorCodes.WorkspaceInUse, ex.ErrorCode);
        watcher.Verify(w => w.StopWatching(It.IsAny<int>()), Times.Never);
        repo.Verify(r => r.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveWorkspaceAsync_StopsWatcher_DeletesRepoRecord_AndPreservesHostDirectory()
    {
        var dir = CreateSubDir("repo-keep-me");
        var markerFile = Path.Combine(dir, "keep.txt");
        await File.WriteAllTextAsync(markerFile, "do not delete");

        var ws = new Workspace { Id = 3, Name = "Idle", RepositoryPath = dir };
        var repo = new Mock<IWorkspaceRepository>();
        repo.Setup(r => r.GetByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(ws);

        var guard = new Mock<IWorkspaceDeletionGuard>();
        guard.Setup(g => g.CheckDeletionBlockedAsync(ws, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkspaceDeletionBlockReason?)null);

        var watcher = new Mock<ITaskMarkdownSyncService>();
        var service = CreateService(repo.Object, guard.Object, watcher.Object);

        await service.RemoveWorkspaceAsync(3);

        watcher.Verify(w => w.StopWatching(3), Times.Once);
        repo.Verify(r => r.DeleteAsync(3, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(markerFile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/path")]
    [InlineData("   ")]
    public void CanonicalizeAndValidateHostPath_RejectsInvalidPaths(string? path)
    {
        Assert.Throws<ArgumentException>(() => WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(path));
    }

    [Fact]
    public void CanonicalizeAndValidateHostPath_RejectsRootPath()
    {
        var root = Path.GetPathRoot(_tempRoot)!;
        Assert.Throws<ArgumentException>(() => WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(root));
    }

    private string CreateSubDir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static WorkspaceLifecycleService CreateService(
        IWorkspaceRepository repo,
        IWorkspaceDeletionGuard? guard = null,
        ITaskMarkdownSyncService? markdownSync = null) =>
        new(
            repo,
            guard ?? Mock.Of<IWorkspaceDeletionGuard>(),
            markdownSync ?? Mock.Of<ITaskMarkdownSyncService>(),
            NullLogger<WorkspaceLifecycleService>.Instance);
}
