namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Manages persisted <c>mdfetch</c> safety configuration and enforces opt-in URL whitelist and always-on SSRF rules.
/// </summary>
/// <remarks>
/// <see cref="EvaluateUrl"/>, <see cref="EvaluateUrlAsync"/>, and <see cref="IsUrlAllowedAsync"/> perform syntactic
/// and literal-IP pre-filtering only and do not perform DNS resolution. Any caller that fetches a URL MUST resolve
/// hostnames, validate the resolved IP addresses against the same SSRF/CIDR/private-IP rules, and re-validate every
/// redirect target to prevent DNS-rebinding and wildcard-DNS SSRF bypasses.
/// </remarks>
public interface IMarkdownFetchSafetyService
{
    Task<MarkdownFetchSafetyConfig> GetConfigAsync(CancellationToken ct = default);
    Task SaveConfigAsync(MarkdownFetchSafetyConfig config, CancellationToken ct = default);
    /// <summary>
    /// Syntactic and literal-IP pre-filter only; does not perform DNS resolution.
    /// Callers fetching URLs must validate resolved IPs and re-check on redirects.
    /// </summary>
    Task<bool> IsUrlAllowedAsync(string url, CancellationToken ct = default);
    /// <summary>
    /// Evaluates a URL against the persisted configuration using syntactic and literal-IP checks only.
    /// Does not perform DNS resolution; callers fetching URLs must validate resolved IPs and re-check on redirects
    /// to prevent DNS-rebinding and wildcard-DNS SSRF.
    /// </summary>
    Task<MarkdownFetchUrlEvaluationResult> EvaluateUrlAsync(string url, CancellationToken ct = default);
    /// <summary>
    /// Evaluates a URL against <paramref name="config"/> using syntactic and literal-IP checks only.
    /// Does not perform DNS resolution; callers fetching URLs must validate resolved IPs and re-check on redirects
    /// to prevent DNS-rebinding and wildcard-DNS SSRF.
    /// </summary>
    MarkdownFetchUrlEvaluationResult EvaluateUrl(string url, MarkdownFetchSafetyConfig config);
    string GetSafetyConfigFilepath();
    void ValidateConfig(MarkdownFetchSafetyConfig config);
}
