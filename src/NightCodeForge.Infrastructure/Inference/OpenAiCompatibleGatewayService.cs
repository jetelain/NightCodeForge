using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Dedicated gateway service for OpenAI-compatible LLM endpoints (vLLM, LM Studio, OpenRouter, DeepSeek, OpenAI).
/// GPU VRAM reclamation is a no-op since remote/cloud gateways do not support client-initiated VRAM eviction.
/// Executes bounded HTTP probes for live readiness/provider detection and resolves context windows deterministically.
/// </summary>
public sealed class OpenAiCompatibleGatewayService : ILlmGatewayService
{
    internal static readonly TimeSpan GatewayProbeTimeout = TimeSpan.FromSeconds(3);
    private const string DefaultAuthorityLabel = "openai-compatible";

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly IDefaultModelSelector _defaultModelSelector;
    private readonly IOpenAiSessionUsageStore _sessionUsageStore;
    private readonly IApiKeySecretStore _secretStore;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly ILogger<OpenAiCompatibleGatewayService> _logger;

    public OpenAiCompatibleGatewayService(
        HttpClient httpClient,
        IOptionsMonitor<LlmProviderOptions> options,
        IOpenAiModelAllowlistCache allowlistCache,
        IDefaultModelSelector defaultModelSelector,
        IOpenAiSessionUsageStore sessionUsageStore,
        IApiKeySecretStore secretStore,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ILogger<OpenAiCompatibleGatewayService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _defaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        _sessionUsageStore = sessionUsageStore ?? throw new ArgumentNullException(nameof(sessionUsageStore));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public LlmProviderType ProviderType => LlmProviderType.OpenAiCompatible;

    public async Task<LlmProviderType?> DetectProviderAsync(CancellationToken cancellationToken = default)
    {
        var probe = await TryProbeConfiguredEndpointAsync(_options.CurrentValue, cancellationToken).ConfigureAwait(false);
        return probe.ProbeResult is { IsSuccess: true } ? LlmProviderType.OpenAiCompatible : null;
    }

    public async Task<GatewayStatusReport> GetGatewayStatusAsync(CancellationToken cancellationToken = default)
    {
        var currentOptions = _options.CurrentValue;
        var stopwatch = Stopwatch.StartNew();
        var probe = await TryProbeConfiguredEndpointAsync(currentOptions, cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        var hasManualAllowedModels = currentOptions.OpenAiCompatible?.AllowedModels?
            .Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)) == true;
        var hasDiscoveredModels = (probe.ProbeResult?.VerifiedModels?.Count ?? 0) > 0;
        var isConnected = probe.ProbeResult is { IsSuccess: true } &&
                          (hasManualAllowedModels || hasDiscoveredModels);

        var reportUrl = !string.IsNullOrWhiteSpace(probe.ProbeResult?.ResolvedBaseUrl)
            ? probe.ProbeResult.ResolvedBaseUrl!
            : probe.NormalizedEndpoint;

        var target = new FleetTargetStatus(
            Name: probe.Authority,
            Url: reportUrl,
            Enabled: true,
            Liveness: isConnected ? FleetLiveness.Online : FleetLiveness.Offline,
            LatencyMs: isConnected ? stopwatch.ElapsedMilliseconds : null,
            Hardware: new FleetTargetHardware(null, "Cloud / External Gateway", [], null, null),
            Execution: new FleetTargetExecution(0, null, null));

        return new GatewayStatusReport(
            IsConnected: isConnected,
            ProviderType: ProviderType,
            BaseUrl: reportUrl,
            Version: "v1",
            FleetTargets: [target]);
    }

    public Task<IReadOnlyList<ResidentModelInfo>> GetResidentModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ResidentModelInfo>>(Array.Empty<ResidentModelInfo>());

    public Task<RouterSessionUsage?> GetSessionUsageAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _sessionUsageStore.GetSessionUsageAsync(sessionId, cancellationToken);

    public Task<RouterSessionUsage?> GetSessionUsageBaselineAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _sessionUsageStore.GetFlushedSessionUsageAsync(sessionId, cancellationToken);

    public Task MarkSessionUsageFlushedAsync(string sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default) =>
        _sessionUsageStore.MarkFlushedAsync(sessionId, flushedUsage, cancellationToken);

    public Task<bool> ReleaseSessionAffinityAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<RouterRecommendationsDto?> GetRecommendationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterRecommendationsDto?>(null);

    public Task<int> ResolveContextWindowAsync(string modelName, CancellationToken cancellationToken = default)
    {
        var currentOptions = _options.CurrentValue;
        string? effectiveModel = null;
        if (!string.IsNullOrWhiteSpace(modelName))
        {
            effectiveModel = modelName.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(currentOptions.DefaultModelId))
        {
            effectiveModel = currentOptions.DefaultModelId.Trim();
        }
        else
        {
            var discovered = _allowlistCache.GetDiscoveredModels();
            var selected = discovered.Count > 0 ? _defaultModelSelector.SelectDefaultModel(discovered) : null;
            if (selected != null && !string.IsNullOrWhiteSpace(selected.ModelId))
            {
                effectiveModel = selected.ModelId;
            }
            else if (currentOptions.OpenAiCompatible?.AllowedModels is { Count: > 0 } allowed)
            {
                var candidates = allowed
                    .Where(m => !string.IsNullOrWhiteSpace(m?.ModelId))
                    .Select(m => new AvailableModelInfo(
                        ModelId: m.ModelId.Trim(),
                        DisplayName: m.DisplayName ?? m.ModelId.Trim(),
                        ContextWindowTokens: m.ContextWindowTokens,
                        PromptCostPerMillion: m.PromptCostPerMillion,
                        CompletionCostPerMillion: m.CompletionCostPerMillion,
                        CachedInputCostPerMillion: m.CachedInputCostPerMillion))
                    .ToList();
                selected = _defaultModelSelector.SelectDefaultModel(candidates);
                effectiveModel = selected?.ModelId;
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveModel))
        {
            // 1. Manual AllowedModels override
            var manual = currentOptions.OpenAiCompatible?.AllowedModels?
                .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), effectiveModel, StringComparison.OrdinalIgnoreCase));
            if (manual != null && manual.ContextWindowTokens > 0)
            {
                return Task.FromResult(manual.ContextWindowTokens);
            }

            // 2. Discovered cache
            if (_allowlistCache.TryGetModel(effectiveModel, out var discoveredModel) && discoveredModel?.ContextWindowTokens is { } tokens && tokens > 0)
            {
                return Task.FromResult(tokens);
            }
        }

        // 3. Default discovered tokens
        var defaultTokens = currentOptions.OpenAiCompatible?.DefaultDiscoveredContextTokens ?? LlmProviderOptions.DefaultContextWindowTokens;
        return Task.FromResult(defaultTokens > 0 ? defaultTokens : LlmProviderOptions.DefaultContextWindowTokens);
    }

    public Task<ModelThinkingCapability?> ResolveThinkingCapabilityAsync(string modelName, CancellationToken cancellationToken = default) =>
        Task.FromResult<ModelThinkingCapability?>(null);

    public Task<bool> ResolveVisionCapabilityAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return Task.FromResult(false);
        }

        var currentOptions = _options.CurrentValue;
        var effectiveModel = modelName.Trim();

        // 1. ModelProfiles explicit SupportsVision override (longest match)
        var profile = currentOptions.FindModelProfile(effectiveModel);
        if (profile?.SupportsVision is { } profileSupportsVision)
        {
            return Task.FromResult(profileSupportsVision);
        }

        // 2. Manual AllowedModels explicit SupportsVision override
        var manual = currentOptions.OpenAiCompatible?.AllowedModels?
            .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), effectiveModel, StringComparison.OrdinalIgnoreCase));
        if (manual?.SupportsVision is { } allowedSupportsVision)
        {
            return Task.FromResult(allowedSupportsVision);
        }

        // 3. Discovered allowlist cache
        if (_allowlistCache.TryGetModel(effectiveModel, out var discoveredModel) && discoveredModel != null)
        {
            return Task.FromResult(discoveredModel.SupportsVision);
        }

        return Task.FromResult(false);
    }

    public Task<bool> ReclaimVramAsync(CancellationToken cancellationToken = default) =>
        ReclaimVramAsync(null, cancellationToken);

    public Task<bool> ReclaimVramAsync(string? targetName, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("VRAM reclaim invoked for OpenAI-compatible endpoint; operation is a no-op.");
        return Task.FromResult(true);
    }

    private sealed record OpenAiGatewayProbeOutcome(
        string NormalizedEndpoint,
        string Authority,
        EndpointVerificationResult? ProbeResult);

    private async Task<OpenAiGatewayProbeOutcome> TryProbeConfiguredEndpointAsync(
        LlmProviderOptions currentOptions,
        CancellationToken cancellationToken)
    {
        var rawEndpoint = currentOptions.OpenAiCompatible?.Endpoint?.Trim() ?? string.Empty;
        if (!ApiKeyEndpointNormalizer.TryNormalizeEndpoint(rawEndpoint, out var normalizedEndpoint) ||
            !Uri.TryCreate(normalizedEndpoint, UriKind.Absolute, out var uri))
        {
            return new OpenAiGatewayProbeOutcome(rawEndpoint, DefaultAuthorityLabel, null);
        }

        var authority = uri.Authority;
        var allowsUnauthenticated = PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(uri);
        if (!allowsUnauthenticated)
        {
            bool hasApiKey;
            try
            {
                hasApiKey = !string.IsNullOrWhiteSpace(_secretStore.ResolveEffectiveOpenAiApiKey(normalizedEndpoint));
            }
            catch (SecretStoreException ex)
            {
                _logger.LogWarning(ex, "Failed to resolve OpenAI-compatible API key for {Endpoint} during gateway status check.", normalizedEndpoint);
                hasApiKey = false;
            }

            if (!hasApiKey)
            {
                // Public cloud endpoints (e.g. OpenRouter) must not report Ready/Connected without an API key.
                return new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, null);
            }
        }

        var openAi = currentOptions.OpenAiCompatible;
        var probeRequest = new OpenAiEndpointProbeRequest(
            Endpoint: normalizedEndpoint,
            ApiKeyOverride: null,
            OrganizationId: openAi?.OrganizationId,
            AllowedModels: openAi?.AllowedModels,
            DefaultDiscoveredContextTokens: openAi?.DefaultDiscoveredContextTokens ?? LlmProviderOptions.DefaultContextWindowTokens);

        try
        {
            var probeResult = await OpenAiEndpointProbeService.ProbeAsync(
                _httpClient,
                _secretStore,
                _logger,
                probeRequest,
                fallbackBaseAddress: null,
                probeTimeout: GatewayProbeTimeout,
                airGappedMode: _securityOptions.CurrentValue.AirGappedMode,
                cancellationToken).ConfigureAwait(false);

            if (probeResult.IsSuccess)
            {
                if (probeResult.VerifiedModels is { Count: > 0 })
                {
                    _allowlistCache.SetDiscoveredModels(probeResult.VerifiedModels);
                }
                else if (probeResult.IsDiscoveryImplemented)
                {
                    _allowlistCache.SetDiscoveredModels(Array.Empty<AvailableModelInfo>());
                }
            }

            return new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, probeResult);
        }
        catch (AirGappedOperationException ex)
        {
            _logger.LogWarning(ex, "Gateway probe blocked by Security:AirGappedMode for {Endpoint}.", normalizedEndpoint);
            return new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, null);
        }
    }
}

