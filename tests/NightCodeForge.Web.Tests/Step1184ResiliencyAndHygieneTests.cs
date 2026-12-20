using System.Text.RegularExpressions;
using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Middleware;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tests.Fixtures;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class Step1184ResiliencyAndHygieneTests : BunitContext
{
    public Step1184ResiliencyAndHygieneTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void ActiveOperationsHero_WhenInStandby_DisablesResumeAndDoesNotCallResumeService()
    {
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(Array.Empty<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(Array.Empty<ShellCommandRecord>());

        var opsControlMock = new Mock<IOperationsControlService>();
        opsControlMock.Setup(o => o.IsPaused).Returns(true);
        opsControlMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Idle);
        opsControlMock.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.IsStandby).Returns(true);
        ownershipMock.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = InstanceOwnershipState.Standby,
            BundleId = Guid.NewGuid(),
            HandedOffAtUtc = DateTimeOffset.UtcNow,
            TargetPeerLabel = "laptop-peer",
            SourceMachineName = "desktop-host"
        });

        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var uiService = new OperationsTelemetryUiService(hubConnection, telemetryMock.Object);

        Services.AddSingleton(workerState);
        Services.AddSingleton(uiService);
        Services.AddSingleton(opsControlMock.Object);
        Services.AddSingleton(ownershipMock.Object);
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<ActiveOperationsHero>();

        var resumeBtn = cut.Find("#btn-hero-resume-operations");
        Assert.True(resumeBtn.HasAttribute("disabled"));
        Assert.Contains("Standby (Locked)", resumeBtn.TextContent);

        resumeBtn.Click();
        opsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ActiveOperationsHero_WhenInStandby_DisablesRetryDeferred_AndUpdatesOnRuntimeOwnershipChange()
    {
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(Array.Empty<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(Array.Empty<ShellCommandRecord>());

        var isPaused = false;
        var opsControlMock = new Mock<IOperationsControlService>();
        opsControlMock.Setup(o => o.IsPaused).Returns(() => isPaused);
        opsControlMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Idle);
        opsControlMock.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        var isStandby = true;
        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.IsStandby).Returns(() => isStandby);

        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hubConnection = TestHubConnectionHelper.Create(workerStateService: workerState);
        var uiService = new OperationsTelemetryUiService(hubConnection, telemetryMock.Object);

        Services.AddSingleton(workerState);
        Services.AddSingleton(uiService);
        Services.AddSingleton(opsControlMock.Object);
        Services.AddSingleton(ownershipMock.Object);
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);

        var cut = Render<ActiveOperationsHero>();
        var retryBtn = cut.Find("#btn-hero-retry-deferred");
        Assert.True(retryBtn.HasAttribute("disabled"));
        retryBtn.Click();
        opsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);

        isPaused = true;
        isStandby = false;
        ownershipMock.Raise(o => o.OwnershipChanged += null, InstanceOwnershipRecord.CreateActive());
        Assert.False(cut.Find("#btn-hero-resume-operations").HasAttribute("disabled"));

        isStandby = true;
        ownershipMock.Raise(
            o => o.OwnershipChanged += null,
            new InstanceOwnershipRecord
            {
                State = InstanceOwnershipState.Standby,
                BundleId = Guid.NewGuid(),
                HandedOffAtUtc = DateTimeOffset.UtcNow,
                TargetPeerLabel = "laptop-peer",
                SourceMachineName = "desktop-host"
            });

        var lockedBtn = cut.Find("#btn-hero-resume-operations");
        Assert.True(lockedBtn.HasAttribute("disabled"));
        Assert.Contains("Standby (Locked)", lockedBtn.TextContent);
    }

    [Fact]
    public async Task GatewayReadinessUiService_DetectsOpenAiMissingKey_EmptyAllowlist_AndOfflineOllama()
    {
        var secretStore = new FakeApiKeySecretStore();
        var apiKeyUi = new ApiKeySettingsUiService(secretStore, _ => null);
        var allowlistCache = new OpenAiModelAllowlistCache();
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(false, LlmProviderType.OpenAiCompatible, options.EffectiveEndpoint, "v1", []));

        var readiness = new GatewayReadinessUiService(
            gatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(options),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        // 1. Missing API key on remote endpoint
        var missingKeyWarning = await readiness.CheckReadinessAsync();
        Assert.NotNull(missingKeyWarning);
        Assert.Contains("API Key Missing", missingKeyWarning!.Title);
        Assert.Equal("/settings", missingKeyWarning.ActionHref);

        // 2. API key present, but no discovered models and no manual allowed models
        secretStore.SetOpenAiApiKey("https://openrouter.ai/api/v1", "sk-or-test");
        var unverifiedWarning = await readiness.CheckReadinessAsync();
        Assert.NotNull(unverifiedWarning);
        Assert.Contains("Unverified", unverifiedWarning!.Title);

        // 3. Discovered models populated + gateway reports connected -> healthy (null)
        allowlistCache.SetDiscoveredModels([new AvailableModelInfo("openai/gpt-4o", "GPT-4o")]);
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, options.EffectiveEndpoint, "v1", []));
        Assert.Null(await readiness.CheckReadinessAsync());

        // 4. OllamaRouter offline -> warning linking to /settings
        var ollamaGatewayMock = new Mock<ILlmGatewayService>();
        ollamaGatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        ollamaGatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(false, LlmProviderType.OllamaRouter, "http://localhost:11434", string.Empty, []));

        var ollamaReadiness = new GatewayReadinessUiService(
            ollamaGatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter }),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        var offlineWarning = await ollamaReadiness.CheckReadinessAsync();
        Assert.NotNull(offlineWarning);
        Assert.Contains("Offline", offlineWarning!.Title);
        Assert.Equal("/settings", offlineWarning.ActionHref);
    }

    [Fact]
    public async Task GatewayReadinessUiService_HandlesBlankOpenAiEndpoint_OfflineStatus_AndProbeExceptions()
    {
        var secretStore = new FakeApiKeySecretStore();
        var apiKeyUi = new ApiKeySettingsUiService(secretStore, _ => null);
        var allowlistCache = new OpenAiModelAllowlistCache();

        // 1. Blank OpenAiCompatible.Endpoint must not fall back to Ollama loopback Endpoint
        var blankOpenAiOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "http://localhost:11434",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "gpt-4o" }]
            }
        };
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);

        var blankReadiness = new GatewayReadinessUiService(
            gatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(blankOpenAiOptions),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        var blankWarning = await blankReadiness.CheckReadinessAsync();
        Assert.NotNull(blankWarning);
        Assert.Equal("OpenAI-Compatible Endpoint Not Configured", blankWarning!.Title);

        // 2. Models + API key configured, but gateway status reports IsConnected: false -> Gateway Offline
        var remoteEndpoint = "https://openrouter.ai/api/v1";
        secretStore.SetOpenAiApiKey(remoteEndpoint, "sk-or-test");
        var configuredOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = remoteEndpoint,
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o" }]
            }
        };
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(false, LlmProviderType.OpenAiCompatible, remoteEndpoint, "v1", []));

        var offlineReadiness = new GatewayReadinessUiService(
            gatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(configuredOptions),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        var offlineWarning = await offlineReadiness.CheckReadinessAsync();
        Assert.NotNull(offlineWarning);
        Assert.Equal("OpenAI-Compatible Gateway Offline", offlineWarning!.Title);

        // 3. GetGatewayStatusAsync throws -> Gateway Unreachable warning instead of unhandled exception
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("probe failed"));

        var unreachableWarning = await offlineReadiness.CheckReadinessAsync();
        Assert.NotNull(unreachableWarning);
        Assert.Equal("OpenAI-Compatible Gateway Unreachable", unreachableWarning!.Title);
    }

    [Fact]
    public async Task GatewayReadinessUiService_LanUnauthenticatedReady_PublicWithoutKeyBlocked_AndEmptyAllowlistStillProbesGateway()
    {
        var secretStore = new FakeApiKeySecretStore();
        var apiKeyUi = new ApiKeySettingsUiService(secretStore, _ => null);
        var allowlistCache = new OpenAiModelAllowlistCache();

        // 1. LAN endpoint without API key and empty allowlist cache still invokes GetGatewayStatusAsync and reports Ready (null warning)
        var lanEndpoint = "http://192.168.1.50:1234/v1";
        var lanOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = lanEndpoint }
        };
        var lanGatewayMock = new Mock<ILlmGatewayService>();
        lanGatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        lanGatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, lanEndpoint, "v1", []));

        var lanReadiness = new GatewayReadinessUiService(
            lanGatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(lanOptions),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        var lanWarning = await lanReadiness.CheckReadinessAsync();
        Assert.Null(lanWarning);
        lanGatewayMock.Verify(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()), Times.Once);

        // 2. Public cloud endpoint without API key reports "OpenAI-Compatible API Key Missing" even if models return 200
        var publicOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o" }]
            }
        };
        var publicGatewayMock = new Mock<ILlmGatewayService>();
        publicGatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);

        var publicReadiness = new GatewayReadinessUiService(
            publicGatewayMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(publicOptions),
            apiKeyUi,
            allowlistCache,
            NullLogger<GatewayReadinessUiService>.Instance);

        var publicWarning = await publicReadiness.CheckReadinessAsync();
        Assert.NotNull(publicWarning);
        Assert.Equal("OpenAI-Compatible API Key Missing", publicWarning!.Title);
    }

    [Fact]
    public void Home_And_Ideation_RenderGatewayWarningBanner_WhenUnconfiguredOrOffline_AndHideWhenReady()
    {
        var offlineWarning = new GatewayReadinessWarning(
            Title: "OpenAI-Compatible API Key Missing",
            Message: "Configure API key in Settings.",
            ActionLabel: "⚙️ Configure in Settings",
            ActionHref: "/settings");

        // Home - offline warning shown
        using var homeContext = new BunitContext();
        homeContext.JSInterop.Mode = JSRuntimeMode.Loose;
        RegisterHomeServices(homeContext.Services, TestServices.CreateGatewayReadinessUiService(offlineWarning));
        var homeOfflineCut = homeContext.Render<Home>();
        var homeBanner = homeOfflineCut.Find("#gateway-offline-warning-banner");
        Assert.Contains("OpenAI-Compatible API Key Missing", homeBanner.TextContent);
        Assert.True(homeBanner.ClassList.Contains("alert"));
        Assert.True(homeBanner.ClassList.Contains("alert-warning"));
        Assert.False(homeBanner.ClassList.Contains("forge-alert-amber"));
        Assert.Equal("/settings", homeOfflineCut.Find("#gateway-offline-settings-link").GetAttribute("href"));

        var componentsCssPath = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css", "components.css");
        var componentsCss = File.ReadAllText(componentsCssPath);
        Assert.Contains(".alert {", componentsCss);
        Assert.Contains(".alert-warning {", componentsCss);

        // Home - healthy (null) -> banner hidden
        using var homeHealthyContext = new BunitContext();
        homeHealthyContext.JSInterop.Mode = JSRuntimeMode.Loose;
        RegisterHomeServices(homeHealthyContext.Services, TestServices.CreateGatewayReadinessUiService(null));
        var homeHealthyCut = homeHealthyContext.Render<Home>();
        Assert.Empty(homeHealthyCut.FindAll("#gateway-offline-warning-banner"));

        // Ideation - offline warning shown
        using var ideationContext = new BunitContext();
        ideationContext.JSInterop.Mode = JSRuntimeMode.Loose;
        RegisterIdeationServices(ideationContext.Services, TestServices.CreateGatewayReadinessUiService(offlineWarning));
        var ideationOfflineCut = ideationContext.Render<Ideation>();
        var ideationBanner = ideationOfflineCut.Find("#gateway-offline-warning-banner");
        Assert.Contains("OpenAI-Compatible API Key Missing", ideationBanner.TextContent);
        Assert.Equal("/settings", ideationOfflineCut.Find("#gateway-offline-settings-link").GetAttribute("href"));

        // Ideation - healthy (null) -> banner hidden
        using var ideationHealthyContext = new BunitContext();
        ideationHealthyContext.JSInterop.Mode = JSRuntimeMode.Loose;
        RegisterIdeationServices(ideationHealthyContext.Services, TestServices.CreateGatewayReadinessUiService(null));
        var ideationHealthyCut = ideationHealthyContext.Render<Ideation>();
        Assert.Empty(ideationHealthyCut.FindAll("#gateway-offline-warning-banner"));
    }

    [Fact]
    public void ReconnectModal_HasReloadButton_AndLayoutCssStylesRejectedAndPointerEvents()
    {
        var workspaceState = new WorkspaceStateService();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(Array.Empty<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(Array.Empty<ShellCommandRecord>());
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hub = TestHubConnectionHelper.Create(workerStateService: workerState);

        Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(workerState);
        Services.AddSingleton(hub);
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton(Mock.Of<ILlmGatewayService>());
        Services.AddSingleton(Mock.Of<IIdeationBacklogService>());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(Mock.Of<IWebNotificationService>());
        Services.AddSingleton(Mock.Of<IWorkspaceProvisioningService>());
        Services.AddSingleton(Mock.Of<IWorkspaceIntakeUiService>());
        Services.AddSingleton<MemoryUpdateTracker>();
        Services.AddSingleton(NullLogger<TopNavBar>.Instance);
        Services.AddSingleton(NullLogger<CommandPaletteService>.Instance);
        Services.AddSingleton(NullLogger<CommandPaletteModal>.Instance);
        TestServices.AddDefaultWebUiServices(Services);

        var cut = Render<MainLayout>();
        var modal = cut.Find("#components-reconnect-modal");
        var reloadBtn = modal.QuerySelector("#reconnect-reload-btn");
        Assert.NotNull(reloadBtn);
        Assert.Contains("Reload Page", reloadBtn!.TextContent);
        Assert.Equal("window.location.reload()", reloadBtn.GetAttribute("onclick"));

        var layoutCssPath = Path.Combine(WebProjectTestHelper.FindWebProjectRoot(), "wwwroot", "css", "layout.css");
        var layoutCss = File.ReadAllText(layoutCssPath);
        Assert.Contains("#components-reconnect-modal.components-reconnect-rejected", layoutCss);
        Assert.Contains("pointer-events: auto;", layoutCss);
        Assert.Contains("#components-reconnect-modal.components-reconnect-failed .reconnect-state-failed", layoutCss);
        Assert.Contains("#components-reconnect-modal.components-reconnect-rejected .reconnect-state-failed", layoutCss);
    }

    [Theory]
    [InlineData(null, null, null, null, null, false)]
    [InlineData("http://localhost:5270", null, null, null, null, false)]
    [InlineData("http://localhost:5272;http://127.0.0.1:5270", null, null, null, null, false)]
    [InlineData("http://localhost:5270", "https://localhost:7203", null, null, null, false)]
    [InlineData("https://localhost:7203;http://localhost:5273", null, null, null, null, true)]
    [InlineData(null, "https://localhost:7203", null, null, null, true)]
    [InlineData(null, null, "7443", null, null, true)]
    [InlineData(null, null, "0", "7443", null, false)]
    [InlineData(null, null, "70000", null, null, false)]
    [InlineData(null, null, "65535", null, null, true)]
    [InlineData(null, null, null, null, "https://localhost:8443", true)]
    public void HttpsRedirectionConfiguration_EnablesOnlyWhenExplicitHttpsConfigured(
        string? urls,
        string? aspNetCoreUrlsEnv,
        string? httpsPort,
        string? aspNetCoreHttpsPortEnv,
        string? kestrelHttpsUrl,
        bool expectedEnabled)
    {
        var values = new Dictionary<string, string?>();
        if (urls is not null)
        {
            values["Urls"] = urls;
        }

        if (httpsPort is not null)
        {
            values["https_port"] = httpsPort;
        }

        if (kestrelHttpsUrl is not null)
        {
            values["Kestrel:Endpoints:Https:Url"] = kestrelHttpsUrl;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var envVars = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (aspNetCoreUrlsEnv is not null)
        {
            envVars["ASPNETCORE_URLS"] = aspNetCoreUrlsEnv;
        }

        if (aspNetCoreHttpsPortEnv is not null)
        {
            envVars["ASPNETCORE_HTTPS_PORT"] = aspNetCoreHttpsPortEnv;
        }

        var actual = HttpsRedirectionConfiguration.ShouldEnableHttpsRedirection(
            config,
            key => envVars.TryGetValue(key, out var val) ? val : null);

        Assert.Equal(expectedEnabled, actual);
    }

    [Fact]
    public void TargetedFiles_ContainZeroBareCatchBlocks()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var repoRoot = Path.GetFullPath(Path.Combine(webRoot, "..", ".."));

        string[] relativePaths =
        [
            Path.Combine("src", "NightCodeForge.Web", "Components", "Layout", "TopNavBar.razor"),
            Path.Combine("src", "NightCodeForge.Web", "Components", "Monitoring", "ActiveOperationsHero.razor"),
            Path.Combine("src", "NightCodeForge.Web", "Services", "WorkspaceProvisioningService.cs"),
            Path.Combine("src", "NightCodeForge.Cli", "Commands", "AuditCommand.cs"),
            Path.Combine("src", "NightCodeForge.Agents", "Mcp", "McpClientManager.cs")
        ];

        var bareCatchRegex = new Regex(@"^\s*catch\s*(\{.*)?$", RegexOptions.Multiline);
        var violations = new List<string>();

        foreach (var relPath in relativePaths)
        {
            var fullPath = Path.Combine(repoRoot, relPath);
            Assert.True(File.Exists(fullPath), $"Missing targeted file: {fullPath}");

            var lines = File.ReadAllLines(fullPath);
            for (int i = 0; i < lines.Length; i++)
            {
                if (bareCatchRegex.IsMatch(lines[i]))
                {
                    violations.Add($"{relPath}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Found bare catch blocks without exception type or logging: {string.Join("; ", violations)}");
    }

    private static void RegisterHomeServices(IServiceCollection services, IGatewayReadinessUiService readinessService)
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();
        var devQueueMock = new Mock<IDevQueueService>();
        devQueueMock.Setup(d => d.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevQueueSnapshot([], [], [], [], [], [], [], [], [], []));

        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetRecentLlmCalls(It.IsAny<int>())).Returns(Array.Empty<LlmCallRecord>());
        telemetryMock.Setup(t => t.GetRecentShellCommands(It.IsAny<int>())).Returns(Array.Empty<ShellCommandRecord>());
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var hub = TestHubConnectionHelper.Create(workerStateService: workerState);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);

        services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        services.AddSingleton<ITaskRepository>(taskRepo);
        services.AddSingleton(devQueueMock.Object);
        services.AddSingleton(new WorkspaceStateService());
        services.AddSingleton(workerState);
        services.AddSingleton(new OperationsTelemetryUiService(hub, telemetryMock.Object));
        services.AddSingleton(TestServices.CreateOperationsControlService());
        services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        services.AddSingleton(readinessService);
        services.AddSingleton(gatewayMock.Object);
        services.AddSingleton(TestServices.CreateToastService());
        services.AddSingleton(NullLogger<Home>.Instance);
        services.AddSingleton(NullLogger<ActiveOperationsHero>.Instance);
    }

    private static void RegisterIdeationServices(IServiceCollection services, IGatewayReadinessUiService readinessService)
    {
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var markdownSync = new MockTaskMarkdownSyncService();
        var coordinator = new MockIdeationConversationCoordinator(taskRepo);
        var sessionState = TestServices.CreateIdeationSessionState(
            coordinator: coordinator,
            taskRepository: taskRepo,
            workflowRepository: workflowRepo,
            markdownSync: markdownSync);

        services.AddSingleton(new WorkspaceStateService());
        services.AddSingleton<ITaskRepository>(taskRepo);
        services.AddSingleton<IWorkflowRepository>(workflowRepo);
        services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        services.AddSingleton<ITaskMarkdownSyncService>(markdownSync);
        services.AddSingleton<IIdeationConversationCoordinator>(coordinator);
        services.AddSingleton(TestServices.CreateToastService());
        services.AddSingleton(sessionState);
        services.AddSingleton(new IdeationRefinementService(taskRepo));
        services.AddSingleton<ICompanionTriageDraftStore>(new CompanionTriageDraftStore(TimeProvider.System));
        services.AddSingleton(readinessService);
        TestServices.AddDefaultWebUiServices(services);
    }
}
