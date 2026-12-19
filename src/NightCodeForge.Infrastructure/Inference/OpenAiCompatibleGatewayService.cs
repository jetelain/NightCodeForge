using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Dedicated gateway service for OpenAI-compatible LLM endpoints (vLLM, LM Studio, OpenRouter, DeepSeek, OpenAI).
/// GPU VRAM reclamation is a no-op since remote/cloud gateways do not support client-initiated VRAM eviction.
/// Executes bounded HTTP probes for live readiness/provider detection and resolves context windows deterministically.
/// </summary>
public sealed class OpenAiCompatibleGatewayService : ILlmGatewayService
{
    internal static readonly TimeSpan GatewayProbeTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ReadinessCacheTtl = TimeSpan.FromSeconds(30);
    private const string DefaultAuthorityLabel = "openai-compatible";
    private const string ReadinessCacheKeyPrefix = "openai-gw-readiness:";
    private const string ReadinessResetTokenKey = "openai-gw-readiness-reset";

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly IDefaultModelSelector _defaultModelSelector;
    private readonly IOpenAiSessionUsageStore _sessionUsageStore;
    private readonly IApiKeySecretStore _secretStore;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<OpenAiCompatibleGatewayService> _logger;

    public OpenAiCompatibleGatewayService(
        HttpClient httpClient,
        IOptionsMonitor<LlmProviderOptions> options,
        IOpenAiModelAllowlistCache allowlistCache,
        IDefaultModelSelector defaultModelSelector,
        IOpenAiSessionUsageStore sessionUsageStore,
        IApiKeySecretStore secretStore,
        IOptionsMonitor<SecurityOptions> securityOptions,
        IMemoryCache memoryCache,
        ILogger<OpenAiCompatibleGatewayService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _defaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        _sessionUsageStore = sessionUsageStore ?? throw new ArgumentNullException(nameof(sessionUsageStore));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _memoryCache = memoryCache ?? throw new ArgumentNullException(nameof(memoryCache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static void InvalidateReadinessCache(IMemoryCache memoryCache)
    {
        ArgumentNullException.ThrowIfNull(memoryCache);
        if (memoryCache.TryGetValue(ReadinessResetTokenKey, out CancellationTokenSource? cts) && cts != null)
        {
            memoryCache.Remove(ReadinessResetTokenKey);
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by concurrent invalidation.
            }
            // Do not dispose cts synchronously: concurrent TryProbeConfiguredEndpointAsync callers
            // may still pass cts.Token to CancellationChangeToken / MemoryCacheEntryOptions.
        }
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
            effectiveModel = OpenAiModelAllowlistValidator.SelectAutoDefaultModelId(
                currentOptions,
                _allowlistCache,
                _defaultModelSelector);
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
        string? resolvedApiKey = null;
        try
        {
            resolvedApiKey = _secretStore.ResolveEffectiveOpenAiApiKey(normalizedEndpoint);
        }
        catch (SecretStoreException ex)
        {
            _logger.LogWarning(ex, "Failed to resolve OpenAI-compatible API key for {Endpoint} during gateway status check.", normalizedEndpoint);
        }

        var allowsUnauthenticated = PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(uri);
        if (!allowsUnauthenticated && string.IsNullOrWhiteSpace(resolvedApiKey))
        {
            // Public cloud endpoints (e.g. OpenRouter) must not report Ready/Connected without an API key.
            return new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, null);
        }

        var openAi = currentOptions.OpenAiCompatible;
        var airGappedMode = _securityOptions.CurrentValue.AirGappedMode;
        var cacheKey = BuildReadinessCacheKey(normalizedEndpoint, openAi, airGappedMode, resolvedApiKey);
        if (_memoryCache.TryGetValue(cacheKey, out OpenAiGatewayProbeOutcome? cachedOutcome) && cachedOutcome?.ProbeResult != null)
        {
            ApplyProbeOutcomeToAllowlistCache(normalizedEndpoint, cachedOutcome.ProbeResult);
            return cachedOutcome;
        }

        var probeRequest = new OpenAiEndpointProbeRequest(
            Endpoint: normalizedEndpoint,
            ApiKeyOverride: resolvedApiKey,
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
                airGappedMode: airGappedMode,
                cancellationToken).ConfigureAwait(false);

            ApplyProbeOutcomeToAllowlistCache(normalizedEndpoint, probeResult);

            var outcome = new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, probeResult);
            if (probeResult.IsSuccess)
            {
                var resetToken = GetOrCreateResetToken();
                if (!resetToken.IsCancellationRequested)
                {
                    var entryOptions = new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = ReadinessCacheTtl
                    };
                    entryOptions.AddExpirationToken(new CancellationChangeToken(resetToken.Token));
                    _memoryCache.Set(cacheKey, outcome, entryOptions);
                }
            }

            return outcome;
        }
        catch (AirGappedOperationException ex)
        {
            _logger.LogWarning(ex, "Gateway probe blocked by Security:AirGappedMode for {Endpoint}.", normalizedEndpoint);
            return new OpenAiGatewayProbeOutcome(normalizedEndpoint, authority, null);
        }
    }

    private void ApplyProbeOutcomeToAllowlistCache(string configuredEndpoint, EndpointVerificationResult probeResult)
    {
        if (!probeResult.IsSuccess)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(probeResult.ResolvedBaseUrl))
        {
            _allowlistCache.SetResolvedBaseUrl(configuredEndpoint, probeResult.ResolvedBaseUrl);
        }

        if (probeResult.VerifiedModels is { Count: > 0 })
        {
            _allowlistCache.SetDiscoveredModels(probeResult.VerifiedModels);
        }
        else if (probeResult.IsDiscoveryImplemented)
        {
            _allowlistCache.SetDiscoveredModels(Array.Empty<AvailableModelInfo>());
        }
    }

    private CancellationTokenSource GetOrCreateResetToken() =>
        _memoryCache.GetOrCreate(ReadinessResetTokenKey, entry =>
        {
            entry.Priority = CacheItemPriority.NeverRemove;
            return new CancellationTokenSource();
        })!;

    private static string BuildReadinessCacheKey(
        string normalizedEndpoint,
        OpenAiCompatibleOptions? openAi,
        bool airGappedMode,
        string? resolvedApiKey)
    {
        var sb = new StringBuilder();
        sb.Append(normalizedEndpoint).Append('|')
          .Append(openAi?.OrganizationId?.Trim() ?? string.Empty).Append('|')
          .Append(openAi?.DefaultDiscoveredContextTokens ?? LlmProviderOptions.DefaultContextWindowTokens).Append('|')
          .Append(airGappedMode ? '1' : '0').Append('|');

        var allowed = OpenAiModelAllowlistValidator.SnapshotAllowedModels(openAi?.AllowedModels);
        foreach (var m in allowed)
        {
            sb.Append(m.ModelId).Append(',')
              .Append(m.ContextWindowTokens).Append(',')
              .Append(m.SupportsReasoning?.ToString() ?? "auto").Append(',')
              .Append(m.SupportsVision?.ToString() ?? "auto").Append(',')
              .Append(m.PromptCostPerMillion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(';');
        }

        sb.Append('|').Append(ComputeSecretFingerprint(resolvedApiKey));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"{ReadinessCacheKeyPrefix}{Convert.ToHexString(hash)}";
    }

    private static string ComputeSecretFingerprint(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return "none";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret.Trim()));
        return Convert.ToHexString(hash);
    }
}

