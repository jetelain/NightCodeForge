using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Context;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Diagnostics;
using NightCodeForge.Agents.Ideation;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Mcp;
using NightCodeForge.Agents.Memory;
using NightCodeForge.Agents.Optimizations;
using NightCodeForge.Agents.Skills;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Infrastructure.Resilience;

namespace NightCodeForge.Agents;

/// <summary>
/// Service collection extension methods registering all NightCodeForge agent harnesses, canonical tools, and optimizations.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddNightCodeForgeAgents(this IServiceCollection services, LlmProviderType providerType)
    {
        // 1. Streaming & Realtime Telemetry
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISecretRedactor>(_ => SecretRedactor.CreatePatternOnly());
        services.TryAddSingleton<IAgentActivityStreamer, InMemoryAgentActivityStreamer>();
        services.BindConfigurationSectionAsDefault<RetryPolicyOptions>(RetryPolicyOptions.SectionName);
        services.BindConfigurationSectionAsDefault<LlmRetryPolicyOptions>(LlmRetryPolicyOptions.SectionName);
        services.BindConfigurationSectionAsDefault<SecurityOptions>(SecurityOptions.SectionName);

        // 2. Canonical Tools & Context Services
        services.TryAddSingleton<IEditorConfigService, EditorConfigService>();
        services.TryAddSingleton<IEditorConfigFileApplier, EditorConfigFileApplier>();
        services.AddHttpClient<OllamaWebSearchService>()
            .AddTransientHttpErrorRetry();
        services.TryAddScoped<IWebSearchService>(sp => sp.GetRequiredService<OllamaWebSearchService>());
        services.TryAddSingleton<IWorkspaceSymbolService, RoslynSymbolIndexProvider>();
        services.TryAddSingleton<ISkillsService, SkillsService>();
        services.TryAddSingleton<SkillsService>();
        services.TryAddSingleton<IBundledSkillsProvider, BundledSkillsProvider>();
        services.TryAddSingleton<IWorkspaceSkillsServiceFactory, WorkspaceSkillsServiceFactory>();
        services.TryAddSingleton<AgentsMdService>();
        services.TryAddSingleton<IAgentMemoryMonitorService, AgentMemoryMonitorService>();
        services.TryAddSingleton<IAgentMemoryWriteNotifier, AgentMemoryWriteNotifier>();
        services.TryAddSingleton<IAgentMemoryTurnTracker, AgentMemoryTurnTracker>();
        services.TryAddSingleton<IMcpClientManager, McpClientManager>();
        services.TryAddSingleton<NightCodeForge.Core.Workflow.Filtering.ICliOutputFilterRegistry, NightCodeForge.Core.Workflow.Filtering.CliOutputFilterRegistry>();

        // Backlog awareness: prompt digest and task specification (dependency cycle) validation
        services.TryAddSingleton(new WorkspaceBacklogDigestOptions());
        services.TryAddScoped<IWorkspaceBacklogSummaryService, WorkspaceBacklogSummaryService>();
        services.TryAddScoped<ITaskMarkdownValidator, TaskMarkdownValidator>();
        services.TryAddScoped<IBacklogMergeModeValidator, BacklogMergeModeValidator>();
        services.TryAddScoped<IBacklogMutationToolService, BacklogMutationToolService>();
        services.TryAddScoped<IBacklogPlanningContext, BacklogPlanningContext>();

        // 3. Transcripts & Diagnostics
        services.TryAddSingleton<ITranscriptAnalysisService, TranscriptAnalysisService>();
        services.TryAddSingleton<SessionTranscriptService>();
        services.TryAddSingleton<ISessionTranscriptService>(sp => sp.GetRequiredService<SessionTranscriptService>());
        services.TryAddScoped<TranscriptDiagnosticService>();
        services.TryAddScoped<IEnvironmentDiagnosticShellService, EnvironmentDiagnosticShellService>();

        // 4. Ideation & Triage Services
        services.TryAddSingleton<IIdeationConversationCoordinator, IdeationConversationCoordinator>();
        services.Replace(ServiceDescriptor.Singleton<IIdeationActivityProbe, IdeationCoordinatorActivityProbe>());
        services.TryAddScoped<NightCodeForge.Core.Workflow.ITriageService, NightCodeForge.Agents.Triage.TriageService>();

        // 5. Agent Harnesses
        services.AddOptions<Acp.AcpHarnessOptions>();
        services.TryAddScoped<ExternalProcess.HarnessActivityRecorder>();
        services.TryAddScoped<ExternalProcess.IHarnessActivityRecorder>(sp => sp.GetRequiredService<ExternalProcess.HarnessActivityRecorder>());
        services.TryAddSingleton<IAcpHarnessCatalogService, Acp.AcpHarnessCatalogService>();
        services.TryAddScoped<Acp.IAcpProcessLauncher, Acp.AcpProcessLauncher>();
        services.TryAddScoped<Acp.IAcpHostRpcHandler, Acp.AcpHostRpcHandler>();
        services.TryAddScoped<ICanonicalToolsetFactory, CanonicalToolsetFactory>();
        services.TryAddScoped<IAgentWorkspaceContextService, AgentWorkspaceContextService>();
        services.TryAddScoped<IHarnessAgentFactory, HarnessAgentFactory>();
        services.TryAddScoped<ICrucibleConversationCoordinator, CrucibleConversationCoordinator>();
        services.TryAddScoped<CrucibleAgentHarness>();
        services.TryAddScoped<AcpAgentHarness>();

        // 6. Harness Registry
        services.TryAddScoped<IHarnessRegistry>(sp =>
        {
            var registry = new HarnessRegistry();
            registry.RegisterHarness(sp.GetRequiredService<CrucibleAgentHarness>());
            registry.RegisterHarness(sp.GetRequiredService<AcpAgentHarness>());
            return registry;
        });

        // 7. Local LLM Chat Client & Factory (Ollama / OllamaRouter via OllamaSharp with tuned timeout)
        services.AddMemoryCache();
        services.TryAddSingleton<IMachineRoutingOverrideProvider>(NoOpMachineRoutingOverrideProvider.Instance);
        services.TryAddSingleton<ILlmContextWindowCache, NightCodeForge.Infrastructure.Inference.LlmContextWindowCache>();
        services.TryAddSingleton<IOpenAiModelAllowlistCache, NightCodeForge.Infrastructure.Inference.OpenAiModelAllowlistCache>();
        services.TryAddSingleton<IOpenAiCallCostCalculator, OpenAiCallCostCalculator>();
        services.TryAddSingleton<IOpenAiSessionUsageStore, OpenAiSessionUsageStore>();
        switch (providerType)
        {
            case LlmProviderType.Ollama:
                services.TryAddSingleton<IDefaultModelSelector, OllamaDefaultModelSelector>();
                services.TryAddSingleton<ILlmCapabilityResolver, Inference.OllamaCapabilityResolver>();
                services.TryAddSingleton<Inference.IOllamaModelCatalogWarmupCoordinator, Inference.OllamaModelCatalogWarmupCoordinator>();
                services.TryAddSingleton<Inference.OllamaChatClientDependencies>();
                services.TryAddSingleton<Inference.ILlmChatClientFactory, Inference.StandaloneOllamaChatClientFactory>();
                break;
            case LlmProviderType.OllamaRouter:
                services.TryAddSingleton<IDefaultModelSelector, OllamaDefaultModelSelector>();
                services.TryAddSingleton<ILlmCapabilityResolver, Inference.OllamaCapabilityResolver>();
                services.TryAddSingleton<Inference.IOllamaModelCatalogWarmupCoordinator, Inference.OllamaModelCatalogWarmupCoordinator>();
                services.TryAddSingleton<Inference.OllamaChatClientDependencies>();
                services.TryAddSingleton<Inference.ILlmChatClientFactory, Inference.OllamaRouterChatClientFactory>();
                break;
            case LlmProviderType.OpenAiCompatible:
                services.TryAddSingleton<IDefaultModelSelector, OpenAiDefaultModelSelector>();
                services.TryAddSingleton<ILlmCapabilityResolver, Inference.OpenAiCapabilityResolver>();
                services.TryAddSingleton<Inference.IOpenAiAllowlistWarmupCoordinator, Inference.OpenAiAllowlistWarmupCoordinator>();
                services.TryAddSingleton<Inference.OpenAiChatClientDependencies>();
                services.TryAddSingleton<Inference.ILlmChatClientFactory, Inference.OpenAiCompatibleChatClientFactory>();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(providerType), providerType, "Unsupported LLM provider type.");
        }
        services.TryAddSingleton<IChatClient>(sp =>
            new Inference.DeferredLlmChatClient(sp.GetRequiredService<Inference.ILlmChatClientFactory>()));

        return services;
    }
}
