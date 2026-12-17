using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Model catalog service for OpenAI-compatible inference endpoints (vLLM, LM Studio, OpenRouter, DeepSeek, OpenAI).
/// Probes <c>/api/v1/models</c> (and <c>/v1/models</c>) dynamically using live <see cref="IOptionsMonitor{TOptions}"/>
/// configuration and <see cref="IApiKeySecretStore"/> credentials, falling back to manual model configuration
/// (<see cref="OpenAiCompatibleOptions.AllowedModels"/>) only if discovery is unimplemented (HTTP 404/501).
/// </summary>
public sealed class OpenAiCompatibleModelCatalogService : LlmModelCatalogServiceBase
{
    private readonly IOptionsMonitor<LlmProviderOptions> _providerOptions;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly IApiKeySecretStore _secretStore;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;

    public OpenAiCompatibleModelCatalogService(
        HttpClient httpClient,
        IOptionsMonitor<LlmProviderOptions> providerOptions,
        IOpenAiModelAllowlistCache allowlistCache,
        IDefaultModelSelector defaultModelSelector,
        IApiKeySecretStore secretStore,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ILogger<OpenAiCompatibleModelCatalogService> logger)
        : base(httpClient, providerOptions, defaultModelSelector, logger)
    {
        _providerOptions = providerOptions ?? throw new ArgumentNullException(nameof(providerOptions));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
    }

    protected override LlmProviderType ProviderType => LlmProviderType.OpenAiCompatible;

    protected override string? DefaultModelId => _providerOptions.CurrentValue.DefaultModelId;

    public override async Task<IReadOnlyList<AvailableModelInfo>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        var currentOptions = _providerOptions.CurrentValue;
        try
        {
            var probeResult = await ProbeEndpointAsync(currentOptions, cancellationToken);
            if (probeResult.IsSuccess && probeResult.VerifiedModels != null)
            {
                return probeResult.VerifiedModels;
            }

            return Array.Empty<AvailableModelInfo>();
        }
        catch (Exception ex) when (ex is not AirGappedOperationException && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            Logger.LogWarning(ex, "Failed to query model catalog from OpenAI-compatible endpoint {Endpoint}", currentOptions.EffectiveEndpoint);
            return Array.Empty<AvailableModelInfo>();
        }
    }

    public override async Task<EndpointVerificationResult> VerifyEndpointAsync(CancellationToken cancellationToken = default)
    {
        return await ProbeEndpointAsync(_providerOptions.CurrentValue, cancellationToken);
    }

    public override async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await GetAvailableModelsAsync(cancellationToken);
    }

    private async Task<EndpointVerificationResult> ProbeEndpointAsync(LlmProviderOptions currentOptions, CancellationToken cancellationToken)
    {
        var openAi = currentOptions.OpenAiCompatible;
        var request = new OpenAiEndpointProbeRequest(
            Endpoint: openAi?.Endpoint,
            ApiKeyOverride: null,
            OrganizationId: openAi?.OrganizationId,
            AllowedModels: openAi?.AllowedModels,
            DefaultDiscoveredContextTokens: openAi?.DefaultDiscoveredContextTokens ?? LlmProviderOptions.DefaultContextWindowTokens);

        var result = await OpenAiEndpointProbeService.ProbeAsync(
            HttpClient,
            _secretStore,
            Logger,
            request,
            HttpClient.BaseAddress,
            _securityOptions.CurrentValue.AirGappedMode,
            cancellationToken);

        if (result.IsSuccess)
        {
            var configuredEndpoint = !string.IsNullOrWhiteSpace(openAi?.Endpoint)
                ? openAi.Endpoint
                : HttpClient.BaseAddress?.AbsoluteUri;
            if (!string.IsNullOrWhiteSpace(result.ResolvedBaseUrl) && !string.IsNullOrWhiteSpace(configuredEndpoint))
            {
                _allowlistCache.SetResolvedBaseUrl(configuredEndpoint, result.ResolvedBaseUrl);
            }

            if (result.VerifiedModels is { Count: > 0 })
            {
                _allowlistCache.SetDiscoveredModels(result.VerifiedModels);
            }
        }

        return result;
    }
}
