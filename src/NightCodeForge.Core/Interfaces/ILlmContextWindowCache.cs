using Pmad.AI.Reasoning;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Thread-safe in-memory cache for discovered LLM model context window token limits.
/// </summary>
public interface ILlmContextWindowCache
{
    /// <summary>
    /// Attempts to retrieve the cached context window (in tokens) for the specified model.
    /// </summary>
    bool TryGetContextWindow(string modelName, out int tokens);

    /// <summary>
    /// Stores the context window (in tokens) for the specified model.
    /// </summary>
    void SetContextWindow(string modelName, int tokens);

    /// <summary>
    /// Stores an architectural fallback context window along with the raw architectural limit and ceiling
    /// so live changes to <c>LlmProviderOptions.ContextWindowTokens</c> can re-evaluate the effective cap.
    /// </summary>
    void SetArchitecturalContextWindow(string modelName, int effectiveTokens, int architecturalTokens, int appliedCeilingTokens) =>
        SetContextWindow(modelName, effectiveTokens);

    /// <summary>
    /// Attempts to retrieve the cached context window and optional architectural ceiling metadata.
    /// </summary>
    bool TryGetContextWindowDetails(string modelName, out int tokens, out int? architecturalTokens, out int? appliedCeilingTokens)
    {
        architecturalTokens = null;
        appliedCeilingTokens = null;
        return TryGetContextWindow(modelName, out tokens);
    }

    /// <summary>
    /// Attempts to retrieve the cached thinking capability for the specified model.
    /// </summary>
    bool TryGetThinkingCapability(string modelName, out ModelThinkingCapability capability);

    /// <summary>
    /// Stores the thinking capability for the specified model.
    /// </summary>
    void SetThinkingCapability(string modelName, ModelThinkingCapability capability);

    /// <summary>
    /// Attempts to retrieve the cached multimodal vision capability for the specified model.
    /// </summary>
    bool TryGetVisionCapability(string modelName, out bool supportsVision);

    /// <summary>
    /// Stores the multimodal vision capability for the specified model.
    /// </summary>
    void SetVisionCapability(string modelName, bool supportsVision);
}
