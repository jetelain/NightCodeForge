using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Registers offline and read-only infrastructure overrides for Frozen Showcase Host Mode.
/// </summary>
public static class ShowcaseServiceCollectionExtensions
{
    /// <summary>
    /// Replaces live/mutating infrastructure services with showcase-safe offline implementations.
    /// Must be invoked after <c>AddNightCodeForgeCoreAndInfrastructure</c>,
    /// <c>AddNightCodeForgeInference</c>, <c>AddNightCodeForgeAgents</c>, and <c>AddNightCodeForgeHangfire</c>.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeShowcaseInfrastructure(
        this IServiceCollection services,
        IShowcaseOverlayProvider overlayProvider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(overlayProvider);

        services.RemoveAll<IShowcaseOverlayProvider>();
        services.AddSingleton(overlayProvider);

        services.RemoveAll<IMachineBindingsStore>();
        services.AddSingleton<IMachineBindingsStore, ShowcaseMachineBindingsStore>();

        services.RemoveAll<IMachineRoutingOverrideProvider>();
        services.AddSingleton<IMachineRoutingOverrideProvider>(sp => sp.GetRequiredService<IMachineBindingsStore>());

        services.RemoveAll<IInstanceOwnershipStore>();
        services.AddSingleton<IInstanceOwnershipStore, ShowcaseInstanceOwnershipStore>();

        services.RemoveAll<IOperationsControlService>();
        services.AddSingleton<IOperationsControlService, ShowcaseOperationsControlService>();

        services.RemoveAll<IWslMetadataService>();
        services.AddSingleton<IWslMetadataService, ShowcaseWslMetadataService>();

        services.RemoveAll<IWorkspacePathResolver>();
        services.AddSingleton<IWorkspacePathResolver, ShowcaseWorkspacePathResolver>();

        services.RemoveAll<ILlmGatewayService>();
        services.AddSingleton<ILlmGatewayService, ShowcaseLlmGatewayService>();

        services.RemoveAll<ILlmModelCatalogService>();
        services.AddSingleton<ILlmModelCatalogService, ShowcaseLlmModelCatalogService>();

        services.RemoveAll<IOpenAiEndpointProbeService>();
        services.AddSingleton<IOpenAiEndpointProbeService, ShowcaseOpenAiEndpointProbeService>();

        services.RemoveAll<ILlmConfigurationWriter>();
        services.AddSingleton<ILlmConfigurationWriter, ShowcaseLlmConfigurationWriter>();

        services.RemoveAll<ILlmWorkerConcurrencyManager>();
        services.AddSingleton<ILlmWorkerConcurrencyManager, ShowcaseLlmWorkerConcurrencyManager>();

        services.RemoveAll<ISecurityOptionsConfigurationWriter>();
        services.AddSingleton<ISecurityOptionsConfigurationWriter, ShowcaseSecurityOptionsConfigurationWriter>();

        services.RemoveAll<ILlmModelPreloadService>();
        services.AddSingleton<ILlmModelPreloadService, ShowcaseLlmModelPreloadService>();

        services.RemoveAll<IApiKeySecretStore>();
        services.AddSingleton<IApiKeySecretStore, ShowcaseApiKeySecretStore>();

        services.RemoveAll<ISandboxSecretStore>();
        services.AddSingleton<ISandboxSecretStore, ShowcaseSandboxSecretStore>();

        services.RemoveAll<IGitHubTokenStore>();
        services.AddSingleton<IGitHubTokenStore, ShowcaseGitHubTokenStore>();

        services.RemoveAll<ITaskJobQueue>();
        services.AddScoped<ITaskJobQueue, ShowcaseTaskJobQueue>();

        services.RemoveAll<ITaskMarkdownSyncService>();
        services.AddSingleton<ITaskMarkdownSyncService, ShowcaseTaskMarkdownSyncService>();

        services.RemoveAll<IGitWorkspaceManager>();
        services.AddSingleton<IGitWorkspaceManager, ShowcaseGitWorkspaceManager>();

        services.RemoveAll<IWorkspaceVerificationService>();
        services.AddScoped<IWorkspaceVerificationService, ShowcaseWorkspaceVerificationService>();

        services.RemoveAll<IGitHubPullRequestDeliveryService>();
        services.AddScoped<IGitHubPullRequestDeliveryService, ShowcaseGitHubPullRequestDeliveryService>();

        services.RemoveAll<IAttachmentIntakeService>();
        services.AddScoped<IAttachmentIntakeService, ShowcaseAttachmentIntakeService>();

        services.RemoveAll<IIdeationConversationCoordinator>();
        services.AddSingleton<IIdeationConversationCoordinator, ShowcaseIdeationConversationCoordinator>();

        services.RemoveAll<WorkspaceLockProvider>();
        services.AddSingleton<WorkspaceLockProvider>();
        services.RemoveAll<IWorkspaceLockProvider>();
        services.AddSingleton<IWorkspaceLockProvider, ShowcaseWorkspaceLockProvider>();

        services.RemoveAll<IApiKeyStore>();
        services.AddSingleton<IApiKeyStore, ShowcaseApiKeyStore>();

        services.RemoveAll<ITaskOrchestrator>();
        services.AddScoped<ITaskOrchestrator, ShowcaseTaskOrchestrator>();

        return services;
    }
}
