using System.Globalization;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Presentation and protocol-URI helpers for <c>OllamaRouterGatewayCard</c> and
/// <c>OllamaRouterClusterMonitor</c>, keeping Razor components free of inline logic.
/// </summary>
public static class OllamaRouterGatewayUiHelper
{
    public const string OpenAppUri = OllamaRouterProtocolUris.OpenApp;
    public const string SetupWizardUri = OllamaRouterProtocolUris.SetupWizard;

    public static string FormatSyncedModelsSummary(MappedRouterRecommendations mapped)
    {
        ArgumentNullException.ThrowIfNull(mapped);

        var architect = string.IsNullOrWhiteSpace(mapped.ArchitectModelId) ? "(inherit)" : mapped.ArchitectModelId;
        var coder = string.IsNullOrWhiteSpace(mapped.CoderModelId) ? "(inherit)" : mapped.CoderModelId;
        var defaultModel = string.IsNullOrWhiteSpace(mapped.DefaultModelId) ? "(auto)" : mapped.DefaultModelId;
        var contextText = mapped.ContextWindowTokens.ToString("N0", CultureInfo.InvariantCulture);

        return $"Architect: {architect} | Coder: {coder} | Default: {defaultModel} | Context: {contextText} tokens. Saved to config/config.json.";
    }

    public static bool RequiresEndpointRestart(string? draftEndpoint, string? configuredEndpoint)
    {
        var draft = NormalizeEndpointOrRaw(draftEndpoint);
        var configured = NormalizeEndpointOrRaw(configuredEndpoint);
        return !string.Equals(draft, configured, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesActiveOpenAiEndpoint(
        LlmProviderType activeProviderType,
        string? activeEffectiveEndpoint,
        string? candidateEndpoint)
    {
        if (activeProviderType != LlmProviderType.OpenAiCompatible)
        {
            return false;
        }

        if (!ApiKeyEndpointNormalizer.TryNormalizeEndpoint(activeEffectiveEndpoint, out var normalizedActive) ||
            !ApiKeyEndpointNormalizer.TryNormalizeEndpoint(candidateEndpoint, out var normalizedCandidate))
        {
            return false;
        }

        return string.Equals(normalizedActive, normalizedCandidate, StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanSyncAllowlistCacheOnProbe(
        LlmProviderType activeProviderType,
        string? activeEffectiveEndpoint,
        string? probedEndpoint,
        IReadOnlyList<OpenAiAllowedModel>? activeAllowedModels,
        IReadOnlyList<OpenAiAllowedModel>? draftAllowedModels)
    {
        if (!MatchesActiveOpenAiEndpoint(activeProviderType, activeEffectiveEndpoint, probedEndpoint))
        {
            return false;
        }

        bool hasActiveManual = activeAllowedModels?.Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)) == true;
        bool hasDraftManual = draftAllowedModels?.Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)) == true;

        // Avoid restricting the live dynamic allowlist cache with an unsaved draft manual list during Test Connection.
        if (!hasActiveManual && hasDraftManual)
        {
            return false;
        }

        return true;
    }

    private static string NormalizeEndpointOrRaw(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return LlmProviderOptions.DefaultEndpoint;
        }

        try
        {
            return OllamaRouterRecommendationMapper.NormalizeEndpoint(endpoint);
        }
        catch (ArgumentException)
        {
            return endpoint.Trim().TrimEnd('/');
        }
    }
}
