using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="ILlmGatewayService"/> for showcase mode serving cluster targets and resident models
/// from <c>showcase-overlay.json</c> (or synthesizing a healthy connected default) with zero HTTP probing.
/// </summary>
public sealed class ShowcaseLlmGatewayService : ILlmGatewayService
{
    private const string DefaultOllamaVersion = "0.6.8";
    private const string DefaultRouterVersion = "1.4.0";
    private const string DefaultOpenAiVersion = "v1";
    private const long DefaultLatencyMs = 8;

    private readonly IShowcaseOverlayProvider _overlayProvider;
    private readonly IOptions<LlmProviderOptions> _llmOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ShowcaseLlmGatewayService> _logger;

    public ShowcaseLlmGatewayService(
        IShowcaseOverlayProvider overlayProvider,
        IOptions<LlmProviderOptions> llmOptions,
        TimeProvider timeProvider,
        ILogger<ShowcaseLlmGatewayService> logger)
    {
        _overlayProvider = overlayProvider ?? throw new ArgumentNullException(nameof(overlayProvider));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public LlmProviderType ProviderType =>
        _overlayProvider.CurrentOverlay?.Gateway?.ProviderType ?? _llmOptions.Value.ProviderType;

    public Task<LlmProviderType?> DetectProviderAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<LlmProviderType?>(ProviderType);

    public Task<GatewayStatusReport> GetGatewayStatusAsync(CancellationToken cancellationToken = default)
    {
        var gatewayOverlay = _overlayProvider.CurrentOverlay?.Gateway;
        var providerType = ProviderType;
        var baseUrl = !string.IsNullOrWhiteSpace(gatewayOverlay?.BaseUrl)
            ? gatewayOverlay.BaseUrl!
            : (!string.IsNullOrWhiteSpace(_llmOptions.Value.EffectiveEndpoint)
                ? _llmOptions.Value.EffectiveEndpoint
                : LlmProviderOptions.DefaultEndpoint);

        var version = !string.IsNullOrWhiteSpace(gatewayOverlay?.Version)
            ? gatewayOverlay.Version!
            : providerType switch
            {
                LlmProviderType.OllamaRouter => DefaultRouterVersion,
                LlmProviderType.OpenAiCompatible => DefaultOpenAiVersion,
                _ => DefaultOllamaVersion
            };

        var isConnected = gatewayOverlay?.IsConnected ?? true;
        var targets = MapFleetTargets(gatewayOverlay, providerType, baseUrl);

        return Task.FromResult(new GatewayStatusReport(
            IsConnected: isConnected,
            ProviderType: providerType,
            BaseUrl: baseUrl,
            Version: version,
            FleetTargets: targets));
    }

    public Task<IReadOnlyList<ResidentModelInfo>> GetResidentModelsAsync(CancellationToken cancellationToken = default)
    {
        var residentOverlays = _overlayProvider.CurrentOverlay?.Gateway?.ResidentModels;
        if (residentOverlays == null || residentOverlays.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ResidentModelInfo>>(Array.Empty<ResidentModelInfo>());
        }

        var utcNow = _timeProvider.GetUtcNow();
        var mapped = residentOverlays
            .Select(rm => new ResidentModelInfo(
                Name: rm.Name,
                Model: string.IsNullOrWhiteSpace(rm.Model) ? rm.Name : rm.Model,
                Size: rm.Size,
                SizeVram: rm.SizeVram,
                ExpiresAt: ShowcaseTimestampParser.ResolveUtcOffset(rm.ExpiresAt, rm.ExpiresAtOffsetSeconds, utcNow),
                Digest: rm.Digest))
            .ToList();

        return Task.FromResult<IReadOnlyList<ResidentModelInfo>>(mapped);
    }

    public Task<int> ResolveContextWindowAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(modelName))
        {
            var trimmed = modelName.Trim();
            var profile = _llmOptions.Value.FindModelProfile(trimmed);
            if (profile?.ContextWindowTokens is > 0)
            {
                return Task.FromResult(profile.ContextWindowTokens.Value);
            }

            var manual = _llmOptions.Value.OpenAiCompatible?.AllowedModels?
                .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
            if (manual?.ContextWindowTokens > 0)
            {
                return Task.FromResult(manual.ContextWindowTokens);
            }
        }

        var configured = _llmOptions.Value.ContextWindowTokens;
        return Task.FromResult(configured > 0 ? configured : LlmProviderOptions.DefaultContextWindowTokens);
    }

    public Task<ModelThinkingCapability?> ResolveThinkingCapabilityAsync(string modelName, CancellationToken cancellationToken = default) =>
        Task.FromResult<ModelThinkingCapability?>(null);

    public Task<bool> ResolveVisionCapabilityAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return Task.FromResult(false);
        }

        var trimmed = modelName.Trim();
        var profile = _llmOptions.Value.FindModelProfile(trimmed);
        if (profile?.SupportsVision is { } profileSupportsVision)
        {
            return Task.FromResult(profileSupportsVision);
        }

        var manual = _llmOptions.Value.OpenAiCompatible?.AllowedModels?
            .FirstOrDefault(m => string.Equals(m?.ModelId?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        if (manual?.SupportsVision is { } allowedSupportsVision)
        {
            return Task.FromResult(allowedSupportsVision);
        }

        return Task.FromResult(false);
    }

    public Task<bool> ReclaimVramAsync(CancellationToken cancellationToken = default) =>
        ReclaimVramAsync(null, cancellationToken);

    public Task<bool> ReclaimVramAsync(string? targetName, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ReclaimVramAsync in showcase mode (Target: {Target}).", targetName ?? "all");
        return Task.FromResult(false);
    }

    public Task<RouterSessionUsage?> GetSessionUsageAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterSessionUsage?>(null);

    public Task<RouterSessionUsage?> GetSessionUsageBaselineAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterSessionUsage?>(null);

    public Task MarkSessionUsageFlushedAsync(string sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<bool> ReleaseSessionAffinityAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed ReleaseSessionAffinityAsync in showcase mode (SessionId: {SessionId}).", sessionId);
        return Task.FromResult(false);
    }

    public Task<RouterRecommendationsDto?> GetRecommendationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<RouterRecommendationsDto?>(null);

    private IReadOnlyList<FleetTargetStatus> MapFleetTargets(
        ShowcaseGatewayOverlay? gatewayOverlay,
        LlmProviderType providerType,
        string baseUrl)
    {
        if (gatewayOverlay?.FleetTargets is { Count: > 0 } overlayTargets)
        {
            return overlayTargets
                .Select(t => new FleetTargetStatus(
                    Name: t.Name,
                    Url: t.Url ?? baseUrl,
                    Enabled: t.Enabled,
                    Liveness: string.IsNullOrWhiteSpace(t.Liveness) ? FleetLiveness.Online : t.Liveness,
                    LatencyMs: t.LatencyMs,
                    Hardware: new FleetTargetHardware(
                        HardwareHint: t.Hardware?.HardwareHint,
                        GpuVendor: string.IsNullOrWhiteSpace(t.Hardware?.GpuVendor)
                            ? FleetTargetHardware.UnknownGpuVendor
                            : t.Hardware.GpuVendor,
                        Devices: t.Hardware?.Devices ?? Array.Empty<string>(),
                        MaxVramMB: t.Hardware?.MaxVramMB,
                        MaxParallel: t.Hardware?.MaxParallel,
                        SpeedFactor: t.Hardware?.SpeedFactor),
                    Execution: new FleetTargetExecution(
                        InFlightRequests: t.Execution?.InFlightRequests ?? 0,
                        ActiveModel: t.Execution?.ActiveModel,
                        ContextAllocation: t.Execution?.ContextAllocation)))
                .ToList();
        }

        var defaultModel = _llmOptions.Value.DefaultModelId;
        var hostAuthority = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Authority)
            ? uri.Authority
            : "localhost";

        return providerType switch
        {
            LlmProviderType.OpenAiCompatible =>
            [
                new FleetTargetStatus(
                    Name: hostAuthority,
                    Url: baseUrl,
                    Enabled: true,
                    Liveness: FleetLiveness.Online,
                    LatencyMs: DefaultLatencyMs,
                    Hardware: new FleetTargetHardware("Cloud / External", "Cloud / External Gateway", Array.Empty<string>(), null, null),
                    Execution: new FleetTargetExecution(0, defaultModel, null))
            ],
            LlmProviderType.OllamaRouter =>
            [
                new FleetTargetStatus(
                    Name: "local-gpu",
                    Url: baseUrl,
                    Enabled: true,
                    Liveness: FleetLiveness.Online,
                    LatencyMs: DefaultLatencyMs,
                    Hardware: new FleetTargetHardware("Showcase Host", "GPU", Array.Empty<string>(), null, 1),
                    Execution: new FleetTargetExecution(0, defaultModel, null))
            ],
            _ =>
            [
                new FleetTargetStatus(
                    Name: hostAuthority,
                    Url: baseUrl,
                    Enabled: true,
                    Liveness: FleetLiveness.Online,
                    LatencyMs: DefaultLatencyMs,
                    Hardware: new FleetTargetHardware("Standalone Host", "GPU", Array.Empty<string>(), null, 1),
                    Execution: new FleetTargetExecution(0, defaultModel, null))
            ]
        };
    }
}
