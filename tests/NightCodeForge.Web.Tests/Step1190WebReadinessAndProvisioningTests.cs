using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Web.Models;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Tests;

public sealed class Step1190WebReadinessAndProvisioningTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1190-web-{Guid.NewGuid():N}");

    public Step1190WebReadinessAndProvisioningTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "NightCodeForge.Web";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task HandoffReadinessChecklistService_DoesNotPassOnPodmanWhenDockerIsMissing()
    {
        var existingRepo = Path.Combine(_tempDir, "repo-exists");
        Directory.CreateDirectory(existingRepo);

        var markerState = new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "SOURCE-HOST",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1,
            HasLocalRoutingProfiles = false,
            KeptPaused = true
        };
        HandoffStartupCoordinator.WritePostImportBanner(_tempDir, markerState);

        var repo = new InMemoryWorkspaceRepository();
        await repo.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "ContainerRepo",
            RepositoryPath = existingRepo,
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, "", "docker: command not found"));
        runnerMock.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "podman"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "podman version 5.0.0", ""));

        var llmMock = new Mock<ILlmGatewayService>();
        llmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OllamaRouter, "http://localhost:11434", "1.0", []));

        var llmMonitor = new Mock<IOptionsMonitor<LlmProviderOptions>>();
        llmMonitor.SetupGet(m => m.CurrentValue).Returns(new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://localhost:11434" });

        var searchSettings = new Mock<IWebSearchSettingsService>();
        searchSettings.Setup(s => s.GetSettings()).Returns(new WebSearchSettings { Provider = WebSearchSettings.DefaultProvider });

        var secretsMock = new Mock<IApiKeySecretStore>();
        secretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns("key");

        var tailscaleMock = new Mock<ITailscaleServeService>();
        tailscaleMock.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = false });

        var context = new HandoffReadinessProbeContext(
            new StubHostEnvironment(_tempDir),
            new ShowcaseOverlayProvider(false, null, null, null),
            repo,
            Mock.Of<IHandoffWslPreflightVerifier>(),
            llmMock.Object,
            llmMonitor.Object,
            searchSettings.Object,
            Mock.Of<IGitHubTokenStore>(),
            secretsMock.Object);

        var sandboxReadinessMock = new Mock<ISandboxCustomizationHandoffReadinessService>();
        sandboxReadinessMock.Setup(r => r.EvaluateCurrentDatabaseAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxCustomizationHandoffReadinessReport([], []));

        var svc = new HandoffReadinessChecklistService(
            context,
            tailscaleMock.Object,
            runnerMock.Object,
            TestServices.CreateOperationsControlService(isPaused: true),
            sandboxReadinessMock.Object,
            new FileMachineBindingsStore(_tempDir),
            NullLogger<HandoffReadinessChecklistService>.Instance);

        var report = await svc.EvaluateChecklistAsync();
        Assert.NotNull(report);
        var containerCheck = report!.Checks[2];
        Assert.Equal(ReadinessCheckSeverity.Warning, containerCheck.Severity);
        Assert.Contains("Docker", containerCheck.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("podman", containerCheck.Summary, StringComparison.OrdinalIgnoreCase);
        runnerMock.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "podman"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WorkspaceProvisioningService_SkipsWslProbeAndExt4Mirror_OnlyWhenBareHostOnWindows()
    {
        var repoDir = Path.Combine(_tempDir, "prov-BareHost");
        Directory.CreateDirectory(repoDir);

        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(m => m.ProbeEnvironment())
            .Returns(new WslProbeResult(false, null, [], "should not probe WSL"));

        var mirrorMock = new Mock<IGitMirrorSyncService>();
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu");

        var gitRunnerMock = new Mock<IGitCliRunner>();
        gitRunnerMock.Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "true", "", TimeSpan.Zero));

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        var service = new WorkspaceProvisioningService(
            new InMemoryWorkspaceRepository(),
            mirrorMock.Object,
            pathResolverMock.Object,
            wslMetaMock.Object,
            gitRunnerMock.Object,
            Mock.Of<ITaskMarkdownSyncService>(),
            Mock.Of<ITaskDiskSyncCoordinator>(),
            config,
            NullLogger<WorkspaceProvisioningService>.Instance)
        {
            IsWindowsOverride = true
        };

        var bareModel = new WorkspaceCreationModel
        {
            Name = "NativeWorkspace",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost,
            UseDedicatedAgentProfiles = false
        };

        var bareWs = await service.ProvisionWorkspaceAsync(bareModel);

        Assert.Null(bareWs.Ext4MirrorPath);
        wslMetaMock.Verify(m => m.ProbeEnvironment(), Times.Never);
        mirrorMock.Verify(m => m.InitializeMirrorAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var containerRepoDir = Path.Combine(_tempDir, "prov-ContainerSandbox");
        Directory.CreateDirectory(containerRepoDir);
        wslMetaMock.Setup(m => m.ProbeEnvironment())
            .Returns(new WslProbeResult(true, "Ubuntu", ["Ubuntu"], null));
        mirrorMock.Setup(m => m.InitializeMirrorAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("/home/dev/.nightcodeforge/wks/2/clone");

        var containerModel = new WorkspaceCreationModel
        {
            Name = "Wsl2ContainerWorkspace",
            RepositoryPath = containerRepoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            UseDedicatedAgentProfiles = false
        };

        var containerWs = await service.ProvisionWorkspaceAsync(containerModel);

        Assert.Equal("Ubuntu", containerWs.WslDistribution);
        Assert.Equal("/home/dev/.nightcodeforge/wks/2/clone", containerWs.Ext4MirrorPath);
        wslMetaMock.Verify(m => m.ProbeEnvironment(), Times.Once);
        mirrorMock.Verify(m => m.InitializeMirrorAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TaskDiskSyncCoordinator_PropagatesWorkspaceWslDistribution()
    {
        var repoDir = Path.Combine(_tempDir, "sync-coord-repo");
        Directory.CreateDirectory(repoDir);

        var markdownMock = new Mock<ITaskMarkdownSyncService>();
        markdownMock
            .Setup(m => m.SyncAllTasksFromDiskWithReportAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<int, TaskBaselineEntry>?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TaskMarkdownSyncReport.Empty);
        markdownMock
            .Setup(m => m.SyncAllTasksToDiskAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncAllToDiskResult(new Dictionary<int, string>(), new Dictionary<int, TaskBaselineEntry>()));

        var cloneHostDir = Path.Combine(_tempDir, "clone-mirror");
        Directory.CreateDirectory(cloneHostDir);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/22/clone", "Debian"))
            .Returns(cloneHostDir);

        var taskRepo = new InMemoryTaskRepository();
        var workspace = new Workspace
        {
            Id = 22,
            Name = "Debian Sync",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Debian",
            Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/22/clone",
            RepositoryPath = repoDir
        };

        var coordinator = new TaskDiskSyncCoordinator(
            markdownMock.Object,
            pathResolverMock.Object,
            taskRepo,
            Mock.Of<IOperationsTelemetryService>(),
            NullLogger<TaskDiskSyncCoordinator>.Instance);

        await coordinator.SyncWorkspaceDocsTasksAsync(workspace);

        pathResolverMock.Verify(p => p.ToHostPath("/home/dev/.nightcodeforge/wks/22/clone", "Debian"), Times.AtLeastOnce);
    }
}
