using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="IOpenAiEndpointProbeService"/> for showcase mode that serves model discovery
/// from request allowlists and the offline catalog without making outbound HTTP calls.
/// </summary>
public sealed class ShowcaseOpenAiEndpointProbeService : IOpenAiEndpointProbeService
{
    private readonly ILlmModelCatalogService _modelCatalogService;
    private readonly ILogger<ShowcaseOpenAiEndpointProbeService> _logger;

    public ShowcaseOpenAiEndpointProbeService(
        ILlmModelCatalogService modelCatalogService,
        ILogger<ShowcaseOpenAiEndpointProbeService> logger)
    {
        _modelCatalogService = modelCatalogService ?? throw new ArgumentNullException(nameof(modelCatalogService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<EndpointVerificationResult> ProbeEndpointAsync(
        OpenAiEndpointProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        _logger.LogInformation("Serving offline OpenAI endpoint probe for '{Endpoint}' in showcase mode.", request.Endpoint);

        var catalogModels = await _modelCatalogService.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
        var defaultCtx = request.DefaultDiscoveredContextTokens > 0
            ? request.DefaultDiscoveredContextTokens
            : LlmProviderOptions.DefaultContextWindowTokens;

        var merged = new List<AvailableModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.AllowedModels != null)
        {
            foreach (var allowed in request.AllowedModels)
            {
                if (allowed == null || string.IsNullOrWhiteSpace(allowed.ModelId))
                {
                    continue;
                }

                var trimmedId = allowed.ModelId.Trim();
                if (!seen.Add(trimmedId))
                {
                    continue;
                }

                merged.Add(new AvailableModelInfo(
                    ModelId: trimmedId,
                    DisplayName: string.IsNullOrWhiteSpace(allowed.DisplayName) ? trimmedId : allowed.DisplayName.Trim(),
                    ContextWindowTokens: allowed.ContextWindowTokens > 0 ? allowed.ContextWindowTokens : defaultCtx,
                    ProviderType: LlmProviderType.OpenAiCompatible,
                    SupportsReasoning: allowed.SupportsReasoning ?? ReasoningModelClassifier.IsReasoningModelName(trimmedId),
                    PromptCostPerMillion: allowed.PromptCostPerMillion,
                    CompletionCostPerMillion: allowed.CompletionCostPerMillion,
                    SupportsVision: allowed.SupportsVision ?? false,
                    CachedInputCostPerMillion: allowed.CachedInputCostPerMillion));
            }
        }

        foreach (var model in catalogModels)
        {
            if (seen.Add(model.ModelId))
            {
                merged.Add(model);
            }
        }

        return new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: merged.Count,
            VerifiedModels: merged);
    }
}
