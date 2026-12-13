using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.GitHub;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Showcase;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class GitHubStandbyGuardTests : IDisposable
{
    private readonly string _tempRoot;

    public GitHubStandbyGuardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf_gh_standby_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void FileInstanceOwnershipStore_PersistsCanonicalCamelCaseContract_AndShowcaseStaysActive()
    {
        var store = new FileInstanceOwnershipStore(_tempRoot);
        var events = new List<InstanceOwnershipRecord>();
        store.OwnershipChanged += r => events.Add(r);

        var bundleId = Guid.NewGuid();
        var handedOffAt = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
        store.TransitionToTransferring(bundleId, "laptop-peer", "DESKTOP-MAIN");
        store.TransitionToStandby(bundleId, handedOffAt, "laptop-peer", "DESKTOP-MAIN");

        Assert.Equal(2, events.Count);
        Assert.True(store.IsStandby);

        var json = File.ReadAllText(store.FilePath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Standby", doc.RootElement.GetProperty("state").GetString());
        Assert.Equal(bundleId.ToString(), doc.RootElement.GetProperty("bundleId").GetString());
        Assert.Equal("laptop-peer", doc.RootElement.GetProperty("targetPeerLabel").GetString());
        Assert.Equal("DESKTOP-MAIN", doc.RootElement.GetProperty("sourceMachineName").GetString());
        Assert.Equal(handedOffAt, doc.RootElement.GetProperty("handedOffAtUtc").GetDateTimeOffset());

        var reloaded = new FileInstanceOwnershipStore(_tempRoot);
        Assert.True(reloaded.IsStandby);

        // Showcase ownership store remains Active and isolated
        var showcase = new ShowcaseInstanceOwnershipStore();
        showcase.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "x", "y");
        Assert.False(showcase.IsStandby);
        Assert.Equal(InstanceOwnershipState.Active, showcase.GetCurrent().State);

        reloaded.ReclaimOwnership();
        Assert.False(reloaded.IsStandby);
    }

    [Fact]
    public void FileInstanceOwnershipStore_CorruptJson_FailsFastWithHandoffConfigurationException()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, HandoffConstants.HandoffStateFileName), "{ corrupt");

        Assert.Throws<HandoffConfigurationException>(() => new FileInstanceOwnershipStore(_tempRoot));
    }

    [Fact]
    public async Task GitHubIssueSyncService_WhenStandby_SuppressesAllPollingAndIntake()
    {
        var ownershipStore = new FileInstanceOwnershipStore(_tempRoot);
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Name = "GitHub Repo",
            RepositoryPath = _tempRoot,
            DefaultBaseBranch = "main",
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                IssueTriageEnabled = true,
                RepositoryOwner = "acme",
                RepositoryName = "demo"
            }
        });

        var gitHubClientMock = new Mock<IGitHubClientService>(MockBehavior.Strict);
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.IsPaused).Returns(false);

        var service = new GitHubIssueSyncService(
            wsRepo,
            new InMemoryTaskRepository(),
            gitHubClientMock.Object,
            Mock.Of<IGitHubTokenStore>(),
            Mock.Of<IGitHubDeviceAuthService>(),
            Mock.Of<ITriageService>(),
            opsMock.Object,
            ownershipStore,
            Options.Create(new SecurityOptions { AirGappedMode = false }),
            NullLogger<GitHubIssueSyncService>.Instance);

        await service.SyncOpenIssuesAsync();
        await service.SyncWorkspaceIssuesAsync(ws.Id);

        gitHubClientMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GitHubTaskMirrorService_WhenStandby_SuppressesPrMergePollingAndMirroring()
    {
        var ownershipStore = new FileInstanceOwnershipStore(_tempRoot);
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");

        var taskRepo = new InMemoryTaskRepository();
        var ws = new Workspace
        {
            Id = 1,
            Name = "GitHub Repo",
            RepositoryPath = _tempRoot,
            DefaultBaseBranch = "main",
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                TaskMirroringEnabled = true,
                PullRequestDeliveryEnabled = true,
                CloseTaskOnPrMerge = true,
                CreateGitHubIssuesForLocalTasks = true,
                RepositoryOwner = "acme",
                RepositoryName = "demo"
            }
        };

        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "PR task",
            Status = TaskOverallStatus.Ready,
            PullRequestNumber = 77,
            BaseBranch = "main"
        });

        var gitHubClientMock = new Mock<IGitHubClientService>(MockBehavior.Strict);
        var mirror = new GitHubTaskMirrorService(
            taskRepo,
            new InMemoryTaskDependencyStore(),
            gitHubClientMock.Object,
            Mock.Of<IGitHubTokenStore>(),
            Mock.Of<IGitHubDeviceAuthService>(),
            new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
            Mock.Of<IOperationsTelemetryService>(),
            ownershipStore,
            Options.Create(new SecurityOptions { AirGappedMode = false }),
            NullLogger<GitHubTaskMirrorService>.Instance);

        var closed = await mirror.SyncMergedPullRequestsAsync(ws, (_, _) => Task.CompletedTask);
        Assert.Empty(closed);

        await mirror.MirrorTaskOpenedAsync(task, ws);
        Assert.True(await mirror.TryClaimIssueForExecutionAsync(task, ws));

        gitHubClientMock.VerifyNoOtherCalls();
    }
}
