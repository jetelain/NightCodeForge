using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Behaviour shared by the standalone Ollama and OllamaRouter gateways: resident model query
/// (<c>/api/ps</c>), context window resolution (<c>/api/show</c> fallback) and provider detection.
/// Provider-specific behaviour (status, reclaim, router context metadata) lives in the subclasses;
/// the implementation is chosen once at startup, so nothing here branches on the provider type.
/// </summary>
public abstract class OllamaGatewayServiceBase : ILlmGatewayService
{
    /// <summary>Context window Ollama applies when a model declares none (its documented default <c>num_ctx</c>).</summary>
    public const int OllamaDefaultContextTokens = 4096;

    protected static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    protected static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(5);

    private readonly ILlmContextWindowCache _contextWindowCache;
    private readonly IOptionsMonitor<LlmEndpointOptions> _options;

    protected OllamaGatewayServiceBase(
        HttpClient httpClient,
        IOptionsMonitor<LlmEndpointOptions> options,
        ILlmContextWindowCache contextWindowCache,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        Http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Logger = logger;
        _contextWindowCache = contextWindowCache ?? throw new ArgumentNullException(nameof(contextWindowCache));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        LlmEndpointHttpClient.Configure(httpClient, options);
    }

    protected HttpClient Http { get; }

    protected ILogger Logger { get; }

    protected ILlmContextWindowCache ContextWindowCache => _contextWindowCache;

    protected LlmEndpointOptions EndpointOptions => _options.CurrentValue;

    protected string BaseUrl => LlmEndpointHttpClient.GetCurrentEndpoint(_options, Http);

    protected Uri BuildRequestUri(string relativePath) =>
        LlmEndpointHttpClient.BuildRequestUri(_options, Http, relativePath);

    public abstract LlmProviderType ProviderType { get; }

    public abstract Task<GatewayStatusReport> GetGatewayStatusAsync(CancellationToken cancellationToken = default);

    public abstract Task<bool> ReclaimVramAsync(string? targetName, CancellationToken cancellationToken = default);

    public Task<bool> ReclaimVramAsync(CancellationToken cancellationToken = default) =>
        ReclaimVramAsync(null, cancellationToken);

    public virtual Task<RouterSessionUsage?> GetSessionUsageAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterSessionUsage?>(null);

    public virtual Task<RouterSessionUsage?> GetSessionUsageBaselineAsync(string sessionId, CancellationToken cancellationToken = default) =>
        GetSessionUsageAsync(sessionId, cancellationToken);

    public virtual Task MarkSessionUsageFlushedAsync(string sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task<bool> ReleaseSessionAffinityAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public virtual Task<RouterRecommendationsDto?> GetRecommendationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterRecommendationsDto?>(null);

    public async Task<LlmProviderType?> DetectProviderAsync(CancellationToken cancellationToken = default)
    {
        var info = await TryGetJsonAsync<RouterInfoProbe>(OllamaApiPaths.RouterInfo, ProbeTimeout, cancellationToken);
        if (info is { IsRouter: true })
        {
            return LlmProviderType.OllamaRouter;
        }

        var version = await TryGetJsonAsync<OllamaVersionDto>(OllamaApiPaths.Version, ProbeTimeout, cancellationToken);
        return version is null ? null : LlmProviderType.Ollama;
    }

    public async Task<IReadOnlyList<ResidentModelInfo>> GetResidentModelsAsync(CancellationToken cancellationToken = default)
    {
        var response = await TryGetJsonAsync<OllamaPsResponse>(OllamaApiPaths.Ps, StatusTimeout, cancellationToken);
        if (response?.Models == null || response.Models.Count == 0)
        {
            return Array.Empty<ResidentModelInfo>();
        }

        return response.Models.Select(m => new ResidentModelInfo(
            Name: m.Name ?? m.Model ?? string.Empty,
            Model: m.Model ?? m.Name ?? string.Empty,
            Size: m.Size,
            SizeVram: m.SizeVram,
            ExpiresAt: m.ExpiresAt,
            Digest: m.Digest)).ToList();
    }

    public async Task<int> ResolveContextWindowAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return _options.CurrentValue.ContextWindowTokens;
        }

        var normalizedModelName = modelName.Trim();
        if (TryResolveCachedContextWindow(normalizedModelName, out var cached))
        {
            return cached;
        }

        var providerTokens = await ProbeProviderContextWindowAsync(normalizedModelName, cancellationToken);
        if (providerTokens is { } provTokens && provTokens > 0)
        {
            _contextWindowCache.SetContextWindow(normalizedModelName, provTokens);
            return provTokens;
        }

        var showDetails = await ProbeShowModelDetailsAsync(normalizedModelName, cancellationToken);
        if (showDetails != null)
        {
            _contextWindowCache.SetThinkingCapability(normalizedModelName, showDetails.ThinkingCapability);
            _contextWindowCache.SetVisionCapability(normalizedModelName, showDetails.SupportsVision);
            if (ResolveEffectiveShowContextWindow(showDetails.ContextWindow) is { } tokens && tokens > 0)
            {
                CacheResolvedShowContextWindow(normalizedModelName, showDetails.ContextWindow);
                return tokens;
            }
        }

        // Discovery failed (not cached so a later call can retry): return 0 (unknown) so callers fall back
        // to ModelCapabilityProfile / LlmProviderOptions.ContextWindowTokens instead of shadowing them with 4096.
        Logger.LogWarning("Could not discover the context window of '{Model}'; returning 0 (unknown) to allow configured fallback.", modelName);
        return 0;
    }

    public async Task<ModelThinkingCapability?> ResolveThinkingCapabilityAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        var normalizedModelName = modelName.Trim();
        if (_contextWindowCache.TryGetThinkingCapability(normalizedModelName, out var cached))
        {
            return cached;
        }

        var showDetails = await ProbeShowModelDetailsAsync(normalizedModelName, cancellationToken);
        if (showDetails != null)
        {
            _contextWindowCache.SetThinkingCapability(normalizedModelName, showDetails.ThinkingCapability);
            _contextWindowCache.SetVisionCapability(normalizedModelName, showDetails.SupportsVision);
            await CacheContextWindowIfMissingAsync(normalizedModelName, showDetails.ContextWindow, cancellationToken);
            return showDetails.ThinkingCapability;
        }

        return null;
    }

    public async Task<bool> ResolveVisionCapabilityAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        var normalizedModelName = modelName.Trim();
        if (_contextWindowCache.TryGetVisionCapability(normalizedModelName, out var cached))
        {
            return cached;
        }

        var showDetails = await ProbeShowModelDetailsAsync(normalizedModelName, cancellationToken);
        if (showDetails != null)
        {
            _contextWindowCache.SetThinkingCapability(normalizedModelName, showDetails.ThinkingCapability);
            _contextWindowCache.SetVisionCapability(normalizedModelName, showDetails.SupportsVision);
            await CacheContextWindowIfMissingAsync(normalizedModelName, showDetails.ContextWindow, cancellationToken);
            return showDetails.SupportsVision;
        }

        return false;
    }

    private async Task CacheContextWindowIfMissingAsync(
        string normalizedModelName,
        OllamaShowParser.OllamaShowContextWindow showContextWindow,
        CancellationToken cancellationToken)
    {
        if (TryResolveCachedContextWindow(normalizedModelName, out _))
        {
            return;
        }

        var providerTokens = await ProbeProviderContextWindowAsync(normalizedModelName, cancellationToken);
        if (providerTokens is { } provTokens && provTokens > 0)
        {
            _contextWindowCache.SetContextWindow(normalizedModelName, provTokens);
            return;
        }

        CacheResolvedShowContextWindow(normalizedModelName, showContextWindow);
    }

    protected virtual bool TryResolveCachedContextWindow(string normalizedModelName, out int tokens) =>
        _contextWindowCache.TryGetContextWindow(normalizedModelName, out tokens);

    internal virtual int? ResolveEffectiveShowContextWindow(OllamaShowParser.OllamaShowContextWindow showContextWindow) =>
        showContextWindow.EffectiveContextWindow;

    internal virtual void CacheResolvedShowContextWindow(string normalizedModelName, OllamaShowParser.OllamaShowContextWindow showContextWindow)
    {
        if (ResolveEffectiveShowContextWindow(showContextWindow) is { } tokens && tokens > 0)
        {
            _contextWindowCache.SetContextWindow(normalizedModelName, tokens);
        }
    }

    /// <summary>Provider-specific context window metadata; null falls through to <c>/api/show</c>.</summary>
    protected virtual Task<int?> ProbeProviderContextWindowAsync(string modelName, CancellationToken cancellationToken) =>
        Task.FromResult<int?>(null);

    /// <summary>GET a JSON document; transport/parse failures are logged and yield null (caller cancellation propagates).</summary>
    protected async Task<T?> TryGetJsonAsync<T>(string path, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            using var response = await Http.GetAsync(BuildRequestUri(path), timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                Logger.LogDebug("GET {Path} returned HTTP {Status}", path, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<T>(timeoutCts.Token);
        }
        catch (Exception ex) when (IsRecoverableProbeFailure(ex, cancellationToken))
        {
            Logger.LogDebug(ex, "GET {Path} failed at {BaseAddress}", path, BaseUrl);
            return null;
        }
    }

    protected static bool IsRecoverableProbeFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException;

    private sealed record ShowModelDetails(OllamaShowParser.OllamaShowContextWindow ContextWindow, ModelThinkingCapability ThinkingCapability, bool SupportsVision);

    private async Task<ShowModelDetails?> ProbeShowModelDetailsAsync(string modelName, CancellationToken cancellationToken)
    {
        try
        {
            using var showCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            showCts.CancelAfter(ProbeTimeout);

            using var response = await Http.PostAsJsonAsync(BuildRequestUri(OllamaApiPaths.Show), new { model = modelName }, showCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                Logger.LogDebug("POST {Path} for {Model} returned HTTP {Status}", OllamaApiPaths.Show, modelName, (int)response.StatusCode);
                return null;
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(showCts.Token), cancellationToken: showCts.Token);
            var ctx = OllamaShowParser.ParseContextWindowDetails(document.RootElement);
            var thinking = OllamaShowParser.ParseThinkingCapability(document.RootElement);
            var supportsVision = OllamaShowParser.SupportsVision(document.RootElement);
            return new ShowModelDetails(ctx, thinking, supportsVision);
        }
        catch (Exception ex) when (IsRecoverableProbeFailure(ex, cancellationToken))
        {
            Logger.LogDebug(ex, "POST {Path} failed for {Model}", OllamaApiPaths.Show, modelName);
            return null;
        }
    }

    private sealed class RouterInfoProbe
    {
        [JsonPropertyName("isRouter")]
        public bool IsRouter { get; init; }
    }

    private sealed class OllamaVersionDto
    {
        [JsonPropertyName("version")]
        public string? Version { get; init; }
    }

    private sealed class OllamaPsResponse
    {
        [JsonPropertyName("models")]
        public List<OllamaPsModel>? Models { get; init; }
    }

    private sealed class OllamaPsModel
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("model")]
        public string? Model { get; init; }

        [JsonPropertyName("size")]
        public long Size { get; init; }

        [JsonPropertyName("size_vram")]
        public long SizeVram { get; init; }

        [JsonPropertyName("expires_at")]
        public DateTimeOffset? ExpiresAt { get; init; }

        [JsonPropertyName("digest")]
        public string? Digest { get; init; }
    }

    /// <summary>Version of the Ollama daemon (<c>GET /api/version</c>), or null when unreachable.</summary>
    protected async Task<string?> TryGetOllamaVersionAsync(CancellationToken cancellationToken)
    {
        var dto = await TryGetJsonAsync<OllamaVersionDto>(OllamaApiPaths.Version, StatusTimeout, cancellationToken);
        return dto is null ? null : dto.Version ?? string.Empty;
    }
}
