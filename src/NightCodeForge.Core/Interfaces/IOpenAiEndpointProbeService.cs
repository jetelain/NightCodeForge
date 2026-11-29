using System.Text;
using NightCodeForge.Agents.Inference;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Parameters for probing an OpenAI-compatible endpoint using live or unsaved configuration values.
/// </summary>
public sealed record OpenAiEndpointProbeRequest(
    string? Endpoint,
    string? ApiKeyOverride = null,
    string? OrganizationId = null,
    IReadOnlyList<OpenAiAllowedModel>? AllowedModels = null,
    int DefaultDiscoveredContextTokens = LlmProviderOptions.DefaultContextWindowTokens)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(nameof(Endpoint)).Append(" = ").Append(Endpoint);
        builder.Append(", ").Append(nameof(ApiKeyOverride)).Append(" = ")
            .Append(string.IsNullOrWhiteSpace(ApiKeyOverride) ? "<none>" : "<redacted>");
        builder.Append(", ").Append(nameof(OrganizationId)).Append(" = ").Append(OrganizationId);
        builder.Append(", ").Append(nameof(AllowedModels)).Append(" = ")
            .Append(AllowedModels is null ? "<null>" : $"{AllowedModels.Count} item(s)");
        builder.Append(", ").Append(nameof(DefaultDiscoveredContextTokens)).Append(" = ").Append(DefaultDiscoveredContextTokens);
        return true;
    }
}

/// <summary>
/// Provider-agnostic service that probes an OpenAI-compatible endpoint for connectivity and model discovery
/// regardless of which <see cref="Domain.LlmProviderType"/> is currently active at startup.
/// </summary>
public interface IOpenAiEndpointProbeService
{
    /// <summary>
    /// Probes the target OpenAI-compatible endpoint and returns discovery and verification diagnostics.
    /// </summary>
    Task<EndpointVerificationResult> ProbeEndpointAsync(
        OpenAiEndpointProbeRequest request,
        CancellationToken cancellationToken = default);
}
