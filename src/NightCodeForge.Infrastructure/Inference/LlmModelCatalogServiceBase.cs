using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Shared model-catalog base for LLM providers (Ollama, OllamaRouter, OpenAI-Compatible).
/// Default model selection is resolved polymorphically via <see cref="IDefaultModelSelector"/>.
/// </summary>
public abstract class LlmModelCatalogServiceBase : ILlmModelCatalogService
{
    protected static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private readonly IDefaultModelSelector _defaultModelSelector;
    private readonly IOptionsMonitor<LlmEndpointOptions>? _endpointOptionsMonitor;
    private readonly IOptionsMonitor<LlmProviderOptions>? _providerOptionsMonitor;

    protected LlmModelCatalogServiceBase(
        HttpClient httpClient,
        IOptionsMonitor<LlmEndpointOptions> options,
        IDefaultModelSelector defaultModelSelector,
        ILogger logger)
    {
        HttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        _endpointOptionsMonitor = options ?? throw new ArgumentNullException(nameof(options));
        LlmEndpointHttpClient.Configure(httpClient, options);
    }

    protected LlmModelCatalogServiceBase(
        HttpClient httpClient,
        IOptionsMonitor<LlmProviderOptions> options,
        IDefaultModelSelector defaultModelSelector,
        ILogger logger)
    {
        HttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        _providerOptionsMonitor = options ?? throw new ArgumentNullException(nameof(options));
        var effective = options.CurrentValue.EffectiveEndpoint;
        if (!string.IsNullOrWhiteSpace(effective) &&
            httpClient.BaseAddress == null &&
            Uri.TryCreate(effective.TrimEnd('/') + "/", UriKind.Absolute, out var parsedBaseUri))
        {
            httpClient.BaseAddress = parsedBaseUri;
        }
    }

    protected HttpClient HttpClient { get; }

    protected ILogger Logger { get; }

    protected virtual string? DefaultModelId => _providerOptionsMonitor?.CurrentValue.DefaultModelId ?? _endpointOptionsMonitor?.CurrentValue.DefaultModelId;

    protected string CurrentEndpointDisplay =>
        _endpointOptionsMonitor != null
            ? LlmEndpointHttpClient.GetCurrentEndpoint(_endpointOptionsMonitor, HttpClient)
            : (_providerOptionsMonitor?.CurrentValue.EffectiveEndpoint ?? HttpClient.BaseAddress?.ToString() ?? string.Empty);

    protected Uri BuildEndpointRequestUri(string relativePath)
    {
        if (_endpointOptionsMonitor != null)
        {
            return LlmEndpointHttpClient.BuildRequestUri(_endpointOptionsMonitor, HttpClient, relativePath);
        }

        var endpoint = _providerOptionsMonitor?.CurrentValue.EffectiveEndpoint;
        if (!string.IsNullOrWhiteSpace(endpoint) &&
            Uri.TryCreate(endpoint.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            return new Uri(baseUri, relativePath.TrimStart('/'));
        }

        return new Uri(relativePath.TrimStart('/'), UriKind.Relative);
    }

    protected abstract LlmProviderType ProviderType { get; }

    public abstract Task<IReadOnlyList<AvailableModelInfo>> GetAvailableModelsAsync(CancellationToken cancellationToken = default);

    public virtual async Task<AvailableModelInfo?> GetDefaultModelAsync(CancellationToken cancellationToken = default)
    {
        var models = await GetAvailableModelsAsync(cancellationToken);
        return _defaultModelSelector.SelectDefaultModel(models, DefaultModelId);
    }

    public virtual async Task<EndpointVerificationResult> VerifyEndpointAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await GetAvailableModelsAsync(cancellationToken);
            if (models.Count > 0)
            {
                return new EndpointVerificationResult(
                    IsSuccess: true,
                    IsDiscoveryImplemented: true,
                    DiscoveredCount: models.Count,
                    VerifiedModels: models);
            }

            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: true,
                DiscoveredCount: 0,
                VerifiedModels: [],
                ErrorMessage: $"Failed to discover models from {CurrentEndpointDisplay}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Endpoint verification failed for {BaseAddress}", CurrentEndpointDisplay);
            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                DiscoveredCount: 0,
                ErrorMessage: $"Connection failed: {ex.Message}");
        }
    }

    public virtual Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
