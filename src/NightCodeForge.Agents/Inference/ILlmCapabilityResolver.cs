using Microsoft.Extensions.AI;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Resolves provider- and model-specific capabilities such as reasoning effort,
/// thinking parameters, and default chat options polymorphically.
/// Prevents provider-specific branching in agent harnesses and ideation services.
/// </summary>
public interface ILlmCapabilityResolver
{
    /// <summary>
    /// Resolves the provider-appropriate reasoning effort level for the given model.
    /// </summary>
    string ResolveReasoningEffort(string? modelId, string? requestedEffort = null);

    /// <summary>
    /// Builds provider-tailored additional reasoning properties (e.g. "think" flag for Ollama).
    /// </summary>
    AdditionalPropertiesDictionary BuildReasoningProperties(string? modelId, string? requestedEffort = null);

    /// <summary>
    /// Creates provider-tailored ChatOptions initialized with reasoning effort, temperature, and thinking parameters.
    /// </summary>
    ChatOptions CreateChatOptions(AgentProfile? profile, string? modelId = null);

    /// <summary>
    /// Determines whether the target model supports multimodal image inputs, giving precedence to static overrides
    /// over dynamic capability caches (fail-closed <see langword="false"/> when unknown).
    /// </summary>
    bool SupportsVision(string? modelId);

    /// <summary>
    /// Determines whether the target model supports reasoning effort parameters.
    /// </summary>
    bool SupportsReasoning(string? modelId) => ReasoningModelClassifier.IsReasoningModelName(modelId);

    /// <summary>
    /// Determines whether the target model supports Ollama's native <c>think</c> parameter.
    /// </summary>
    bool SupportsThinking(string? modelId) => false;

    /// <summary>
    /// Determines whether temperature must be omitted for the target model (e.g. OpenAI reasoning models).
    /// </summary>
    bool ShouldSuppressTemperature(string? modelId) => false;

    /// <summary>
    /// Determines whether temperature must be omitted for the target model given the profile's thinking effort
    /// (e.g. Anthropic extended-thinking models forbid temperature when reasoning is active).
    /// </summary>
    bool ShouldSuppressTemperature(string? modelId, ThinkingEffort thinkingEffort) => ShouldSuppressTemperature(modelId);
}

