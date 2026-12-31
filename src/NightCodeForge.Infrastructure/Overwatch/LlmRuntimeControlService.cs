using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Overwatch;

/// <summary>
/// Shared LLM runtime introspection and preload service wrapping
/// <see cref="ILlmGatewayService"/>, <see cref="ILlmModelCatalogService"/>,
/// and <see cref="ILlmModelPreloadService"/> with strict URL/secret sanitization.
/// </summary>
public sealed class LlmRuntimeControlService : ILlmRuntimeControlService
{
    private readonly ILlmGatewayService _gatewayService;
    private readonly ILlmModelCatalogService _catalogService;
    private readonly ILlmModelPreloadService _preloadService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<LlmRuntimeControlService> _logger;

    public LlmRuntimeControlService(
        ILlmGatewayService gatewayService,
        ILlmModelCatalogService catalogService,
        ILlmModelPreloadService preloadService,
        ISecretRedactor secretRedactor,
        ILogger<LlmRuntimeControlService> logger)
    {
        _gatewayService = gatewayService ?? throw new ArgumentNullException(nameof(gatewayService));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _preloadService = preloadService ?? throw new ArgumentNullException(nameof(preloadService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<LlmRuntimeStatusReport> GetStatusAsync(CancellationToken cancellationToken)
    {
        string? warning = null;
        GatewayStatusReport status;

        try
        {
            status = await _gatewayService.GetGatewayStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query LLM gateway status.");
            warning = _secretRedactor.Redact($"Failed to query LLM gateway status: {ex.Message}");
            status = new GatewayStatusReport(
                IsConnected: false,
                ProviderType: _gatewayService.ProviderType,
                BaseUrl: string.Empty,
                Version: string.Empty,
                FleetTargets: []);
        }

        IReadOnlyList<ResidentModelInfo> residentModels = [];
        if (status.IsConnected)
        {
            try
            {
                residentModels = await _gatewayService.GetResidentModelsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query resident VRAM models from LLM gateway.");
                var resWarning = _secretRedactor.Redact($"Failed to query resident models: {ex.Message}");
                warning = string.IsNullOrWhiteSpace(warning) ? resWarning : $"{warning}; {resWarning}";
            }
        }

        var nodes = status.FleetTargets
            .Select(t => new LlmFleetNodeSummary(
                Name: t.Name,
                Endpoint: string.IsNullOrWhiteSpace(t.Url) ? null : LlmEndpointSanitizer.Sanitize(t.Url),
                Enabled: t.Enabled,
                Liveness: t.Liveness,
                State: t.State.ToString(),
                LatencyMs: t.LatencyMs,
                GpuVendor: t.Hardware.GpuVendor,
                HardwareHint: t.Hardware.HardwareHint,
                MaxVramMb: t.Hardware.MaxVramMB,
                MaxParallel: t.Hardware.MaxParallel,
                InFlightRequests: t.Execution.InFlightRequests,
                ActiveModel: t.Execution.ActiveModel,
                ContextAllocation: t.Execution.ContextAllocation))
            .ToList();

        var residentEntries = residentModels
            .Select(m => new LlmResidentModelEntry(
                Name: m.Name,
                Model: m.Model,
                SizeBytes: m.Size,
                SizeVramBytes: m.SizeVram,
                VramPercent: m.VramPercentage,
                ExpiresAtUtc: m.ExpiresAt?.ToUniversalTime(),
                Digest: m.Digest))
            .ToList();

        return new LlmRuntimeStatusReport(
            IsConnected: status.IsConnected,
            ProviderType: status.ProviderType.ToString(),
            Endpoint: LlmEndpointSanitizer.Sanitize(status.BaseUrl),
            Version: _secretRedactor.Redact(status.Version) ?? string.Empty,
            IsRouterProxy: status.IsRouterProxy,
            ResidentModels: residentEntries,
            Nodes: nodes,
            DiagnosticWarning: warning);
    }

    public async Task<LlmModelCatalogReport> GetModelsAsync(string? search, CancellationToken cancellationToken)
    {
        var available = await _catalogService.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var filtered = normalizedSearch is null
            ? available
            : available.Where(m =>
                m.ModelId.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayName.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                m.CompanyPrefix.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase)).ToList();

        var entries = filtered
            .Select(m => new LlmModelCatalogEntry(
                ModelId: m.ModelId,
                DisplayName: m.DisplayName,
                ProviderType: m.ProviderType.ToString(),
                Group: m.CompanyPrefix,
                ContextWindowTokens: m.ContextWindowTokens,
                SizeBytes: m.SizeBytes,
                SupportsVision: m.SupportsVision,
                SupportsReasoning: m.SupportsReasoning,
                SupportsTools: m.SupportsTools,
                IsAgentCompatible: m.IsAgentCompatible,
                PromptCostPerMillion: m.PromptCostPerMillion,
                CompletionCostPerMillion: m.CompletionCostPerMillion,
                CachedInputCostPerMillion: m.CachedInputCostPerMillion))
            .ToList();

        return new LlmModelCatalogReport(
            ProviderType: _gatewayService.ProviderType.ToString(),
            Search: normalizedSearch,
            TotalCount: entries.Count,
            Models: entries);
    }

    public async Task<LlmPreloadReport> PreloadModelAsync(
        string modelId,
        int? contextTokens,
        string changedBy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("Model ID is required.", nameof(modelId));
        }

        if (contextTokens.HasValue && contextTokens.Value <= 0)
        {
            throw new ArgumentException("Context tokens must be a positive integer.", nameof(contextTokens));
        }

        var trimmedModel = modelId.Trim();
        var catalog = await _catalogService.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);

        var requiresCatalogMatch = _gatewayService.ProviderType == LlmProviderType.OpenAiCompatible || catalog.Count > 0;
        if (requiresCatalogMatch &&
            !catalog.Any(m => string.Equals(m.ModelId, trimmedModel, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ModelNotFoundException(
                trimmedModel,
                $"Model '{trimmedModel}' was not found in the active {_gatewayService.ProviderType} model catalog/allowlist.");
        }

        var options = contextTokens.HasValue
            ? new ModelPreloadOptions(ContextIntentTokens: contextTokens.Value)
            : null;

        _logger.LogInformation("Triggering LLM preload for model '{ModelId}' (contextTokens={ContextTokens}) requested by {Actor}.",
            trimmedModel, contextTokens, string.IsNullOrWhiteSpace(changedBy) ? AuditActors.System : changedBy);

        var result = await _preloadService.PreloadModelAsync(trimmedModel, options, cancellationToken).ConfigureAwait(false);

        return new LlmPreloadReport(
            Success: result.Success,
            ModelId: result.Model,
            SelectedTarget: result.SelectedTarget,
            ContextTokens: result.ContextIntentTokens ?? contextTokens,
            NumCtx: result.NumCtx,
            KeepAliveSeconds: result.KeepAliveSeconds,
            LoadAccepted: result.LoadAccepted,
            ResidencyConfirmed: result.ResidencyConfirmed,
            DurationMs: result.PreloadDurationMs,
            Reason: result.Reason is null ? null : _secretRedactor.Redact(result.Reason));
    }
}
