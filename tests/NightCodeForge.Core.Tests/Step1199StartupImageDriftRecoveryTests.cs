using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Tests.Fixtures;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests;

/// <summary>
/// Step 11.99: StartupRecoveryService eagerly reconciles image drift for surviving recoverable task containers
/// before resuming active task execution, skips non-recoverable/reaped tasks, and fails fast on recreation errors.
/// </summary>
public sealed class Step1199StartupImageDriftRecoveryTests
{
    private readonly InMemoryTaskRepository _taskRepo = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepo = new();
    private readonly FakeGitWorkspaceManager _gitManager = new();

    private (StartupRecoveryService Service, Mock<IExecutionEnvironmentProvider> EnvProvider, Mock<IActiveTaskRecoveryService> ActiveRecovery) BuildSut()
    {
        var envProvider = new Mock<IExecutionEnvironmentProvider>();
        var activeRecovery = new Mock<IActiveTaskRecoveryService>();
        activeRecovery
            .Setup(r => r.RecoverAllActiveTasksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        var gitRunner = new Mock<IGitCliRunner>();
        gitRunner
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var gitRecovery = new WorkspaceGitRecoveryService(
            gitRunner.Object,
            _gitManager,
            new Mock<IWorkspacePathResolver>().Object,
            new Mock<IProcessRunner>().Object,
            _taskRepo,
            NullLogger<WorkspaceGitRecoveryService>.Instance);

        var service = new StartupRecoveryService(
            _workspaceRepo,
            _taskRepo,
            gitRecovery,
            activeRecovery.Object,
            envProvider.Object,
            NullLogger<StartupRecoveryService>.Instance);

        return (service, envProvider, activeRecovery);
    }

    [Fact]
    public async Task ReconcileWorkspacesAsync_ReconcilesOnlySurvivingActiveTaskContainers_BeforeResumingTasks()
    {
        var workspace = new Workspace
        {
            Id = 10,
            Name = "ComicGenCLI",
            RepositoryPath = "C:/test/comicgen",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };
        await _workspaceRepo.CreateAsync(workspace);

        var activeTask = await _taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 10, Status = TaskOverallStatus.Open });
        var closedTask = await _taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 10, Status = TaskOverallStatus.Closed });
        var readyTask = await _taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 10, Status = TaskOverallStatus.Ready });

        var callOrder = new List<string>();
        var (service, envProvider, activeRecovery) = BuildSut();

        envProvider
            .Setup(p => p.ListTaskContainerIdsAsync(It.Is<Workspace>(w => w.Id == 10), It.IsAny<CancellationToken>()))
            .ReturnsAsync([closedTask.Id, readyTask.Id, activeTask.Id]);

        envProvider
            .Setup(p => p.ReconcileTaskContainerImageAsync(It.Is<Workspace>(w => w.Id == 10), activeTask.Id, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("reconcile-image"))
            .ReturnsAsync(new ContainerImageDriftRecoveryResult(
                workspace.Id,
                activeTask.Id,
                $"ncf-sandbox-10-task-{activeTask.Id}",
                ContainerImageDriftOutcome.Recreated,
                "ncf-stack-old111:v7",
                "ncf-stack-new222:v7",
                "Image mismatch: 'ncf-stack-old111:v7' vs 'ncf-stack-new222:v7'"));

        activeRecovery
            .Setup(r => r.RecoverAllActiveTasksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("recover-active"))
            .ReturnsAsync(1);

        await service.ReconcileWorkspacesAsync();

        Assert.Equal(["reconcile-image", "recover-active"], callOrder);
        envProvider.Verify(p => p.ReconcileTaskContainerImageAsync(It.IsAny<Workspace>(), closedTask.Id, It.IsAny<CancellationToken>()), Times.Never);
        envProvider.Verify(p => p.ReconcileTaskContainerImageAsync(It.IsAny<Workspace>(), readyTask.Id, It.IsAny<CancellationToken>()), Times.Never);
        envProvider.Verify(p => p.ReconcileTaskContainerImageAsync(It.IsAny<Workspace>(), activeTask.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileWorkspacesAsync_WhenEagerRecreationFails_FailsFastWithoutResumingTasks()
    {
        var workspace = new Workspace
        {
            Id = 11,
            Name = "FailFastWS",
            RepositoryPath = "C:/test/failfast",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };
        await _workspaceRepo.CreateAsync(workspace);

        var activeTask = await _taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 11, Status = TaskOverallStatus.Implemented });
        var (service, envProvider, activeRecovery) = BuildSut();

        envProvider
            .Setup(p => p.ListTaskContainerIdsAsync(It.Is<Workspace>(w => w.Id == 11), It.IsAny<CancellationToken>()))
            .ReturnsAsync([activeTask.Id]);

        envProvider
            .Setup(p => p.ReconcileTaskContainerImageAsync(It.Is<Workspace>(w => w.Id == 11), activeTask.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Failed to build target image ncf-stack-new222:v7"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReconcileWorkspacesAsync());
        Assert.Contains("ncf-stack-new222:v7", ex.Message, StringComparison.Ordinal);

        activeRecovery.Verify(
            r => r.RecoverAllActiveTasksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
