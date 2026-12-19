using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Capability resolver specialized for OpenAI-compatible inference endpoints (vLLM, OpenRouter, OpenAI):
/// Populates <see cref="ChatOptions.Reasoning"/> strictly for reasoning-capable models (normalizing
/// <c>xhigh</c> to <see cref="ReasoningEffort.High"/>) and suppresses unsupported <c>temperature</c> parameters.
/// </summary>
public sealed class OpenAiCapabilityResolver : ILlmCapabilityResolver
{
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly ILlmContextWindowCache _capabilityCache;

    public OpenAiCapabilityResolver(
        IOptionsMonitor<LlmProviderOptions> options,
        IOpenAiModelAllowlistCache allowlistCache,
        ILlmContextWindowCache capabilityCache)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _capabilityCache = capabilityCache ?? throw new ArgumentNullException(nameof(capabilityCache));
    }

    public string ResolveReasoningEffort(string? modelId, string? requestedEffort = null)
    {
        var options = _options.CurrentValue;
        var profile = ModelCapabilityResolver.FindProfile(options, modelId);
        var requested = !string.IsNullOrWhiteSpace(requestedEffort)
            ? requestedEffort
            : (!string.IsNullOrWhiteSpace(options.ReasoningEffort) ? options.ReasoningEffort : profile?.DefaultEffort);

        var val = string.IsNullOrWhiteSpace(requested) ? "high" : requested.Trim().ToLowerInvariant();

        // OpenAI reasoning_effort standard: normalize xhigh to high, minimal to low
        if (val == "xhigh")
        {
            return "high";
        }
        if (val == "minimal")
        {
            return "low";
        }

        if (profile?.EffortMap.TryGetValue(val, out var mapped) == true && !string.IsNullOrWhiteSpace(mapped))
        {
            var mappedVal = mapped.Trim().ToLowerInvariant();
            if (mappedVal == "xhigh") return "high";
            if (mappedVal == "minimal") return "low";
            return mappedVal is "low" or "medium" or "high" ? mappedVal : "high";
        }

        return val is "low" or "medium" or "high" ? val : "high";
    }

    public AdditionalPropertiesDictionary BuildReasoningProperties(string? modelId, string? requestedEffort = null) =>
        new();

    public bool SupportsReasoning(string? modelId)
    {
        var effectiveModel = ResolveEffectiveModel(null, modelId);
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return false;
        }

        var currentOptions = _options.CurrentValue;
        var profile = ModelCapabilityResolver.FindProfile(currentOptions, effectiveModel);
        if (profile?.SupportsReasoning is { } profileOverride)
        {
            return profileOverride;
        }

        var allowedModel = currentOptions.OpenAiCompatible?.AllowedModels?
            .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), effectiveModel, StringComparison.OrdinalIgnoreCase));
        if (allowedModel?.SupportsReasoning is { } allowedOverride)
        {
            return allowedOverride;
        }

        if (_allowlistCache.TryGetModel(effectiveModel, out var discovered) && discovered?.SupportsReasoning == true)
        {
            return true;
        }

        return ReasoningModelClassifier.IsReasoningModelName(effectiveModel);
    }

    public bool ShouldSuppressTemperature(string? modelId) =>
        ShouldSuppressTemperature(modelId, ThinkingEffort.None);

    public bool ShouldSuppressTemperature(string? modelId, ThinkingEffort thinkingEffort)
    {
        var effectiveModel = ResolveEffectiveModel(null, modelId);
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return false;
        }

        var profile = ModelCapabilityResolver.FindProfile(_options.CurrentValue, effectiveModel);
        if (profile?.SupportsTemperature is { } supportsTemperature)
        {
            return !supportsTemperature;
        }

        if (ReasoningModelClassifier.IsTemperatureRestrictedModelName(effectiveModel))
        {
            return true;
        }

        return thinkingEffort != ThinkingEffort.None
            && ReasoningModelClassifier.IsAnthropicClaudeModelName(effectiveModel)
            && SupportsReasoning(effectiveModel);
    }

    public ChatOptions CreateChatOptions(AgentProfile? profile, string? modelId = null)
    {
        var effectiveModel = ResolveEffectiveModel(profile, modelId);
        var effectiveEffort = profile?.ThinkingEffort ?? ThinkingEffort.Medium;

        var chatOptions = new ChatOptions
        {
            ModelId = effectiveModel,
            Temperature = ShouldSuppressTemperature(effectiveModel, effectiveEffort) ? null : (float?)profile?.Temperature
        };

        // Gate ChatOptions.Reasoning strictly on profile opt-in and model reasoning capability
        if (profile?.ThinkingEffort == ThinkingEffort.None || !SupportsReasoning(effectiveModel))
        {
            return chatOptions;
        }

        var requestedEffort = profile != null
            ? MapThinkingEffort(profile.ThinkingEffort)
            : null;

        var resolvedEffort = ResolveReasoningEffort(effectiveModel, requestedEffort);
        chatOptions.Reasoning = new ReasoningOptions
        {
            Effort = MapToReasoningEffort(resolvedEffort)
        };
        return chatOptions;
    }

    public bool SupportsVision(string? modelId)
    {
        var currentOptions = _options.CurrentValue;
        var effectiveModel = !string.IsNullOrWhiteSpace(modelId)
            ? modelId.Trim()
            : currentOptions.DefaultModelId?.Trim();

        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return false;
        }

        var profile = ModelCapabilityResolver.FindProfile(currentOptions, effectiveModel);
        if (profile?.SupportsVision is { } profileOverride)
        {
            return profileOverride;
        }

        var allowedModel = currentOptions.OpenAiCompatible?.AllowedModels?
            .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), effectiveModel, StringComparison.OrdinalIgnoreCase));
        if (allowedModel?.SupportsVision is { } allowedOverride)
        {
            return allowedOverride;
        }

        if (_capabilityCache.TryGetVisionCapability(effectiveModel, out var cached))
        {
            return cached;
        }

        if (_allowlistCache.TryGetModel(effectiveModel, out var discovered) && discovered != null)
        {
            return discovered.SupportsVision;
        }

        return false;
    }

    private string? ResolveEffectiveModel(AgentProfile? profile, string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId)
            ? modelId.Trim()
            : (!string.IsNullOrWhiteSpace(profile?.ModelName) ? profile.ModelName.Trim() : _options.CurrentValue.DefaultModelId?.Trim());

    private static ReasoningEffort MapToReasoningEffort(string resolvedEffort) => resolvedEffort switch
    {
        "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        _ => ReasoningEffort.High
    };

    private static string? MapThinkingEffort(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High or ThinkingEffort.ExtraHigh => "high",
        _ => null
    };
}
