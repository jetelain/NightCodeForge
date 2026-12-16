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

    /// <summary>
    /// Returns <see langword="true"/> only when the OllamaRouter endpoint targets loopback
    /// (the local workstation where <c>ollamarouter://</c> desktop protocol links can launch the local app).
    /// </summary>
    public static bool IsLocalRouterEndpoint(string? endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint) && SecurityOptions.IsExplicitLoopbackHttpUrl(endpoint);

    public static string FormatSyncedModelsSummary(MappedRouterRecommendations mapped, int reconciledProfileCount = 0)
    {
        ArgumentNullException.ThrowIfNull(mapped);

        var architect = string.IsNullOrWhiteSpace(mapped.ArchitectModelId) ? "(inherit)" : mapped.ArchitectModelId;
        var coder = string.IsNullOrWhiteSpace(mapped.CoderModelId) ? "(inherit)" : mapped.CoderModelId;
        var defaultModel = string.IsNullOrWhiteSpace(mapped.DefaultModelId) ? "(auto)" : mapped.DefaultModelId;
        var contextText = mapped.ContextWindowTokens.ToString("N0", CultureInfo.InvariantCulture);

        return $"Architect: {architect} | Coder: {coder} | Default: {defaultModel} | Context: {contextText} tokens. Saved to config/config.json.{FormatReconciledProfilesSuffix(reconciledProfileCount)}";
    }

    public static string FormatReconciledProfilesSuffix(int reconciledProfileCount) =>
        reconciledProfileCount switch
        {
            <= 0 => string.Empty,
            1 => " Reconciled 1 agent profile.",
            _ => $" Reconciled {reconciledProfileCount.ToString(CultureInfo.InvariantCulture)} agent profiles."
        };

    public static bool IsOllamaFamily(LlmProviderType providerType) =>
        providerType is LlmProviderType.Ollama or LlmProviderType.OllamaRouter;

    public static GatewayDraftModelSelections ResolveDraftModelsOnProviderChange(
        LlmProviderType previousProvider,
        LlmProviderType nextProvider,
        GatewayDraftModelSelections currentDraft,
        GatewayRuntimeConfigSnapshot? savedSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(currentDraft);

        if (IsOllamaFamily(previousProvider) == IsOllamaFamily(nextProvider))
        {
            return currentDraft;
        }

        if (savedSnapshot != null && IsOllamaFamily(savedSnapshot.ProviderType) == IsOllamaFamily(nextProvider))
        {
            var defaultModel = savedSnapshot.DefaultModelId ?? string.Empty;
            var coderModel = savedSnapshot.CoderModelId ?? string.Empty;
            var architectModel = savedSnapshot.ArchitectModelId ?? string.Empty;
            var differentiate = !string.IsNullOrWhiteSpace(coderModel) || !string.IsNullOrWhiteSpace(architectModel);
            return new GatewayDraftModelSelections(defaultModel, coderModel, architectModel, differentiate);
        }

        return new GatewayDraftModelSelections(
            DefaultModelId: string.Empty,
            CoderModelId: string.Empty,
            ArchitectModelId: string.Empty,
            DifferentiateRoles: false);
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

    public static bool HasRuntimeRestartChanges(
        GatewayRuntimeConfigSnapshot? startup,
        GatewayRuntimeConfigSnapshot? current)
    {
        if (startup is null || current is null)
        {
            return false;
        }

        if (startup.ProviderType != current.ProviderType ||
            startup.MaxConcurrentInferenceTasks != current.MaxConcurrentInferenceTasks ||
            startup.ContextWindowTokens != current.ContextWindowTokens ||
            !string.Equals(startup.DefaultModelId, current.DefaultModelId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(startup.CoderModelId, current.CoderModelId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(startup.ArchitectModelId, current.ArchitectModelId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (current.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            if (!string.Equals(startup.OpenAiEndpoint, current.OpenAiEndpoint, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(startup.OpenAiOrganizationId, current.OpenAiOrganizationId, StringComparison.Ordinal))
            {
                return true;
            }

            return !AreAllowedModelsEqual(startup.AllowedModels, current.AllowedModels);
        }

        return !string.Equals(startup.OllamaEndpoint, current.OllamaEndpoint, StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreAllowedModelsEqual(
        IReadOnlyList<OpenAiAllowedModel> left,
        IReadOnlyList<OpenAiAllowedModel> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.ModelId, b.ModelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) ||
                a.ContextWindowTokens != b.ContextWindowTokens ||
                a.SupportsReasoning != b.SupportsReasoning ||
                a.DefaultThinkingEffort != b.DefaultThinkingEffort ||
                a.PromptCostPerMillion != b.PromptCostPerMillion ||
                a.CompletionCostPerMillion != b.CompletionCostPerMillion ||
                a.CachedInputCostPerMillion != b.CachedInputCostPerMillion ||
                a.SupportsVision != b.SupportsVision)
            {
                return false;
            }
        }

        return true;
    }

    internal static string NormalizeOpenAiEndpointOrRaw(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return string.Empty;
        }

        return ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalized)
            ? normalized
            : endpoint.Trim().TrimEnd('/');
    }

    internal static string NormalizeEndpointOrRaw(string? endpoint)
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

    public static LlmProviderOptions CloneOptionsSnapshot(LlmProviderOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new LlmProviderOptions
        {
            ProviderType = source.ProviderType,
            Endpoint = source.Endpoint,
            RequestTimeoutMinutes = source.RequestTimeoutMinutes,
            MaxConcurrentInferenceTasks = source.MaxConcurrentInferenceTasks,
            ContextWindowTokens = source.ContextWindowTokens,
            StreamIdleTimeoutMinutes = source.StreamIdleTimeoutMinutes,
            DefaultModelId = source.DefaultModelId,
            DefaultThinkingEffort = source.DefaultThinkingEffort,
            ReasoningEffort = source.ReasoningEffort,
            CoderModelId = source.CoderModelId,
            CoderThinkingEffort = source.CoderThinkingEffort,
            ArchitectModelId = source.ArchitectModelId,
            ArchitectThinkingEffort = source.ArchitectThinkingEffort,
            ExpertHarnessId = source.ExpertHarnessId,
            ExpertModelId = source.ExpertModelId,
            ExpertThinkingEffort = source.ExpertThinkingEffort,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = source.OpenAiCompatible?.Endpoint ?? OpenAiCompatibleOptions.DefaultEndpoint,
                OrganizationId = source.OpenAiCompatible?.OrganizationId,
                DefaultDiscoveredContextTokens = source.OpenAiCompatible?.DefaultDiscoveredContextTokens ?? LlmProviderOptions.DefaultContextWindowTokens,
                AllowedModels = source.OpenAiCompatible?.AllowedModels?.Select(m => m == null ? null! : new OpenAiAllowedModel
                {
                    ModelId = m.ModelId,
                    DisplayName = m.DisplayName,
                    ContextWindowTokens = m.ContextWindowTokens,
                    SupportsReasoning = m.SupportsReasoning,
                    DefaultThinkingEffort = m.DefaultThinkingEffort,
                    PromptCostPerMillion = m.PromptCostPerMillion,
                    CompletionCostPerMillion = m.CompletionCostPerMillion,
                    CachedInputCostPerMillion = m.CachedInputCostPerMillion,
                    SupportsVision = m.SupportsVision
                }).ToList() ?? []
            }
        };
    }
}

public sealed record GatewayDraftModelSelections(
    string DefaultModelId,
    string CoderModelId,
    string ArchitectModelId,
    bool DifferentiateRoles);

public sealed record GatewayRuntimeConfigSnapshot(
    LlmProviderType ProviderType,
    int MaxConcurrentInferenceTasks,
    string OllamaEndpoint,
    string OpenAiEndpoint,
    string? OpenAiOrganizationId,
    string? DefaultModelId,
    string? CoderModelId,
    string? ArchitectModelId,
    int ContextWindowTokens,
    IReadOnlyList<OpenAiAllowedModel> AllowedModels)
{
    public static GatewayRuntimeConfigSnapshot FromStartupOptions(
        LlmProviderOptions options,
        LlmProviderType activeProviderType)
    {
        ArgumentNullException.ThrowIfNull(options);

        return new GatewayRuntimeConfigSnapshot(
            ProviderType: activeProviderType,
            MaxConcurrentInferenceTasks: Math.Clamp(
                options.MaxConcurrentInferenceTasks,
                LlmProviderOptions.MinConcurrentInferenceTasks,
                LlmProviderOptions.MaxConcurrentInferenceTasksLimit),
            OllamaEndpoint: OllamaRouterGatewayUiHelper.NormalizeEndpointOrRaw(
                string.IsNullOrWhiteSpace(options.Endpoint) ? LlmProviderOptions.DefaultEndpoint : options.Endpoint),
            OpenAiEndpoint: OllamaRouterGatewayUiHelper.NormalizeOpenAiEndpointOrRaw(
                string.IsNullOrWhiteSpace(options.OpenAiCompatible?.Endpoint) ? OpenAiCompatibleOptions.DefaultEndpoint : options.OpenAiCompatible.Endpoint),
            OpenAiOrganizationId: TrimOrNull(options.OpenAiCompatible?.OrganizationId),
            DefaultModelId: TrimOrNull(options.DefaultModelId),
            CoderModelId: TrimOrNull(options.CoderModelId),
            ArchitectModelId: TrimOrNull(options.ArchitectModelId),
            ContextWindowTokens: options.ContextWindowTokens,
            AllowedModels: SnapshotAllowedModels(options.OpenAiCompatible?.AllowedModels));
    }

    public static GatewayRuntimeConfigSnapshot FromDraft(
        LlmProviderType selectedProvider,
        int maxConcurrentTasks,
        string? ollamaEndpoint,
        string? openAiEndpoint,
        string? openAiOrganizationId,
        string? defaultModelId,
        bool differentiateRoles,
        string? coderModelId,
        string? architectModelId,
        int contextWindowTokens,
        IEnumerable<OpenAiAllowedModel?>? allowedModels)
    {
        return new GatewayRuntimeConfigSnapshot(
            ProviderType: selectedProvider,
            MaxConcurrentInferenceTasks: Math.Clamp(
                maxConcurrentTasks,
                LlmProviderOptions.MinConcurrentInferenceTasks,
                LlmProviderOptions.MaxConcurrentInferenceTasksLimit),
            OllamaEndpoint: OllamaRouterGatewayUiHelper.NormalizeEndpointOrRaw(ollamaEndpoint),
            OpenAiEndpoint: OllamaRouterGatewayUiHelper.NormalizeOpenAiEndpointOrRaw(openAiEndpoint),
            OpenAiOrganizationId: TrimOrNull(openAiOrganizationId),
            DefaultModelId: TrimOrNull(defaultModelId),
            CoderModelId: differentiateRoles ? TrimOrNull(coderModelId) : null,
            ArchitectModelId: differentiateRoles ? TrimOrNull(architectModelId) : null,
            ContextWindowTokens: contextWindowTokens,
            AllowedModels: SnapshotAllowedModels(allowedModels));
    }

    public GatewayRuntimeConfigSnapshot WithSyncedRouterRecommendations(
        MappedRouterRecommendations mapped,
        string? endpointOverride)
    {
        ArgumentNullException.ThrowIfNull(mapped);

        return this with
        {
            ProviderType = LlmProviderType.OllamaRouter,
            OllamaEndpoint = !string.IsNullOrWhiteSpace(endpointOverride)
                ? OllamaRouterGatewayUiHelper.NormalizeEndpointOrRaw(endpointOverride)
                : OllamaRouterGatewayUiHelper.NormalizeEndpointOrRaw(OllamaEndpoint),
            DefaultModelId = TrimOrNull(mapped.DefaultModelId),
            ArchitectModelId = TrimOrNull(mapped.ArchitectModelId),
            CoderModelId = TrimOrNull(mapped.CoderModelId),
            ContextWindowTokens = Math.Max(LlmProviderOptions.DefaultContextWindowTokens, mapped.ContextWindowTokens)
        };
    }

    public GatewayRuntimeConfigSnapshot WithSavedFormSettings(GatewayRuntimeConfigSnapshot draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        return this with
        {
            ProviderType = draft.ProviderType,
            MaxConcurrentInferenceTasks = draft.MaxConcurrentInferenceTasks,
            OllamaEndpoint = draft.ProviderType == LlmProviderType.OpenAiCompatible ? OllamaEndpoint : draft.OllamaEndpoint,
            OpenAiEndpoint = draft.ProviderType == LlmProviderType.OpenAiCompatible ? draft.OpenAiEndpoint : OpenAiEndpoint,
            OpenAiOrganizationId = draft.ProviderType == LlmProviderType.OpenAiCompatible ? draft.OpenAiOrganizationId : OpenAiOrganizationId,
            DefaultModelId = draft.DefaultModelId,
            CoderModelId = draft.CoderModelId,
            ArchitectModelId = draft.ArchitectModelId,
            AllowedModels = draft.ProviderType == LlmProviderType.OpenAiCompatible ? draft.AllowedModels : AllowedModels
        };
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<OpenAiAllowedModel> SnapshotAllowedModels(IEnumerable<OpenAiAllowedModel?>? models)
    {
        if (models is null)
        {
            return [];
        }

        var result = new List<OpenAiAllowedModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            if (model is null || string.IsNullOrWhiteSpace(model.ModelId))
            {
                continue;
            }

            var trimmedId = model.ModelId.Trim();
            if (!seen.Add(trimmedId))
            {
                continue;
            }

            result.Add(new OpenAiAllowedModel
            {
                ModelId = trimmedId,
                DisplayName = string.IsNullOrWhiteSpace(model.DisplayName) ? null : model.DisplayName.Trim(),
                ContextWindowTokens = model.ContextWindowTokens > 0
                    ? model.ContextWindowTokens
                    : LlmProviderOptions.DefaultContextWindowTokens,
                SupportsReasoning = model.SupportsReasoning,
                DefaultThinkingEffort = model.DefaultThinkingEffort,
                PromptCostPerMillion = model.PromptCostPerMillion,
                CompletionCostPerMillion = model.CompletionCostPerMillion,
                CachedInputCostPerMillion = model.CachedInputCostPerMillion,
                SupportsVision = model.SupportsVision
            });
        }

        return result;
    }
}
