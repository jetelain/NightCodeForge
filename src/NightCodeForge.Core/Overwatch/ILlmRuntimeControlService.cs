using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Overwatch;

/// <summary>
/// Resident GPU VRAM model summary with sanitized metadata.
/// </summary>
public sealed record LlmResidentModelEntry(
    string Name,
    string Model,
    long SizeBytes,
    long SizeVramBytes,
    double VramPercent,
    DateTimeOffset? ExpiresAtUtc,
    string? Digest);

/// <summary>
/// Health and execution summary for an OllamaRouter or standalone Ollama fleet node.
/// </summary>
public sealed record LlmFleetNodeSummary(
    string Name,
    string? Endpoint,
    bool Enabled,
    string Liveness,
    string State,
    long? LatencyMs,
    string GpuVendor,
    string? HardwareHint,
    int? MaxVramMb,
    int? MaxParallel,
    int InFlightRequests,
    string? ActiveModel,
    string? ContextAllocation);

/// <summary>
/// Sanitized LLM gateway runtime status report.
/// </summary>
public sealed record LlmRuntimeStatusReport(
    bool IsConnected,
    string ProviderType,
    string Endpoint,
    string Version,
    bool IsRouterProxy,
    IReadOnlyList<LlmResidentModelEntry> ResidentModels,
    IReadOnlyList<LlmFleetNodeSummary> Nodes,
    string? DiagnosticWarning);

/// <summary>
/// Entry in the live discovered or OpenAI allowlisted model catalog.
/// </summary>
public sealed record LlmModelCatalogEntry(
    string ModelId,
    string DisplayName,
    string ProviderType,
    string Group,
    int? ContextWindowTokens,
    long? SizeBytes,
    bool SupportsVision,
    bool SupportsReasoning,
    bool? SupportsTools,
    bool IsAgentCompatible,
    decimal? PromptCostPerMillion,
    decimal? CompletionCostPerMillion,
    decimal? CachedInputCostPerMillion);

/// <summary>
/// Catalog response returned by <see cref="ILlmRuntimeControlService.GetModelsAsync"/>.
/// </summary>
public sealed record LlmModelCatalogReport(
    string ProviderType,
    string? Search,
    int TotalCount,
    IReadOnlyList<LlmModelCatalogEntry> Models);

/// <summary>
/// Outcome of preloading/warming up an LLM model.
/// </summary>
public sealed record LlmPreloadReport(
    bool Success,
    string ModelId,
    string? SelectedTarget,
    int? ContextTokens,
    int? NumCtx,
    int? KeepAliveSeconds,
    bool? LoadAccepted,
    bool? ResidencyConfirmed,
    long? DurationMs,
    string? Reason);

/// <summary>
/// Strips userinfo credentials and query-string secrets from LLM gateway/node URLs.
/// </summary>
public static class LlmEndpointSanitizer
{
    public static string Sanitize(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return string.Empty;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return trimmed.Split('?', 2)[0];
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };

        var sanitized = builder.Uri.GetLeftPart(UriPartial.Path);
        return sanitized.TrimEnd('/');
    }
}

/// <summary>
/// Cohesive Core contract for sanitized LLM gateway health, VRAM residency, model catalog queries,
/// and validated model preload/warmup triggers.
/// </summary>
public interface ILlmRuntimeControlService
{
    Task<LlmRuntimeStatusReport> GetStatusAsync(CancellationToken cancellationToken);

    Task<LlmModelCatalogReport> GetModelsAsync(string? search, CancellationToken cancellationToken);

    Task<LlmPreloadReport> PreloadModelAsync(
        string modelId,
        int? contextTokens,
        string changedBy,
        CancellationToken cancellationToken);
}
