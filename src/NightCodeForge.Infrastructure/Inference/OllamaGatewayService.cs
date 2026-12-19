using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Gateway to a standalone Ollama daemon (single host, no router): the fleet is the single configured
/// host, and VRAM is reclaimed by unloading the resident models (<c>keep_alive: 0</c>).
/// </summary>
public sealed class OllamaGatewayService : OllamaGatewayServiceBase
{
    private const int UnloadKeepAlive = 0;

    public OllamaGatewayService(
        HttpClient httpClient,
        IOptionsMonitor<LlmEndpointOptions> options,
        ILlmContextWindowCache contextWindowCache,
        ILogger<OllamaGatewayService> logger)
        : base(httpClient, options, contextWindowCache, logger)
    {
    }

    public override LlmProviderType ProviderType => LlmProviderType.Ollama;

    protected override bool TryResolveCachedContextWindow(string normalizedModelName, out int tokens)
    {
        if (!ContextWindowCache.TryGetContextWindowDetails(normalizedModelName, out tokens, out var architecturalTokens, out var appliedCeilingTokens))
        {
            return false;
        }

        if (architecturalTokens is { } archTokens && archTokens > 0)
        {
            var currentCeiling = ResolveConfiguredContextCeiling();
            if (appliedCeilingTokens != currentCeiling)
            {
                tokens = Math.Min(archTokens, currentCeiling);
                ContextWindowCache.SetArchitecturalContextWindow(normalizedModelName, tokens, archTokens, currentCeiling);
            }
        }

        return tokens > 0;
    }

    internal override int? ResolveEffectiveShowContextWindow(OllamaShowParser.OllamaShowContextWindow showContextWindow)
    {
        if (showContextWindow.ExplicitNumCtx is { } explicitNumCtx && explicitNumCtx > 0)
        {
            return explicitNumCtx;
        }

        if (showContextWindow.ArchitecturalContextLength is { } archTokens && archTokens > 0)
        {
            return Math.Min(archTokens, ResolveConfiguredContextCeiling());
        }

        return null;
    }

    internal override void CacheResolvedShowContextWindow(string normalizedModelName, OllamaShowParser.OllamaShowContextWindow showContextWindow)
    {
        if (showContextWindow.ExplicitNumCtx is { } explicitNumCtx && explicitNumCtx > 0)
        {
            ContextWindowCache.SetContextWindow(normalizedModelName, explicitNumCtx);
            return;
        }

        if (showContextWindow.ArchitecturalContextLength is { } archTokens && archTokens > 0)
        {
            var ceiling = ResolveConfiguredContextCeiling();
            var effective = Math.Min(archTokens, ceiling);
            ContextWindowCache.SetArchitecturalContextWindow(normalizedModelName, effective, archTokens, ceiling);
        }
    }

    private int ResolveConfiguredContextCeiling() =>
        EndpointOptions.ContextWindowTokens > 0
            ? EndpointOptions.ContextWindowTokens
            : LlmEndpointOptions.DefaultContextWindowTokens;

    public override async Task<GatewayStatusReport> GetGatewayStatusAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var version = await TryGetOllamaVersionAsync(cancellationToken);
        stopwatch.Stop();

        if (version is null)
        {
            return new GatewayStatusReport(false, ProviderType, BaseUrl, string.Empty, [BuildHostTarget(online: false, latencyMs: null, activeModel: null)]);
        }

        var resident = await GetResidentModelsAsync(cancellationToken);
        var target = BuildHostTarget(online: true, stopwatch.ElapsedMilliseconds, resident.FirstOrDefault()?.Name);
        return new GatewayStatusReport(true, ProviderType, BaseUrl, version, [target]);
    }

    /// <summary>The daemon is the only target: <paramref name="targetName"/> is irrelevant and all resident models are unloaded.</summary>
    public override async Task<bool> ReclaimVramAsync(string? targetName, CancellationToken cancellationToken = default)
    {
        var version = await TryGetOllamaVersionAsync(cancellationToken);
        if (version is null)
        {
            Logger.LogWarning("Cannot reclaim VRAM: Ollama daemon is unreachable at {BaseAddress}.", BaseUrl);
            return false;
        }

        var resident = await GetResidentModelsAsync(cancellationToken);
        var allUnloaded = true;

        foreach (var model in resident)
        {
            try
            {
                using var response = await Http.PostAsJsonAsync(
                    BuildRequestUri(OllamaApiPaths.Generate),
                    new { model = model.Name, keep_alive = UnloadKeepAlive },
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    Logger.LogWarning("Failed to unload '{Model}' (HTTP {Status}).", model.Name, (int)response.StatusCode);
                    allUnloaded = false;
                }
            }
            catch (HttpRequestException ex)
            {
                Logger.LogWarning(ex, "Failed to unload '{Model}' from {BaseAddress}.", model.Name, BaseUrl);
                allUnloaded = false;
            }
        }

        return allUnloaded;
    }

    private FleetTargetStatus BuildHostTarget(bool online, long? latencyMs, string? activeModel) => new(
        Name: new Uri(BaseUrl).Authority,
        Url: BaseUrl,
        Enabled: true,
        Liveness: online ? FleetLiveness.Online : FleetLiveness.Offline,
        LatencyMs: online ? latencyMs : null,
        Hardware: new FleetTargetHardware(
            HardwareHint: null,
            GpuVendor: FleetTargetHardware.UnknownGpuVendor,
            Devices: [],
            MaxVramMB: null,
            MaxParallel: null),
        Execution: new FleetTargetExecution(
            InFlightRequests: 0,
            ActiveModel: activeModel,
            ContextAllocation: null));
}
