using NightCodeForge.Core.Domain;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Configuration for an explicitly permitted model on an OpenAI-compatible endpoint.
/// </summary>
public class OpenAiAllowedModel
{
    /// <summary>
    /// Exact model identifier required by the remote endpoint (e.g. "deepseek-chat", "gpt-4o", "meta-llama/llama-3.1-70b-instruct").
    /// </summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    /// Human-friendly display label rendered in UI dropdowns and badges (e.g. "DeepSeek-V3 (64k)").
    /// If null or empty, defaults to ModelId.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Safe context window in tokens, used directly to size Crucible in-loop compaction.
    /// </summary>
    public int ContextWindowTokens { get; set; } = LlmProviderOptions.DefaultContextWindowTokens;

    /// <summary>
    /// Optional static override indicating whether the model supports chain-of-thought or reasoning parameters (e.g. OpenAI o1/o3-mini, DeepSeek-R1).
    /// When <see langword="null"/>, dynamic discovery metadata and model-family heuristics are used.
    /// </summary>
    public bool? SupportsReasoning { get; set; }

    /// <summary>
    /// Default thinking effort level if reasoning is enabled (Low, Medium, High, ExtraHigh).
    /// </summary>
    public ThinkingEffort DefaultThinkingEffort { get; set; } = ThinkingEffort.Medium;

    /// <summary>
    /// Optional prompt pricing per million tokens (e.g. 0.14 for $0.14/M tokens), used to determine lowest cost default model.
    /// </summary>
    public decimal? PromptCostPerMillion { get; set; }

    /// <summary>
    /// Optional completion pricing per million tokens, used for cost evaluation.
    /// </summary>
    public decimal? CompletionCostPerMillion { get; set; }

    /// <summary>
    /// Optional cached-input (prompt cache read) USD pricing per million tokens.
    /// </summary>
    public decimal? CachedInputCostPerMillion { get; set; }

    /// <summary>
    /// Optional static override specifying whether this allowed model accepts multimodal image inputs.
    /// When <see langword="null"/>, dynamic discovery metadata (<c>input_modalities</c>, <c>supports_vision</c>, <c>architecture.modality</c>) is used.
    /// </summary>
    public bool? SupportsVision { get; set; }
}

/// <summary>
/// Configuration settings for the OpenAI-compatible inference provider.
/// API keys are stored separately in the native OS keyring via <see cref="Interfaces.IApiKeySecretStore"/>
/// (or supplied via the <c>OPENAI_API_KEY</c> environment variable) and never persisted in config JSON.
/// </summary>
public class OpenAiCompatibleOptions
{
    public const string DefaultEndpoint = "https://api.openai.com/v1";

    /// <summary>
    /// Base URL of the OpenAI-compatible API (e.g. "http://localhost:1234/v1", "https://openrouter.ai/api/v1", "https://api.openai.com/v1").
    /// </summary>
    public string Endpoint { get; set; } = DefaultEndpoint;

    /// <summary>
    /// Optional organization identifier for multi-tenant OpenAI accounts.
    /// </summary>
    public string? OrganizationId { get; set; }

    /// <summary>
    /// Explicit allowlist / manual models configuration.
    /// Only required if the remote endpoint does not implement /api/v1/models (HTTP 404/501),
    /// or when an administrator explicitly restricts the discovered models or overrides context parameters.
    /// </summary>
    public List<OpenAiAllowedModel> AllowedModels { get; set; } = [];

    /// <summary>
    /// Default context window tokens used for discovered models if the endpoint returns model IDs
    /// without context_length metadata and no manual override is configured (default: 32,768).
    /// </summary>
    public int DefaultDiscoveredContextTokens { get; set; } = LlmProviderOptions.DefaultContextWindowTokens;
}
