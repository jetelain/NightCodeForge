using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Skills;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Components.Workspaces;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;
using NightCodeForge.Web.Tests.Fixtures;
using Moq;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class SettingsComponentTests : BunitContext, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly WorkspaceStateService _workspaceState;
    private readonly ToastService _toastService;
    private readonly MockGlobalOptimizationSettingsService _optService;
    private readonly MockModelCatalogService _catalogService;
    private readonly MockOpenAiEndpointProbeService _openAiProbeService;
    private readonly MockOllamaRouterGatewayService _gatewayService;
    private readonly MockWslMetadataService _wslService;
    private readonly MockGitMirrorSyncService _mirrorService;
    private readonly MockWebSearchSettingsService _webSearchSettingsService;
    private readonly NightCodeForge.Agents.Tools.MockWebSearchService _webSearchService;
    private readonly MockLlmConfigurationWriter _configWriter;
    private readonly LlmProviderOptions _llmOptions;
    private readonly Mock<ITailscaleServeService> _tailscaleServeService;
    private readonly Mock<ITailscaleConfigurationWriter> _tailscaleConfigWriter;
    private readonly Mock<IOptionsMonitor<TailscaleOptions>> _tailscaleOptionsMonitor;
    private readonly MockAcpHarnessCatalogService _acpCatalogService;
    private readonly FakeApiKeySecretStore _secretStore;
    private readonly OpenAiModelAllowlistCache _allowlistCache;
    private readonly Dictionary<string, string?> _fakeEnvVars = new(StringComparer.Ordinal);
    private readonly ApiKeySettingsUiService _apiKeyUiService;
    private readonly Mock<IHandoffHostRestartService> _hostRestartServiceMock;

    public SettingsComponentTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using (var initDb = new AppDbContext(_dbOptions))
        {
            initDb.Database.EnsureCreated();
            initDb.Workspaces.Add(new Workspace { Id = 42, Name = "TestProject", RepositoryPath = "/repo" });
            initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen2.5-coder:32b").GetAwaiter().GetResult();
        }

        _workspaceState = new WorkspaceStateService();
        _toastService = TestServices.CreateToastService();
        _optService = new MockGlobalOptimizationSettingsService();
        _catalogService = new MockModelCatalogService();
        _openAiProbeService = new MockOpenAiEndpointProbeService();
        _gatewayService = new MockOllamaRouterGatewayService();
        _wslService = new MockWslMetadataService();
        _mirrorService = new MockGitMirrorSyncService();
        _webSearchSettingsService = new MockWebSearchSettingsService();
        _webSearchService = new NightCodeForge.Agents.Tools.MockWebSearchService();
        _configWriter = new MockLlmConfigurationWriter();
        _llmOptions = new LlmProviderOptions();
        _tailscaleServeService = new Mock<ITailscaleServeService>();
        _tailscaleConfigWriter = new Mock<ITailscaleConfigurationWriter>();
        _tailscaleOptionsMonitor = new Mock<IOptionsMonitor<TailscaleOptions>>();
        _acpCatalogService = new MockAcpHarnessCatalogService();
        _secretStore = new FakeApiKeySecretStore();
        _allowlistCache = new OpenAiModelAllowlistCache();
        _apiKeyUiService = new ApiKeySettingsUiService(
            _secretStore,
            name => _fakeEnvVars.TryGetValue(name, out var val) ? val : null);
        _hostRestartServiceMock = new Mock<IHandoffHostRestartService>();

        _tailscaleOptionsMonitor.SetupGet(m => m.CurrentValue).Returns(new TailscaleOptions());
        _tailscaleServeService.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Inactive,
                "1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                null));

        Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlite(_connection));
        Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        Services.AddScoped<IWorkspaceRepository, EfCoreWorkspaceRepository>();
        Services.AddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IGlobalOptimizationSettingsService>(_optService);
        Services.AddSingleton<IWebSearchSettingsService>(_webSearchSettingsService);
        Services.AddSingleton<NightCodeForge.Agents.Tools.IWebSearchService>(_webSearchService);
        Services.AddSingleton<ILlmModelCatalogService>(_catalogService);
        Services.AddSingleton<IOpenAiEndpointProbeService>(_openAiProbeService);
        Services.AddSingleton<IOpenAiModelAllowlistCache>(_allowlistCache);
        Services.AddSingleton<IAcpHarnessCatalogService>(_acpCatalogService);
        var runtimeDetectorMock = new Mock<IContainerRuntimeDetector>();
        runtimeDetectorMock.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));
        var acpProvisionerMock = new Mock<IContainerAcpProvisioner>();
        acpProvisionerMock.Setup(p => p.GetAcpToolsVolumeName(It.IsAny<string>())).Returns<string>(a => $"ncf-acp-tools-{a}");
        Services.AddSingleton(runtimeDetectorMock.Object);
        Services.AddSingleton(acpProvisionerMock.Object);
        Services.AddSingleton(Mock.Of<ISandboxToolchainManagementService>());
        Services.AddSingleton<ILlmGatewayService>(_gatewayService);
        Services.AddSingleton<IWslMetadataService>(_wslService);
        Services.AddSingleton<IGitMirrorSyncService>(_mirrorService);
        Services.AddSingleton(Mock.Of<IWorkspaceVerificationUiService>());
        Services.AddMemoryCache();
        Services.AddSingleton<ILlmContextWindowCache, NightCodeForge.Infrastructure.Inference.LlmContextWindowCache>();
        Services.AddSingleton<ILlmConfigurationWriter>(_configWriter);
        Services.AddSingleton<NightCodeForge.Core.Concurrency.ILlmWorkerConcurrencyManager>(new FakeLlmWorkerConcurrencyManager());
        Services.AddSingleton<IAgentProfileProviderReconciliationService, NightCodeForge.Infrastructure.Services.AgentProfileProviderReconciliationService>();
        Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(_llmOptions));
        Services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<LlmProviderOptions>>(new StaticOptionsMonitor<LlmProviderOptions>(_llmOptions));
        Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new NightCodeForge.Core.Security.SecurityOptions()));
        var securityMonitorMock = new Mock<Microsoft.Extensions.Options.IOptionsMonitor<NightCodeForge.Core.Security.SecurityOptions>>();
        securityMonitorMock.SetupGet(m => m.CurrentValue).Returns(new NightCodeForge.Core.Security.SecurityOptions());
        Services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<NightCodeForge.Core.Security.SecurityOptions>>(securityMonitorMock.Object);
        Services.AddSingleton<ICompanionToolInstaller>(new Mock<ICompanionToolInstaller>().Object);
        Services.AddSingleton<IWorkspaceSkillsServiceFactory>(new WorkspaceSkillsServiceFactory(
            new SkillsService(),
            new BundledSkillsProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceSkillsService>.Instance));
        Services.AddSingleton<IGlobalSkillsManagerService>(new GlobalSkillsManagerService(
            new BundledSkillsProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GlobalSkillsManagerService>.Instance));
        Services.AddSingleton<ITailscaleServeService>(_tailscaleServeService.Object);
        Services.AddSingleton<ITailscaleConfigurationWriter>(_tailscaleConfigWriter.Object);
        Services.AddSingleton<IOptionsMonitor<TailscaleOptions>>(_tailscaleOptionsMonitor.Object);
        Services.AddSingleton<IAccessManagementUiService>(Mock.Of<IAccessManagementUiService>());
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton<IApiKeySecretStore>(_secretStore);
        Services.AddSingleton<IApiKeySettingsUiService>(_apiKeyUiService);
        Services.AddSingleton<IHandoffHostRestartService>(_hostRestartServiceMock.Object);
        Services.AddSingleton<ISecuritySettingsService, InMemorySecuritySettingsService>();

        var mockNotificationService = new Mock<IWebNotificationService>();
        mockNotificationService.Setup(n => n.GetPermissionStateAsync()).ReturnsAsync(NotificationConstants.PermissionStates.Default);
        mockNotificationService.Setup(n => n.GetPreferencesAsync()).ReturnsAsync(new NotificationPreferences());
        mockNotificationService.Setup(n => n.IsSupportedAsync()).ReturnsAsync(true);
        Services.AddSingleton<IWebNotificationService>(mockNotificationService.Object);
    }

    public new void Dispose()
    {
        _connection.Dispose();
        base.Dispose();
    }

    #region SettingsPage Tests

    [Fact]
    public void SettingsPage_ExposesUnifiedSecurityTab_InGlobalAndWorkspaceScopes()
    {
        _workspaceState.SetActiveWorkspace(new Workspace
        {
            Id = 42,
            Name = "TestProject",
            RepositoryPath = "/repo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        });

        var cut = Render<Settings>();

        cut.Find("#settings-global-security-tab-btn").Click();
        Assert.NotNull(cut.Find("#security-settings-tab"));
        Assert.Contains("Global System Defaults", cut.Find("#security-scope-badge").TextContent);

        cut.FindAll(".scope-switcher button")[1].Click();
        cut.Find("#settings-workspace-security-tab-btn").Click();
        Assert.NotNull(cut.Find("#security-settings-tab"));
        Assert.Contains("Inherited from Global", cut.Find("#security-scope-badge").TextContent);
    }

    [Fact]
    public void SettingsPage_ScopeSwitching_TogglesBetweenGlobalAndWorkspace()
    {
        var cut = Render<Settings>();

        // Default: Global Scope
        Assert.Contains("Global System Settings", cut.Markup);
        Assert.Contains("Local LLM Optimizations", cut.Markup);
        Assert.Contains("Global Agent Profiles", cut.Markup);

        // Click Workspace Scope button (No workspace active)
        var scopeButtons = cut.FindAll(".scope-switcher button");
        scopeButtons[1].Click();

        Assert.Contains("No Active Workspace Selected", cut.Markup);
        Assert.Contains("Launch Workspace Creation Wizard", cut.Markup);

        // Set active workspace
        _workspaceState.SetActiveWorkspace(new Workspace
        {
            Id = 1,
            Name = "ForgeRepo",
            RepositoryPath = @"C:\repos\ForgeRepo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        });

        cut.Render();

        Assert.Contains("Confinement &amp; Sandboxing", cut.Markup);
        Assert.Contains("Workspace Agent Profiles", cut.Markup);
    }

    [Fact]
    public void SettingsPage_WhenActiveWorkspaceChanges_AutomaticallyReRendersWorkspaceSettings()
    {
        var cut = Render<Settings>();

        var scopeButtons = cut.FindAll(".scope-switcher button");
        scopeButtons[1].Click();

        Assert.Contains("No Active Workspace Selected", cut.Markup);

        // Setting active workspace triggers OnWorkspaceChanged, automatically updating the view
        _workspaceState.SetActiveWorkspace(new Workspace
        {
            Id = 1,
            Name = "ForgeRepo",
            RepositoryPath = @"C:\repos\ForgeRepo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost
        });

        cut.WaitForState(() => cut.Markup.Contains("Confinement &amp; Sandboxing"));
        Assert.Contains("Workspace Agent Profiles", cut.Markup);
    }

    [Fact]
    public void SettingsPage_GlobalScope_RendersGlobalTabs_ExcludesABTesting()
    {
        var cut = Render<Settings>();

        var globalTabs = cut.FindAll(".settings-tabs button");
        Assert.Equal(14, globalTabs.Count);
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Local LLM Optimizations"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Agent Profiles"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Workflows & Stages"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Sandbox Toolchains"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Sandbox Env & Refs"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("OllamaRouter Gateway"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Cloud & Web Search"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Global Skills Store"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Remote & Tailscale"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Web Notifications"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Security & Guardrails"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("mdfetch Whitelist"));
        Assert.Contains(globalTabs, b => b.TextContent.Contains("Container Egress"));
        Assert.DoesNotContain(globalTabs, b => b.TextContent.Contains("A/B Testing"));
    }

    [Fact]
    public void SettingsPage_GlobalScope_WhenProviderIsOpenAiCompatible_RendersOpenAiGatewayTab()
    {
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<Settings>();

        var globalTabs = cut.FindAll(".settings-tabs button");
        Assert.Contains(globalTabs, b => b.TextContent.Contains("OpenAI Compatible Gateway"));
    }

    [Fact]
    public void SettingsPage_GatewayTabLabel_WhenOllamaRouter_DisplaysOllamaRouterLabel()
    {
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<Settings>();

        var tabButtons = cut.FindAll(".settings-tabs button");
        Assert.Contains(tabButtons, b => b.TextContent.Contains("OllamaRouter Gateway & VRAM"));
    }

    [Fact]
    public void SettingsPage_GatewayTabLabel_WhenStandaloneOllama_DisplaysOllamaLabel()
    {
        _gatewayService.ProviderType = LlmProviderType.Ollama;

        var cut = Render<Settings>();

        var tabButtons = cut.FindAll(".settings-tabs button");
        Assert.Contains(tabButtons, b => b.TextContent.Contains("Standalone Ollama Gateway"));
    }

    [Fact]
    public void SettingsPage_NavigatesToWebSearchTab_AndRendersWebSearchCard()
    {
        var cut = Render<Settings>();

        // Find web search tab button
        var webSearchTab = cut.FindAll(".settings-tabs button")
            .FirstOrDefault(b => b.TextContent.Contains("Web Search"));
        Assert.NotNull(webSearchTab);

        webSearchTab.Click();

        Assert.Contains("Cloud &amp; Web Search Integration", cut.Markup);
        Assert.Contains("Search Provider", cut.Markup);
        Assert.Contains("Ollama API Key", cut.Markup);
        Assert.Contains("Live Connectivity &amp; Search Tester", cut.Markup);
    }

    [Fact]
    public void SettingsPage_NavigatesToTailscaleTab_AndRendersTailscaleCard()
    {
        var cut = Render<Settings>();

        var tailscaleTab = cut.FindAll(".settings-tabs button")
            .FirstOrDefault(b => b.TextContent.Contains("Remote & Tailscale"));
        Assert.NotNull(tailscaleTab);

        tailscaleTab.Click();

        Assert.Contains("Remote &amp; Tailscale Access", cut.Markup);
        Assert.Contains("Exposition Configuration", cut.Markup);
        Assert.Contains("Mobile Onboarding &amp; Live Mesh Status", cut.Markup);
    }

    #endregion

    #region OllamaRouterGatewayCard Tests

    [Fact]
    public void OllamaRouterGatewayCard_RendersTargetStatusAndTriggersReclaim()
    {
        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("OllamaRouter Gateway &amp; VRAM Inspector", cut.Markup);
        Assert.Contains("🟢 Gateway Connected", cut.Markup);
        Assert.Contains("OllamaRouter Fleet Active", cut.Markup);
        Assert.Contains("Local GPU Target", cut.Markup);
        Assert.Contains("Remote Server Target", cut.Markup);
        Assert.Contains("Cloud Overflow Target", cut.Markup);
        Assert.Contains("qwen2.5-coder:32b", cut.Markup);

        // Click reclaim
        var reclaimBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Reclaim GPU VRAM"));
        reclaimBtn.Click();

        Assert.True(_gatewayService.ReclaimCalled);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenProviderIsOpenAiCompatible_RendersOpenAiFieldsAndHidesVramReclaim()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("OpenAI Compatible Gateway &amp; Models", cut.Markup);
        Assert.NotNull(cut.Find("#openai-endpoint-input"));
        Assert.NotNull(cut.Find("#openai-apikey-input"));
        Assert.NotNull(cut.Find("#openai-orgid-input"));
        Assert.DoesNotContain("Reclaim GPU VRAM", cut.Markup);
        Assert.DoesNotContain("Resident Models in GPU Memory", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_StandaloneOllama_RendersHostStatusAndReclaim()
    {
        _llmOptions.ProviderType = LlmProviderType.Ollama;
        _gatewayService.ProviderType = LlmProviderType.Ollama;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("Standalone Ollama Gateway &amp; VRAM Inspector", cut.Markup);
        Assert.Contains("Host Inference Backend &amp; Health", cut.Markup);
        Assert.Contains("Reclaim GPU VRAM", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_ToggleApiKeyVisibility_ChangesInputType()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        var keyInput = cut.Find("#openai-apikey-input");
        Assert.Equal("password", keyInput.GetAttribute("type"));

        // Click Show button
        var toggleBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Show"));
        toggleBtn.Click();

        keyInput = cut.Find("#openai-apikey-input");
        Assert.Equal("text", keyInput.GetAttribute("type"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenDiscoveryImplemented_DisplaysDiscoveredCountBadge()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(true, true, 24, [new("deepseek-chat", "DeepSeek Chat", ContextWindowTokens: 65536)]);

        var cut = Render<OllamaRouterGatewayCard>();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("Probed /api/v1/models: 24 models discovered automatically", badge.TextContent);
        Assert.Contains("Custom Model Overrides &amp; Explicit Restrictions", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenDiscoveryNotImplemented_RendersMandatoryAllowedModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(false, false, 0, null, ErrorMessage: "/api/v1/models not implemented (HTTP 404)");

        var cut = Render<OllamaRouterGatewayCard>();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("/api/v1/models not implemented", badge.TextContent);
        Assert.Contains("Allowed Models &amp; Context Sizing (Mandatory)", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenProbeFails_ShowsErrorAlert()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: false,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 0,
            ErrorMessage: "Connection refused to remote host");

        var cut = Render<OllamaRouterGatewayCard>();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("Connection or probe failed: Connection refused to remote host", badge.TextContent);
    }

    [Fact]
    public void OllamaRouterGatewayCard_TestConnection_CallsVerifyEndpointAsync()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        var testBtn = cut.Find("#btn-test-connection");
        testBtn.Click();

        Assert.Contains("discovery-status-badge", cut.Markup);
        Assert.Equal(2, _openAiProbeService.CallCount);
        Assert.Equal(0, _catalogService.VerifyEndpointCallCount);
    }

    [Fact]
    public void OllamaRouterGatewayCard_RoleDifferentiation_TogglesCoderAndArchitectDropdowns()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Empty(cut.FindAll("#select-coder-model"));
        Assert.Empty(cut.FindAll("#select-architect-model"));

        cut.Find("#chk-differentiate-roles").Change(true);

        Assert.NotNull(cut.Find("#select-coder-model"));
        Assert.NotNull(cut.Find("#select-architect-model"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_SaveSettings_InvokesLlmConfigurationWriter()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";

        var cut = Render<OllamaRouterGatewayCard>();

        var saveBtn = cut.Find("#btn-save-settings");
        saveBtn.Click();

        Assert.True(_configWriter.SaveProviderCalled);
        Assert.Equal(1, _configWriter.SaveProviderCallCount);
        Assert.False(_configWriter.SaveAllowedModelsCalled);
        Assert.Equal(LlmProviderType.OpenAiCompatible, _configWriter.LastSavedOptions.ProviderType);
    }

    [Fact]
    public void OllamaRouterGatewayCard_SaveSettings_PersistsToConfigurationWriterWithRolesAndAllowedModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        // Toggle role differentiation
        cut.Find("#chk-differentiate-roles").Change(true);

        cut.Find("#btn-save-settings").Click();

        Assert.True(_configWriter.SaveProviderCalled);
        Assert.Equal(1, _configWriter.SaveProviderCallCount);
        Assert.False(_configWriter.SaveAllowedModelsCalled);
        Assert.Equal(LlmProviderType.OpenAiCompatible, _configWriter.LastSavedOptions.ProviderType);
    }

    [Fact]
    public void OllamaRouterGatewayCard_ProviderSwitching_UpdatesUI()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("OllamaRouter Gateway &amp; VRAM Inspector", cut.Markup);

        // Click OpenAI Compatible radio
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        Assert.Contains("OpenAI Compatible Gateway &amp; Models", cut.Markup);
        Assert.Contains("Restart required after saving to activate OpenAiCompatible", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenAuthenticationFails_ShowsErrorAlertNot404Warning()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        // Real-world 401 response sets IsSuccess=false and IsDiscoveryImplemented=false
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: false,
            IsDiscoveryImplemented: false,
            DiscoveredCount: 0,
            ErrorMessage: "Authentication failed (HTTP 401 Unauthorized). Verify your API key in Settings.");

        var cut = Render<OllamaRouterGatewayCard>();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("Authentication failed (HTTP 401 Unauthorized)", badge.TextContent);
        Assert.DoesNotContain("/api/v1/models not implemented", badge.TextContent);
        Assert.DoesNotContain("Allowed Models &amp; Context Sizing (Mandatory)", cut.Markup);
    }

    [Fact]
    public void OllamaRouterGatewayCard_ProviderSwitching_SeparatesOllamaAndOpenAiEndpoints()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://my-ollama-router:11434";
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.deepseek.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();

        // In Ollama mode: check endpoint input
        var ollamaInput = cut.Find("input.forge-input.font-mono");
        Assert.Equal("http://my-ollama-router:11434", ollamaInput.GetAttribute("value"));

        // Switch to OpenAI Compatible
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        var openAiInput = cut.Find("#openai-endpoint-input");
        Assert.Equal("https://api.deepseek.com/v1", openAiInput.GetAttribute("value"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_CoderAndArchitectDropdowns_UseAllowedModelsWhenDiscoveryUnavailable()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.AllowedModels =
        [
            new OpenAiAllowedModel { ModelId = "custom-deepseek", DisplayName = "Custom DeepSeek", ContextWindowTokens = 65536 }
        ];
        _catalogService.Models = [];
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(false, false, 0, null, ErrorMessage: "/api/v1/models not implemented (HTTP 404)");
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        // Toggle role differentiation
        cut.Find("#chk-differentiate-roles").Change(true);

        var coderSelect = cut.Find("#select-coder-model");
        Assert.Contains("Inherit Default Model", coderSelect.InnerHtml);
        Assert.Contains("custom-deepseek", coderSelect.InnerHtml);

        var architectSelect = cut.Find("#select-architect-model");
        Assert.Contains("Inherit Default Model", architectSelect.InnerHtml);
        Assert.Contains("custom-deepseek", architectSelect.InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_DefaultModelDropdown_IncludesAutoSelect_WhenUsingAllowedModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.AllowedModels =
        [
            new OpenAiAllowedModel { ModelId = "custom-qwen", DisplayName = "Custom Qwen", ContextWindowTokens = 131072 }
        ];
        _catalogService.Models = [];
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(false, false, 0, null, ErrorMessage: "/api/v1/models not implemented (HTTP 404)");
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        var defaultSelect = cut.Find("#select-default-model");
        Assert.Contains("Auto-select (Strategy-based: lowest prompt cost)", defaultSelect.InnerHtml);
        Assert.Contains("custom-qwen", defaultSelect.InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_SwitchingFromOllamaRouterToOpenAi_TestConnectionProbesEnteredOpenAiEndpointNotOllamaCatalog()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _catalogService.Models = [new("Qwen3.8-27B:latest", "Qwen3.8-27B:latest", ContextWindowTokens: 262144, SupportsVision: true)];
        _catalogService.VerificationResult = new EndpointVerificationResult(true, true, 1, _catalogService.Models);
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 2,
            VerifiedModels:
            [
                new("openai/gpt-4o", "OpenAI: GPT-4o", ContextWindowTokens: 128000, ProviderType: LlmProviderType.OpenAiCompatible),
                new("anthropic/claude-sonnet-4", "Anthropic: Claude Sonnet 4", ContextWindowTokens: 200000, ProviderType: LlmProviderType.OpenAiCompatible)
            ]);

        var cut = Render<OllamaRouterGatewayCard>();

        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");
        cut.Find("#openai-apikey-input").Input("sk-or-v1-test-key");
        cut.Find("#openai-orgid-input").Change("org-openrouter");

        cut.Find("#btn-test-connection").Click();

        Assert.Equal(0, _catalogService.VerifyEndpointCallCount);
        Assert.Equal(1, _openAiProbeService.CallCount);
        Assert.NotNull(_openAiProbeService.LastRequest);
        Assert.Equal("https://openrouter.ai/api/v1", _openAiProbeService.LastRequest.Endpoint);
        Assert.Equal("sk-or-v1-test-key", _openAiProbeService.LastRequest.ApiKeyOverride);
        Assert.Equal("org-openrouter", _openAiProbeService.LastRequest.OrganizationId);

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("Probed /api/v1/models: 2 models discovered automatically", badge.TextContent);

        var defaultSelect = cut.Find("#select-default-model");
        Assert.Contains("openai/gpt-4o", defaultSelect.InnerHtml);
        Assert.Contains("anthropic/claude-sonnet-4", defaultSelect.InnerHtml);
        Assert.DoesNotContain("Qwen3.8-27B:latest", defaultSelect.InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_EditingOpenAiEndpoint_ClearsStaleVerificationResultAndModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels: [new("gpt-4o", "GPT-4o", ContextWindowTokens: 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.NotNull(cut.Find("#discovery-status-badge"));
        Assert.Contains("gpt-4o", cut.Find("#select-default-model").InnerHtml);

        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");

        Assert.Empty(cut.FindAll("#discovery-status-badge"));
        Assert.Equal("INPUT", cut.Find("#select-default-model").TagName);
    }

    [Fact]
    public void OllamaRouterGatewayCard_TestConnectionFailsAfterPreviousSuccess_ClearsStaleDiscoveredModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels: [new("openai/gpt-4o", "GPT-4o", ContextWindowTokens: 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("openai/gpt-4o", cut.Find("#select-default-model").InnerHtml);

        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: false,
            IsDiscoveryImplemented: false,
            ErrorMessage: "Authentication failed (HTTP 401 Unauthorized). Verify your API key in Settings.");

        cut.Find("#btn-test-connection").Click();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("Authentication failed (HTTP 401 Unauthorized)", badge.TextContent);
        Assert.Equal("INPUT", cut.Find("#select-default-model").TagName);
    }

    [Fact]
    public void OllamaRouterGatewayCard_OpenAiActive_DoesNotDuplicateInitProbe_AndHeaderRefreshPreservesLiveProbedModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _catalogService.Models = [new("saved-stale-model", "Saved Stale Model", ContextWindowTokens: 32000)];
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels: [new("gpt-4o", "GPT-4o", ContextWindowTokens: 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Equal(0, _catalogService.GetAvailableModelsCallCount);
        Assert.Equal(1, _openAiProbeService.CallCount);

        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels: [new("anthropic/claude-sonnet-4", "Claude Sonnet 4", ContextWindowTokens: 200000, ProviderType: LlmProviderType.OpenAiCompatible)]);
        cut.Find("#btn-test-connection").Click();

        var refreshBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Refresh"));
        refreshBtn.Click();

        Assert.Equal(0, _catalogService.GetAvailableModelsCallCount);
        var defaultSelect = cut.Find("#select-default-model");
        Assert.Contains("anthropic/claude-sonnet-4", defaultSelect.InnerHtml);
        Assert.DoesNotContain("saved-stale-model", defaultSelect.InnerHtml);
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_InFlightProbeCancelledOnEndpointEdit_IgnoresStaleResult()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();

        var tcs = new TaskCompletionSource<EndpointVerificationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedToken = default;
        _openAiProbeService.Handler = (_, ct) =>
        {
            capturedToken = ct;
            return tcs.Task;
        };

        var clickTask = cut.InvokeAsync(() => cut.Find("#btn-test-connection").Click());
        Assert.True(capturedToken.CanBeCanceled);
        Assert.False(capturedToken.IsCancellationRequested);

        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");
        Assert.True(capturedToken.IsCancellationRequested);

        tcs.SetResult(new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels: [new("stale-in-flight-model", "Stale Model", ContextWindowTokens: 64000, ProviderType: LlmProviderType.OpenAiCompatible)]));
        await clickTask;

        Assert.Empty(cut.FindAll("#discovery-status-badge"));
        Assert.Equal("INPUT", cut.Find("#select-default-model").TagName);
    }

    [Fact]
    public void OllamaRouterGatewayCard_When200ReturnsZeroDiscoveredModelsWithManualFallback_ShowsWarningBadgeAndPopulatesDropdown()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 0,
            VerifiedModels: [new("manual-model", "Manual Model", ContextWindowTokens: 65536, ProviderType: LlmProviderType.OpenAiCompatible)],
            WarningMessage: "Remote endpoint returned 0 models. Configured manual models are active.");

        var cut = Render<OllamaRouterGatewayCard>();

        var badge = cut.Find("#discovery-status-badge");
        Assert.Contains("forge-alert-amber", badge.GetAttribute("class"));
        Assert.Contains("Remote endpoint returned 0 models. Configured manual models are active.", badge.TextContent);
        Assert.DoesNotContain("models discovered automatically", badge.TextContent);

        var defaultSelect = cut.Find("#select-default-model");
        Assert.Equal("SELECT", defaultSelect.TagName);
        Assert.Contains("manual-model", defaultSelect.InnerHtml);
    }

    private static List<AvailableModelInfo> CreateOpenRouterSampleCatalog() =>
    [
        new(
            "google/imagen-4:free",
            "Imagen 4 Free",
            ContextWindowTokens: 4096,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 0m,
            CompletionCostPerMillion: 0m,
            SupportsTextInput: true,
            SupportsTextOutput: false,
            SupportsTools: false),
        new(
            "openai/no-tools-chat",
            "No Tools Chat",
            ContextWindowTokens: 32768,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 0.1m,
            CompletionCostPerMillion: 0.2m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: false),
        new(
            "deepseek/deepseek-r1:free",
            "DeepSeek R1 Free",
            ContextWindowTokens: 64000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            SupportsReasoning: true,
            PromptCostPerMillion: 0m,
            CompletionCostPerMillion: 0m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            "anthropic/claude-sonnet-4",
            "Claude Sonnet 4",
            ContextWindowTokens: 200000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 3m,
            CompletionCostPerMillion: 15m,
            SupportsVision: true,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            "custom-local",
            "Custom Local",
            ContextWindowTokens: 131072,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 1m,
            CompletionCostPerMillion: 2m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true)
    ];

    [Fact]
    public void OllamaRouterGatewayCard_OpenRouterCatalog_GroupsByFreeAndCompany_AndFiltersAllModelDropdowns()
    {
        var catalog = CreateOpenRouterSampleCatalog();
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: catalog.Count,
            VerifiedModels: catalog);

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#chk-differentiate-roles").Change(true);

        var compatToggle = cut.Find("#chk-compatible-models-only");
        Assert.True(compatToggle.HasAttribute("checked"));
        Assert.Contains("(3 / 5)", cut.Markup);

        foreach (var selectId in new[] { "#select-default-model", "#select-coder-model", "#select-architect-model" })
        {
            var select = cut.Find(selectId);
            var groupLabels = select.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label") ?? string.Empty).ToArray();
            Assert.Equal(["Free (1)", "anthropic (1)", "deepseek (1)", "Other (1)"], groupLabels);
            Assert.DoesNotContain("google/imagen-4:free", select.InnerHtml);
            Assert.DoesNotContain("openai/no-tools-chat", select.InnerHtml);
        }

        // DeepSeek free model appears both in Free and in deepseek company group
        var freeGroup = cut.Find("#select-default-model").QuerySelectorAll("optgroup")[0];
        var deepseekGroup = cut.Find("#select-default-model").QuerySelectorAll("optgroup")[2];
        Assert.Contains("deepseek/deepseek-r1:free", freeGroup.InnerHtml);
        Assert.Contains("deepseek/deepseek-r1:free", deepseekGroup.InnerHtml);

        var categorySelect = cut.Find("#select-model-category");
        var categoryTexts = categorySelect.QuerySelectorAll("option").Select(o => o.TextContent.Trim()).ToArray();
        Assert.Equal(["All Models (3)", "Free (1)", "anthropic (1)", "deepseek (1)", "Other (1)"], categoryTexts);

        // Select Free category -> all three dropdowns filter to Free only
        categorySelect.Change(OpenAiModelGroupingHelper.FreeCategoryKey);
        foreach (var selectId in new[] { "#select-default-model", "#select-coder-model", "#select-architect-model" })
        {
            var select = cut.Find(selectId);
            var groupLabels = select.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label") ?? string.Empty).ToArray();
            Assert.Equal(["Free (1)"], groupLabels);
            Assert.Contains("deepseek/deepseek-r1:free", select.InnerHtml);
            Assert.DoesNotContain("anthropic/claude-sonnet-4", select.InnerHtml);
        }

        // Reset to All Models and uncheck compatibility filter -> incompatible models & their company groups appear
        cut.Find("#select-model-category").Change(OpenAiModelGroupingHelper.AllCategoryKey);
        cut.Find("#chk-compatible-models-only").Change(false);

        var expandedLabels = cut.Find("#select-default-model")
            .QuerySelectorAll("optgroup")
            .Select(g => g.GetAttribute("label") ?? string.Empty)
            .ToArray();
        Assert.Equal(["Free (2)", "anthropic (1)", "deepseek (1)", "google (1)", "openai (1)", "Other (1)"], expandedLabels);
        Assert.Contains("google/imagen-4:free", cut.Find("#select-default-model").InnerHtml);
        Assert.Contains("openai/no-tools-chat", cut.Find("#select-default-model").InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_OpenRouterCatalog_PreservesConfiguredModelWhenFilteredOut_AndResetsCategoryOnEndpointEdit()
    {
        var catalog = CreateOpenRouterSampleCatalog();
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _llmOptions.DefaultModelId = "openai/no-tools-chat";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: catalog.Count,
            VerifiedModels: catalog);

        var cut = Render<OllamaRouterGatewayCard>();

        var defaultSelect = cut.Find("#select-default-model");
        Assert.Contains("openai/no-tools-chat (Configured)", defaultSelect.InnerHtml);

        cut.Find("#select-model-category").Change("anthropic");
        Assert.Contains("anthropic (1)", cut.Find("#select-default-model").InnerHtml);
        Assert.DoesNotContain("deepseek/deepseek-r1:free", cut.Find("#select-default-model").InnerHtml);

        // Edit endpoint -> clears verification and resets category; probe a new catalog without anthropic
        cut.Find("#openai-endpoint-input").Input("https://custom.gateway.test/v1");
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 2,
            VerifiedModels:
            [
                new("meta/llama-3.3-70b", "Llama 3.3 70B", ContextWindowTokens: 131072, ProviderType: LlmProviderType.OpenAiCompatible),
                new("qwen/qwen3-32b", "Qwen 3 32B", ContextWindowTokens: 131072, ProviderType: LlmProviderType.OpenAiCompatible)
            ]);
        cut.Find("#btn-test-connection").Click();

        var refreshedCategory = cut.Find("#select-model-category");
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, refreshedCategory.GetAttribute("value"));
        var refreshedDefault = cut.Find("#select-default-model");
        Assert.Contains("meta/llama-3.3-70b", refreshedDefault.InnerHtml);
        Assert.Contains("qwen/qwen3-32b", refreshedDefault.InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_SingleGroupCatalogWithoutCapabilityMetadata_RendersFlatOptionsWithoutFilterStrip()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "http://localhost:1234/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 2,
            VerifiedModels:
            [
                new("local-coder-a", "Local Coder A", ContextWindowTokens: 32768, ProviderType: LlmProviderType.OpenAiCompatible),
                new("local-coder-b", "Local Coder B", ContextWindowTokens: 65536, ProviderType: LlmProviderType.OpenAiCompatible)
            ]);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Empty(cut.FindAll("#chk-compatible-models-only"));
        Assert.Empty(cut.FindAll("#select-model-category"));

        var defaultSelect = cut.Find("#select-default-model");
        Assert.Empty(defaultSelect.QuerySelectorAll("optgroup"));
        Assert.Contains("local-coder-a", defaultSelect.InnerHtml);
        Assert.Contains("local-coder-b", defaultSelect.InnerHtml);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenAllModelsIncompatible_PreservesSingleEmptyAutoSelectOptionAndShowsDisabledPlaceholder()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 2,
            VerifiedModels:
            [
                new("google/imagen-4:free", "Imagen 4 Free", ContextWindowTokens: 4096, ProviderType: LlmProviderType.OpenAiCompatible, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false),
                new("openai/no-tools-chat", "No Tools Chat", ContextWindowTokens: 32768, ProviderType: LlmProviderType.OpenAiCompatible, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: false)
            ]);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("(0 / 2)", cut.Markup);
        var defaultSelect = cut.Find("#select-default-model");
        var options = defaultSelect.QuerySelectorAll("option").ToList();
        var emptyValueOptions = options.Where(o => o.GetAttribute("value") == string.Empty).ToList();
        Assert.Single(emptyValueOptions);
        Assert.Contains("Auto-select", emptyValueOptions[0].TextContent);

        var placeholderOption = options.Single(o => o.TextContent.Contains("No matching models (adjust filter above)"));
        Assert.True(placeholderOption.HasAttribute("disabled"));
        Assert.False(placeholderOption.HasAttribute("value"));
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_DisposedDuringInitialRefresh_DoesNotLaunchOpenAiProbe()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var statusTcs = new TaskCompletionSource<GatewayStatusReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        _gatewayService.GetGatewayStatusHandler = _ => statusTcs.Task;

        var cut = Render<OllamaRouterGatewayCard>();
        Assert.Equal(0, _openAiProbeService.CallCount);

        cut.Instance.Dispose();
        statusTcs.SetResult(new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, "https://openrouter.ai/api/v1", "1.0.0", []));
        await Task.Yield();

        Assert.Equal(0, _openAiProbeService.CallCount);
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_SwitchingToOpenAiDuringInFlightOllamaRefresh_IgnoresStaleOllamaModels()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var catalogTcs = new TaskCompletionSource<IReadOnlyList<AvailableModelInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogService.GetAvailableModelsHandler = _ => catalogTcs.Task;

        var cut = Render<OllamaRouterGatewayCard>();

        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        catalogTcs.SetResult([new("qwen2.5-coder:32b", "qwen2.5-coder:32b", ContextWindowTokens: 131072)]);
        await Task.Yield();

        var defaultControl = cut.Find("#select-default-model");
        Assert.Equal("INPUT", defaultControl.TagName);
        Assert.DoesNotContain("qwen2.5-coder:32b", cut.Markup);
        Assert.Equal(0, _openAiProbeService.CallCount);
    }

    [Fact]
    public void OllamaRouterGatewayCard_WriteOnlyKeyUx_NeverEchoesStoredKey_PreservesOnBlank_ReplacesAndClears()
    {
        const string initialSecret = "sk-secret-never-rendered-in-dom";
        const string rotatedSecret = "sk-rotated-openai-key-999";

        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _secretStore.SeedOpenAiKey("https://api.openai.com/v1", initialSecret);

        var cut = Render<OllamaRouterGatewayCard>();

        // Stored key MUST never appear in DOM or input value
        Assert.DoesNotContain(initialSecret, cut.Markup);
        var keyInput = cut.Find("#openai-apikey-input");
        Assert.True(string.IsNullOrEmpty(keyInput.GetAttribute("value")));

        var badge = cut.Find("#openai-apikey-status-badge");
        Assert.Contains(ApiKeySettingsUiService.StoredInKeyringBadgeText, badge.TextContent);
        Assert.Contains("Pmad.KeySharp", cut.Markup);
        Assert.Contains("config/config.json", cut.Markup);

        // Save with blank input preserves existing keyring entry
        cut.Find("#btn-save-settings").Click();
        Assert.Equal(initialSecret, _secretStore.PeekRawOpenAiKey("https://api.openai.com/v1"));
        Assert.True(_configWriter.SaveProviderCalled);

        // Save with new non-empty input trims, stores in keyring, clears input, keeps badge
        cut.Find("#openai-apikey-input").Input($"  {rotatedSecret}  ");
        cut.Find("#btn-save-settings").Click();

        Assert.Equal(rotatedSecret, _secretStore.PeekRawOpenAiKey("https://api.openai.com/v1"));
        Assert.DoesNotContain(rotatedSecret, cut.Markup);
        Assert.True(string.IsNullOrEmpty(cut.Find("#openai-apikey-input").GetAttribute("value")));
        Assert.Contains(ApiKeySettingsUiService.StoredInKeyringBadgeText, cut.Find("#openai-apikey-status-badge").TextContent);

        // Explicit Clear Key removes entry from keyring and updates badge
        cut.Find("#btn-clear-openai-apikey").Click();
        Assert.Null(_secretStore.PeekRawOpenAiKey("https://api.openai.com/v1"));
        Assert.Contains(ApiKeySettingsUiService.NotConfiguredBadgeText, cut.Find("#openai-apikey-status-badge").TextContent);
        Assert.Empty(cut.FindAll("#btn-clear-openai-apikey"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_EditingEndpointRefreshesBadgeWithoutCopying_AndOllamaModeSkipsKeyring()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _secretStore.SeedOpenAiKey("https://api.openai.com/v1", "sk-openai-only");

        var cut = Render<OllamaRouterGatewayCard>();

        // In OllamaRouter mode, OS keyring MUST NOT be queried
        Assert.Equal(0, _secretStore.OpenAiHasCalls);

        // Switch to OpenAI Compatible -> queries keyring for initial endpoint
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        Assert.Equal(1, _secretStore.OpenAiHasCalls);
        Assert.Contains(ApiKeySettingsUiService.StoredInKeyringBadgeText, cut.Find("#openai-apikey-status-badge").TextContent);

        // Edit endpoint URL -> badge updates immediately for target endpoint, never copying key
        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");
        Assert.Contains(ApiKeySettingsUiService.NotConfiguredBadgeText, cut.Find("#openai-apikey-status-badge").TextContent);
        Assert.Null(_secretStore.PeekRawOpenAiKey("https://openrouter.ai/api/v1"));
        Assert.Equal("sk-openai-only", _secretStore.PeekRawOpenAiKey("https://api.openai.com/v1"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_DisplaysInheritedEnvAndKeyringUnavailableBadges()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _fakeEnvVars[ApiKeySecretConstants.OpenAiApiKeyEnvironmentVariable] = "sk-env-inherited";

        var cut = Render<OllamaRouterGatewayCard>();
        Assert.Contains(ApiKeySettingsUiService.InheritedFromOpenAiEnvBadgeText, cut.Find("#openai-apikey-status-badge").TextContent);
        Assert.DoesNotContain("sk-env-inherited", cut.Markup);

        _fakeEnvVars.Clear();
        _secretStore.KeyringAvailable = false;
        var unavailableCut = Render<OllamaRouterGatewayCard>();
        Assert.Contains(ApiKeySettingsUiService.KeyringUnavailableBadgeText, unavailableCut.Find("#openai-apikey-status-badge").TextContent);
    }

    [Fact]
    public void OllamaRouterGatewayCard_HandlesSecretStoreExceptionGracefully_AndRejectsInvalidEndpointOnSave()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _secretStore.ThrowOnRead = new SecretStoreException("Keyring access denied on read");

        var errorCut = Render<OllamaRouterGatewayCard>();
        Assert.Contains(ApiKeySettingsUiService.KeyringErrorBadgeText, errorCut.Find("#openai-apikey-status-badge").TextContent);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Keyring access denied on read"));

        // Endpoint edit while keyring read fails surfaces error badge & toast without crashing
        errorCut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1");
        Assert.Contains(ApiKeySettingsUiService.KeyringErrorBadgeText, errorCut.Find("#openai-apikey-status-badge").TextContent);

        // Save and Clear errors surface error toasts without persisting config.json
        _secretStore.ThrowOnRead = null;
        _secretStore.SeedOpenAiKey("https://api.openai.com/v1", "sk-existing");
        var cut = Render<OllamaRouterGatewayCard>();

        _secretStore.ThrowOnWrite = new SecretStoreException("Keyring write failure");
        cut.Find("#openai-apikey-input").Input("sk-new-secret");
        cut.Find("#btn-save-settings").Click();
        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Keyring write failure"));

        _secretStore.ThrowOnWrite = null;
        _secretStore.ThrowOnDelete = new SecretStoreException("Keyring delete failure");
        cut.Find("#btn-clear-openai-apikey").Click();
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Keyring delete failure"));

        // Invalid endpoint URL on save -> shows error toast and never invokes ConfigurationWriter
        _secretStore.ThrowOnDelete = null;
        cut.Find("#openai-endpoint-input").Input("not-a-valid-uri");
        cut.Find("#btn-save-settings").Click();
        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Title == "Error Saving Settings");
    }

    [Fact]
    public void OllamaRouterGatewayCard_RendersProtocolShortcutsWithoutBlankTarget_AndHidesRemovedMonitorLink()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();

        var openAppLink = cut.Find("#link-open-ollamarouter-app");
        Assert.Equal(OllamaRouterProtocolUris.OpenApp, openAppLink.GetAttribute("href"));
        Assert.False(openAppLink.HasAttribute("target"));
        Assert.Contains("Open OllamaRouter App", openAppLink.TextContent);

        var wizardLink = cut.Find("#link-run-ollamarouter-wizard");
        Assert.Equal(OllamaRouterProtocolUris.SetupWizard, wizardLink.GetAttribute("href"));
        Assert.False(wizardLink.HasAttribute("target"));
        Assert.Contains("Run Router Setup Wizard", wizardLink.TextContent);

        Assert.NotNull(cut.Find("#btn-sync-recommended-models"));
        Assert.DoesNotContain("/monitor", cut.Markup);
        Assert.DoesNotContain("Open Router Monitor", cut.Markup);

        // Switching to Standalone Ollama hides OllamaRouter protocol links and sync button
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[0].Change(new ChangeEventArgs { Value = "Ollama" });
        Assert.Empty(cut.FindAll("#link-open-ollamarouter-app"));
        Assert.Empty(cut.FindAll("#link-run-ollamarouter-wizard"));
        Assert.Empty(cut.FindAll("#btn-sync-recommended-models"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_WhenRemoteEndpointConfigured_HidesProtocolLinksButKeepsSyncButton()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://192.168.1.50:11434";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Empty(cut.FindAll("#link-open-ollamarouter-app"));
        Assert.Empty(cut.FindAll("#link-run-ollamarouter-wizard"));
        Assert.NotNull(cut.Find("#btn-sync-recommended-models"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_PopulatesRolesAndPersistsConfig()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.Basic] = new("basic", "gemma4:e4b", 131072, "Fast auxiliary", []),
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", []),
                [OllamaRouterRoleNames.SoftwareArchitect] = new("software_architect", "qwen3.8:27b", 262144, "Architecture", []),
                [OllamaRouterRoleNames.SeniorDeveloper] = new("senior_developer", "qwen3.6:35b-a3b", 131072, "Implementation", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();

        cut.Find("#btn-sync-recommended-models").Click();

        Assert.True(_configWriter.SaveProviderCalled);
        Assert.Equal(LlmProviderType.OllamaRouter, _configWriter.LastSavedOptions.ProviderType);
        Assert.Equal("qwen3.8:27b", _configWriter.LastSavedOptions.DefaultModelId);
        Assert.Equal("qwen3.8:27b", _configWriter.LastSavedOptions.ArchitectModelId);
        Assert.Equal("qwen3.6:35b-a3b", _configWriter.LastSavedOptions.CoderModelId);
        Assert.Equal(262144, _configWriter.LastSavedOptions.ContextWindowTokens);

        Assert.NotNull(cut.Find("#select-coder-model"));
        Assert.NotNull(cut.Find("#select-architect-model"));
        Assert.Equal("qwen3.8:27b", cut.Find("#select-default-model").GetAttribute("value"));
        Assert.Equal("qwen3.6:35b-a3b", cut.Find("#select-coder-model").GetAttribute("value"));
        Assert.Equal("qwen3.8:27b", cut.Find("#select-architect-model").GetAttribute("value"));

        Assert.Contains(
            _toastService.Toasts,
            t => t.Level == ToastLevel.Warning &&
                 t.Title == "Recommended Models Synced" &&
                 t.Message.Contains("qwen3.8:27b") &&
                 t.Message.Contains("qwen3.6:35b-a3b") &&
                 t.Message.Contains("Restart NightCodeForge"));
        Assert.NotNull(cut.Find("#gw-restart-required-banner"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenUnreachableOrEmpty_ShowsWarningWithoutPersisting()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = null;

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#btn-sync-recommended-models").Click();

        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "OllamaRouter Unreachable");

        _gatewayService.Recommendations = new RouterRecommendationsDto(null, new Dictionary<string, RouterRoleRecommendationDto>());
        cut.Find("#btn-sync-recommended-models").Click();

        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "No Recommendations Available");
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenActiveProviderNotOllamaRouter_ShowsRestartRequiredToast()
    {
        _llmOptions.ProviderType = LlmProviderType.Ollama;
        _gatewayService.ProviderType = LlmProviderType.Ollama;

        var cut = Render<OllamaRouterGatewayCard>();
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[1].Change(new ChangeEventArgs { Value = "OllamaRouter" });

        cut.Find("#btn-sync-recommended-models").Click();

        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Restart Required");
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenPersistenceThrows_PreservesUiStateAndShowsErrorToast()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.DefaultModelId = "existing:latest";
        _llmOptions.ArchitectModelId = null;
        _llmOptions.CoderModelId = null;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", []),
                [OllamaRouterRoleNames.SoftwareArchitect] = new("software_architect", "qwen3.8:27b", 262144, "Architecture", []),
                [OllamaRouterRoleNames.SeniorDeveloper] = new("senior_developer", "qwen3.6:35b-a3b", 131072, "Implementation", [])
            });
        _configWriter.ThrowOnSaveProvider = new IOException("Disk full");

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#btn-sync-recommended-models").Click();

        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Title == "Recommendation Sync Error" && t.Message.Contains("Disk full"));
        Assert.Equal("existing:latest", cut.Find("#select-default-model").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#select-coder-model"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_InvalidOllamaEndpoint_BlocksBothSyncAndSaveWithoutPersisting()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#ollama-endpoint-input").Change("not-a-url");

        cut.Find("#btn-sync-recommended-models").Click();
        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Title == "Recommendation Sync Error");

        cut.Find("#btn-save-settings-ollama").Click();
        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Title == "Error Saving Settings");
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenEndpointChangedWithoutRestart_ShowsRestartRequiredToast()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#ollama-endpoint-input").Change("http://127.0.0.1:22434");

        cut.Find("#btn-sync-recommended-models").Click();

        Assert.False(_configWriter.SaveProviderCalled);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Restart Required");
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenEndpointMatchesModuloTrailingSlash_SyncsNormally()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#ollama-endpoint-input").Change(" http://localhost:11434/ ");

        cut.Find("#btn-sync-recommended-models").Click();

        Assert.True(_configWriter.SaveProviderCalled);
        Assert.Equal("http://localhost:11434", _configWriter.LastSavedOptions.Endpoint);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Recommended Models Synced" && t.Message.Contains("Restart NightCodeForge"));
        Assert.NotNull(cut.Find("#gw-restart-required-banner"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_RoleDifferentiation_SavesAndClearsForOllamaRouterAndOllama()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _catalogService.Models =
        [
            new AvailableModelInfo("qwen3.8:27b", "qwen3.8:27b", ContextWindowTokens: 262144),
            new AvailableModelInfo("qwen3.6:35b-a3b", "qwen3.6:35b-a3b", ContextWindowTokens: 131072)
        ];

        var cut = Render<OllamaRouterGatewayCard>();

        cut.Find("#chk-differentiate-roles").Change(true);
        cut.Find("#select-default-model").Change("qwen3.8:27b");
        cut.Find("#select-coder-model").Change("qwen3.6:35b-a3b");
        cut.Find("#select-architect-model").Change("qwen3.8:27b");
        cut.Find("#btn-save-settings-ollama").Click();

        Assert.True(_configWriter.SaveProviderCalled);
        Assert.Equal(LlmProviderType.OllamaRouter, _configWriter.LastSavedOptions.ProviderType);
        Assert.Equal("qwen3.8:27b", _configWriter.LastSavedOptions.DefaultModelId);
        Assert.Equal("qwen3.6:35b-a3b", _configWriter.LastSavedOptions.CoderModelId);
        Assert.Equal("qwen3.8:27b", _configWriter.LastSavedOptions.ArchitectModelId);

        // Unchecking clears role overrides
        cut.Find("#chk-differentiate-roles").Change(false);
        cut.Find("#btn-save-settings-ollama").Click();
        Assert.Null(_configWriter.LastSavedOptions.CoderModelId);
        Assert.Null(_configWriter.LastSavedOptions.ArchitectModelId);

        // Also works for Standalone Ollama
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[0].Change(new ChangeEventArgs { Value = "Ollama" });
        cut.Find("#chk-differentiate-roles").Change(true);
        cut.Find("#select-coder-model").Change("coder-local:latest");
        cut.Find("#select-architect-model").Change("architect-local:latest");
        cut.Find("#btn-save-settings-ollama").Click();

        Assert.Equal(LlmProviderType.Ollama, _configWriter.LastSavedOptions.ProviderType);
        Assert.Equal("coder-local:latest", _configWriter.LastSavedOptions.CoderModelId);
        Assert.Equal("architect-local:latest", _configWriter.LastSavedOptions.ArchitectModelId);
    }

    [Fact]
    public void OllamaRouterGatewayUiHelper_ExposesProtocolUrisAndFormatsSummary()
    {
        Assert.Equal("ollamarouter://open", OllamaRouterGatewayUiHelper.OpenAppUri);
        Assert.Equal("ollamarouter://wizard", OllamaRouterGatewayUiHelper.SetupWizardUri);

        var summary = OllamaRouterGatewayUiHelper.FormatSyncedModelsSummary(
            new NightCodeForge.Core.Inference.MappedRouterRecommendations(
                DefaultModelId: "qwen3.8:27b",
                ArchitectModelId: "qwen3.8:27b",
                CoderModelId: "qwen3.6:35b-a3b",
                ContextWindowTokens: 262144,
                GeneratedAt: DateTimeOffset.UtcNow));

        Assert.Contains("Architect: qwen3.8:27b", summary);
        Assert.Contains("Coder: qwen3.6:35b-a3b", summary);
        Assert.Contains("Default: qwen3.8:27b", summary);
        Assert.Contains("262,144 tokens", summary);
        Assert.Contains("config/config.json", summary);
    }

    [Fact]
    public void OllamaRouterGatewayCard_OpenAiAllowedModelsHydration_PreservesCachedInputCostPerMillionOnSave()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _llmOptions.OpenAiCompatible.AllowedModels =
        [
            new OpenAiAllowedModel
            {
                ModelId = "anthropic/claude-sonnet-4",
                DisplayName = "Claude Sonnet 4",
                ContextWindowTokens = 200000,
                PromptCostPerMillion = 3.0m,
                CompletionCostPerMillion = 15.0m,
                CachedInputCostPerMillion = 0.30m
            }
        ];
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#btn-save-settings").Click();

        Assert.Equal(1, _configWriter.SaveProviderCallCount);
        Assert.False(_configWriter.SaveAllowedModelsCalled);
        var saved = Assert.Single(_configWriter.LastSavedOptions.OpenAiCompatible.AllowedModels);
        Assert.Equal("anthropic/claude-sonnet-4", saved.ModelId);
        Assert.Equal(3.0m, saved.PromptCostPerMillion);
        Assert.Equal(15.0m, saved.CompletionCostPerMillion);
        Assert.Equal(0.30m, saved.CachedInputCostPerMillion);
    }

    [Fact]
    public void OllamaRouterGatewayCard_TestAndSave_PopulatesAllowlistCacheOnlyForMatchingActiveOpenAiEndpoint()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels:
            [
                new AvailableModelInfo("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible, SupportsVision: true)
            ]);

        var cut = Render<OllamaRouterGatewayCard>();

        // 1. Active matching OpenAiCompatible endpoint -> cache populated on probe
        Assert.True(_allowlistCache.IsModelAllowed("openai/gpt-4o"));

        // 2. Unsaved draft probe against a different endpoint -> must NOT overwrite live cache
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels:
            [
                new AvailableModelInfo("draft-endpoint/model", "Draft Model", 32768, ProviderType: LlmProviderType.OpenAiCompatible)
            ]);

        cut.Find("#openai-endpoint-input").Input("https://other-provider.example.com/v1");
        cut.Find("#btn-test-connection").Click();

        Assert.True(_allowlistCache.IsModelAllowed("openai/gpt-4o"));
        Assert.False(_allowlistCache.IsModelAllowed("draft-endpoint/model"));

        // 3. Matching endpoint (with trailing slash) + Save Settings -> refreshes live cache
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels:
            [
                new AvailableModelInfo("deepseek/deepseek-reasoner", "DeepSeek Reasoner", 65536, ProviderType: LlmProviderType.OpenAiCompatible, SupportsReasoning: true)
            ]);

        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai/api/v1/");
        cut.Find("#btn-save-settings").Click();

        Assert.True(_allowlistCache.IsModelAllowed("deepseek/deepseek-reasoner"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_TestConnection_WhenActiveProviderIsOllamaRouter_DoesNotMutateOpenAiAllowlistCache()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: 1,
            VerifiedModels:
            [
                new AvailableModelInfo("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
            ]);

        var cut = Render<OllamaRouterGatewayCard>();
        var radioInputs = cut.FindAll("input[name=providerOption]");
        radioInputs[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        cut.Find("#btn-test-connection").Click();

        Assert.Empty(_allowlistCache.GetDiscoveredModels());
    }

    [Fact]
    public void OllamaRouterGatewayCard_TestConnection_WithUnsavedDraftAllowedModels_DoesNotRestrictLiveDynamicCacheUntilSaved()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _llmOptions.OpenAiCompatible.AllowedModels = [];
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        _allowlistCache.SetDiscoveredModels(
        [
            new AvailableModelInfo("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible),
            new AvailableModelInfo("anthropic/claude-sonnet-4", "Claude Sonnet 4", 200000, ProviderType: LlmProviderType.OpenAiCompatible)
        ]);

        _openAiProbeService.Handler = (req, _) =>
        {
            var models = req.AllowedModels?.Count > 0
                ? req.AllowedModels.Select(m => new AvailableModelInfo(m.ModelId, m.DisplayName ?? m.ModelId, m.ContextWindowTokens, ProviderType: LlmProviderType.OpenAiCompatible)).ToList()
                : _allowlistCache.GetDiscoveredModels().ToList();
            return Task.FromResult(new EndpointVerificationResult(true, true, models.Count, models));
        };

        var cut = Render<OllamaRouterGatewayCard>();

        // Add an unsaved manual model override in AllowedModelsTable without clicking Save Settings
        cut.Find("#btn-add-allowed-model").Click();
        cut.Find("#input-model-id").Change("draft/only-model");
        cut.Find("#btn-save-model").Click();

        cut.Find("#btn-test-connection").Click();

        // Live dynamic allowlist cache must NOT be overwritten/restricted by unsaved draft AllowedModels
        Assert.True(_allowlistCache.IsModelAllowed("openai/gpt-4o"));
        Assert.True(_allowlistCache.IsModelAllowed("anthropic/claude-sonnet-4"));
        Assert.False(_allowlistCache.IsModelAllowed("draft/only-model"));

        // Saving applies the configured AllowedModels and refreshes the cache
        cut.Find("#btn-save-settings").Click();
        Assert.True(_allowlistCache.IsModelAllowed("draft/only-model"));
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_SaveSettings_CancelsInFlightTestProbe_SoStaleProbeDoesNotOverwriteSavedCache()
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var inFlightProbeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStaleProbeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstProbeCompleted = false;
        int callNum = 0;

        _openAiProbeService.Handler = async (_, ct) =>
        {
            int current = Interlocked.Increment(ref callNum);
            if (current == 1)
            {
                firstProbeCompleted = true;
                return new EndpointVerificationResult(true, true, 1, [new AvailableModelInfo("initial/model", "Initial", 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);
            }

            if (current == 2)
            {
                inFlightProbeStarted.SetResult(true);
                try
                {
                    await allowStaleProbeCompletion.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new EndpointVerificationResult(true, true, 1, [new AvailableModelInfo("stale/probe-model", "Stale", 32768, ProviderType: LlmProviderType.OpenAiCompatible)]);
                }

                return new EndpointVerificationResult(true, true, 1, [new AvailableModelInfo("stale/probe-model", "Stale", 32768, ProviderType: LlmProviderType.OpenAiCompatible)]);
            }

            return new EndpointVerificationResult(true, true, 1, [new AvailableModelInfo("saved/fresh-model", "Saved Fresh", 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);
        };

        var cut = Render<OllamaRouterGatewayCard>();
        Assert.True(firstProbeCompleted);

        var testTask = cut.InvokeAsync(() => cut.Find("#btn-test-connection").Click());
        await inFlightProbeStarted.Task;

        await cut.InvokeAsync(() => cut.Find("#btn-save-settings").Click());
        allowStaleProbeCompletion.SetResult(true);
        await testTask;

        Assert.True(_allowlistCache.IsModelAllowed("saved/fresh-model"));
        Assert.False(_allowlistCache.IsModelAllowed("stale/probe-model"));
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("org")]
    [InlineData("defaultModel")]
    public void OllamaRouterGatewayCard_OpenAiRuntimeChangeWithoutProviderSwitch_FlagsRestart_AndGuardsRestartButton(string fieldToChange)
    {
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _llmOptions.OpenAiCompatible.OrganizationId = "org-initial";
        _llmOptions.DefaultModelId = "openai/gpt-4o-mini";
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _hostRestartServiceMock.SetupGet(r => r.IsSupervisedByLauncher).Returns(false);

        var cut = Render<OllamaRouterGatewayCard>();
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));

        switch (fieldToChange)
        {
            case "endpoint":
                cut.Find("#openai-endpoint-input").Change("https://api.openai.com/v1");
                break;
            case "org":
                cut.Find("#openai-orgid-input").Change("org-updated");
                break;
            case "defaultModel":
                cut.Find("#select-default-model").Change("openai/gpt-4o");
                break;
        }

        Assert.Contains("Restart required after saving changes", cut.Markup);
        cut.Find("#btn-save-settings").Click();

        Assert.NotNull(cut.Find("#gw-restart-required-banner"));
        Assert.NotNull(cut.Find("#gw-manual-restart-guidance"));
        Assert.Empty(cut.FindAll("#btn-gw-restart-now"));
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Settings Saved — Restart Required");
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_WhenSupervised_EnablesRestartNowAndRequestsSwap()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", [])
            });
        _hostRestartServiceMock.SetupGet(r => r.IsSupervisedByLauncher).Returns(true);

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#btn-sync-recommended-models").Click();

        Assert.NotNull(cut.Find("#gw-restart-required-banner"));
        Assert.Empty(cut.FindAll("#gw-manual-restart-guidance"));
        var restartBtn = cut.Find("#btn-gw-restart-now");
        restartBtn.Click();

        _hostRestartServiceMock.Verify(r => r.RequestRestartSwap(), Times.Once);
    }

    [Fact]
    public void OllamaRouterGatewayCard_SaveWithoutRuntimeChanges_ShowsSuccessToastWithoutRestartBanner()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _llmOptions.DefaultModelId = "qwen2.5-coder:32b";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#btn-save-settings-ollama").Click();

        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Success && t.Title == "Settings Saved");
    }

    [Theory]
    [InlineData(LlmProviderType.OllamaRouter)]
    [InlineData(LlmProviderType.OpenAiCompatible)]
    public void OllamaRouterGatewayCard_BlankStartupEndpoints_DoNotShowFalsePositiveRestartBadge(LlmProviderType providerType)
    {
        _llmOptions.ProviderType = providerType;
        _llmOptions.Endpoint = "";
        _llmOptions.OpenAiCompatible.Endpoint = "";
        _gatewayService.ProviderType = providerType;

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.DoesNotContain("Restart required after saving changes", cut.Markup);
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_SyncRecommendedModels_TracksSavedSnapshotIndependentlyFromUnsavedFormEdits()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _llmOptions.DefaultModelId = "qwen3.8:27b";
        _llmOptions.ArchitectModelId = "qwen3.8:27b";
        _llmOptions.CoderModelId = "qwen3.8:27b";
        _llmOptions.ContextWindowTokens = 262144;
        _llmOptions.MaxConcurrentInferenceTasks = 1;
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new("agentic_chat", "qwen3.8:27b", 262144, "Ideation", []),
                [OllamaRouterRoleNames.SoftwareArchitect] = new("software_architect", "qwen3.8:27b", 262144, "Architect", []),
                [OllamaRouterRoleNames.SeniorDeveloper] = new("senior_developer", "qwen3.8:27b", 262144, "Coder", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();

        // 1. Unsaved MaxConcurrentTasks edit does NOT flag restart required (hot-scalable in Step 12.73)
        cut.Find("#input-max-concurrent-tasks").Change("3");
        Assert.DoesNotContain("Restart required after saving changes", cut.Markup);
        cut.Find("#btn-sync-recommended-models").Click();
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));

        // 2. Saving concurrency-only change applies live with no restart banner
        cut.Find("#btn-save-settings-ollama").Click();
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));

        // 3. Reverting the input without saving and syncing identical recommendations keeps the restart banner hidden
        cut.Find("#input-max-concurrent-tasks").Change("1");
        cut.Find("#btn-sync-recommended-models").Click();
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));

        // 4. Changing an endpoint still flags restart required independently of concurrency
        cut.Find("#ollama-endpoint-input").Change("http://gpu-server:11434");
        Assert.Contains("Restart required after saving changes", cut.Markup);
        cut.Find("#btn-save-settings-ollama").Click();
        Assert.NotNull(cut.Find("#gw-restart-required-banner"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_RoleModelChange_FlagsRestartAndUsesValidAlertClasses()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _llmOptions.DefaultModelId = "qwen2.5-coder:32b";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();
        cut.Find("#chk-differentiate-roles").Change(true);
        cut.Find("#select-coder-model").Change("qwen3.8:27b");
        cut.Find("#btn-save-settings-ollama").Click();

        var banner = cut.Find("#gw-restart-required-banner");
        Assert.True(banner.ClassList.Contains("alert"));
        Assert.True(banner.ClassList.Contains("alert-warning"));
        Assert.False(banner.ClassList.Contains("forge-alert-amber"));
    }

    [Fact]
    public void OllamaRouterGatewayCard_ProviderSwitch_ClearsIncompatibleDraftModels_AndTestUpdatesCanonicalBaseUrl()
    {
        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _llmOptions.DefaultModelId = "qwen3.8:27b";
        _llmOptions.CoderModelId = "qwen3-coder:30b";
        _llmOptions.ArchitectModelId = "deepseek-r1:32b";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;

        var cut = Render<OllamaRouterGatewayCard>();

        // Switch provider from OllamaRouter -> OpenAiCompatible
        cut.FindAll("input[name=providerOption]")[2].Change(new ChangeEventArgs { Value = "OpenAiCompatible" });

        // Incompatible Ollama draft models are cleared before saving
        cut.Find("#openai-endpoint-input").Change("http://localhost:1234/models");
        _openAiProbeService.VerificationResult = new EndpointVerificationResult(
            true,
            true,
            1,
            [new AvailableModelInfo("local-model", "Local Model", 32768, ProviderType: LlmProviderType.OpenAiCompatible)],
            ResolvedBaseUrl: "http://localhost:1234/v1");

        cut.Find("#btn-test-connection").Click();
        Assert.Equal("http://localhost:1234/v1", cut.Find("#openai-endpoint-input").GetAttribute("value"));

        cut.Find("#btn-save-settings").Click();
        Assert.Null(_configWriter.LastSavedOptions.DefaultModelId);
        Assert.Null(_configWriter.LastSavedOptions.CoderModelId);
        Assert.Null(_configWriter.LastSavedOptions.ArchitectModelId);
        Assert.Equal("http://localhost:1234/v1", _configWriter.LastSavedOptions.OpenAiCompatible.Endpoint);
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_SaveAndSyncRecommendedModels_ReconcileGlobalAgentProfilesAndShowConfirmationToast()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            var existing = await seedDb.AgentProfiles.Where(p => p.WorkspaceId == null).ToListAsync();
            seedDb.AgentProfiles.RemoveRange(existing);
            await seedDb.SaveChangesAsync();

            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                DefaultModelId = "qwen3.8:27b",
                CoderModelId = "qwen3-coder:30b",
                ArchitectModelId = "deepseek-r1:32b"
            });
        }

        _llmOptions.ProviderType = LlmProviderType.OllamaRouter;
        _llmOptions.Endpoint = "http://localhost:11434";
        _llmOptions.DefaultModelId = "qwen3.8:27b";
        _llmOptions.CoderModelId = "qwen3-coder:30b";
        _llmOptions.ArchitectModelId = "deepseek-r1:32b";
        _gatewayService.ProviderType = LlmProviderType.OllamaRouter;
        _gatewayService.Recommendations = new RouterRecommendationsDto(
            GeneratedAt: DateTimeOffset.UtcNow,
            Roles: new Dictionary<string, RouterRoleRecommendationDto>
            {
                [OllamaRouterRoleNames.AgenticChat] = new(OllamaRouterRoleNames.AgenticChat, "qwen3.8:35b", 131072, "Chat", []),
                [OllamaRouterRoleNames.SeniorDeveloper] = new(OllamaRouterRoleNames.SeniorDeveloper, "qwen3-coder:48b", 131072, "Coder", []),
                [OllamaRouterRoleNames.SoftwareArchitect] = new(OllamaRouterRoleNames.SoftwareArchitect, "deepseek-r1:70b", 131072, "Architect", [])
            });

        var cut = Render<OllamaRouterGatewayCard>();

        cut.Find("#btn-sync-recommended-models").Click();

        await using (var verifyDb = new AppDbContext(_dbOptions))
        {
            var dev = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
            var triage = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
            Assert.Equal("qwen3-coder:48b", dev.ModelName);
            Assert.Equal("deepseek-r1:70b", triage.ModelName);
        }

        Assert.Contains(_toastService.Toasts, t => t.Message.Contains("agent profile", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_OpenAiEndpointSwitchAndSave_ClearsOldCache_PopulatesNewCache_AndReconcilesProfiles()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            var existing = await seedDb.AgentProfiles.Where(p => p.WorkspaceId == null).ToListAsync();
            seedDb.AgentProfiles.RemoveRange(existing);
            await seedDb.SaveChangesAsync();

            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                DefaultModelId = "old/gpt-4o"
            });
        }

        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        _llmOptions.DefaultModelId = "old/gpt-4o";
        _llmOptions.CoderModelId = null;
        _llmOptions.ArchitectModelId = null;
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        _allowlistCache.SetDiscoveredModels([
            new AvailableModelInfo("old/gpt-4o", "Old GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
        ]);

        _openAiProbeService.Handler = (req, _) =>
        {
            if (req.Endpoint?.Contains("192.168.1.50", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new EndpointVerificationResult(
                    IsSuccess: true,
                    IsDiscoveryImplemented: true,
                    DiscoveredCount: 1,
                    VerifiedModels:
                    [
                        new AvailableModelInfo("local/qwen3-coder", "Local Qwen3 Coder", 65536, ProviderType: LlmProviderType.OpenAiCompatible)
                    ],
                    ResolvedBaseUrl: "http://192.168.1.50:1234/v1"));
            }

            return Task.FromResult(new EndpointVerificationResult(
                IsSuccess: true,
                IsDiscoveryImplemented: true,
                DiscoveredCount: 1,
                VerifiedModels:
                [
                    new AvailableModelInfo("old/gpt-4o", "Old GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
                ],
                ResolvedBaseUrl: "https://openrouter.ai/api/v1"));
        };

        var cut = Render<OllamaRouterGatewayCard>();

        // Switch OpenAI endpoint, probe, update default model, and save
        cut.Find("#openai-endpoint-input").Input("http://192.168.1.50:1234/v1");
        cut.Find("#btn-test-connection").Click();
        cut.Find("#select-default-model").Change("local/qwen3-coder");
        cut.Find("#btn-save-settings").Click();

        // Stale old-endpoint model cleared from allowlist cache; new endpoint model populated
        Assert.False(_allowlistCache.IsModelAllowed("old/gpt-4o"));
        Assert.True(_allowlistCache.IsModelAllowed("local/qwen3-coder"));

        await using var verifyDb = new AppDbContext(_dbOptions);
        var dev = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        var triage = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
        Assert.Equal("local/qwen3-coder", dev.ModelName);
        Assert.Equal("local/qwen3-coder", triage.ModelName);
    }

    #endregion

    #region AgentProfilesTab Tests

    [Fact]
    public void AgentProfilesTab_GlobalScope_RendersStandardProfilesAndGenerousTurns()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains("Global Agent Reasoning Profiles", cut.Markup);
        Assert.Contains("Stage 0 Untrusted Intake Triage Agent", cut.Markup);
        Assert.Contains("Implementation Agent", cut.Markup);
        Assert.Contains("Code Review &amp; Targeted Fix Agent", cut.Markup);

        // Verify model options from catalog
        Assert.Contains("qwen2.5-coder:32b", cut.Markup);

        // Verify OllamaRouter target options
        Assert.Contains("Host GPU", cut.Markup);
        Assert.Contains("LAN GPU Server", cut.Markup);
        Assert.Contains("Cloud Overflow", cut.Markup);

        // Verify Temperature is empty by default with Model default summary chip and placeholder once drawer is expanded
        Assert.Contains("500 turns", cut.Find("[data-profile-id='implementation'] .profile-drawer-chips").TextContent);
        Assert.Contains("Temp: model default", cut.Find("[data-profile-id='implementation'] .profile-drawer-chips").TextContent);

        cut.Find("#btn-toggle-all-drawers").Click();
        var tempInputs = cut.FindAll("input[type=number]")
            .Where(i => i.GetAttribute("placeholder") == "Model default")
            .ToList();
        Assert.NotEmpty(tempInputs);
        Assert.All(tempInputs, input => Assert.True(string.IsNullOrEmpty(input.GetAttribute("value"))));
    }

    [Fact]
    public async Task AgentProfilesTab_WorkspaceScope_CreatesAndRevertsDedicatedProfiles()
    {
        const int workspaceId = 42;
        var cut = Render<AgentProfilesTab>(p => p
            .Add(x => x.Scope, AgentProfilesTab.ProfileScope.Workspace)
            .Add(x => x.WorkspaceId, workspaceId)
            .Add(x => x.WorkspaceName, "TestProject"));

        // Initial state: Inheriting global
        Assert.Contains("Global System Profiles", cut.Markup);
        var customizeBtn = cut.Find("button.agent-inherit-cta");
        await cut.InvokeAsync(() => customizeBtn.Click());

        // After creation: dedicated profiles created
        await cut.WaitForAssertionAsync(async () =>
        {
            await using var db = new AppDbContext(_dbOptions);
            var dedicated = await db.AgentProfiles.Where(x => x.WorkspaceId == workspaceId).ToListAsync();
            Assert.Equal(5, dedicated.Count);
            Assert.Contains(dedicated, d => d.Id.StartsWith($"ws-{workspaceId}:"));
        });

        cut.WaitForAssertion(() => Assert.Contains("Revert to Global Profiles", cut.Markup));

        // Click revert
        var revertBtn = cut.Find("#btn-revert-global-profiles");
        await cut.InvokeAsync(() => revertBtn.Click());

        // After revert: dedicated profiles deleted
        await cut.WaitForAssertionAsync(async () =>
        {
            await using var db = new AppDbContext(_dbOptions);
            var dedicated = await db.AgentProfiles.Where(x => x.WorkspaceId == workspaceId).ToListAsync();
            Assert.Empty(dedicated);
        });
    }

    [Fact]
    public void AgentProfilesTab_OverridesOptimizationFlags_ExposesCompleteParameters()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Expand advanced drawer on task-review and click Override
        cut.Find("[data-profile-id='task-review'] button.profile-drawer-toggle").Click();
        var overrideBtn = cut.FindAll("[data-profile-id='task-review'] button.profile-card-opt-btn").First(b => b.TextContent.Contains("Override"));
        overrideBtn.Click();

        // Verify boolean switches appear
        Assert.Contains("Complete Profile Optimization Overrides", cut.Markup);
        Assert.Contains("Guided Grammar Decoding", cut.Markup);
        Assert.Contains("Deterministic Symbol Map", cut.Markup);
        Assert.Contains("Smart CLI Output Filtering", cut.Markup);
        Assert.Contains("JIT Model Preload", cut.Markup);
        Assert.Contains("Synthetic Conversation Priming", cut.Markup);
    }

    [Fact]
    public void AgentProfilesTab_GlobalScope_SaveProfilesButtonIsEnabledAndSavesChanges()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Find "Save Profiles" button
        var saveBtn = cut.Find("#btn-save-profiles");
        Assert.False(saveBtn.HasAttribute("disabled"), "Save Profiles button must be enabled in Global scope");

        // Expand drawer and update MaxTurns on task-review
        cut.Find("[data-profile-id='task-review'] button.profile-drawer-toggle").Click();
        var maxTurnsInput = cut.Find("[data-profile-id='task-review'] input.drawer-max-turns-input");
        maxTurnsInput.Change(750);

        // Click Save Profiles
        saveBtn.Click();

        // Verify in DB that MaxTurns was persisted
        using var db = new AppDbContext(_dbOptions);
        var updatedProfile = db.AgentProfiles.FirstOrDefault(p => p.WorkspaceId == null && p.Id == StandardStageIds.TaskReview);
        Assert.NotNull(updatedProfile);
        Assert.Equal(750, updatedProfile!.MaxTurns);
    }

    [Fact]
    public void AgentProfilesTab_CustomModelToggle_SwitchesBetweenDropdownAndInput()
    {
        // Add a mock model to catalog
        _catalogService.Models = new List<AvailableModelInfo>
        {
            new("llama3:8b", "llama3:8b", SizeBytes: 4_000_000_000)
        };

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Find compact "Custom" button on implementation Standard row
        var customBtn = cut.Find("[data-profile-id='implementation'] [data-tier='Standard'] button.tier-custom-btn");
        Assert.Contains("Custom", customBtn.TextContent);

        // Click it to switch to manual input
        customBtn.Click();

        // Verify button text changed to "List" and text input is rendered
        var toggledBtn = cut.Find("[data-profile-id='implementation'] [data-tier='Standard'] button.tier-custom-btn");
        Assert.Contains("List", toggledBtn.TextContent);
        Assert.NotNull(cut.Find("[data-profile-id='implementation'] [data-tier='Standard'] input.tier-model-input"));
    }

    [Fact]
    public void AgentProfilesTab_GlobalScope_ChangingProfileModel_PersistsToDatabase()
    {
        _catalogService.Models = new List<AvailableModelInfo>
        {
            new("model-a:latest", "model-a:latest", SizeBytes: 1024),
            new("model-b:latest", "model-b:latest", SizeBytes: 2048)
        };

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var modelSelect = cut.Find("[data-profile-id='code-review-fix'] [data-tier='Standard'] select.tier-model-select");
        modelSelect.Change("model-b:latest");
        cut.Find("#btn-save-profiles").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new AppDbContext(_dbOptions);
            var updatedProfile = db.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == "code-review-fix");
            Assert.Equal("model-b:latest", updatedProfile.ModelName);

            var implProfile = db.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == "implementation");
            Assert.Equal("qwen2.5-coder:32b", implProfile.ModelName);
        });
    }

    [Fact]
    public void AgentProfilesTab_GlobalScope_ExtraHigh_PreservedOnSave()
    {
        using (var dbInit = new AppDbContext(_dbOptions))
        {
            var impl = dbInit.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
            impl.ThinkingEffort = ThinkingEffort.ExtraHigh;
            dbInit.SaveChanges();
        }

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Profiles"));
        saveBtn.Click();

        using var db = new AppDbContext(_dbOptions);
        var implAfter = db.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        Assert.Equal(ThinkingEffort.ExtraHigh, implAfter.ThinkingEffort);
    }

    [Fact]
    public void AgentProfilesTab_WhenOpenAiCompatible_DisplaysOpenAiInConnectionStrip()
    {
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;
        _llmOptions.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains("OpenAI-Compatible Gateway connected", cut.Markup);
        Assert.DoesNotContain("OllamaRouter Target", cut.Markup);
    }

    [Fact]
    public void AgentProfilesTab_WhenOpenAiCompatible_HidesOllamaRouterTargetPinning()
    {
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Empty(cut.FindAll("select option[value='Local']"));
        Assert.Empty(cut.FindAll("select option[value='Remote']"));
        Assert.Empty(cut.FindAll("select option[value='Cloud']"));
    }

    [Fact]
    public async Task AgentProfilesTab_WhenOpenAiCompatible_SaveProfiles_ResetsRoutingTargetToAuto()
    {
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Profiles"));
        await cut.InvokeAsync(() => saveBtn.Click());

        await using var db = new AppDbContext(_dbOptions);
        var profiles = await db.AgentProfiles.Where(p => p.WorkspaceId == null).ToListAsync();
        Assert.All(profiles, p => Assert.Equal(OllamaRoutingTarget.Auto, p.RoutingTarget));
    }

    [Fact]
    public async Task AgentProfilesTab_DetectProvider_WhenMatchesConfiguredOpenAi_DisplaysVerifiedToast()
    {
        _gatewayService.ProviderType = LlmProviderType.OpenAiCompatible;

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var detectBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Auto-Detect"));
        await cut.InvokeAsync(() => detectBtn.Click());

        Assert.Contains("The endpoint matches the configured provider", _toastService.Toasts.LastOrDefault()?.Message ?? "");
    }

    [Fact]
    public void AgentProfilesTab_DisplaysThinkingCapabilityBadge_WhenModelSupportsReasoning()
    {
        _catalogService.Models =
        [
            new(
                ModelId: "qwen2.5-coder:32b",
                DisplayName: "qwen2.5-coder:32b",
                ContextWindowTokens: 131072,
                SupportsReasoning: true,
                ThinkingCapability: new ModelThinkingCapability(true, ["low", "medium", "xhigh"], false, "medium"))
        ];

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains("🧠 Reasoning: low, medium, xhigh", cut.Markup);
    }

    [Fact]
    public void AgentProfilesTab_DisplaysAntigravityAcpStatus_AndOpensLoginModal()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var badge = cut.Find("#acp-status-badge");
        Assert.Contains("Antigravity ACP v1.5.3 Ready", badge.TextContent);
        Assert.Contains("Google AI Ultra", badge.TextContent);
        Assert.NotNull(badge.ParentElement);
        Assert.Empty(badge.ParentElement!.QuerySelectorAll(".status-dot"));

        cut.Find("#btn-acp-login-hints").Click();
        var modal = cut.Find("#acp-login-modal");
        Assert.Contains("wsl -e ~/.local/bin/agy login", modal.TextContent);
        Assert.DoesNotContain("`agy acp`", modal.TextContent);
        Assert.Equal("agy acp", modal.QuerySelector(".acp-login-title code")?.TextContent);

        _acpCatalogService.Status = new AcpCatalogProviderStatus(
            KnownAcpCatalogIds.Antigravity,
            AcpHarnessCatalogService.AntigravityDisplayName,
            IsInstalled: true,
            IsAuthenticated: false,
            DetectedExecutablePath: "~/.local/bin/agy",
            ExecutionTargetDescription: "WSL2",
            ServerVersion: "1.5.3",
            AccountTierName: null,
            DiagnosticMessage: "Sign in required",
            AvailableModels: AcpHarnessCatalogService.DefaultAntigravityModels);

        cut.Find("#btn-refresh-acp").Click();
        Assert.Contains("Authentication Required", cut.Find("#acp-status-badge").TextContent);
    }

    [Fact]
    public void AgentProfilesTab_PipelineStagesAllowSwitchingToAcp_WhileTriageAndIdeationRemainPinnedToCrucible()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var triageCard = cut.Find("[data-profile-id='triage']");
        Assert.Contains("Pinned: Crucible", triageCard.TextContent);
        Assert.Empty(triageCard.QuerySelectorAll("select.harness-select"));

        var ideationCard = cut.Find("[data-profile-id='ideation']");
        Assert.Contains("Pinned: Crucible", ideationCard.TextContent);
        Assert.Empty(ideationCard.QuerySelectorAll("select.harness-select"));

        var implStdRow = cut.Find("[data-profile-id='implementation'] [data-tier='Standard']");
        var harnessSelect = implStdRow.QuerySelector("select.tier-harness-select");
        Assert.NotNull(harnessSelect);

        harnessSelect!.Change(StandardHarnessIds.Acp);

        var updatedImplStdRow = cut.Find("[data-profile-id='implementation'] [data-tier='Standard']");
        var expectedDefaultAcpModel = AcpHarnessCatalogService.DefaultAntigravityModels[0].ModelId;
        Assert.Contains(expectedDefaultAcpModel, updatedImplStdRow.InnerHtml);
        Assert.DoesNotContain("OllamaRouter Target", updatedImplStdRow.TextContent);

        var thinkingSelect = updatedImplStdRow.QuerySelector("select.tier-thinking-select");
        Assert.NotNull(thinkingSelect);
        Assert.Contains("thought_level: high", thinkingSelect!.InnerHtml);
        thinkingSelect.Change(nameof(ThinkingEffort.High));

        cut.Find("#btn-save-profiles").Click();

        using var db = new AppDbContext(_dbOptions);
        var implAfter = db.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        Assert.Equal(StandardHarnessIds.Acp, implAfter.HarnessId);
        Assert.Equal(expectedDefaultAcpModel, implAfter.ModelName);
        Assert.Equal(ThinkingEffort.High, implAfter.ThinkingEffort);
    }

    [Fact]
    public void AgentProfileAcpPresentationHelper_EnforcesPinnedStages_FormatsBadges_AndSynchronizesHarnessFields()
    {
        Assert.False(AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(StandardStageIds.Triage));
        Assert.False(AgentProfileAcpPresentationHelper.IsStageHarnessSelectable("ws-42:ideation"));
        Assert.True(AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(StandardStageIds.Implementation));
        Assert.True(AgentProfileAcpPresentationHelper.IsStageHarnessSelectable("ws-42:task-review"));

        Assert.Contains("Not Detected", AgentProfileAcpPresentationHelper.FormatAntigravityBadge(null, false).Text);
        Assert.Contains("Probing", AgentProfileAcpPresentationHelper.FormatAntigravityBadge(null, true).Text);

        var globalImpl = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Impl",
            HarnessId = StandardHarnessIds.Acp,
            HarnessConfigurationJson = "{\"executablePath\":\"custom-agy\"}",
            ModelName = "gemini-4-argon"
        };

        var cloned = AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(globalImpl, 9, "MyRepo");
        Assert.Equal(StandardHarnessIds.Acp, cloned.HarnessId);
        Assert.Equal("{\"executablePath\":\"custom-agy\"}", cloned.HarnessConfigurationJson);
    }

    [Fact]
    public void AgentProfilesTab_SelectingAcpModelWithRestrictedThoughtLevels_AndSecurityTierNormalization()
    {
        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var taskReviewStd = cut.Find("[data-profile-id='task-review'] [data-tier='Standard']");
        var harnessSelect = taskReviewStd.QuerySelector("select.tier-harness-select");
        Assert.NotNull(harnessSelect);

        harnessSelect!.Change(StandardHarnessIds.Acp);

        var updatedStd = cut.Find("[data-profile-id='task-review'] [data-tier='Standard']");
        var modelSelect = updatedStd.QuerySelector("select.tier-model-select");
        Assert.NotNull(modelSelect);
        modelSelect!.Change("gpt-oss-120b-medium");

        var refreshedStd = cut.Find("[data-profile-id='task-review'] [data-tier='Standard']");
        var thinkingSelect = refreshedStd.QuerySelector("select.tier-thinking-select");
        Assert.NotNull(thinkingSelect);
        Assert.Contains("thought_level:", thinkingSelect!.InnerHtml);
        var thinkingOptions = thinkingSelect.QuerySelectorAll("option");
        Assert.Single(thinkingOptions);
        Assert.Equal(nameof(ThinkingEffort.Medium), thinkingOptions[0].GetAttribute("value"));

        // Expand drawer to inspect locked Security Tier
        cut.Find("[data-profile-id='task-review'] button.profile-drawer-toggle").Click();
        var securitySelect = cut.Find("[data-profile-id='task-review'] select.drawer-security-select");
        Assert.True(securitySelect.HasAttribute("disabled"));
        Assert.Empty(securitySelect.QuerySelectorAll("option[value='RestrictedReadOnly']"));

        // Switching only an escalated tier (Expert) on code-review-fix to ACP also locks Security Tier
        cut.Find("[data-profile-id='code-review-fix'] [data-tier='Expert'] select.tier-harness-select").Change(StandardHarnessIds.Acp);
        cut.Find("[data-profile-id='code-review-fix'] button.profile-drawer-toggle").Click();
        var codeReviewSecuritySelect = cut.Find("[data-profile-id='code-review-fix'] select.drawer-security-select");
        Assert.True(codeReviewSecuritySelect.HasAttribute("disabled"));

        cut.Find("#btn-save-profiles").Click();

        using var db = new AppDbContext(_dbOptions);
        var saved = db.AgentProfiles.First(p => p.WorkspaceId == null && p.Id == StandardStageIds.TaskReview);
        Assert.Equal(StandardHarnessIds.Acp, saved.HarnessId);
        Assert.Equal("gpt-oss-120b-medium", saved.ModelName);
        Assert.Equal(ThinkingEffort.Medium, saved.ThinkingEffort);
        Assert.Equal(SandboxSecurityTier.Standard, saved.SecurityTier);
    }

    [Fact]
    public async Task AppDbContext_EnsureDefaultGlobalAgentProfilesAsync_NormalizesLegacyPiRpcProfilesToCrucible()
    {
        await using (var db = new AppDbContext(_dbOptions))
        {
            var impl = await db.AgentProfiles.FirstAsync(p => p.Id == StandardStageIds.Implementation);
            impl.HarnessId = "PiRpc";
            await db.SaveChangesAsync();

            await db.EnsureDefaultGlobalAgentProfilesAsync("qwen2.5-coder:32b");
        }

        await using (var verifyDb = new AppDbContext(_dbOptions))
        {
            var impl = await verifyDb.AgentProfiles.FirstAsync(p => p.Id == StandardStageIds.Implementation);
            Assert.Equal(StandardHarnessIds.Crucible, impl.HarnessId);
        }
    }

    #endregion

    #region GlobalOptimizationSettingsTab Tests

    [Fact]
    public void GlobalOptimizationSettingsTab_RendersSyntheticConversationPrimingSwitch()
    {
        var cut = Render<GlobalOptimizationSettingsTab>();
        Assert.Contains("Synthetic Conversation Priming", cut.Markup);
        Assert.Contains("chkSyntheticPriming", cut.Markup);
    }

    #endregion

    #region WorkspaceSettingsTab Tests

    [Fact]
    public void WorkspaceSettingsTab_RendersAndSavesWorkspaceParameters()
    {
        var workspace = new Workspace
        {
            Id = 10,
            Name = "AlphaRepo",
            RepositoryPath = @"C:\repos\AlphaRepo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost,
            Ext4MirrorPath = @"/home/user/mirrors/alpha"
        };
        _workspaceState.SetActiveWorkspace(workspace);

        var cut = Render<WorkspaceSettingsTab>();

        Assert.Contains("Repository &amp; Execution Confinement", cut.Markup);
        Assert.Contains("AlphaRepo", cut.Markup);
        Assert.Contains(@"C:\repos\AlphaRepo", cut.Markup);
        Assert.Contains("WSL2 Native Environment", cut.Markup);
        Assert.Contains("Git Ext4 Mirror Synchronization", cut.Markup);

        // Save
        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Workspace Settings"));
        saveBtn.Click();

        // Sync mirror
        var syncBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Sync Ext4 Mirror Now"));
        syncBtn.Click();

        Assert.True(_mirrorService.FetchCalled);
    }

    #endregion

    #region WebSearchSettingsTab Tests

    [Fact]
    public void WebSearchSettingsTab_PastingApiKey_EnablesTestButtonAndAllowsSaving()
    {
        _fakeEnvVars.Clear();
        _secretStore.SeedOllamaKey(null);
        _webSearchSettingsService.CurrentSettings = new WebSearchSettings();

        var cut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        // Find the API key input (password input) — must start empty
        var apiKeyInput = cut.Find("#websearch-apikey-input");
        Assert.Equal("password", apiKeyInput.GetAttribute("type"));
        Assert.True(string.IsNullOrEmpty(apiKeyInput.GetAttribute("value")));
        Assert.Contains(ApiKeySettingsUiService.NotConfiguredBadgeText, cut.Find("#websearch-apikey-status-badge").TextContent);
        Assert.Contains("Pmad.KeySharp", cut.Markup);
        Assert.Contains("SQLite", cut.Markup);

        // Save button in header should be enabled (not disabled)
        var saveBtn = cut.Find("button.forge-btn-primary");
        Assert.False(saveBtn.HasAttribute("disabled"));

        // Test button should initially be disabled because no API key is configured
        var testBtn = cut.FindAll("button").FirstOrDefault(b => b.TextContent.Contains("Test Search Connection"));
        Assert.NotNull(testBtn);
        Assert.True(testBtn.HasAttribute("disabled"));

        // Simulate pasting / typing an API key
        apiKeyInput.Input("  ollama_pasted_key_12345  ");

        // Now the test button should be enabled!
        testBtn = cut.FindAll("button").FirstOrDefault(b => b.TextContent.Contains("Test Search Connection"));
        Assert.NotNull(testBtn);
        Assert.False(testBtn.HasAttribute("disabled"));

        // Click save button -> stores trimmed key in OS keyring, clears input, updates badge
        saveBtn.Click();

        Assert.Equal("ollama_pasted_key_12345", _secretStore.PeekRawOllamaKey());
        Assert.DoesNotContain("ollama_pasted_key_12345", cut.Markup);
        Assert.True(string.IsNullOrEmpty(cut.Find("#websearch-apikey-input").GetAttribute("value")));
        Assert.Contains(ApiKeySettingsUiService.StoredInKeyringBadgeText, cut.Find("#websearch-apikey-status-badge").TextContent);
    }

    [Fact]
    public void WebSearchSettingsTab_WriteOnlyPreserveOnBlank_ExplicitClear_AndInheritedEnvTestEnablement()
    {
        const string storedKey = "ollama_stored_keyring_secret_777";
        _secretStore.SeedOllamaKey(storedKey);

        var cut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        // Stored key must never be echoed into DOM
        Assert.DoesNotContain(storedKey, cut.Markup);
        Assert.True(string.IsNullOrEmpty(cut.Find("#websearch-apikey-input").GetAttribute("value")));
        Assert.Contains(ApiKeySettingsUiService.StoredInKeyringBadgeText, cut.Find("#websearch-apikey-status-badge").TextContent);

        // Test Search Connection enabled when keyring key exists
        var testBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Test Search Connection"));
        Assert.False(testBtn.HasAttribute("disabled"));

        // Save with blank input preserves stored keyring entry
        cut.Find("button.forge-btn-primary").Click();
        Assert.Equal(storedKey, _secretStore.PeekRawOllamaKey());

        // Clear Key deletes entry from keyring and disables Test button
        cut.Find("#btn-clear-websearch-apikey").Click();
        Assert.Null(_secretStore.PeekRawOllamaKey());
        Assert.Contains(ApiKeySettingsUiService.NotConfiguredBadgeText, cut.Find("#websearch-apikey-status-badge").TextContent);
        testBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Test Search Connection"));
        Assert.True(testBtn.HasAttribute("disabled"));

        // Inherited from OLLAMA_API_KEY env var shows badge without echoing key and enables Test button
        _fakeEnvVars[ApiKeySecretConstants.OllamaApiKeyEnvironmentVariable] = "ollama_env_secret_888";
        var envCut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();
        Assert.Contains(ApiKeySettingsUiService.InheritedFromOllamaEnvBadgeText, envCut.Find("#websearch-apikey-status-badge").TextContent);
        Assert.DoesNotContain("ollama_env_secret_888", envCut.Markup);
        var envTestBtn = envCut.FindAll("button").First(b => b.TextContent.Contains("Test Search Connection"));
        Assert.False(envTestBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void WebSearchSettingsTab_AirGappedMode_RendersWarningBannerAndDisablesControls()
    {
        var secDescriptor = Services.First(s => s.ServiceType == typeof(Microsoft.Extensions.Options.IOptions<NightCodeForge.Core.Security.SecurityOptions>));
        Services.Remove(secDescriptor);
        Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new NightCodeForge.Core.Security.SecurityOptions { AirGappedMode = true }));

        _secretStore.SeedOllamaKey("ollama_key_123");

        var cut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        // Verify Warning Banner is displayed with exact text
        Assert.Contains("🛡️ Air-Gapped Mode Active: External web search via ollama.com is currently deactivated to prevent external network traffic.", cut.Markup);

        // Header status badge indicates Air-Gapped
        Assert.Contains("🛡️ Search Deactivated (Air-Gapped)", cut.Markup);
        Assert.DoesNotContain("Reset to Default", cut.Markup);

        // Save & Reset buttons should be disabled and have explanatory tooltips
        var buttons = cut.FindAll("button");
        var saveBtn = buttons.First(b => b.TextContent.Contains("Save Search Settings"));
        var resetBtn = buttons.First(b => b.TextContent.Contains("Reset Defaults"));
        Assert.True(saveBtn.HasAttribute("disabled"));
        Assert.True(resetBtn.HasAttribute("disabled"));
        Assert.Equal("Configuration cannot be saved in Air-Gapped mode.", saveBtn.GetAttribute("title"));
        Assert.Equal("Configuration cannot be reset in Air-Gapped mode.", resetBtn.GetAttribute("title"));

        // Show/Hide and Clear API Key buttons should also be disabled with tooltips
        var showBtn = buttons.First(b => b.TextContent.Contains("Show") || b.TextContent.Contains("Hide"));
        var clearBtn = cut.Find("#btn-clear-websearch-apikey");
        Assert.True(showBtn.HasAttribute("disabled"));
        Assert.True(clearBtn.HasAttribute("disabled"));
        Assert.Equal("API key configuration is disabled in Air-Gapped mode.", showBtn.GetAttribute("title"));
        Assert.Equal("API key configuration is disabled in Air-Gapped mode.", clearBtn.GetAttribute("title"));

        // All inputs should be disabled
        var inputs = cut.FindAll("input");
        foreach (var input in inputs)
        {
            Assert.True(input.HasAttribute("disabled"), $"Input element should be disabled in air-gapped mode: {input.OuterHtml}");
        }

        // Test connection button should be disabled with tooltip
        var testBtn = buttons.First(b => b.TextContent.Contains("Test Search Connection"));
        Assert.True(testBtn.HasAttribute("disabled"));
        Assert.Equal("Search testing is disabled in Air-Gapped mode.", testBtn.GetAttribute("title"));
    }

    [Fact]
    public void WebSearchSettingsTab_AirGappedViaWebSearchService_RendersWarningBannerAndDisablesControls()
    {
        var searchDescriptor = Services.First(s => s.ServiceType == typeof(NightCodeForge.Agents.Tools.IWebSearchService));
        Services.Remove(searchDescriptor);
        Services.AddSingleton<NightCodeForge.Agents.Tools.IWebSearchService>(
            new NightCodeForge.Agents.Tools.MockWebSearchService(
                isConfigured: true,
                isEnabled: false,
                disabledReason: "Web search is disabled in Air-Gapped mode (external cloud search to ollama.com is prohibited)."));

        _secretStore.SeedOllamaKey("ollama_key_123");

        var cut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        Assert.Contains("🛡️ Air-Gapped Mode Active: External web search via ollama.com is currently deactivated to prevent external network traffic.", cut.Markup);
        Assert.Contains("🛡️ Search Deactivated (Air-Gapped)", cut.Markup);

        var buttons = cut.FindAll("button");
        var saveBtn = buttons.First(b => b.TextContent.Contains("Save Search Settings"));
        Assert.True(saveBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void WebSearchSettingsTab_HandlesSecretStoreExceptionGracefully_OnRenderSaveAndClear()
    {
        _secretStore.ThrowOnRead = new SecretStoreException("Ollama keyring read denied");
        var errorCut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        Assert.Contains(ApiKeySettingsUiService.KeyringErrorBadgeText, errorCut.Find("#websearch-apikey-status-badge").TextContent);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Ollama keyring read denied"));

        _secretStore.ThrowOnRead = null;
        _secretStore.SeedOllamaKey("ollama-existing");
        var cut = Render<NightCodeForge.Web.Components.Settings.WebSearchSettingsTab>();

        _secretStore.ThrowOnWrite = new SecretStoreException("Ollama keyring write failed");
        cut.Find("#websearch-apikey-input").Input("ollama-new-key");
        cut.Find("button.forge-btn-primary").Click();
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Ollama keyring write failed"));

        _secretStore.ThrowOnWrite = null;
        _secretStore.ThrowOnDelete = new SecretStoreException("Ollama keyring delete failed");
        cut.Find("#btn-clear-websearch-apikey").Click();
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Error && t.Message.Contains("Ollama keyring delete failed"));
    }

    #endregion

    [Fact]
    public void AgentProfilesTab_DisplaysVisionCapabilityBadgeForVisionModels()
    {
        _catalogService.Models =
        [
            new AvailableModelInfo("qwen3-vl:8b", "qwen3-vl:8b", ContextWindowTokens: 131072, SupportsVision: true),
            new AvailableModelInfo("qwen2.5-coder:32b", "qwen2.5-coder:32b", ContextWindowTokens: 65536, SupportsVision: false)
        ];

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains(VisionConstants.VisionBadgeLabel, cut.Markup);
        var modelSelect = cut.Find("[data-profile-id='ideation'] select");
        modelSelect.Change("qwen3-vl:8b");
        Assert.NotEmpty(cut.FindAll(".vision-capability-badge"));
    }

    #region Test Mocks

    private class MockGlobalOptimizationSettingsService : IGlobalOptimizationSettingsService
    {
        private LocalOptimizationFlags _flags = new();
        public LocalOptimizationFlags GetFlags() => _flags;
        public Task<LocalOptimizationFlags> LoadFlagsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_flags);
        public Task UpdateFlagsAsync(LocalOptimizationFlags flags, CancellationToken cancellationToken = default)
        {
            _flags = flags;
            OnFlagsChanged?.Invoke(flags);
            return Task.CompletedTask;
        }
        public event Action<LocalOptimizationFlags>? OnFlagsChanged;
    }

    private class MockModelCatalogService : ILlmModelCatalogService
    {
        public int VerifyEndpointCallCount { get; private set; }
        public int GetAvailableModelsCallCount { get; private set; }
        public Func<CancellationToken, Task<IReadOnlyList<AvailableModelInfo>>>? GetAvailableModelsHandler { get; set; }

        public List<AvailableModelInfo> Models { get; set; } = new()
        {
            new("qwen2.5-coder:32b", "qwen2.5-coder:32b", SizeBytes: 19800000000)
        };

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public EndpointVerificationResult VerificationResult { get; set; } = new(true, true, 1, [new("qwen2.5-coder:32b", "qwen2.5-coder:32b", ContextWindowTokens: 131072)]);

        public Task<AvailableModelInfo?> GetDefaultModelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Models.FirstOrDefault());

        public Task<EndpointVerificationResult> VerifyEndpointAsync(CancellationToken cancellationToken = default)
        {
            VerifyEndpointCallCount++;
            return Task.FromResult(VerificationResult);
        }

        public Task<IReadOnlyList<AvailableModelInfo>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
        {
            GetAvailableModelsCallCount++;
            if (GetAvailableModelsHandler != null)
            {
                return GetAvailableModelsHandler(cancellationToken);
            }
            return Task.FromResult<IReadOnlyList<AvailableModelInfo>>(Models);
        }
    }

    private class MockOpenAiEndpointProbeService : IOpenAiEndpointProbeService
    {
        public int CallCount { get; private set; }
        public OpenAiEndpointProbeRequest? LastRequest { get; private set; }
        public Func<OpenAiEndpointProbeRequest, CancellationToken, Task<EndpointVerificationResult>>? Handler { get; set; }
        public EndpointVerificationResult VerificationResult { get; set; } =
            new(true, true, 1, [new("gpt-4o", "GPT-4o", ContextWindowTokens: 128000, ProviderType: LlmProviderType.OpenAiCompatible)]);

        public Task<EndpointVerificationResult> ProbeEndpointAsync(
            OpenAiEndpointProbeRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastRequest = request;
            if (Handler != null)
            {
                return Handler(request, cancellationToken);
            }
            return Task.FromResult(VerificationResult);
        }
    }

    private class MockLlmConfigurationWriter : ILlmConfigurationWriter
    {
        public bool SaveProviderCalled => SaveProviderCallCount > 0;
        public int SaveProviderCallCount { get; private set; }
        public bool SaveAllowedModelsCalled { get; private set; }
        public Exception? ThrowOnSaveProvider { get; set; }
        public LlmProviderOptions LastSavedOptions { get; private set; } = new();
        public List<OpenAiAllowedModel> LastSavedAllowedModels { get; private set; } = [];

        public Task SaveProviderConfigurationAsync(Action<LlmProviderOptions> updateAction, CancellationToken cancellationToken = default)
        {
            if (ThrowOnSaveProvider is not null)
            {
                throw ThrowOnSaveProvider;
            }

            SaveProviderCallCount++;
            updateAction(LastSavedOptions);
            return Task.CompletedTask;
        }

        public Task SaveAllowedModelsAsync(IEnumerable<OpenAiAllowedModel> allowedModels, CancellationToken cancellationToken = default)
        {
            SaveAllowedModelsCalled = true;
            LastSavedAllowedModels = allowedModels.ToList();
            return Task.CompletedTask;
        }
    }

    private class MockOllamaRouterGatewayService : ILlmGatewayService
    {
        public bool ReclaimCalled { get; private set; }

        public LlmProviderType ProviderType { get; set; } = LlmProviderType.OllamaRouter;

        public RouterRecommendationsDto? Recommendations { get; set; }

        public Func<CancellationToken, Task<GatewayStatusReport>>? GetGatewayStatusHandler { get; set; }

        public Task<LlmProviderType?> DetectProviderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<LlmProviderType?>(ProviderType);

        public Task<GatewayStatusReport> GetGatewayStatusAsync(CancellationToken cancellationToken = default)
        {
            if (GetGatewayStatusHandler != null)
            {
                return GetGatewayStatusHandler(cancellationToken);
            }

            var targets = new List<FleetTargetStatus>
            {
                new("Local GPU Target", "http://localhost:11434", true, FleetLiveness.Online, 15, new FleetTargetHardware("Desktop", "Nvidia", ["GPU"], 16384, 2), new FleetTargetExecution(0, null, null)),
                new("Remote Server Target", null, true, FleetLiveness.Probing, 20, new FleetTargetHardware("Server", "Nvidia", ["GPU"], 98304, 4), new FleetTargetExecution(0, null, null)),
                new("Cloud Overflow Target", null, true, FleetLiveness.Online, 40, new FleetTargetHardware(null, FleetTargetHardware.UnknownGpuVendor, [], null, 8), new FleetTargetExecution(0, null, null))
            };
            return Task.FromResult(new GatewayStatusReport(true, LlmProviderType.OllamaRouter, "http://localhost:11434", "1.0.0", targets));
        }

        public Task<IReadOnlyList<ResidentModelInfo>> GetResidentModelsAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ResidentModelInfo> list = new List<ResidentModelInfo>
            {
                new("qwen2.5-coder:32b", "qwen2.5-coder:32b", 19800000000, 14200000000, DateTimeOffset.UtcNow.AddMinutes(15))
            };
            return Task.FromResult(list);
        }

        public Task<int> ResolveContextWindowAsync(string modelName, CancellationToken cancellationToken = default) =>
            Task.FromResult(131072);

        public Task<ModelThinkingCapability?> ResolveThinkingCapabilityAsync(string modelName, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModelThinkingCapability?>(null);

        public Task<bool> ResolveVisionCapabilityAsync(string modelName, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> ReclaimVramAsync(CancellationToken cancellationToken = default) =>
            ReclaimVramAsync(null, cancellationToken);

        public Task<bool> ReclaimVramAsync(string? targetName, CancellationToken cancellationToken = default)
        {
            ReclaimCalled = true;
            return Task.FromResult(true);
        }

        public Task<RouterSessionUsage?> GetSessionUsageAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RouterSessionUsage?>(null);

        public Task<RouterSessionUsage?> GetSessionUsageBaselineAsync(string sessionId, CancellationToken cancellationToken = default) =>
            GetSessionUsageAsync(sessionId, cancellationToken);

        public Task MarkSessionUsageFlushedAsync(string sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> ReleaseSessionAffinityAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<RouterRecommendationsDto?> GetRecommendationsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Recommendations);
    }

    private class MockWslMetadataService : IWslMetadataService
    {
        public WslProbeResult ProbeEnvironment() => new(true, "Ubuntu", ["Ubuntu"], null);
        public string GetDefaultDistributionName() => "Ubuntu";
        public string GetDefaultUserName(string? distribution = null) => "julien";
        public void ClearCache() { }
    }

    private class MockGitMirrorSyncService : IGitMirrorSyncService
    {
        public bool FetchCalled { get; private set; }
        public Task ConfigureHostRepositoryAsync(string hostRepoPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<HostGitHygieneResult> ApplyHostGitHygieneAsync(string hostRepoPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HostGitHygieneResult(false, Array.Empty<string>(), false, null));
        public Task<string> InitializeMirrorAsync(Workspace workspace, string mirrorDirectory, CancellationToken cancellationToken = default) => Task.FromResult("/mirrors/test");
        public Task PullFromHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default)
        {
            FetchCalled = true;
            return Task.CompletedTask;
        }
        public Task<GitSyncResult> PushToHostAsync(string mirrorRepoPath, int taskId, CancellationToken cancellationToken = default) => Task.FromResult(new GitSyncResult(true, false, "main", null));
        public Task<GitSyncResult> PushBaseBranchToHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default) => Task.FromResult(new GitSyncResult(true, false, "main", null));
    }

    private class MockWebSearchSettingsService : IWebSearchSettingsService
    {
        public WebSearchSettings CurrentSettings { get; set; } = new();
        public event Action<WebSearchSettings>? OnSettingsChanged;

        public WebSearchSettings GetSettings() => CurrentSettings.Clone();
        public Task<WebSearchSettings> LoadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetSettings());
        public Task UpdateSettingsAsync(WebSearchSettings settings, CancellationToken cancellationToken = default)
        {
            CurrentSettings = settings.Clone();
            OnSettingsChanged?.Invoke(CurrentSettings);
            return Task.CompletedTask;
        }
    }

    private class MockAcpHarnessCatalogService : IAcpHarnessCatalogService
    {
        public AcpCatalogProviderStatus Status { get; set; } = new(
            KnownAcpCatalogIds.Antigravity,
            AcpHarnessCatalogService.AntigravityDisplayName,
            IsInstalled: true,
            IsAuthenticated: true,
            DetectedExecutablePath: "~/.local/bin/agy",
            ExecutionTargetDescription: "WSL2 + Container",
            ServerVersion: "1.5.3",
            AccountTierName: "Google AI Ultra",
            DiagnosticMessage: null,
            AvailableModels: AcpHarnessCatalogService.DefaultAntigravityModels);

        public Task<IReadOnlyList<AcpCatalogProviderStatus>> GetCatalogStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AcpCatalogProviderStatus>>([Status]);

        public Task<AcpCatalogProviderStatus> ProbeProviderAsync(string catalogId, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(Status);
    }

    #endregion
}
