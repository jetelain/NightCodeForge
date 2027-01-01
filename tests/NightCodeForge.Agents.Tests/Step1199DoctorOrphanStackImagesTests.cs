using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Diagnostics;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow.Filtering;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public sealed class Step1199DoctorOrphanStackImagesTests
{
    private static (EnvironmentDiagnosticShellService Sut, Mock<IContainerStackImageMaintenanceService> Maintenance) BuildSut()
    {
        var workspace = new Workspace
        {
            Id = 1,
            Name = "ComicGenCLI",
            RepositoryPath = "/repo/comicgen",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var scope = SandboxScopeDescriptor.ForWorkspace(workspace, SandboxSecurityTier.Standard, taskId: null, mountTable: null);

        var factory = new Mock<IContainerEnvironmentFactory>();
        factory
            .Setup(f => f.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard, null))
            .Returns(scope);

        var env = new Mock<IExecutionEnvironment>();
        env.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        env
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(
                0,
                """
                ===NCF_DOC:IDENTITY===
                UID=1000
                GID=1000
                USER=ubuntu
                HOME=/ncf-home
                HOME_WRITABLE=1
                """,
                string.Empty,
                TimeSpan.FromMilliseconds(5)));

        var envProvider = new Mock<IExecutionEnvironmentProvider>();
        envProvider
            .Setup(p => p.GetEnvironmentAsync(scope, It.IsAny<CancellationToken>()))
            .ReturnsAsync(env.Object);

        var maintenance = new Mock<IContainerStackImageMaintenanceService>();

        var sut = new EnvironmentDiagnosticShellService(
            wsRepo.Object,
            envProvider.Object,
            factory.Object,
            new Mock<IWorkspacePathResolver>().Object,
            new Mock<ICliOutputFilterRegistry>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            SecretRedactor.CreatePatternOnly(),
            maintenance.Object,
            NullLogger<EnvironmentDiagnosticShellService>.Instance)
        {
            IsWindowsOverride = false
        };

        return (sut, maintenance);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_WhenNoOrphanedStackImages_AppendsPassedCheck()
    {
        var (sut, maintenance) = BuildSut();
        maintenance
            .Setup(m => m.PruneStackImagesAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StackImagePruneResult(
                DryRun: true,
                TotalStackImages: 1,
                KeptCount: 1,
                CandidateCount: 0,
                RemovedCount: 0,
                ReclaimableBytes: 0,
                ReclaimedBytes: 0,
                Candidates: [],
                Kept: [new StackImageEntry("ncf-stack-335528a94b7d:v7", "abc123", 8_780_000_000L, null, true, true, "Active")],
                RemovedImageTags: []));

        var checks = await sut.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: 1));

        var orphanCheck = Assert.Single(checks, c => c.Name == "Orphaned Stack Images");
        Assert.Equal(DoctorCheckStatus.Passed, orphanCheck.Status);
        Assert.Contains("0 orphaned ncf-stack-*", orphanCheck.Summary, StringComparison.Ordinal);
        Assert.All(checks, c => Assert.NotEqual(DoctorCheckStatus.Failed, c.Status));
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_WhenOrphanedStackImagesExist_AppendsWarningWithSizeAndHint()
    {
        var (sut, maintenance) = BuildSut();
        maintenance
            .Setup(m => m.PruneStackImagesAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StackImagePruneResult(
                DryRun: true,
                TotalStackImages: 3,
                KeptCount: 1,
                CandidateCount: 2,
                RemovedCount: 0,
                ReclaimableBytes: 17_570_000_000L,
                ReclaimedBytes: 0,
                Candidates:
                [
                    new StackImageEntry("ncf-stack-fed40b018131:v7", "111111111111", 8_790_000_000L, null, false, false, null),
                    new StackImageEntry("ncf-stack-d49afa2e60c2:v7", "222222222222", 8_780_000_000L, null, false, false, null)
                ],
                Kept: [new StackImageEntry("ncf-stack-335528a94b7d:v7", "333333333333", 8_780_000_000L, null, true, true, "Active")],
                RemovedImageTags: []));

        var checks = await sut.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: 1));

        var orphanCheck = Assert.Single(checks, c => c.Name == "Orphaned Stack Images");
        Assert.Equal(DoctorCheckStatus.Warning, orphanCheck.Status);
        Assert.Contains("2 orphaned ncf-stack-*", orphanCheck.Summary, StringComparison.Ordinal);
        Assert.Contains("ncf env prune-images --dry-run", orphanCheck.Summary, StringComparison.Ordinal);
        Assert.Contains("GiB", orphanCheck.Summary, StringComparison.Ordinal);
        Assert.NotNull(orphanCheck.DiagnosticOutput);
        Assert.Contains("ncf-stack-fed40b018131:v7", orphanCheck.DiagnosticOutput, StringComparison.Ordinal);
        Assert.All(checks, c => Assert.NotEqual(DoctorCheckStatus.Failed, c.Status));
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_WhenHostScanThrows_AppendsWarningWithRedactedMessage()
    {
        const string fakeSecret = "ghp_SUPERSECRETTOKEN998877665544332211";
        var (sut, maintenance) = BuildSut();
        maintenance
            .Setup(m => m.PruneStackImagesAsync(true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"docker daemon failed with token {fakeSecret}"));

        var checks = await sut.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: 1));

        var orphanCheck = Assert.Single(checks, c => c.Name == "Orphaned Stack Images");
        Assert.Equal(DoctorCheckStatus.Warning, orphanCheck.Status);
        Assert.NotNull(orphanCheck.DiagnosticOutput);
        Assert.DoesNotContain(fakeSecret, orphanCheck.DiagnosticOutput, StringComparison.Ordinal);
        Assert.All(checks, c => Assert.NotEqual(DoctorCheckStatus.Failed, c.Status));
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_OnBareHost_SkipsOrphanedStackImagesCheck()
    {
        var workspace = new Workspace
        {
            Id = 2,
            Name = "BareHostWS",
            RepositoryPath = "/repo/bare",
            ExecutionMode = ExecutionMode.BareHost
        };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var scope = SandboxScopeDescriptor.ForWorkspace(workspace, SandboxSecurityTier.Standard, taskId: null, mountTable: null);
        var factory = new Mock<IContainerEnvironmentFactory>();
        factory
            .Setup(f => f.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard, null))
            .Returns(scope);

        var env = new Mock<IExecutionEnvironment>();
        env.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        env
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(
                0,
                """
                ===NCF_DOC:IDENTITY===
                UID=1000
                GID=1000
                USER=ubuntu
                HOME=/home/ubuntu
                HOME_WRITABLE=1
                """,
                string.Empty,
                TimeSpan.FromMilliseconds(5)));

        var envProvider = new Mock<IExecutionEnvironmentProvider>();
        envProvider
            .Setup(p => p.GetEnvironmentAsync(scope, It.IsAny<CancellationToken>()))
            .ReturnsAsync(env.Object);

        var maintenance = new Mock<IContainerStackImageMaintenanceService>();

        var sut = new EnvironmentDiagnosticShellService(
            wsRepo.Object,
            envProvider.Object,
            factory.Object,
            new Mock<IWorkspacePathResolver>().Object,
            new Mock<ICliOutputFilterRegistry>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            SecretRedactor.CreatePatternOnly(),
            maintenance.Object,
            NullLogger<EnvironmentDiagnosticShellService>.Instance)
        {
            IsWindowsOverride = false
        };

        var checks = await sut.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: 2));

        Assert.DoesNotContain(checks, c => c.Name == "Orphaned Stack Images");
        maintenance.Verify(m => m.PruneStackImagesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
