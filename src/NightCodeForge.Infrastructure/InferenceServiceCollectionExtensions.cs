using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Infrastructure.Resilience;

namespace NightCodeForge.Infrastructure;

/// <summary>Provider-specific registration of LLM inference services.</summary>
public static class InferenceServiceCollectionExtensions
{
    /// <summary>
    /// Default HTTP timeout for JIT model preload requests, which may cold-load large models into VRAM.
    /// </summary>
    public static readonly TimeSpan ModelPreloadHttpTimeout =
        TimeSpan.FromMinutes(LlmEndpointOptions.DefaultRequestTimeoutMinutes);

    /// <summary>
    /// Registers the gateway and catalog implementations matching <paramref name="providerType"/>.
    /// The provider is fixed at startup; switching requires a restart.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeInference(this IServiceCollection services, LlmProviderType providerType)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<LlmEndpointOptions>();
        services.AddOptions<SecurityOptions>();
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMachineRoutingOverrideProvider>(NoOpMachineRoutingOverrideProvider.Instance);
        services.TryAddSingleton<ILlmContextWindowCache, LlmContextWindowCache>();
        services.TryAddSingleton<IOpenAiModelAllowlistCache, OpenAiModelAllowlistCache>();
        services.TryAddSingleton<IOpenAiCallCostCalculator, OpenAiCallCostCalculator>();
        services.TryAddSingleton<IOpenAiSessionUsageStore, OpenAiSessionUsageStore>();
        services.TryAddSingleton<ILlmConfigurationWriter, LlmConfigurationWriter>();
        services.AddHttpClient<IOpenAiEndpointProbeService, OpenAiEndpointProbeService>();

        switch (providerType)
        {
            case LlmProviderType.Ollama:
                services.TryAddSingleton<IDefaultModelSelector, OllamaDefaultModelSelector>();
                services.AddHttpClient<ILlmGatewayService, OllamaGatewayService>();
                services.AddHttpClient<ILlmModelCatalogService, OllamaModelCatalogService>();
                AddModelPreloadHttpClient<OllamaModelPreloadService>(services);
                break;
            case LlmProviderType.OllamaRouter:
                services.TryAddSingleton<IDefaultModelSelector, OllamaDefaultModelSelector>();
                services.AddHttpClient<ILlmGatewayService, OllamaRouterGatewayService>();
                services.AddHttpClient<ILlmModelCatalogService, OllamaRouterModelCatalogService>();
                AddModelPreloadHttpClient<OllamaRouterModelPreloadService>(services);
                break;
            case LlmProviderType.OpenAiCompatible:
                services.TryAddSingleton<IDefaultModelSelector, OpenAiDefaultModelSelector>();
                services.AddHttpClient<ILlmGatewayService, OpenAiCompatibleGatewayService>();
                services.AddHttpClient<ILlmModelCatalogService, OpenAiCompatibleModelCatalogService>();
                services.TryAddSingleton<ILlmModelPreloadService, NoOpModelPreloadService>();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(providerType), providerType, "Unsupported LLM provider type.");
        }

        services.TryAddTransient<ILlmPreloadContextIntentResolver, LlmPreloadContextIntentResolver>();

        return services;
    }

    private static void AddModelPreloadHttpClient<TImplementation>(IServiceCollection services)
        where TImplementation : class, ILlmModelPreloadService
    {
        services.AddHttpClient<ILlmModelPreloadService, TImplementation>(ConfigureModelPreloadHttpClient)
            .AddTransientHttpErrorRetry(CreatePreloadRetryOptions);
    }

    private static void ConfigureModelPreloadHttpClient(IServiceProvider serviceProvider, HttpClient client)
    {
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<LlmEndpointOptions>>().CurrentValue;
        client.Timeout = ResolveModelPreloadHttpTimeout(options);
    }

    private static TimeSpan ResolveModelPreloadHttpTimeout(LlmEndpointOptions options)
    {
        var minutes = options.RequestTimeoutMinutes;
        if (!double.IsFinite(minutes) || minutes <= 0)
        {
            return ModelPreloadHttpTimeout;
        }

        var clampedMinutes = Math.Clamp(
            minutes,
            LlmEndpointOptions.MinRequestTimeoutMinutes,
            LlmEndpointOptions.MaxRequestTimeoutMinutes);
        return TimeSpan.FromMinutes(clampedMinutes);
    }

    private static RetryPolicyOptions CreatePreloadRetryOptions(RetryPolicyOptions baseOptions)
    {
        if (!baseOptions.PerAttemptTimeout.HasValue)
        {
            return baseOptions;
        }

        // Clear PerAttemptTimeout so a shorter global RetryPolicy:PerAttemptTimeout cannot
        // prematurely abort cold VRAM model loading governed by HttpClient.Timeout.
        return new RetryPolicyOptions
        {
            MaxRetries = baseOptions.MaxRetries,
            BaseDelay = baseOptions.BaseDelay,
            MaxDelay = baseOptions.MaxDelay,
            MaxRetryAfterDelay = baseOptions.MaxRetryAfterDelay,
            MaxRetryDuration = baseOptions.MaxRetryDuration,
            MaxTimeoutRetries = baseOptions.MaxTimeoutRetries,
            PerAttemptTimeout = null,
            OnRetry = baseOptions.OnRetry,
            OnRetryAsync = baseOptions.OnRetryAsync
        };
    }
}
