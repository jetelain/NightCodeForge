using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Agents.Dispatcher;
using NightCodeForge.Agents.Optimizations;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using OllamaSharp;
using OllamaSharp.Models;
using Pmad.AI.Tools;
using Pmad.AI.Vision;

namespace NightCodeForge.Agents.Inference;

/// <summary>Everything needed to assemble the <see cref="HarnessAgent"/> of one agent session.</summary>
/// <param name="CreateTracingClient">Creates the tracer sitting above the lenient tool-dispatch client.</param>
/// <param name="DecorateTracingClient">Optional middleware inserted above the tracer (e.g. history persistence).</param>
/// <param name="GrammarFlags">When <see cref="LocalOptimizationFlags.GuidedGrammarDecoding"/> is set, grammar constraints are applied to the chat options.</param>
/// <param name="DefaultTemperature">Temperature applied when neither the profile nor the resolver set one (reasoning models excluded).</param>
/// <param name="Dispatcher">Optional session <see cref="LenientToolDispatcher"/>; when null, a default NightCodeForge-configured dispatcher is created.</param>
/// <param name="MultimodalAttachmentQueue">Optional session visual queue; when set, injects staged images after contiguous tool runs.</param>
public sealed record HarnessAgentRequest(
    AgentProfile Profile,
    string SessionId,
    string AgentId,
    string AgentName,
    string Instructions,
    IList<AITool> Tools,
    int MaxTurns,
    Func<IChatClient, ThinkingAndActivityTracingChatClient> CreateTracingClient,
    Func<ThinkingAndActivityTracingChatClient, IChatClient>? DecorateTracingClient = null,
    LocalOptimizationFlags? GrammarFlags = null,
    float? DefaultTemperature = null,
    LenientToolDispatcher? Dispatcher = null,
    IMultimodalAttachmentQueue? MultimodalAttachmentQueue = null);

/// <summary>The assembled agent of a session with its middlewares and options.</summary>
public sealed record HarnessAgentSetup(
    IChatClient BaseClient,
    ThinkingAndActivityTracingChatClient TracingClient,
    IChatClient ActiveClient,
    HarnessAgentOptions Options,
    HarnessAgent Agent,
    string? EffectiveModelId);

/// <summary>Factorizes model resolution, chat options, context window discovery, compaction and middleware assembly.</summary>
public interface IHarnessAgentFactory
{
    /// <summary>Resolves the effective optimization flags: explicit, then profile, then global settings.</summary>
    LocalOptimizationFlags ResolveOptimizationFlags(AgentProfile profile, LocalOptimizationFlags? explicitFlags);

    /// <summary>
    /// Resolves whether the target profile's effective model supports multimodal vision inputs,
    /// honoring static overrides before probing the gateway/cache.
    /// </summary>
    Task<bool> ResolveVisionCapabilityAsync(AgentProfile profile, CancellationToken cancellationToken = default);

    Task<HarnessAgentSetup> CreateAsync(HarnessAgentRequest request, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class HarnessAgentFactory : IHarnessAgentFactory
{
    private readonly ILlmChatClientFactory _chatClientFactory;
    private readonly ILlmGatewayService _gatewayService;
    private readonly ILlmCapabilityResolver _capabilityResolver;
    private readonly IGlobalOptimizationSettingsService _globalOptimizationSettings;
    private readonly IOptionsMonitor<LlmProviderOptions> _llmOptions;
    private readonly ILogger<HarnessAgentFactory> _logger;

    public HarnessAgentFactory(
        ILlmChatClientFactory chatClientFactory,
        ILlmGatewayService gatewayService,
        ILlmCapabilityResolver capabilityResolver,
        IGlobalOptimizationSettingsService globalOptimizationSettings,
        IOptionsMonitor<LlmProviderOptions> llmOptions,
        ILogger<HarnessAgentFactory> logger)
    {
        _chatClientFactory = chatClientFactory ?? throw new ArgumentNullException(nameof(chatClientFactory));
        _gatewayService = gatewayService ?? throw new ArgumentNullException(nameof(gatewayService));
        _capabilityResolver = capabilityResolver ?? throw new ArgumentNullException(nameof(capabilityResolver));
        _globalOptimizationSettings = globalOptimizationSettings ?? throw new ArgumentNullException(nameof(globalOptimizationSettings));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public LocalOptimizationFlags ResolveOptimizationFlags(AgentProfile profile, LocalOptimizationFlags? explicitFlags)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return explicitFlags ?? profile.OptimizationFlags ?? _globalOptimizationSettings.GetFlags() ?? new LocalOptimizationFlags();
    }

    public async Task<bool> ResolveVisionCapabilityAsync(AgentProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var llmOptions = _llmOptions.CurrentValue;
        var effectiveModel = !string.IsNullOrWhiteSpace(profile.ModelName)
            ? profile.ModelName.Trim()
            : llmOptions.ModelId?.Trim();

        bool catalogWarmed = false;
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            await _chatClientFactory.EnsureModelCatalogWarmedAsync(cancellationToken).ConfigureAwait(false);
            catalogWarmed = true;

            effectiveModel = _chatClientFactory.TryResolveEffectiveModelId(profile.ModelName)?.Trim();
        }

        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return false;
        }

        // Static overrides take strict precedence over gateway probing.
        var staticProfile = ModelCapabilityResolver.FindProfile(llmOptions, effectiveModel);
        if (staticProfile?.SupportsVision is { } profileOverride)
        {
            return profileOverride;
        }

        if (llmOptions.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            var allowedOverride = llmOptions.OpenAiCompatible?.AllowedModels?
                .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), effectiveModel, StringComparison.OrdinalIgnoreCase))?
                .SupportsVision;
            if (allowedOverride.HasValue)
            {
                return allowedOverride.Value;
            }
        }

        if (!catalogWarmed)
        {
            await _chatClientFactory.EnsureModelCatalogWarmedAsync(cancellationToken).ConfigureAwait(false);
        }

        bool discoveredVision = false;
        try
        {
            discoveredVision = await _gatewayService.ResolveVisionCapabilityAsync(effectiveModel, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to resolve vision capability for '{Model}'", effectiveModel);
        }

        return discoveredVision || _capabilityResolver.SupportsVision(effectiveModel);
    }

    public async Task<HarnessAgentSetup> CreateAsync(HarnessAgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = request.Profile;

        var llmOptions = _llmOptions.CurrentValue;
        await _chatClientFactory.EnsureModelCatalogWarmedAsync(cancellationToken).ConfigureAwait(false);
        var baseClient = _chatClientFactory.CreateClient(profile, request.SessionId);
        var effectiveModel = !string.IsNullOrWhiteSpace(profile.ModelName)
            ? profile.ModelName
            : (baseClient.GetService<ChatClientMetadata>()?.DefaultModelId ?? llmOptions.ModelId);

        // LenientToolDispatchChatClient sits immediately above baseClient so that the tracing client
        // and persisted chat history observe the healed, canonical FunctionCallContent items.
        var effectiveDispatcher = request.Dispatcher ?? CreateDefaultDispatcher(request.Tools, request.SessionId);
        var dispatchClient = new LenientToolDispatchChatClient(baseClient, effectiveDispatcher, _logger);
        var tracingClient = request.CreateTracingClient(dispatchClient);
        var activeClient = request.DecorateTracingClient?.Invoke(tracingClient) ?? tracingClient;
        if (request.MultimodalAttachmentQueue != null)
        {
            activeClient = new MultimodalToolInjectionChatClient(
                activeClient,
                request.MultimodalAttachmentQueue,
                VisionConstants.CreateMultimodalToolInjectionOptions());
        }

        if (!string.IsNullOrWhiteSpace(effectiveModel))
        {
            try
            {
                await _gatewayService.ResolveThinkingCapabilityAsync(effectiveModel, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to resolve thinking capability for '{Model}' during cold-start probe", effectiveModel);
            }

            try
            {
                await _gatewayService.ResolveVisionCapabilityAsync(effectiveModel, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to resolve vision capability for '{Model}' during cold-start probe", effectiveModel);
            }
        }

        var (explicitContext, resolutionSource) = await ResolveContextWindowAsync(profile, effectiveModel, cancellationToken);
        var (resolvedContextWindow, resolvedContextSource) = ModelCapabilityResolver.ResolveContextWindowBudget(
            llmOptions,
            effectiveModel,
            explicitContext ?? profile.ContextWindowTokens,
            resolutionSource);

        int? effectiveNumCtx = llmOptions.ProviderType == LlmProviderType.Ollama && resolvedContextWindow > 0
            ? resolvedContextWindow
            : (llmOptions.ProviderType == LlmProviderType.OllamaRouter && profile.ContextWindowTokens is > 0
                ? profile.ContextWindowTokens.Value
                : null);

        var chatOptions = _capabilityResolver.CreateChatOptions(profile, effectiveModel);
        chatOptions.Tools = request.Tools;

        if (effectiveNumCtx is > 0)
        {
            chatOptions.AddOllamaOption(OllamaOption.NumCtx, effectiveNumCtx.Value);
        }

        if (request.GrammarFlags is { GuidedGrammarDecoding: true } grammarFlags)
        {
            GuidedGrammarHelper.ApplyGrammarConstraints(chatOptions, grammarFlags);
        }

        if (_capabilityResolver.ShouldSuppressTemperature(effectiveModel, profile.ThinkingEffort))
        {
            chatOptions.Temperature = null;
        }
        else if (request.DefaultTemperature.HasValue
            && chatOptions.Temperature == null
            && profile.Temperature == null)
        {
            chatOptions.Temperature = request.DefaultTemperature.Value;
        }

        var compactionStrategy = ModelCapabilityResolver.BuildCompactionStrategy(
            llmOptions,
            effectiveModel,
            _logger,
            explicitContextWindowTokens: resolvedContextWindow,
            summarizerClient: baseClient,
            explicitResolutionSource: resolvedContextSource,
            supportsReasoning: _capabilityResolver.SupportsReasoning(effectiveModel),
            supportsThinking: _capabilityResolver.SupportsThinking(effectiveModel),
            numCtx: effectiveNumCtx);

        if (compactionStrategy is PiStyleCrucibleCompactionStrategy piStrategy)
        {
            if (request.MultimodalAttachmentQueue != null)
            {
                piStrategy.AttachMultimodalAttachmentQueue(request.MultimodalAttachmentQueue);
            }

            tracingClient.SetMeasuredUsageCallback(usage =>
                piStrategy.RecordMeasuredCallTokens(
                    usage.InputTokens,
                    usage.OutputTokens,
                    usage.SentMessageCount,
                    usage.ResponseMessageCount));
        }

        var options = new HarnessAgentOptions
        {
            Id = request.AgentId,
            Name = request.AgentName,
            HarnessInstructions = request.Instructions,
            ChatOptions = chatOptions,
            MaximumIterationsPerRequest = request.MaxTurns,
            CompactionStrategy = compactionStrategy,
            DisableTodoProvider = true,
            DisableAgentModeProvider = true,
            DisableFileMemory = true,
            DisableAgentSkillsProvider = true,
            DisableWebSearch = true,
            DisableToolAutoApproval = false
        };

        var agent = new HarnessAgent(activeClient, options);
        return new HarnessAgentSetup(baseClient, tracingClient, activeClient, options, agent, effectiveModel);
    }

    private async Task<(int? ContextWindowTokens, string? ResolutionSource)> ResolveContextWindowAsync(
        AgentProfile profile,
        string? effectiveModel,
        CancellationToken cancellationToken)
    {
        if (profile.ContextWindowTokens.HasValue && profile.ContextWindowTokens.Value > 0)
        {
            return (profile.ContextWindowTokens.Value, "AgentProfile");
        }

        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return (profile.ContextWindowTokens, null);
        }

        try
        {
            var discovered = await _gatewayService.ResolveContextWindowAsync(effectiveModel, cancellationToken);
            if (discovered > 0)
            {
                return (discovered, "GatewayDiscovery");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to resolve context window for '{Model}', falling back to configured options", effectiveModel);
        }

        return (null, null);
    }

    private LenientToolDispatcher CreateDefaultDispatcher(IList<AITool> tools, string sessionId)
    {
        var dispatcher = NightCodeForgeToolDispatcher.Create(logger: _logger, sessionId: sessionId);
        dispatcher.RegisterTools(tools.OfType<AIFunction>());
        return dispatcher;
    }
}

