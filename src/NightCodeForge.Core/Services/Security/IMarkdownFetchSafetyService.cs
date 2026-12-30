namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Manages persisted <c>mdfetch</c> safety configuration and enforces opt-in URL whitelist and always-on SSRF rules.
/// </summary>
public interface IMarkdownFetchSafetyService
{
    Task<MarkdownFetchSafetyConfig> GetConfigAsync(CancellationToken ct = default);
    Task SaveConfigAsync(MarkdownFetchSafetyConfig config, CancellationToken ct = default);
    Task<bool> IsUrlAllowedAsync(string url, CancellationToken ct = default);
    Task<MarkdownFetchUrlEvaluationResult> EvaluateUrlAsync(string url, CancellationToken ct = default);
    MarkdownFetchUrlEvaluationResult EvaluateUrl(string url, MarkdownFetchSafetyConfig config);
    string GetSafetyConfigFilepath();
    void ValidateConfig(MarkdownFetchSafetyConfig config);
}
