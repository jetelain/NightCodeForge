using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Model capability utilities for in-loop Crucible context compaction sizing and model profile matching.
/// Provider-specific reasoning formatting and chat options are resolved polymorphically via <see cref="ILlmCapabilityResolver"/>.
/// </summary>
public static class ModelCapabilityResolver
{
    /// <summary>
    /// Builds the Pi-style in-loop context compaction strategy sized for the agent profile's model and context window.
    /// In multi-node fleet environments, the context window should reflect the largest capability of the fleet
    /// to prevent premature compaction while capable larger nodes or cloud overflow can service the context.
    /// </summary>
    public static CompactionStrategy BuildCompactionStrategy(
        AgentProfile profile,
        ILogger logger,
        LlmProviderOptions? options = null,
        int? explicitContextWindowTokens = null,
        int? explicitReserveTokens = null,
        int? explicitKeepRecentTokens = null,
        IChatClient? summarizerClient = null,
        string? explicitResolutionSource = null,
        bool? supportsReasoning = null,
        bool? supportsThinking = null,
        int? numCtx = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(logger);
        int? windowTokens = explicitContextWindowTokens ?? profile.ContextWindowTokens;
        var resolutionSource = !string.IsNullOrWhiteSpace(explicitResolutionSource)
            ? explicitResolutionSource
            : (profile.ContextWindowTokens.HasValue && profile.ContextWindowTokens.Value > 0
                ? "AgentProfile"
                : (explicitContextWindowTokens.HasValue && explicitContextWindowTokens.Value > 0 ? "GatewayDiscovery" : null));
        var modelId = !string.IsNullOrWhiteSpace(profile.ModelName) ? profile.ModelName : options?.DefaultModelId;
        int? effectiveNumCtx = numCtx ?? (options?.ProviderType == LlmProviderType.OllamaRouter && profile.ContextWindowTokens is > 0
            ? profile.ContextWindowTokens.Value
            : null);
        return BuildCompactionStrategy(
            options,
            modelId,
            logger,
            explicitContextWindowTokens: windowTokens,
            explicitReserveTokens: explicitReserveTokens,
            explicitKeepRecentTokens: explicitKeepRecentTokens,
            summarizerClient: summarizerClient,
            explicitResolutionSource: resolutionSource,
            supportsReasoning: supportsReasoning,
            supportsThinking: supportsThinking,
            numCtx: effectiveNumCtx);
    }

    /// <summary>
    /// Resolves the effective context window budget and its resolution source using the standard precedence chain:
    /// explicit override / gateway discovery → static model profile → <see cref="LlmProviderOptions.ContextWindowTokens"/> → 32k default.
    /// </summary>
    public static (int ContextWindowTokens, string ResolutionSource) ResolveContextWindowBudget(
        LlmProviderOptions? options,
        string? modelId,
        int? explicitContextWindowTokens = null,
        string? explicitResolutionSource = null)
    {
        var profile = FindProfile(options, modelId);

        if (explicitContextWindowTokens.HasValue && explicitContextWindowTokens.Value > 0)
        {
            var source = !string.IsNullOrWhiteSpace(explicitResolutionSource) ? explicitResolutionSource : "AgentProfile";
            return (explicitContextWindowTokens.Value, source);
        }

        if (profile?.ContextWindowTokens is { } profileTokens && profileTokens > 0)
        {
            return (profileTokens, "ModelCapabilityProfile");
        }

        if (options?.ContextWindowTokens is { } optionsTokens && optionsTokens > 0)
        {
            return (optionsTokens, "LlmProviderOptions (appsettings.json)");
        }

        return (LlmProviderOptions.DefaultContextWindowTokens, "Default (32k fallback)");
    }

    /// <summary>
    /// Finds the profile whose key is the longest case-insensitive substring of <paramref name="modelId"/>.
    /// </summary>
    public static ModelCapabilityProfile? FindProfile(LlmProviderOptions? options, string? modelId) =>
        options?.FindModelProfile(modelId);

    /// <summary>
    /// Builds the Pi-style in-loop context compaction strategy sized for the model's context window.
    /// </summary>
    public static CompactionStrategy BuildCompactionStrategy(
        LlmProviderOptions? options,
        string? modelId,
        ILogger logger,
        int? explicitContextWindowTokens = null,
        int? explicitReserveTokens = null,
        int? explicitKeepRecentTokens = null,
        IChatClient? summarizerClient = null,
        string? explicitResolutionSource = null,
        bool? supportsReasoning = null,
        bool? supportsThinking = null,
        int? numCtx = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var (contextWindow, resolutionSource) = ResolveContextWindowBudget(
            options,
            modelId,
            explicitContextWindowTokens,
            explicitResolutionSource);

        bool isSmallWindow = contextWindow <= CrucibleCompactionOptions.SmallContextWindowTokens;

        int defaultReserve = isSmallWindow
            ? Math.Max(CrucibleCompactionOptions.MinSmallWindowBudgetTokens, contextWindow / 4)
            : CrucibleCompactionOptions.DefaultReserveTokens;

        // The reserve must always leave room for context: never let it reach the window itself.
        int reserveTokens = explicitReserveTokens ?? defaultReserve;
        if (reserveTokens >= contextWindow)
        {
            reserveTokens = Math.Max(1, contextWindow / 4);
        }

        int usableTokens = Math.Max(1, contextWindow - reserveTokens);

        int defaultKeepRecent = isSmallWindow
            ? Math.Max(CrucibleCompactionOptions.MinSmallWindowBudgetTokens, usableTokens / 2)
            : contextWindow < CrucibleCompactionOptions.StandardLargeContextWindowTokens
                ? Math.Min(CrucibleCompactionOptions.DefaultKeepRecentTokens, Math.Max(CrucibleCompactionOptions.MinSmallWindowBudgetTokens, usableTokens / 3))
                : CrucibleCompactionOptions.DefaultKeepRecentTokens;

        int keepRecentTokens = explicitKeepRecentTokens ?? defaultKeepRecent;
        if (keepRecentTokens >= usableTokens)
        {
            keepRecentTokens = Math.Max(1, usableTokens / 2);
        }

        var providerType = options?.ProviderType ?? LlmProviderType.OllamaRouter;
        int? effectiveNumCtx = numCtx ?? (providerType == LlmProviderType.Ollama ? contextWindow : null);

        var compactionOptions = new CrucibleCompactionOptions
        {
            ContextWindowTokens = contextWindow,
            ReserveTokens = reserveTokens,
            KeepRecentTokens = keepRecentTokens,
            SummarizerModelId = modelId,
            ResolutionSource = resolutionSource,
            ProviderType = providerType,
            SupportsReasoning = supportsReasoning ?? false,
            SupportsThinking = supportsThinking ?? false,
            NumCtx = effectiveNumCtx
        };

        return new PiStyleCrucibleCompactionStrategy(compactionOptions, summarizerClient, logger);
    }

    /// <summary>
    /// Legacy fallback method forwarding to <see cref="OllamaCapabilityResolver"/>.
    /// New code should inject <see cref="ILlmCapabilityResolver"/> polymorphically.
    /// </summary>
    public static string ResolveReasoningEffort(
        LlmProviderOptions? options,
        string? modelId,
        string? requestedEffort = null)
    {
        var resolver = new OllamaCapabilityResolver(new StaticOptionsMonitor<LlmProviderOptions>(options ?? new LlmProviderOptions()), EmptyLlmContextWindowCache.Instance);
        return resolver.ResolveReasoningEffort(modelId, requestedEffort);
    }

    /// <summary>
    /// Legacy fallback method forwarding to <see cref="OllamaCapabilityResolver"/>.
    /// New code should inject <see cref="ILlmCapabilityResolver"/> polymorphically.
    /// </summary>
    public static AdditionalPropertiesDictionary BuildReasoningProperties(
        LlmProviderOptions? options,
        string? modelId,
        string? requestedEffort = null)
    {
        var resolver = new OllamaCapabilityResolver(new StaticOptionsMonitor<LlmProviderOptions>(options ?? new LlmProviderOptions()), EmptyLlmContextWindowCache.Instance);
        return resolver.BuildReasoningProperties(modelId, requestedEffort);
    }
}
