namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Per-model capability overrides (reasoning effort levels, context window) resolved by case-insensitive
/// substring match of the model identifier (e.g. key "qwen3.8" matches "qwen3.8:35b").
/// </summary>
public class ModelCapabilityProfile
{
    /// <summary>
    /// Reasoning effort levels natively accepted by the model (e.g. low, medium, xhigh).
    /// When empty, any requested level is forwarded unchanged.
    /// </summary>
    public List<string> SupportedEfforts { get; set; } = new();

    /// <summary>
    /// Explicit remapping of requested effort levels onto supported ones (e.g. high -> xhigh).
    /// Applied before the nearest-level fallback.
    /// </summary>
    public Dictionary<string, string> EffortMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional default effort for this model, used when no explicit effort is requested.
    /// </summary>
    public string? DefaultEffort { get; set; }

    /// <summary>
    /// Optional context window (tokens) overriding <see cref="LlmProviderOptions.ContextWindowTokens"/>.
    /// </summary>
    public int? ContextWindowTokens { get; set; }

    /// <summary>
    /// Optional static override declaring whether this model supports multimodal image inputs.
    /// When <see langword="null"/>, vision capability is determined dynamically from model discovery.
    /// </summary>
    public bool? SupportsVision { get; set; }

    /// <summary>
    /// Optional static override declaring whether this model supports reasoning effort parameters.
    /// When <see langword="null"/>, reasoning support is resolved from catalog discovery and model family heuristics.
    /// </summary>
    public bool? SupportsReasoning { get; set; }

    /// <summary>
    /// Optional static override declaring whether this model accepts explicit temperature sampling values.
    /// When <see langword="null"/>, temperature is suppressed automatically for reasoning-capable models.
    /// </summary>
    public bool? SupportsTemperature { get; set; }
}
