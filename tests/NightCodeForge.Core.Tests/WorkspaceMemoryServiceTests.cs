using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Core.Tests;

public sealed class WorkspaceMemoryServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoDir;
    private readonly string _localMemDir;

    public WorkspaceMemoryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-ws-mem-core-{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempRoot, "repo");
        _localMemDir = Path.Combine(_tempRoot, "local-mem");
        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(_localMemDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SaveAndDeleteLocal_RecordsWrite_MarksContextDirty_AndBroadcastsMemoryUpdated()
    {
        var wsRepo = CreateWorkspaceRepo(1, _repoDir);
        var pathResolver = CreatePathResolver(1, _localMemDir);
        var coordinator = new Mock<IIdeationConversationCoordinator>();
        var monitor = new Mock<IAgentMemoryMonitorService>();
        var events = new List<AgentActivityEvent>();
        var streamer = new Mock<IAgentActivityStreamer>();
        streamer.Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((evt, _) => events.Add(evt))
            .Returns(Task.CompletedTask);

        var service = new WorkspaceMemoryService(
            wsRepo,
            pathResolver,
            coordinator.Object,
            monitor.Object,
            streamer.Object,
            TimeProvider.System,
            NullLogger<WorkspaceMemoryService>.Instance);

        var createKind = await service.SaveLocalAsync(1, "notes.md", "# Notes\nHello memory\n");
        Assert.Equal(AgentMemoryChangeKind.Created, createKind);

        var updateKind = await service.SaveLocalAsync(1, "notes.md", "# Notes\nUpdated memory\n");
        Assert.Equal(AgentMemoryChangeKind.Updated, updateKind);

        await service.DeleteLocalAsync(1, "notes.md");

        monitor.Verify(m => m.RecordWrite(1, AgentMemoryScope.LocalWorkspace, "/workspace/memory/notes.md", It.Is<string?>(h => h != null)), Times.Exactly(2));
        monitor.Verify(m => m.RecordWrite(1, AgentMemoryScope.LocalWorkspace, "/workspace/memory/notes.md", null), Times.Once);
        coordinator.Verify(c => c.MarkWorkspaceContextDirty(1), Times.Exactly(3));

        Assert.Equal(3, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(AgentActivityKind.Notice, e.Kind);
            Assert.NotNull(e.Metadata);
            Assert.Equal(AgentActivityMetadataKeys.ActionTypeMemoryUpdated, e.Metadata![AgentActivityMetadataKeys.ActionType]);
            Assert.Equal(1, e.Metadata[AgentActivityMetadataKeys.WorkspaceId]);
            Assert.Equal("notes.md", e.Metadata[AgentActivityMetadataKeys.MemoryRelativePath]);
            Assert.Equal(AgentMemoryConstants.ScopeLocalMetadataValue, e.Metadata[AgentActivityMetadataKeys.MemoryScope]);
        });
        Assert.Equal(AgentMemoryChangeKind.Created.ToString(), events[0].Metadata![AgentActivityMetadataKeys.MemoryChangeKind]);
        Assert.Equal(AgentMemoryChangeKind.Updated.ToString(), events[1].Metadata![AgentActivityMetadataKeys.MemoryChangeKind]);
        Assert.Equal(AgentMemoryChangeKind.Deleted.ToString(), events[2].Metadata![AgentActivityMetadataKeys.MemoryChangeKind]);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("sub/notes.md")]
    [InlineData("notes.txt")]
    [InlineData(".hidden.md")]
    [InlineData("")]
    [InlineData(".md")]
    public async Task SaveLocalAsync_RejectsInvalidFileNames(string invalidName)
    {
        var service = CreateService(1);
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.SaveLocalAsync(1, invalidName, "# Content"));
    }

    [Fact]
    public async Task SaveLocalAsync_RejectsOversizedContent()
    {
        var service = CreateService(1);
        var oversized = new string('a', MemoryLimits.MaxMemoryFileBytes + 1);
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.SaveLocalAsync(1, "big.md", oversized));
    }

    [Fact]
    public async Task ReadAsync_Shared_RejectsTraversalPaths()
    {
        var service = CreateService(1);
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.ReadAsync(1, AgentMemoryScope.SharedRepository, "../secret.md"));
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.ReadAsync(1, AgentMemoryScope.SharedRepository, "/etc/passwd"));
    }

    [Fact]
    public async Task ReadAsync_Shared_ReadsCommittedAgentsMarkdown()
    {
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "AGENTS.md"), "# Repo Guidelines\nFollow rules.\n");
        var service = CreateService(1);

        var content = await service.ReadAsync(1, AgentMemoryScope.SharedRepository, "AGENTS.md");
        Assert.Equal(AgentMemoryScope.SharedRepository, content.Entry.Scope);
        Assert.Contains("Follow rules.", content.Content);
    }

    [Fact]
    public void MemoryContentHelper_ComputesNearAndOverBudgetFlags()
    {
        var nearLines = string.Join('\n', Enumerable.Repeat("line", (int)(AgentMemoryConstants.MaxPinnedMemoryLines * 0.85)));
        var nearBudget = MemoryContentHelper.ComputeBudget(nearLines);
        Assert.True(nearBudget.IsNearBudget);
        Assert.False(nearBudget.IsOverBudget);

        var overLines = string.Join('\n', Enumerable.Repeat("line", AgentMemoryConstants.MaxPinnedMemoryLines + 10));
        var overBudget = MemoryContentHelper.ComputeBudget(overLines);
        Assert.True(overBudget.IsOverBudget);
        Assert.False(overBudget.IsNearBudget);
    }

    [Fact]
    public async Task ReadAndSaveLocal_RejectsSymlinkWhenSupportedByOs()
    {
        var targetFile = Path.Combine(_tempRoot, "outside.md");
        await File.WriteAllTextAsync(targetFile, "outside secret");
        var symlinkPath = Path.Combine(_localMemDir, "link.md");
        try
        {
            File.CreateSymbolicLink(symlinkPath, targetFile);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // OS account lacks symlink creation privilege (common on non-elevated Windows runners).
            return;
        }

        var service = CreateService(1);
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.ReadAsync(1, AgentMemoryScope.LocalWorkspace, "link.md"));
        await Assert.ThrowsAsync<MemoryValidationException>(() =>
            service.SaveLocalAsync(1, "link.md", "overwrite attempt"));
    }

    private WorkspaceMemoryService CreateService(int workspaceId) =>
        new(
            CreateWorkspaceRepo(workspaceId, _repoDir),
            CreatePathResolver(workspaceId, _localMemDir),
            Mock.Of<IIdeationConversationCoordinator>(),
            Mock.Of<IAgentMemoryMonitorService>(),
            Mock.Of<IAgentActivityStreamer>(),
            TimeProvider.System,
            NullLogger<WorkspaceMemoryService>.Instance);

    private static IWorkspaceRepository CreateWorkspaceRepo(int workspaceId, string repoPath)
    {
        var mock = new Mock<IWorkspaceRepository>();
        mock.Setup(r => r.GetByIdAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = workspaceId, Name = "TestWs", RepositoryPath = repoPath });
        return mock.Object;
    }

    private static IWorkspacePathResolver CreatePathResolver(int workspaceId, string localDir)
    {
        var mock = new Mock<IWorkspacePathResolver>();
        mock.Setup(r => r.GetWorkspaceMemoryPath(workspaceId)).Returns(localDir);
        mock.Setup(r => r.ToHostPath(localDir)).Returns(localDir);
        return mock.Object;
    }
}
