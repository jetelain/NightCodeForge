using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

internal sealed class ControlPlaneStep1268CTestHost : IAsyncDisposable
{
    public string TempRoot { get; }
    public WebApplication Host { get; }
    public Mock<IWorkspaceRepository> WorkspaceRepo { get; } = new();
    public Mock<ITaskRepository> TaskRepo { get; } = new();
    public Mock<IWorkspaceProvisioningService> ProvisioningService { get; } = new();
    public Mock<IWorkspaceLifecycleService> LifecycleService { get; } = new();
    public Mock<IWorkspaceVerificationService> VerificationService { get; } = new();
    public Mock<IControlPlaneQueryService> QueryService { get; } = new();
    public Mock<ILlmConfigurationWriter> LlmConfigWriter { get; } = new();
    public Mock<ILlmWorkerConcurrencyManager> ConcurrencyManager { get; } = new();
    public Mock<ISecurityOptionsConfigurationWriter> SecurityOptionsWriter { get; } = new();
    public Mock<IApiKeySecretStore> ApiKeySecretStore { get; } = new();
    public Mock<IAgentProfileSettingsService> ProfileSettingsService { get; } = new();
    public Mock<ISecuritySettingsService> SecuritySettingsService { get; } = new();
    public Mock<IWebSearchSettingsService> WebSearchSettingsService { get; } = new();
    public Mock<IGlobalOptimizationSettingsService> OptimizationSettingsService { get; } = new();
    public Mock<ISandboxCustomizationUiService> SandboxUiService { get; } = new();
    public Mock<IWorkspaceMemoryService> MemoryService { get; } = new();
    public Mock<IContainerEgressSettingsService> EgressSettingsService { get; } = new();
    public Mock<IEnvoyConfigGenerator> EnvoyConfigGenerator { get; } = new();
    public Mock<IMarkdownFetchSafetyService> MarkdownFetchSafetyService { get; } = new();
    public Mock<IGitHubDeviceAuthService> GitHubDeviceAuthService { get; } = new();
    public Mock<IGitHubClientService> GitHubClientService { get; } = new();
    public Mock<Hangfire.IRecurringJobManager> RecurringJobManager { get; } = new();

    private ControlPlaneStep1268CTestHost(string tempRoot, WebApplication host)
    {
        TempRoot = tempRoot;
        Host = host;
    }

    public static Task<ControlPlaneStep1268CTestHost> CreateAsync(
        bool isStandby = false,
        Action<WebApplicationBuilder>? configure = null)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-1268c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        return CreateInternalAsync(tempRoot, isStandby, configure);
    }

    private static async Task<ControlPlaneStep1268CTestHost> CreateInternalAsync(
        string tempRoot,
        bool isStandby,
        Action<WebApplicationBuilder>? configure)
    {
        var ownershipStore = new Mock<IInstanceOwnershipStore>();
        ownershipStore.Setup(o => o.IsStandby).Returns(isStandby);
        ownershipStore.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = tempRoot,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.Configure<SecurityOptions>(opts => opts.AirGappedMode = false);
        builder.Services.Configure<LlmProviderOptions>(opts =>
        {
            opts.ProviderType = LlmProviderType.OllamaRouter;
            opts.Endpoint = "http://localhost:11434";
            opts.MaxConcurrentInferenceTasks = 2;
            opts.OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.example.com/v1" };
        });
        builder.Services.AddNightCodeForgeWebAuth(tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        builder.Services.AddSingleton<ISecretRedactor>(SecretRedactor.CreatePatternOnly());
        builder.Services.AddSingleton<IInstanceOwnershipStore>(ownershipStore.Object);

        var ctx = new ControlPlaneStep1268CTestHost(tempRoot, null!);
        builder.Services.AddSingleton(ctx.WorkspaceRepo.Object);
        builder.Services.AddSingleton(ctx.TaskRepo.Object);
        builder.Services.AddSingleton(Mock.Of<ITaskDiskSyncCoordinator>());
        builder.Services.AddSingleton(Mock.Of<ITaskOrchestrator>());
        builder.Services.AddSingleton(Mock.Of<ITaskPullRequestService>());
        builder.Services.AddSingleton(Mock.Of<IEnvironmentRemediationService>());
        builder.Services.AddSingleton(Mock.Of<IOperationsControlService>());
        builder.Services.AddSingleton(Mock.Of<IWorkflowPipelineProvider>());
        builder.Services.AddSingleton(ctx.QueryService.Object);
        builder.Services.AddScoped<IControlPlaneMutationService, ControlPlaneMutationService>();
        builder.Services.AddSingleton(Mock.Of<NightCodeForge.Core.Interfaces.IContainerStackImageMaintenanceService>());

        builder.Services.AddSingleton(ctx.ProvisioningService.Object);
        builder.Services.AddSingleton(ctx.LifecycleService.Object);
        builder.Services.AddSingleton(ctx.VerificationService.Object);
        builder.Services.AddSingleton(ctx.LlmConfigWriter.Object);
        builder.Services.AddSingleton(ctx.ConcurrencyManager.Object);
        builder.Services.AddSingleton(ctx.SecurityOptionsWriter.Object);
        builder.Services.AddSingleton(ctx.ApiKeySecretStore.Object);
        builder.Services.AddSingleton(ctx.ProfileSettingsService.Object);
        builder.Services.AddSingleton(ctx.SecuritySettingsService.Object);
        builder.Services.AddSingleton(ctx.WebSearchSettingsService.Object);
        builder.Services.AddSingleton(ctx.OptimizationSettingsService.Object);
        builder.Services.AddSingleton(ctx.SandboxUiService.Object);
        builder.Services.AddSingleton(ctx.MemoryService.Object);
        builder.Services.AddSingleton(ctx.EgressSettingsService.Object);
        builder.Services.AddSingleton(ctx.EnvoyConfigGenerator.Object);
        builder.Services.AddSingleton(ctx.MarkdownFetchSafetyService.Object);
        builder.Services.AddSingleton(ctx.GitHubDeviceAuthService.Object);
        builder.Services.AddSingleton(ctx.GitHubClientService.Object);
        builder.Services.AddSingleton(ctx.RecurringJobManager.Object);
        builder.Services.AddScoped<GitHubSettingsUiService>();
        builder.Services.AddScoped<ControlPlaneGitHubSettingsFacade>();
        builder.Services.AddSingleton(Mock.Of<IQueueControlService>());
        builder.Services.AddSingleton(Mock.Of<ILlmRuntimeControlService>());
        builder.Services.AddSingleton(Mock.Of<IOverwatchDiagnosticsService>());
        builder.Services.AddSingleton(Mock.Of<IControlPlaneEventStreamService>());
        builder.Services.AddSingleton(Mock.Of<IWorkflowRepository>());

        builder.Services.AddScoped<IControlPlaneWorkspaceService, ControlPlaneWorkspaceService>();
        builder.Services.AddScoped<ControlPlaneSecuritySettingsFacade>();
        builder.Services.AddScoped<IControlPlaneSettingsService, ControlPlaneSettingsService>();
        builder.Services.AddScoped<IControlPlaneMemoryService, ControlPlaneMemoryService>();

        configure?.Invoke(builder);

        var app = builder.Build();
        app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        app.UseControlPlaneJsonStatusCodes();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlPlaneEndpoints();
        await app.StartAsync();

        var field = typeof(ControlPlaneStep1268CTestHost).GetField("<Host>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.SetValue(ctx, app);
        return ctx;
    }

    public HttpClient CreateAuthorizedClient(string apiKey)
    {
        var client = new HttpClient { BaseAddress = new Uri(Host.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    public string GetDefaultKey() => Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

    public async Task<string> MintKeyAsync(string name, params string[] scopes)
    {
        var store = Host.Services.GetRequiredService<IApiKeyStore>();
        var res = await store.CreateUserKeyAsync(name, new ApiKeyCreateOptions
        {
            Scopes = scopes,
            ValidFor = TimeSpan.FromHours(1)
        });
        Assert.True(res.Success);
        return res.Created!.Key;
    }

    public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    public static async Task AssertErrorEnvelopeAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedCode)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
        {
            await Host.StopAsync();
            await Host.DisposeAsync();
        }

        if (Directory.Exists(TempRoot))
        {
            try { Directory.Delete(TempRoot, recursive: true); } catch (IOException) { }
        }
    }
}
