using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="ILlmModelCatalogService"/> for showcase mode that derives available models
/// from <c>showcase-overlay.json</c> and configured <see cref="LlmProviderOptions"/> with zero HTTP probes.
/// </summary>
public sealed class ShowcaseLlmModelCatalogService : ILlmModelCatalogService
{
    private readonly IShowcaseOverlayProvider _overlayProvider;
    private readonly IOptions<LlmProviderOptions> _llmOptions;
    private readonly ILogger<ShowcaseLlmModelCatalogService> _logger;

    public ShowcaseLlmModelCatalogService(
        IShowcaseOverlayProvider overlayProvider,
        IOptions<LlmProviderOptions> llmOptions,
        ILogger<ShowcaseLlmModelCatalogService> logger)
    {
        _overlayProvider = overlayProvider ?? throw new ArgumentNullException(nameof(overlayProvider));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<AvailableModelInfo>> GetAvailableModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(BuildModels());

    public Task<AvailableModelInfo?> GetDefaultModelAsync(CancellationToken cancellationToken = default)
    {
        var models = BuildModels();
        if (models.Count == 0)
        {
            return Task.FromResult<AvailableModelInfo?>(null);
        }

        var defaultId = _llmOptions.Value.DefaultModelId;
        if (!string.IsNullOrWhiteSpace(defaultId))
        {
            var matched = models.FirstOrDefault(m =>
                string.Equals(m.ModelId, defaultId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                return Task.FromResult<AvailableModelInfo?>(matched);
            }
        }

        return Task.FromResult<AvailableModelInfo?>(models[0]);
    }

    public Task<EndpointVerificationResult> VerifyEndpointAsync(CancellationToken cancellationToken = default)
    {
        var models = BuildModels();
        return Task.FromResult(new EndpointVerificationResult(
            IsSuccess: true,
            IsDiscoveryImplemented: true,
            DiscoveredCount: models.Count,
            VerifiedModels: models));
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Suppressed LLM model catalog network refresh in showcase mode.");
        return Task.CompletedTask;
    }

    private IReadOnlyList<AvailableModelInfo> BuildModels()
    {
        var options = _llmOptions.Value;
        var overlay = _overlayProvider.CurrentOverlay;
        var providerType = overlay?.Gateway?.ProviderType ?? options.ProviderType;
        var defaultCtx = options.ContextWindowTokens > 0
            ? options.ContextWindowTokens
            : LlmProviderOptions.DefaultContextWindowTokens;

        var result = new List<AvailableModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddModel(
            string? modelId,
            string? displayName = null,
            int? contextTokens = null,
            long? sizeBytes = null,
            bool supportsReasoning = false,
            decimal? promptCostPerMillion = null,
            decimal? completionCostPerMillion = null,
            bool supportsVision = false,
            decimal? cachedInputCostPerMillion = null)
        {
            if (string.IsNullOrWhiteSpace(modelId))
            {
                return;
            }

            var trimmedId = modelId.Trim();
            if (!seen.Add(trimmedId))
            {
                return;
            }

            result.Add(new AvailableModelInfo(
                ModelId: trimmedId,
                DisplayName: string.IsNullOrWhiteSpace(displayName) ? trimmedId : displayName.Trim(),
                ContextWindowTokens: contextTokens ?? defaultCtx,
                SizeBytes: sizeBytes,
                ProviderType: providerType,
                SupportsReasoning: supportsReasoning,
                PromptCostPerMillion: promptCostPerMillion,
                CompletionCostPerMillion: completionCostPerMillion,
                SupportsVision: supportsVision,
                CachedInputCostPerMillion: cachedInputCostPerMillion));
        }

        if (overlay?.Gateway?.ResidentModels != null)
        {
            foreach (var rm in overlay.Gateway.ResidentModels)
            {
                var id = string.IsNullOrWhiteSpace(rm.Model) ? rm.Name : rm.Model;
                TryAddModel(id, rm.Name, sizeBytes: rm.Size > 0 ? rm.Size : null);
            }
        }

        if (overlay?.Gateway?.FleetTargets != null)
        {
            foreach (var target in overlay.Gateway.FleetTargets)
            {
                TryAddModel(target.Execution?.ActiveModel);
            }
        }

        TryAddModel(overlay?.Worker?.Model);
        TryAddModel(options.DefaultModelId);

        if (options.OpenAiCompatible?.AllowedModels != null)
        {
            foreach (var allowed in options.OpenAiCompatible.AllowedModels)
            {
                if (allowed == null)
                {
                    continue;
                }

                TryAddModel(
                    allowed.ModelId,
                    allowed.DisplayName,
                    allowed.ContextWindowTokens > 0 ? allowed.ContextWindowTokens : defaultCtx,
                    supportsReasoning: allowed.SupportsReasoning ?? ReasoningModelClassifier.IsReasoningModelName(allowed.ModelId),
                    promptCostPerMillion: allowed.PromptCostPerMillion,
                    completionCostPerMillion: allowed.CompletionCostPerMillion,
                    supportsVision: allowed.SupportsVision ?? false,
                    cachedInputCostPerMillion: allowed.CachedInputCostPerMillion);
            }
        }

        return result;
    }
}
