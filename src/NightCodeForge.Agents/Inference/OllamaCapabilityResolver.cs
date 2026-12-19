using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Capability resolver specialized for Ollama and OllamaRouter:
/// Configures thinking/reasoning properties using dynamic capability discovery (<see cref="ModelThinkingCapability"/>)
/// and maps reasoning effort to Ollama/Qwen supported levels ("low", "medium", "xhigh") via <see cref="OllamaThinkingEffortMapper"/>,
/// falling back to static model profiles when capabilities are uncached.
/// </summary>
public sealed class OllamaCapabilityResolver : ILlmCapabilityResolver
{
    private static readonly string[] EffortRank = ["minimal", "low", "medium", "high", "xhigh", "maximum"];
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly ILlmContextWindowCache _capabilityCache;

    public OllamaCapabilityResolver(IOptionsMonitor<LlmProviderOptions> options, ILlmContextWindowCache capabilityCache)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _capabilityCache = capabilityCache ?? throw new ArgumentNullException(nameof(capabilityCache));
    }

    public string ResolveReasoningEffort(string? modelId, string? requestedEffort = null)
    {
        var effectiveModel = ResolveEffectiveModel(modelId);

        if (!string.IsNullOrWhiteSpace(effectiveModel)
            && _capabilityCache.TryGetThinkingCapability(effectiveModel, out var capability)
            && ShouldUseDynamicCapability(effectiveModel, capability))
        {
            if (capability.StringLevels.Count > 0)
            {
                var effortToResolve = !string.IsNullOrWhiteSpace(requestedEffort)
                    ? requestedEffort
                    : _options.CurrentValue.ReasoningEffort;
                return OllamaThinkingEffortMapper.ResolveReasoningEffort(effortToResolve, capability);
            }

            if (capability.SupportsBooleanOnly)
            {
                return "true";
            }

            if (!capability.SupportsThinking)
            {
                return string.Empty;
            }
        }

        var options = _options.CurrentValue;
        var profile = ModelCapabilityResolver.FindProfile(options, effectiveModel);
        var requested = !string.IsNullOrWhiteSpace(requestedEffort)
            ? requestedEffort
            : (!string.IsNullOrWhiteSpace(options.ReasoningEffort) ? options.ReasoningEffort : profile?.DefaultEffort);

        var val = string.IsNullOrWhiteSpace(requested) ? "xhigh" : requested.Trim().ToLowerInvariant();

        if (profile == null)
        {
            return val;
        }

        if (profile.EffortMap.TryGetValue(val, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
        {
            return mapped.Trim().ToLowerInvariant();
        }

        var supported = profile.SupportedEfforts
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .ToList();

        if (supported.Count == 0 || supported.Contains(val))
        {
            return val;
        }

        int target = Array.IndexOf(EffortRank, val);
        if (target < 0) return supported[0];

        return supported
            .Select(s => (Level: s, Rank: Array.IndexOf(EffortRank, s)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => Math.Abs(x.Rank - target))
            .ThenByDescending(x => x.Rank)
            .Select(x => x.Level)
            .DefaultIfEmpty(supported[0])
            .First();
    }

    public AdditionalPropertiesDictionary BuildReasoningProperties(string? modelId, string? requestedEffort = null)
    {
        var effectiveModel = ResolveEffectiveModel(modelId);
        var actualEffort = !string.IsNullOrWhiteSpace(requestedEffort)
            ? requestedEffort
            : _options.CurrentValue.ReasoningEffort;

        if (!string.IsNullOrWhiteSpace(effectiveModel)
            && _capabilityCache.TryGetThinkingCapability(effectiveModel, out var capability)
            && ShouldUseDynamicCapability(effectiveModel, capability))
        {
            if (!capability.SupportsThinking)
            {
                return new AdditionalPropertiesDictionary();
            }

            if (capability.SupportsBooleanOnly && capability.StringLevels.Count == 0)
            {
                bool enableThink = !IsThinkDisabledEffort(actualEffort);
                if (!enableThink && !capability.AllowsBooleanFalse)
                {
                    return new AdditionalPropertiesDictionary();
                }

                return new AdditionalPropertiesDictionary
                {
                    ["think"] = enableThink
                };
            }

            if (capability.StringLevels.Count > 0)
            {
                if (IsThinkDisabledEffort(actualEffort))
                {
                    if (!capability.AllowsBooleanFalse)
                    {
                        return new AdditionalPropertiesDictionary();
                    }

                    return new AdditionalPropertiesDictionary
                    {
                        ["think"] = false
                    };
                }

                var resolved = OllamaThinkingEffortMapper.ResolveReasoningEffort(actualEffort, capability);
                return new AdditionalPropertiesDictionary
                {
                    ["think"] = resolved
                };
            }
        }

        // https://docs.ollama.com/capabilities/thinking
        // Only emit "think" on cold cache when a matching static ModelCapabilityProfile indicates thinking support;
        // unknown models fall back conservatively to None (omit "think") so non-thinking models do not return HTTP 400.
        var staticProfile = ModelCapabilityResolver.FindProfile(_options.CurrentValue, effectiveModel);
        if (!StaticProfileSupportsThinking(staticProfile))
        {
            return new AdditionalPropertiesDictionary();
        }

        if (IsThinkDisabledEffort(actualEffort))
        {
            return new AdditionalPropertiesDictionary
            {
                ["think"] = false
            };
        }

        if (string.IsNullOrWhiteSpace(staticProfile?.DefaultEffort)
            && (staticProfile?.SupportedEfforts.Count ?? 0) == 0
            && (staticProfile?.EffortMap.Count ?? 0) == 0)
        {
            return new AdditionalPropertiesDictionary
            {
                ["think"] = true
            };
        }

        return new AdditionalPropertiesDictionary
        {
            ["think"] = ResolveReasoningEffort(effectiveModel, actualEffort)
        };
    }

    public ChatOptions CreateChatOptions(AgentProfile? profile, string? modelId = null)
    {
        var effectiveModel = !string.IsNullOrWhiteSpace(modelId)
            ? modelId.Trim()
            : (!string.IsNullOrWhiteSpace(profile?.ModelName) ? profile.ModelName.Trim() : _options.CurrentValue.DefaultModelId?.Trim());

        var chatOptions = new ChatOptions
        {
            ModelId = effectiveModel,
            Temperature = ShouldSuppressTemperature(effectiveModel) ? null : (float?)profile?.Temperature
        };

        if (!string.IsNullOrWhiteSpace(effectiveModel)
            && _capabilityCache.TryGetThinkingCapability(effectiveModel, out var capability)
            && ShouldUseDynamicCapability(effectiveModel, capability))
        {
            if (profile != null)
            {
                var mapped = OllamaThinkingEffortMapper.MapThinkingEffort(ToReasoningEffort(profile.ThinkingEffort), capability);
                if (mapped != null)
                {
                    chatOptions.AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["think"] = mapped
                    };
                }
            }
            else
            {
                var props = BuildReasoningProperties(effectiveModel, null);
                if (props.Count > 0)
                {
                    chatOptions.AdditionalProperties = props;
                }
            }

            return chatOptions;
        }

        var staticProfile = ModelCapabilityResolver.FindProfile(_options.CurrentValue, effectiveModel);
        if (!StaticProfileSupportsThinking(staticProfile))
        {
            return chatOptions;
        }

        if (profile?.ThinkingEffort == ThinkingEffort.None)
        {
            chatOptions.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = false
            };
            return chatOptions;
        }

        var requestedEffort = profile != null
            ? MapThinkingEffort(profile.ThinkingEffort)
            : null;

        var staticProps = BuildReasoningProperties(effectiveModel, requestedEffort);
        if (staticProps.Count > 0)
        {
            chatOptions.AdditionalProperties = staticProps;
        }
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
        if (profile?.SupportsVision is { } overrideSupport)
        {
            return overrideSupport;
        }

        if (_capabilityCache.TryGetVisionCapability(effectiveModel, out var cached))
        {
            return cached;
        }

        return false;
    }

    public bool SupportsThinking(string? modelId)
    {
        var effectiveModel = ResolveEffectiveModel(modelId);
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            return false;
        }

        if (_capabilityCache.TryGetThinkingCapability(effectiveModel, out var capability)
            && ShouldUseDynamicCapability(effectiveModel, capability))
        {
            return capability.SupportsThinking;
        }

        var staticProfile = ModelCapabilityResolver.FindProfile(_options.CurrentValue, effectiveModel);
        return StaticProfileSupportsThinking(staticProfile);
    }

    public bool SupportsReasoning(string? modelId)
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
        if (profile?.SupportsReasoning is { } profileOverride)
        {
            return profileOverride;
        }

        if (_capabilityCache.TryGetThinkingCapability(effectiveModel, out var capability))
        {
            return capability.SupportsThinking;
        }

        return StaticProfileSupportsThinking(profile) || ReasoningModelClassifier.IsReasoningModelName(effectiveModel);
    }

    public bool ShouldSuppressTemperature(string? modelId)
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
        if (profile?.SupportsTemperature is { } supportsTemperature)
        {
            return !supportsTemperature;
        }

        return ReasoningModelClassifier.IsTemperatureRestrictedModelName(effectiveModel);
    }

    private string? ResolveEffectiveModel(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId)
            ? modelId.Trim()
            : _options.CurrentValue.DefaultModelId?.Trim();

    private static bool StaticProfileSupportsThinking(ModelCapabilityProfile? profile)
    {
        if (profile == null || profile.SupportsReasoning == false)
        {
            return false;
        }

        return profile.SupportsReasoning == true
            || profile.SupportedEfforts.Count > 0
            || profile.EffortMap.Count > 0
            || !string.IsNullOrWhiteSpace(profile.DefaultEffort);
    }

    private static bool IsThinkDisabledEffort(string? effort) =>
        string.Equals(effort?.Trim(), "false", StringComparison.OrdinalIgnoreCase)
        || string.Equals(effort?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    private bool ShouldUseDynamicCapability(string modelId, ModelThinkingCapability capability)
    {
        var staticProfile = ModelCapabilityResolver.FindProfile(_options.CurrentValue, modelId);
        if (staticProfile?.SupportsReasoning == false)
        {
            return false;
        }

        bool hasStaticEfforts = staticProfile != null && staticProfile.SupportedEfforts.Count > 0;
        return !(capability.SupportsBooleanOnly && capability.StringLevels.Count == 0 && hasStaticEfforts);
    }

    private static ReasoningEffort ToReasoningEffort(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.None => ReasoningEffort.None,
        ThinkingEffort.Low => ReasoningEffort.Low,
        ThinkingEffort.Medium => ReasoningEffort.Medium,
        ThinkingEffort.High => ReasoningEffort.High,
        ThinkingEffort.ExtraHigh => ReasoningEffort.ExtraHigh,
        _ => ReasoningEffort.None
    };

    private static string? MapThinkingEffort(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.ExtraHigh => "xhigh",
        _ => null
    };
}
