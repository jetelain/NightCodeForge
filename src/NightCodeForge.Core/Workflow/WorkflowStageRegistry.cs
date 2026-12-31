namespace NightCodeForge.Core.Workflow;

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Default implementation of IWorkflowStageRegistry supporting unified 'agentic' and discrete deterministic stages.
/// </summary>
public class WorkflowStageRegistry : IWorkflowStageRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ConcurrentDictionary<string, Func<IServiceProvider, StageDefinition, IWorkflowStage>> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    public WorkflowStageRegistry()
    {
        RegisterDefaults();
    }

    public void RegisterHandler(string implementationType, Func<IServiceProvider, StageDefinition, IWorkflowStage> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(implementationType);
        ArgumentNullException.ThrowIfNull(factory);
        _factories[implementationType] = factory;
    }

    public bool TryGetFactory(string implementationType, out Func<IServiceProvider, StageDefinition, IWorkflowStage>? factory)
    {
        if (string.IsNullOrWhiteSpace(implementationType))
        {
            factory = null;
            return false;
        }

        return _factories.TryGetValue(implementationType, out factory);
    }

    public IReadOnlyCollection<string> RegisteredTypes => _factories.Keys.ToList();

    private void RegisterDefaults()
    {
        // 1. Unified data-driven agentic stage type
        RegisterHandler(StageImplementationTypes.Agentic, (sp, def) =>
        {
            var config = !string.IsNullOrWhiteSpace(def.ConfigurationJson)
                ? JsonSerializer.Deserialize<AgenticStageConfig>(def.ConfigurationJson, JsonOptions) ?? new AgenticStageConfig()
                : new AgenticStageConfig();
            var renderer = sp.GetRequiredService<IPromptTemplateRenderer>();
            var timeProvider = sp.GetRequiredService<TimeProvider>();
            return new GenericAgenticStage(def.StageId, def.DisplayName, config, renderer, timeProvider)
            {
                IsConflictResolutionTarget = def.IsConflictResolutionTarget,
                RequiresNonEmptyDiff = def.RequiresNonEmptyDiff
            };
        });

        // 2. Deterministic discrete quality gate stages
        RegisterHandler(StageImplementationTypes.DeterministicBuild, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var pathResolver = sp.GetRequiredService<IWorkspacePathResolver>();
            var preload = sp.GetService<ILlmModelPreloadService>();
            var runner = sp.GetRequiredService<IBackgroundTaskRunner>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicBuildStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicBuildStage>.Instance;
            var wsRepo = sp.GetService<IWorkspaceRepository>();
            var globalOpt = sp.GetService<IGlobalOptimizationSettingsService>();
            var routingOverride = sp.GetService<IMachineRoutingOverrideProvider>() ?? NoOpMachineRoutingOverrideProvider.Instance;
            var contextIntentResolver = sp.GetService<ILlmPreloadContextIntentResolver>();
            var config = DeserializeDeterministicStageConfig(def);
            var options = new DeterministicBuildStageOptions(config?.Command, def.StageId, def.DisplayName);
            return new DeterministicBuildStage(env, pathResolver, preload, runner, logger, options, wsRepo, globalOpt, routingOverride, contextIntentResolver);
        });
        RegisterHandler(StageImplementationTypes.DeterministicTest, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var pathResolver = sp.GetRequiredService<IWorkspacePathResolver>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicTestStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicTestStage>.Instance;
            var config = DeserializeDeterministicStageConfig(def);
            return new DeterministicTestStage(env, pathResolver, logger, config?.Command, def.StageId, def.DisplayName);
        });
        RegisterHandler(StageImplementationTypes.DeterministicFormat, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var pathResolver = sp.GetRequiredService<IWorkspacePathResolver>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicFormatStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicFormatStage>.Instance;
            var config = DeserializeDeterministicStageConfig(def);
            return new DeterministicFormatStage(env, pathResolver, logger, config?.Command, def.StageId, def.DisplayName, config?.IgnoreFormatFailures);
        });
        RegisterHandler(StageImplementationTypes.DeterministicTestWithCoverage, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var pathResolver = sp.GetRequiredService<IWorkspacePathResolver>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicTestWithCoverageGate>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicTestWithCoverageGate>.Instance;
            var config = DeserializeDeterministicStageConfig(def);
            return new DeterministicTestWithCoverageGate(env, pathResolver, logger, def.StageId, def.DisplayName, config?.Command);
        });
        RegisterHandler(StageImplementationTypes.DeterministicSast, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var devSkimRunner = sp.GetRequiredService<IDevSkimSastRunner>();
            var securitySettings = sp.GetRequiredService<ISecuritySettingsService>();
            var pathResolver = sp.GetRequiredService<IWorkspacePathResolver>();
            var streamer = sp.GetRequiredService<Streaming.IAgentActivityStreamer>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicSastStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicSastStage>.Instance;
            var config = DeserializeDeterministicStageConfig(def) ?? new DeterministicStageConfig();
            return new DeterministicSastStage(env, devSkimRunner, securitySettings, pathResolver, streamer, logger, config, def.StageId, def.DisplayName);
        });
        RegisterHandler(StageImplementationTypes.DeterministicSecurityGuardrail, (sp, def) =>
        {
            var diffRiskScanner = sp.GetRequiredService<IDiffRiskScanner>();
            var securitySettings = sp.GetRequiredService<ISecuritySettingsService>();
            var streamer = sp.GetRequiredService<Streaming.IAgentActivityStreamer>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicSecurityGuardrailStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicSecurityGuardrailStage>.Instance;
            var config = DeserializeDeterministicStageConfig(def) ?? new DeterministicStageConfig();
            return new DeterministicSecurityGuardrailStage(diffRiskScanner, securitySettings, streamer, logger, config, def.StageId, def.DisplayName);
        });
        RegisterHandler(StageImplementationTypes.DeterministicPathScope, (sp, def) =>
        {
            var env = sp.GetRequiredService<IExecutionEnvironmentProvider>();
            var streamer = sp.GetRequiredService<Streaming.IAgentActivityStreamer>();
            var logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<DeterministicPathScopeStage>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicPathScopeStage>.Instance;
            var config = DeserializeDeterministicStageConfig(def) ?? new DeterministicStageConfig();
            return new DeterministicPathScopeStage(env, streamer, logger, config, def.StageId, def.DisplayName);
        });
        RegisterHandler(StageImplementationTypes.DeterministicRatchet, (sp, def) => new DeterministicWarningRatchetStage(def.StageId, def.DisplayName));
        RegisterHandler(StageImplementationTypes.DeterministicComposite, (sp, def) =>
            new CompositeDeterministicStage(def, sp, this, sp.GetRequiredService<IWorkspacePathResolver>()));
        RegisterHandler(StageImplementationTypes.DeterministicScript, (sp, def) => new DeterministicScriptStage(def, sp));
    }

    private static DeterministicStageConfig? DeserializeDeterministicStageConfig(StageDefinition def) =>
        !string.IsNullOrWhiteSpace(def.ConfigurationJson)
            ? JsonSerializer.Deserialize<DeterministicStageConfig>(def.ConfigurationJson, JsonOptions)
            : null;
}
