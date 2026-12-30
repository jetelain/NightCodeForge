using System.Net;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Lifecycle;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Lifecycle;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Tests.Handoff;

public sealed class HandoffWebServicesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_web_handoff_svc_{Guid.NewGuid():N}");

    public HandoffWebServicesTests()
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
    public void HandoffDownloadRegistry_RegistersValidatesAndResolvesFiles()
    {
        var registry = new HandoffDownloadRegistry();
        var bundleId = Guid.NewGuid();
        var filePath = Path.Combine(_tempDir, "bundle.ncf-handoff");
        File.WriteAllText(filePath, "zip");

        Assert.Throws<ArgumentException>(() => registry.Register(Guid.Empty, filePath, "bundle.ncf-handoff"));
        registry.Register(bundleId, filePath, "../ignored-dir/bundle.ncf-handoff");

        Assert.True(registry.TryGet(bundleId, out var resolvedPath, out var resolvedName));
        Assert.Equal(Path.GetFullPath(filePath), resolvedPath);
        Assert.Equal("bundle.ncf-handoff", resolvedName);

        File.Delete(filePath);
        Assert.False(registry.TryGet(bundleId, out _, out _));
    }

    [Fact]
    public async Task HandoffHostRestartService_DetectsSupervision_AndSetsPlannedExitCode75()
    {
        var previousEnv = Environment.GetEnvironmentVariable(HandoffConstants.SupervisedByLauncherEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(HandoffConstants.SupervisedByLauncherEnvironmentVariable, HandoffConstants.SupervisedByLauncherValue);

            var logsDir = Path.Combine(_tempDir, "logs");
            Directory.CreateDirectory(logsDir);
            var store = new InstanceLifecycleStateStore(Path.Combine(logsDir, "instance-lifecycle.json"), new SystemProcessLivenessChecker());
            var info = new HostLifecycleInfo(123, "sess", "1.0.0", "Production", _tempDir, logsDir, UserConfigLoadStatus.Absent, DateTimeOffset.UtcNow, "OS", ".NET");
            using var monitor = new HostLifecycleMonitor(store, info, NullLogger<HostLifecycleMonitor>.Instance, TimeProvider.System, () => { }, _ => { });

            using var stoppingCts = new CancellationTokenSource();
            var stoppedTcs = new TaskCompletionSource();
            var lifetime = new Mock<IHostApplicationLifetime>();
            lifetime.SetupGet(l => l.ApplicationStopping).Returns(stoppingCts.Token);
            lifetime.Setup(l => l.StopApplication()).Callback(() => stoppedTcs.TrySetResult());

            var svc = new HandoffHostRestartService(monitor, lifetime.Object, NullLogger<HandoffHostRestartService>.Instance);
            Assert.True(svc.IsSupervisedByLauncher);

            svc.RequestRestartSwap();
            Assert.Equal(HandoffConstants.ExitCodeRestartRequested, monitor.PlannedExitCode);
            await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HandoffConstants.SupervisedByLauncherEnvironmentVariable, previousEnv);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task HandoffWebService_Export_SetsTailscaleRouteReleasedBasedOnAutoServe(bool autoServe, bool expectedReleased)
    {
        var bundleId = Guid.NewGuid();
        var bundleEngine = new Mock<IHandoffBundleEngine>();
        bundleEngine
            .Setup(e => e.ExportBundleAsync(It.IsAny<HandoffExportRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HandoffExportRequest req, CancellationToken _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(req.OutputBundlePath)!);
                File.WriteAllText(req.OutputBundlePath, "bundle");
                return new HandoffExportResult(
                    req.OutputBundlePath,
                    bundleId,
                    "abc123",
                    6,
                    new HandoffManifest { BundleId = bundleId },
                    EnteredStandby: !req.IsBackupOnly);
            });

        var tailscaleServe = new Mock<ITailscaleServeService>();
        tailscaleServe.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = autoServe });

        var collab = new HandoffWebCollaborators(
            new StubHostEnvironment(_tempDir),
            bundleEngine.Object,
            Mock.Of<IHandoffPreflightService>(),
            Mock.Of<ITaildropTransferService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            new FileMachineBindingsStore(_tempDir),
            Mock.Of<IWslMetadataService>(),
            Mock.Of<IGitCliRunner>(),
            tailscaleServe.Object);

        var svc = new HandoffWebService(
            collab,
            new InMemoryWorkspaceRepository(),
            new InMemoryTaskAttachmentRepository(new InMemoryTaskRepository()),
            TestServices.CreateOperationsControlService(isPaused: true),
            new HandoffDatabaseConnections("Data Source=main.db;", "Data Source=hangfire.db;"),
            new HandoffDownloadRegistry(),
            Mock.Of<IHandoffHostRestartService>(),
            NullLogger<HandoffWebService>.Instance);

        var result = await svc.ExportAsync(new HandoffWebExportRequest(
            HandoffExportDeliveryMode.LocalDownload,
            TaildropPeerTarget: null,
            HandoffDirtyTreePolicy.IncludeAsPatch,
            new Dictionary<Guid, HandoffDirtyTreePolicy>(),
            IsBackupOnly: false));

        Assert.Equal(expectedReleased, result.TailscaleRouteReleased);
        Assert.Equal($"{HandoffEndpoints.RoutePrefix}/bundles/{bundleId:D}", result.DownloadUrl);
    }

    [Fact]
    public async Task HandoffWebService_SaveUploadedBundle_CleansPartialFileOnCancellation_AndExecuteImportIncludesBootId()
    {
        var bundleEngine = new Mock<IHandoffBundleEngine>();
        var bundleId = Guid.NewGuid();
        var stagedDb = Path.Combine(_tempDir, HandoffConstants.StagingDirectoryName, "run-1", "nightcodeforge.db");
        Directory.CreateDirectory(Path.GetDirectoryName(stagedDb)!);
        await File.WriteAllTextAsync(stagedDb, "db");

        bundleEngine
            .Setup(e => e.ImportBundleAsync(It.IsAny<HandoffImportRequest>(), "Data Source=custom_main.db;", "Data Source=custom_hf.db;", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffImportResult(
                bundleId,
                new HandoffManifest { BundleId = bundleId, SourceMachineName = "DESKTOP", HasLocalRoutingProfiles = true },
                new TargetDatabaseClassification(TargetDatabaseState.FreshEmptyDatabase, "custom_main.db", 0, 0, InstanceOwnershipState.Active, false),
                new Dictionary<Guid, WorkspaceMachineBinding>(),
                DatabaseSwapped: false,
                StagedDatabasePath: stagedDb,
                BackupDatabasePath: null));

        var restartSvc = new Mock<IHandoffHostRestartService>();
        restartSvc.SetupGet(r => r.IsSupervisedByLauncher).Returns(true);

        var collab = new HandoffWebCollaborators(
            new StubHostEnvironment(_tempDir),
            bundleEngine.Object,
            Mock.Of<IHandoffPreflightService>(),
            Mock.Of<ITaildropTransferService>(),
            StaticActiveInstanceOwnershipStore.Instance,
            new FileMachineBindingsStore(_tempDir),
            Mock.Of<IWslMetadataService>(),
            Mock.Of<IGitCliRunner>(),
            Mock.Of<ITailscaleServeService>());

        var svc = new HandoffWebService(
            collab,
            new InMemoryWorkspaceRepository(),
            new InMemoryTaskAttachmentRepository(new InMemoryTaskRepository()),
            TestServices.CreateOperationsControlService(isPaused: true),
            new HandoffDatabaseConnections("Data Source=custom_main.db;", "Data Source=custom_hf.db;"),
            new HandoffDownloadRegistry(),
            restartSvc.Object,
            NullLogger<HandoffWebService>.Instance);

        using var failingStream = new FailingAfterFirstReadStream();
        await Assert.ThrowsAsync<IOException>(() => svc.SaveUploadedBundleAsync(failingStream, "partial.ncf-handoff"));
        var uploadsDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(_tempDir), HandoffConstants.UploadsDirectoryName);
        Assert.Empty(Directory.GetFiles(uploadsDir));

        var execResult = await svc.ExecuteImportAsync(new HandoffWebImportRequest(
            Path.Combine(_tempDir, "bundle.ncf-handoff"),
            null,
            false,
            new Dictionary<Guid, WorkspaceMachineBinding>(),
            false,
            false,
            true,
            MachineRoutingTargetOverride.RemapLocalToRemote));

        Assert.Equal(HandoffImportRestartOutcome.SupervisedAutoRestart, execResult.RestartOutcome);
        Assert.Equal(HandoffEndpoints.CurrentBootId, execResult.CurrentBootId);
        restartSvc.Verify(r => r.RequestRestartSwap(), Times.Once);
        Assert.Equal(MachineRoutingTargetOverride.RemapLocalToRemote, new FileMachineBindingsStore(_tempDir).Load().RoutingTargetOverride);
    }

    [Fact]
    public async Task ReadinessChecklistService_EvaluatesAllFiveChecks_AndBypassesShowcaseMode()
    {
        HandoffStartupCoordinator.WritePostImportBanner(_tempDir, new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1,
            KeptPaused = true
        });

        var showcaseTrue = new ShowcaseOverlayProvider(isShowcaseEnabled: true, showcaseDirectory: null, overlayPath: null, currentOverlay: null);
        var showcaseSvc = CreateReadinessService(showcaseTrue, new InMemoryWorkspaceRepository(), out _, out _, out _, out _);
        Assert.Null(showcaseSvc.GetActiveBannerState());
        Assert.Null(await showcaseSvc.EvaluateChecklistAsync());

        // Real mode: test Fail (missing workspace path) + Warnings (LLM unreachable, Docker unreachable, missing credentials, Tailscale offline)
        var repo = new InMemoryWorkspaceRepository();
        await repo.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "MissingRepo",
            RepositoryPath = Path.Combine(_tempDir, "does-not-exist"),
            ExecutionMode = ExecutionMode.ContainerSandbox,
            WslDistribution = "Ubuntu",
            GitHubSettings = new GitHubIntegrationSettings { Enabled = true }
        });

        var showcaseFalse = new ShowcaseOverlayProvider(isShowcaseEnabled: false, showcaseDirectory: null, overlayPath: null, currentOverlay: null);
        var svc = CreateReadinessService(showcaseFalse, repo, out var llmMock, out var runnerMock, out var secretsMock, out var tailscaleMock);

        llmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("Connection refused"));
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "docker not running"));
        secretsMock.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns((string?)null);
        secretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns((string?)null);
        tailscaleMock.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf" });
        tailscaleMock.Setup(t => t.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, null, null, null, null, null, null, "offline"));

        var report = await svc.EvaluateChecklistAsync();
        Assert.NotNull(report);
        Assert.Equal(6, report!.Checks.Count);
        Assert.Equal(ReadinessCheckSeverity.Fail, report.Checks[0].Severity);
        Assert.Equal(ReadinessCheckSeverity.Warning, report.Checks[1].Severity);
        Assert.Equal(ReadinessCheckSeverity.Warning, report.Checks[2].Severity);
        Assert.Equal(ReadinessCheckSeverity.Warning, report.Checks[3].Severity);
        Assert.Equal(ReadinessCheckSeverity.Warning, report.Checks[4].Severity);
        Assert.Equal(ReadinessCheckSeverity.Pass, report.Checks[5].Severity);
        Assert.Equal(HandoffReadinessChecklistService.SandboxCheckTitle, report.Checks[5].Title);

        // Pass path when directory exists, LLM connected, Docker active, tokens present, Tailscale active
        var existingRepo = Path.Combine(_tempDir, "existing-repo");
        Directory.CreateDirectory(existingRepo);
        var existingWs = (await repo.GetAllAsync())[0];
        existingWs.RepositoryPath = existingRepo;
        await repo.UpdateAsync(existingWs);

        llmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OllamaRouter, "http://localhost:11434", "1.0", []));
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "27.0.0", string.Empty));
        secretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns("ollama-key");
        tailscaleMock.Setup(t => t.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(TailscaleDaemonState.Active, "1.78", "laptop.ts.net", "ts.net", "100.64.0.2", "127.0.0.1:5270", "https://ncf.ts.net"));

        var passReport = await svc.EvaluateChecklistAsync();
        Assert.NotNull(passReport);
        Assert.All(passReport!.Checks, c => Assert.Equal(ReadinessCheckSeverity.Pass, c.Severity));
    }

    [Fact]
    public async Task ReadinessChecklist_OpenAiCredentials_AllowsUnauthenticatedLanEndpoint_WarnsOnPublicCloudWithoutKey()
    {
        HandoffStartupCoordinator.WritePostImportBanner(_tempDir, new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 0,
            KeptPaused = true
        });

        var showcaseFalse = new ShowcaseOverlayProvider(isShowcaseEnabled: false, showcaseDirectory: null, overlayPath: null, currentOverlay: null);

        var lanOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://192.168.1.50:1234/v1" }
        };
        var lanSvc = CreateReadinessService(
            showcaseFalse,
            new InMemoryWorkspaceRepository(),
            out var lanLlmMock,
            out _,
            out var lanSecretsMock,
            out var lanTailscaleMock,
            lanOptions);
        lanLlmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, "http://192.168.1.50:1234/v1", "v1", []));
        lanSecretsMock.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns((string?)null);
        lanSecretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns("ollama-key");
        lanTailscaleMock.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = false });
        lanTailscaleMock.Setup(t => t.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, null, null, null, null, null, null, null));

        var lanReport = await lanSvc.EvaluateChecklistAsync();
        Assert.NotNull(lanReport);
        var lanCredCheck = Assert.Single(lanReport!.Checks, c => c.Title.Contains("Credentials", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ReadinessCheckSeverity.Pass, lanCredCheck.Severity);

        var publicOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };
        var publicSvc = CreateReadinessService(
            showcaseFalse,
            new InMemoryWorkspaceRepository(),
            out var publicLlmMock,
            out _,
            out var publicSecretsMock,
            out var publicTailscaleMock,
            publicOptions);
        publicLlmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(false, LlmProviderType.OpenAiCompatible, "https://openrouter.ai/api/v1", "v1", []));
        publicSecretsMock.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns((string?)null);
        publicSecretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns("ollama-key");
        publicTailscaleMock.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = false });
        publicTailscaleMock.Setup(t => t.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, null, null, null, null, null, null, null));

        var publicReport = await publicSvc.EvaluateChecklistAsync();
        Assert.NotNull(publicReport);
        var publicCredCheck = Assert.Single(publicReport!.Checks, c => c.Title.Contains("Credentials", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ReadinessCheckSeverity.Warning, publicCredCheck.Severity);
        Assert.Contains("openrouter.ai", publicCredCheck.Detail);
    }

    private HandoffReadinessChecklistService CreateReadinessService(
        IShowcaseOverlayProvider showcaseOverlay,
        IWorkspaceRepository workspaceRepo,
        out Mock<ILlmGatewayService> llmMock,
        out Mock<IProcessRunner> runnerMock,
        out Mock<IApiKeySecretStore> secretsMock,
        out Mock<ITailscaleServeService> tailscaleMock,
        LlmProviderOptions? overrideLlmOptions = null,
        ISandboxCustomizationHandoffReadinessService? sandboxReadinessService = null,
        IMachineBindingsStore? machineBindingsStore = null)
    {
        llmMock = new Mock<ILlmGatewayService>();
        runnerMock = new Mock<IProcessRunner>();
        secretsMock = new Mock<IApiKeySecretStore>();
        tailscaleMock = new Mock<ITailscaleServeService>();

        var wslVerifier = new Mock<IHandoffWslPreflightVerifier>();
        var llmMonitor = new Mock<IOptionsMonitor<LlmProviderOptions>>();
        llmMonitor.SetupGet(m => m.CurrentValue).Returns(overrideLlmOptions ?? new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://localhost:11434" });

        var searchSettings = new Mock<IWebSearchSettingsService>();
        searchSettings.Setup(s => s.GetSettings()).Returns(new WebSearchSettings { Provider = WebSearchSettings.DefaultProvider });

        var ghTokenStore = new Mock<IGitHubTokenStore>();
        ghTokenStore.Setup(g => g.HasTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var defaultSandboxReadiness = sandboxReadinessService;
        if (defaultSandboxReadiness is null)
        {
            var readinessMock = new Mock<ISandboxCustomizationHandoffReadinessService>();
            readinessMock.Setup(r => r.EvaluateCurrentDatabaseAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SandboxCustomizationHandoffReadinessReport([], []));
            defaultSandboxReadiness = readinessMock.Object;
        }

        var context = new HandoffReadinessProbeContext(
            new StubHostEnvironment(_tempDir),
            showcaseOverlay,
            workspaceRepo,
            wslVerifier.Object,
            llmMock.Object,
            llmMonitor.Object,
            searchSettings.Object,
            ghTokenStore.Object,
            secretsMock.Object);

        return new HandoffReadinessChecklistService(
            context,
            tailscaleMock.Object,
            runnerMock.Object,
            TestServices.CreateOperationsControlService(isPaused: true),
            defaultSandboxReadiness,
            machineBindingsStore ?? new FileMachineBindingsStore(_tempDir),
            NullLogger<HandoffReadinessChecklistService>.Instance);
    }

    [Fact]
    public async Task ReadinessChecklistService_SurfacesMissingSandboxSecretsWithDeepLinksAndUnboundHostRefs()
    {
        HandoffStartupCoordinator.WritePostImportBanner(_tempDir, new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1,
            KeptPaused = true
        });

        var wsUid = Guid.NewGuid();
        var repo = new InMemoryWorkspaceRepository();
        var ws = await repo.CreateAsync(new Workspace
        {
            Uid = wsUid,
            Name = "TargetRepo",
            RepositoryPath = _tempDir,
            ExecutionMode = ExecutionMode.BareHost
        });

        var mountUid = Guid.NewGuid();
        var sandboxReadiness = new Mock<ISandboxCustomizationHandoffReadinessService>();
        sandboxReadiness.Setup(s => s.EvaluateCurrentDatabaseAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxCustomizationHandoffReadinessReport(
                MissingSecrets:
                [
                    new MissingSandboxSecretReadinessItem(Guid.NewGuid(), "GLOBAL_KEY", NightCodeForge.Core.Security.SandboxSecretScope.Global, null, null, null),
                    new MissingSandboxSecretReadinessItem(Guid.NewGuid(), "WS_KEY", NightCodeForge.Core.Security.SandboxSecretScope.Workspace, wsUid, ws.Name, "ws secret")
                ],
                UnboundHostReferenceMounts:
                [
                    new UnboundHostReferenceMountReadinessItem(mountUid, "shared-docs", NightCodeForge.Core.Security.SandboxSecretScope.Global, null, null, "/missing/path", null, "Path does not exist")
                ]));

        var bindings = new FileMachineBindingsStore(_tempDir);
        bindings.UpsertSandboxReferencePath(mountUid, "/new/local/override");

        var showcaseFalse = new ShowcaseOverlayProvider(false, null, null, null);
        var svc = CreateReadinessService(
            showcaseFalse,
            repo,
            out var llmMock,
            out var runnerMock,
            out var secretsMock,
            out var tailscaleMock,
            sandboxReadinessService: sandboxReadiness.Object,
            machineBindingsStore: bindings);

        llmMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OllamaRouter, "http://localhost:11434", "1.0", []));
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "27.0.0", string.Empty));
        secretsMock.Setup(s => s.ResolveEffectiveOllamaWebSearchApiKey()).Returns("ollama-key");
        tailscaleMock.Setup(t => t.GetCurrentOptions()).Returns(new TailscaleOptions { AutoServe = false });

        var report = await svc.EvaluateChecklistAsync();
        Assert.NotNull(report);
        Assert.Equal(6, report!.Checks.Count);
        var sandboxCheck = report.Checks.Single(c => c.Title == HandoffReadinessChecklistService.SandboxCheckTitle);
        Assert.Equal(ReadinessCheckSeverity.Warning, sandboxCheck.Severity);
        Assert.NotNull(report.SandboxDetails);
        Assert.Equal(2, report.SandboxDetails!.MissingSecrets.Count);
        Assert.Equal(SandboxCustomizationUiConstants.GlobalSettingsDeepLink, report.SandboxDetails.MissingSecrets[0].SettingsDeepLink);
        Assert.Equal(SandboxCustomizationUiConstants.BuildWorkspaceSettingsDeepLink(ws.Id), report.SandboxDetails.MissingSecrets[1].SettingsDeepLink);
        Assert.Equal(ws.Id, report.SandboxDetails.MissingSecrets[1].WorkspaceId);
        var unbound = Assert.Single(report.SandboxDetails.UnboundHostReferenceMounts);
        Assert.Equal("/new/local/override", unbound.MachineBindingOverridePath);
    }

    private sealed class FailingAfterFirstReadStream : Stream
    {
        private bool _firstRead = true;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Simulated stream interruption");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_firstRead)
            {
                _firstRead = false;
                buffer.Span[0] = (byte)'P';
                return ValueTask.FromResult(1);
            }

            throw new IOException("Simulated stream interruption");
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("192.168.1.50", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData(null, false)]
    public void HandoffEndpoints_IsLoopbackRequest_ValidatesRemoteAddress(string? ipString, bool expectedLoopback)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = ipString is null ? null : IPAddress.Parse(ipString);

        Assert.Equal(expectedLoopback, HandoffEndpoints.IsLoopbackRequest(context));
    }

    [Theory]
    [InlineData("203.0.113.10")]
    [InlineData(null)]
    public void HandoffEndpoints_RequestShutdown_RejectsNonLoopbackOrMissingIpWith403(string? ipString)
    {
        var logsDir = Path.Combine(_tempDir, $"logs_403_{Guid.NewGuid():N}");
        Directory.CreateDirectory(logsDir);
        var store = new InstanceLifecycleStateStore(Path.Combine(logsDir, "instance-lifecycle.json"), new SystemProcessLivenessChecker());
        var info = new HostLifecycleInfo(123, "sess", "1.0.0", "Production", _tempDir, logsDir, UserConfigLoadStatus.Absent, DateTimeOffset.UtcNow, "OS", ".NET");
        using var monitor = new HostLifecycleMonitor(store, info, NullLogger<HostLifecycleMonitor>.Instance, TimeProvider.System, () => { }, _ => { });
        monitor.BeginStartup();

        var lifetime = new Mock<IHostApplicationLifetime>();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = ipString is null ? null : IPAddress.Parse(ipString);

        var result = HandoffEndpoints.RequestShutdown(context, monitor, lifetime.Object, NullLoggerFactory.Instance);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);

        Assert.Equal(StatusCodes.Status403Forbidden, statusResult.StatusCode);
        var state = store.InspectPreviousRun(currentProcessId: 999999);
        Assert.NotEqual(HostLifecycleMonitor.TriggerGracefulShutdownApi, state.PreviousState?.ShutdownReason);
        lifetime.Verify(l => l.StopApplication(), Times.Never);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task HandoffEndpoints_RequestShutdown_LoopbackReturns202AndTriggersCleanExit(string ipString)
    {
        var logsDir = Path.Combine(_tempDir, $"logs_202_{Guid.NewGuid():N}");
        Directory.CreateDirectory(logsDir);
        var store = new InstanceLifecycleStateStore(Path.Combine(logsDir, "instance-lifecycle.json"), new SystemProcessLivenessChecker());
        var info = new HostLifecycleInfo(123, "sess", "1.0.0", "Production", _tempDir, logsDir, UserConfigLoadStatus.Absent, DateTimeOffset.UtcNow, "OS", ".NET");
        using var monitor = new HostLifecycleMonitor(store, info, NullLogger<HostLifecycleMonitor>.Instance, TimeProvider.System, () => { }, _ => { });
        monitor.BeginStartup();

        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(CancellationToken.None);
        lifetime.Setup(l => l.StopApplication()).Callback(() => stopRequested.TrySetResult());

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ipString);

        var result = HandoffEndpoints.RequestShutdown(context, monitor, lifetime.Object, NullLoggerFactory.Instance);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);

        Assert.Equal(StatusCodes.Status202Accepted, statusResult.StatusCode);
        var payload = Assert.IsType<HandoffShutdownResponse>(valueResult.Value);
        Assert.True(payload.Accepted);
        Assert.Equal(HandoffEndpoints.CurrentBootId, payload.BootId);
        Assert.Equal(HostExitCodes.ExitCodeSuccess, monitor.PlannedExitCode);

        await stopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.MarkRunCompleted();

        var state = store.InspectPreviousRun(currentProcessId: 999999);
        Assert.Equal(PreviousInstanceAssessmentKind.StoppedCleanly, state.Kind);
        Assert.Equal(HostExitCodes.ExitCodeSuccess, state.PreviousState?.ExitCode);
        Assert.Equal(HostLifecycleMonitor.TriggerGracefulShutdownApi, state.PreviousState?.ShutdownReason);

        lifetime.Verify(l => l.StopApplication(), Times.Once);
    }

    [Theory]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "null")]
    [InlineData("Origin", "http://localhost:5270")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Sec-Fetch-Site", "same-origin")]
    public void HandoffEndpoints_RequestShutdown_RejectsBrowserOriginOrFetchSiteHeadersWith403(string headerName, string headerValue)
    {
        var logsDir = Path.Combine(_tempDir, $"logs_csrf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(logsDir);
        var store = new InstanceLifecycleStateStore(Path.Combine(logsDir, "instance-lifecycle.json"), new SystemProcessLivenessChecker());
        var info = new HostLifecycleInfo(123, "sess", "1.0.0", "Production", _tempDir, logsDir, UserConfigLoadStatus.Absent, DateTimeOffset.UtcNow, "OS", ".NET");
        using var monitor = new HostLifecycleMonitor(store, info, NullLogger<HostLifecycleMonitor>.Instance, TimeProvider.System, () => { }, _ => { });
        monitor.BeginStartup();

        var lifetime = new Mock<IHostApplicationLifetime>();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers[headerName] = headerValue;

        Assert.False(HandoffEndpoints.IsAllowedShutdownRequest(context));
        var result = HandoffEndpoints.RequestShutdown(context, monitor, lifetime.Object, NullLoggerFactory.Instance);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);

        Assert.Equal(StatusCodes.Status403Forbidden, statusResult.StatusCode);
        var state = store.InspectPreviousRun(currentProcessId: 999999);
        Assert.NotEqual(HostLifecycleMonitor.TriggerGracefulShutdownApi, state.PreviousState?.ShutdownReason);
        lifetime.Verify(l => l.StopApplication(), Times.Never);
    }

    [Fact]
    public async Task HandoffEndpoints_RequestShutdown_LoopbackWithSecFetchSiteNoneReturns202()
    {
        var logsDir = Path.Combine(_tempDir, $"logs_none_{Guid.NewGuid():N}");
        Directory.CreateDirectory(logsDir);
        var store = new InstanceLifecycleStateStore(Path.Combine(logsDir, "instance-lifecycle.json"), new SystemProcessLivenessChecker());
        var info = new HostLifecycleInfo(123, "sess", "1.0.0", "Production", _tempDir, logsDir, UserConfigLoadStatus.Absent, DateTimeOffset.UtcNow, "OS", ".NET");
        using var monitor = new HostLifecycleMonitor(store, info, NullLogger<HostLifecycleMonitor>.Instance, TimeProvider.System, () => { }, _ => { });
        monitor.BeginStartup();

        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(CancellationToken.None);
        lifetime.Setup(l => l.StopApplication()).Callback(() => stopRequested.TrySetResult());

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["Sec-Fetch-Site"] = "none";

        Assert.True(HandoffEndpoints.IsAllowedShutdownRequest(context));
        var result = HandoffEndpoints.RequestShutdown(context, monitor, lifetime.Object, NullLoggerFactory.Instance);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status202Accepted, statusResult.StatusCode);

        await stopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifetime.Verify(l => l.StopApplication(), Times.Once);
    }
}
