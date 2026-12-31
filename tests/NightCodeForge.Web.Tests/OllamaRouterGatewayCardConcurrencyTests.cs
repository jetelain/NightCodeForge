using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tests.Fixtures;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class OllamaRouterGatewayCardConcurrencyTests : BunitContext
{
    private readonly FakeLlmWorkerConcurrencyManager _concurrencyManager = new(initialWorkerCount: 2);

    private void RegisterServices()
    {
        var initialOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            Endpoint = "http://localhost:11434",
            MaxConcurrentInferenceTasks = 2
        };

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OllamaRouter, "http://localhost:11434", "1.0.0", []));
        gatewayMock.Setup(g => g.GetResidentModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var reconciliationMock = new Mock<IAgentProfileProviderReconciliationService>();
        reconciliationMock
            .Setup(r => r.ReconcileAsync(It.IsAny<AgentProfileReconciliationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentProfileReconciliationResult(0, 0, []));

        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(catalogMock.Object);
        Services.AddSingleton(Mock.Of<IOpenAiEndpointProbeService>());
        Services.AddSingleton<IOpenAiModelAllowlistCache>(new OpenAiModelAllowlistCache());
        Services.AddSingleton(Mock.Of<ILlmConfigurationWriter>());
        Services.AddSingleton<ILlmWorkerConcurrencyManager>(_concurrencyManager);
        Services.AddSingleton<IOptionsMonitor<LlmProviderOptions>>(new StaticOptionsMonitor<LlmProviderOptions>(initialOptions));
        Services.AddSingleton(reconciliationMock.Object);
        Services.AddSingleton<IApiKeySecretStore>(new FakeApiKeySecretStore());
        Services.AddSingleton<IApiKeySettingsUiService, ApiKeySettingsUiService>();
        Services.AddSingleton(Mock.Of<IHandoffHostRestartService>());
        Services.AddSingleton(TestServices.CreateToastService());
    }

    [Fact]
    public void GatewayCard_ShowsLiveCounts_SupportsApplyWhenIdle_AndCancelPendingBanner()
    {
        RegisterServices();
        _concurrencyManager.SetState(active: 2, configured: 2, processing: 1, enqueued: 6);

        var cut = Render<OllamaRouterGatewayCard>();

        Assert.Contains("Active Workers: 2", cut.Find("#gw-concurrency-active").TextContent);
        Assert.Contains("Configured: 2", cut.Find("#gw-concurrency-configured").TextContent);
        Assert.Contains("Processing: 1", cut.Find("#gw-concurrency-processing").TextContent);
        Assert.Contains("Enqueued: 6", cut.Find("#gw-concurrency-enqueued").TextContent);

        // Apply Now disabled while processing > 0
        var applyNowBtn = cut.Find("#btn-apply-concurrency-now");
        Assert.True(applyNowBtn.HasAttribute("disabled"));
        Assert.Contains("Apply When Idle", applyNowBtn.GetAttribute("title"));

        // Queue deferred scale 2 -> 1
        cut.Find("#input-max-concurrent-tasks").Change("1");
        cut.Find("#btn-apply-concurrency-when-idle").Click();

        var banner = cut.Find("#gw-concurrency-pending-banner");
        Assert.Contains("Scaling from 2 → 1 worker once active stage finishes", banner.TextContent);

        // Cancel pending change
        cut.Find("#btn-cancel-pending-concurrency").Click();
        Assert.Empty(cut.FindAll("#gw-concurrency-pending-banner"));
        Assert.Equal(1, _concurrencyManager.CancelCallCount);
    }

    [Fact]
    public void GatewayCard_WhenIdle_ApplyNowScalesImmediatelyWithoutRestartNotice()
    {
        RegisterServices();
        _concurrencyManager.SetState(active: 2, configured: 2, processing: 0, enqueued: 3);

        var cut = Render<OllamaRouterGatewayCard>();

        var applyNowBtn = cut.Find("#btn-apply-concurrency-now");
        Assert.False(applyNowBtn.HasAttribute("disabled"));
        Assert.Empty(cut.FindAll("#btn-apply-concurrency-when-idle"));

        cut.Find("#input-max-concurrent-tasks").Change("4");
        Assert.DoesNotContain("Restart required after saving changes", cut.Markup);
        applyNowBtn.Click();

        Assert.Contains("Active Workers: 4", cut.Find("#gw-concurrency-active").TextContent);
        Assert.Empty(cut.FindAll("#gw-restart-required-banner"));
    }

    [Fact]
    public void WorkerStateService_RefreshesConfiguredWorkerCount_OnConcurrencyManagerEvent()
    {
        var telemetry = new Mock<IOperationsTelemetryService>();
        telemetry.Setup(t => t.GetActiveTasks()).Returns([]);

        using var service = WorkerStateTestHelper.Create(telemetry.Object, maxConcurrentTasks: 1, concurrencyManager: _concurrencyManager);
        var notifications = 0;
        service.OnWorkerStateChanged += () => notifications++;

        _concurrencyManager.SetState(active: 3, configured: 3);

        Assert.Equal(3, service.ConfiguredWorkerCount);
        Assert.Equal(3, service.Current.ConfiguredWorkerCount);
        Assert.Equal(1, notifications);
    }
}
