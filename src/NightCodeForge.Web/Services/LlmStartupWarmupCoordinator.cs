using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Performs bounded-timeout LLM model catalog warmup and default model resolution during Web startup.
/// </summary>
public static class LlmStartupWarmupCoordinator
{
    public static readonly TimeSpan StartupCatalogWarmupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Warms <see cref="IOpenAiModelAllowlistCache"/> on startup whenever <see cref="LlmProviderType.OpenAiCompatible"/>
    /// is active (even if <see cref="LlmProviderOptions.DefaultModelId"/> is already configured), resolves
    /// <see cref="LlmProviderOptions.DefaultModelId"/> from the catalog when unset, and returns any discovered models.
    /// </summary>
    public static async Task<IReadOnlyList<AvailableModelInfo>> WarmupCatalogAndResolveDefaultsAsync(
        IServiceProvider serviceProvider,
        LlmProviderOptions llmOptions,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(llmOptions);
        ArgumentNullException.ThrowIfNull(logger);

        IReadOnlyList<AvailableModelInfo> discoveredModels = Array.Empty<AvailableModelInfo>();
        var isOpenAi = llmOptions.ProviderType == LlmProviderType.OpenAiCompatible;
        var needsDefaultModel = string.IsNullOrWhiteSpace(llmOptions.DefaultModelId);

        if (isOpenAi || needsDefaultModel)
        {
            var catalogService = serviceProvider.GetService<ILlmModelCatalogService>();
            if (catalogService != null)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(StartupCatalogWarmupTimeout);

                try
                {
                    var models = await catalogService.GetAvailableModelsAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (models is { Count: > 0 })
                    {
                        discoveredModels = models;
                        if (isOpenAi)
                        {
                            var allowlistCache = serviceProvider.GetService<IOpenAiModelAllowlistCache>();
                            if (allowlistCache != null && allowlistCache.GetDiscoveredModels().Count == 0)
                            {
                                allowlistCache.SetDiscoveredModels(models);
                            }
                        }

                        if (needsDefaultModel)
                        {
                            var selector = serviceProvider.GetService<IDefaultModelSelector>();
                            var detectedModel = selector != null
                                ? selector.SelectDefaultModel(models, llmOptions.DefaultModelId)
                                : await catalogService.GetDefaultModelAsync(timeoutCts.Token).ConfigureAwait(false);
                            if (detectedModel != null && !string.IsNullOrWhiteSpace(detectedModel.ModelId))
                            {
                                llmOptions.DefaultModelId = detectedModel.ModelId;
                            }
                        }
                    }
                    else if (needsDefaultModel)
                    {
                        var detectedModel = await catalogService.GetDefaultModelAsync(timeoutCts.Token).ConfigureAwait(false);
                        if (detectedModel != null && !string.IsNullOrWhiteSpace(detectedModel.ModelId))
                        {
                            llmOptions.DefaultModelId = detectedModel.ModelId;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(
                        ex,
                        "Startup LLM model catalog warmup failed for provider {ProviderType} at {Endpoint}; continuing host startup and deferring discovery to lazy runtime warmup.",
                        llmOptions.ProviderType,
                        llmOptions.EffectiveEndpoint);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(llmOptions.DefaultModelId) &&
            isOpenAi &&
            llmOptions.OpenAiCompatible?.AllowedModels is { Count: > 0 } allowedModels)
        {
            var fallback = allowedModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m?.ModelId));
            if (fallback != null)
            {
                llmOptions.DefaultModelId = fallback.ModelId.Trim();
            }
        }

        return discoveredModels;
    }
}
