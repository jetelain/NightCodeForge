using NightCodeForge.Core.Domain;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Core.Interfaces;

public record AvailableModelInfo(
    string ModelId,
    string DisplayName,
    int? ContextWindowTokens = null,
    long? SizeBytes = null,
    LlmProviderType ProviderType = LlmProviderType.Ollama,
    bool SupportsReasoning = false,
    IReadOnlyDictionary<string, object?>? Metadata = null,
    decimal? PromptCostPerMillion = null,
    decimal? CompletionCostPerMillion = null,
    bool IsMoE = false,
    ModelThinkingCapability? ThinkingCapability = null,
    bool SupportsVision = false,
    bool? SupportsTextInput = null,
    bool? SupportsTextOutput = null,
    bool? SupportsTools = null,
    decimal? CachedInputCostPerMillion = null)
{
    /// <summary>Whether any modality or tool-calling capability metadata was reported by the endpoint.</summary>
    public bool HasCapabilityMetadata => SupportsTextInput.HasValue || SupportsTextOutput.HasValue || SupportsTools.HasValue;

    /// <summary>Whether the model is compatible with text + tool-calling agentic coding workflows.</summary>
    public bool IsAgentCompatible => SupportsTextInput != false && SupportsTextOutput != false && SupportsTools != false;

    /// <summary>Provider/company prefix extracted from <see cref="ModelId"/> before the first <c>/</c>, or <c>"Other"</c>.</summary>
    public string CompanyPrefix => NightCodeForge.Core.Inference.OpenAiModelGroupingHelper.ExtractCompanyPrefix(ModelId);

    /// <summary>Whether prompt, completion, and optional cached-input pricing are all zero.</summary>
    public bool IsFree => PromptCostPerMillion == 0m
        && CompletionCostPerMillion == 0m
        && (CachedInputCostPerMillion is null or 0m);

    /// <summary>Formatted badge for UI dropdowns (e.g. "19.8 GB" or "128k ctx").</summary>
    public string FormattedBadge => ContextWindowTokens.HasValue
        ? $"{ContextWindowTokens.Value / 1024}k ctx"
        : (SizeBytes.HasValue ? $"{SizeBytes.Value / (1024.0 * 1024 * 1024):F1} GB" : string.Empty);

    /// <summary>Formatted badge combining context/size info and <see cref="VisionConstants.VisionBadgeLabel"/> when vision is supported.</summary>
    public string FormattedCapabilitiesBadge
    {
        get
        {
            var baseBadge = FormattedBadge;
            if (!SupportsVision)
            {
                return baseBadge;
            }

            return string.IsNullOrWhiteSpace(baseBadge)
                ? VisionConstants.VisionBadgeLabel
                : $"{baseBadge} · {VisionConstants.VisionBadgeLabel}";
        }
    }
}

/// <summary>
/// Result of probing an inference endpoint for model discovery and connectivity.
/// </summary>
public record EndpointVerificationResult(
    bool IsSuccess,
    bool IsDiscoveryImplemented,
    int DiscoveredCount = 0,
    IReadOnlyList<AvailableModelInfo>? VerifiedModels = null,
    string? WarningMessage = null,
    string? ErrorMessage = null,
    string? ResolvedBaseUrl = null);

public interface ILlmModelCatalogService
{
    Task<IReadOnlyList<AvailableModelInfo>> GetAvailableModelsAsync(CancellationToken cancellationToken = default);
    Task<AvailableModelInfo?> GetDefaultModelAsync(CancellationToken cancellationToken = default);
    Task<EndpointVerificationResult> VerifyEndpointAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync(CancellationToken cancellationToken = default);
}
