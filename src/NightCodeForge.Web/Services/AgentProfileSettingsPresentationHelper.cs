using System.Globalization;
using System.Text;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

public enum AgentProfileRoleSection
{
    Pipeline,
    PrePipelineAndInteractive
}

public sealed record OrderedAgentProfileItem(
    AgentProfile Profile,
    AgentProfileRoleSection Section,
    int StepNumber,
    string BaseStageId,
    string JumpLabel,
    string AnchorId);

public sealed record OrderedAgentProfileSections(
    IReadOnlyList<OrderedAgentProfileItem> PipelineRoles,
    IReadOnlyList<OrderedAgentProfileItem> PrePipelineRoles,
    IReadOnlyList<OrderedAgentProfileItem> AllOrdered);

public sealed record ProfileTierViewState(
    TaskDifficulty Difficulty,
    bool IsBaseline,
    bool HasExplicitOverride,
    TaskDifficulty? InheritedFromTier,
    string InheritedSourceLabel,
    string HarnessId,
    bool IsAcp,
    string ModelName,
    ThinkingEffort ThinkingEffort,
    int? ThinkingTokenBudget,
    OllamaRoutingTarget RoutingTarget,
    int? ContextWindowTokens,
    string SummaryText);

public sealed record TierHarnessSummary(
    bool HasAnyAcp,
    bool HasAnyCrucible,
    bool AllAcp);

public sealed record ProfileDrawerSummary(
    string TurnsLabel,
    string TemperatureLabel,
    string SecurityTierLabel,
    string OptimizationsLabel,
    bool IsSecurityLockedByAcp,
    bool IsMixedHarness,
    bool IsAllAcp);

/// <summary>
/// Presentation, lifecycle ordering, per-role difficulty tier resolution/editing,
/// drawer summaries, dirty-state tracking, and save normalization for <c>AgentProfilesTab</c>.
/// Keeps Razor components free of domain mapping and state comparison logic.
/// </summary>
public static class AgentProfileSettingsPresentationHelper
{
    public const string PipelineSectionTitle = "Task Execution Pipeline Roles";
    public const string PrePipelineSectionTitle = "Pre-Pipeline & Interactive Roles";
    public const string ScrollToElementJsFunction = "NightCodeForge.scrollToElement";

    private static readonly Dictionary<string, int> PipelineStageOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        [StandardStageIds.TaskReview] = 0,
        [StandardStageIds.Implementation] = 1,
        [StandardStageIds.CodeReviewAndFix] = 2
    };

    private static readonly Dictionary<string, int> PrePipelineStageOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        [StandardStageIds.Triage] = 0,
        [StandardStageIds.Ideation] = 1
    };

    public static OrderedAgentProfileSections OrderProfilesByLifecycle(IEnumerable<AgentProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var validProfiles = profiles.Where(p => p != null).ToList();

        var pipelineSorted = validProfiles
            .Where(p => AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(p.Id))
            .Select(p => (Profile: p, BaseStageId: AgentProfileAcpPresentationHelper.ExtractBaseStageId(p.Id)))
            .OrderBy(x => PipelineStageOrder.TryGetValue(x.BaseStageId, out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x.BaseStageId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Profile.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var prePipelineSorted = validProfiles
            .Where(p => !AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(p.Id))
            .Select(p => (Profile: p, BaseStageId: AgentProfileAcpPresentationHelper.ExtractBaseStageId(p.Id)))
            .OrderBy(x => PrePipelineStageOrder.TryGetValue(x.BaseStageId, out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x.BaseStageId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Profile.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pipelineItems = new List<OrderedAgentProfileItem>(pipelineSorted.Count);
        var prePipelineItems = new List<OrderedAgentProfileItem>(prePipelineSorted.Count);
        var allOrdered = new List<OrderedAgentProfileItem>(validProfiles.Count);

        var step = 1;
        foreach (var entry in pipelineSorted)
        {
            var item = new OrderedAgentProfileItem(
                entry.Profile,
                AgentProfileRoleSection.Pipeline,
                step++,
                entry.BaseStageId,
                GetJumpLabel(entry.BaseStageId, entry.Profile.Name),
                BuildAnchorId(entry.Profile.Id));
            pipelineItems.Add(item);
            allOrdered.Add(item);
        }

        foreach (var entry in prePipelineSorted)
        {
            var item = new OrderedAgentProfileItem(
                entry.Profile,
                AgentProfileRoleSection.PrePipelineAndInteractive,
                step++,
                entry.BaseStageId,
                GetJumpLabel(entry.BaseStageId, entry.Profile.Name),
                BuildAnchorId(entry.Profile.Id));
            prePipelineItems.Add(item);
            allOrdered.Add(item);
        }

        return new OrderedAgentProfileSections(pipelineItems, prePipelineItems, allOrdered);
    }

    public static string GetJumpLabel(string baseStageId, string? fallbackName)
    {
        if (string.Equals(baseStageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase))
        {
            return "Task Review";
        }

        if (string.Equals(baseStageId, StandardStageIds.Implementation, StringComparison.OrdinalIgnoreCase))
        {
            return "Implementation";
        }

        if (string.Equals(baseStageId, StandardStageIds.CodeReviewAndFix, StringComparison.OrdinalIgnoreCase))
        {
            return "Code Review & Fix";
        }

        if (string.Equals(baseStageId, StandardStageIds.Triage, StringComparison.OrdinalIgnoreCase))
        {
            return "Intake Triage";
        }

        if (string.Equals(baseStageId, StandardStageIds.Ideation, StringComparison.OrdinalIgnoreCase))
        {
            return "Ideation";
        }

        return !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : baseStageId;
    }

    public static string BuildAnchorId(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return "profile-card-unknown";
        }

        var sb = new StringBuilder("profile-card-", profileId.Length + 16);
        foreach (var ch in profileId)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-');
        }

        return sb.ToString();
    }

    public static string BuildJumpHref(string? currentUri, string anchorId)
    {
        if (string.IsNullOrWhiteSpace(anchorId))
        {
            return "#";
        }

        var trimmedAnchor = anchorId.Trim();
        var trimmedUri = currentUri?.Trim();
        if (string.IsNullOrEmpty(trimmedUri))
        {
            return $"#{trimmedAnchor}";
        }

        if (Uri.TryCreate(trimmedUri, UriKind.Absolute, out var absoluteUri))
        {
            if (string.Equals(absoluteUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(absoluteUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return $"{absoluteUri.PathAndQuery}#{trimmedAnchor}";
            }

            if (!(trimmedUri.StartsWith('/') && !trimmedUri.StartsWith("//", StringComparison.Ordinal)))
            {
                return $"#{trimmedAnchor}";
            }
        }

        if (trimmedUri.StartsWith("//", StringComparison.Ordinal))
        {
            return $"#{trimmedAnchor}";
        }

        var hashIdx = trimmedUri.IndexOf('#');
        var basePath = hashIdx >= 0 ? trimmedUri[..hashIdx] : trimmedUri;
        return $"{basePath}#{trimmedAnchor}";
    }

    public static void ApplyDiscoveredContextWindowIfUnchanged(
        AgentProfile profile,
        TaskDifficulty difficulty,
        string expectedModelName,
        IReadOnlyDictionary<string, int> discoveredContextWindows)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(discoveredContextWindows);

        if (string.IsNullOrWhiteSpace(expectedModelName))
        {
            return;
        }

        var normalizedExpected = expectedModelName.Trim();
        if (!discoveredContextWindows.TryGetValue(normalizedExpected, out var ctxTokens) || ctxTokens <= 0)
        {
            return;
        }

        if (difficulty == TaskDifficulty.Standard)
        {
            if (!AgentProfileAcpPresentationHelper.IsAcpProfile(profile) &&
                string.Equals(profile.ModelName?.Trim(), normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                profile.ContextWindowTokens = ctxTokens;
            }

            return;
        }

        if (profile.DifficultyOverrides != null &&
            profile.DifficultyOverrides.TryGetValue(difficulty, out var ov) &&
            ov != null)
        {
            var effectiveHarness = string.IsNullOrWhiteSpace(ov.HarnessId) ? profile.HarnessId : ov.HarnessId;
            if (!string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ov.ModelName?.Trim(), normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                ov.ContextWindowTokens = ctxTokens;
            }
        }
    }

    public static IReadOnlyList<ProfileTierViewState> BuildTierViewStates(
        AgentProfile profile,
        LlmProviderType providerType)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var result = new List<ProfileTierViewState>(TaskDifficultyPresentationHelper.AllDifficulties.Count);
        foreach (var difficulty in TaskDifficultyPresentationHelper.AllDifficulties)
        {
            var isBaseline = difficulty == TaskDifficulty.Standard;
            DifficultyStageOverride? explicitOverride = null;
            var hasExplicit = !isBaseline &&
                              profile.DifficultyOverrides != null &&
                              profile.DifficultyOverrides.TryGetValue(difficulty, out explicitOverride) &&
                              explicitOverride != null;

            string effectiveHarness;
            string effectiveModel;
            ThinkingEffort effectiveEffort;
            int? effectiveBudget;
            OllamaRoutingTarget effectiveRouting;
            int? effectiveContextWindow;

            if (isBaseline)
            {
                effectiveHarness = NormalizeHarnessId(profile.HarnessId);
                effectiveModel = profile.ModelName ?? string.Empty;
                effectiveEffort = profile.ThinkingEffort;
                effectiveBudget = profile.ThinkingTokenBudget;
                effectiveRouting = profile.RoutingTarget;
                effectiveContextWindow = profile.ContextWindowTokens;
            }
            else if (hasExplicit && explicitOverride != null)
            {
                effectiveHarness = NormalizeHarnessId(
                    string.IsNullOrWhiteSpace(explicitOverride.HarnessId) ? profile.HarnessId : explicitOverride.HarnessId);
                effectiveModel = explicitOverride.ModelName ?? string.Empty;
                effectiveEffort = explicitOverride.ThinkingEffort;
                effectiveBudget = explicitOverride.ThinkingTokenBudget;
                effectiveRouting = explicitOverride.RoutingTarget;
                effectiveContextWindow = explicitOverride.ContextWindowTokens;
            }
            else
            {
                var resolved = profile.ResolveForDifficulty(difficulty);
                effectiveHarness = NormalizeHarnessId(resolved.HarnessId);
                effectiveModel = resolved.ModelName ?? string.Empty;
                effectiveEffort = resolved.ThinkingEffort;
                effectiveBudget = resolved.ThinkingTokenBudget;
                effectiveRouting = resolved.RoutingTarget;
                effectiveContextWindow = resolved.ContextWindowTokens;
            }

            var isAcp = string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase);

            TaskDifficulty? inheritedFrom = null;
            var inheritedSourceLabel = string.Empty;
            if (!isBaseline && !hasExplicit)
            {
                var difficultIsConfigured = difficulty == TaskDifficulty.Expert &&
                                            profile.DifficultyOverrides != null &&
                                            profile.DifficultyOverrides.TryGetValue(TaskDifficulty.Difficult, out var diffOv) &&
                                            diffOv != null &&
                                            !string.IsNullOrWhiteSpace(diffOv.ModelName);

                inheritedFrom = difficultIsConfigured ? TaskDifficulty.Difficult : TaskDifficulty.Standard;
                inheritedSourceLabel = difficultIsConfigured ? "Same as Difficult" : "Same as Standard";
            }

            var summaryText = FormatTierSummaryText(
                isAcp,
                effectiveModel,
                effectiveEffort,
                effectiveBudget,
                effectiveRouting,
                providerType);

            result.Add(new ProfileTierViewState(
                Difficulty: difficulty,
                IsBaseline: isBaseline,
                HasExplicitOverride: hasExplicit,
                InheritedFromTier: inheritedFrom,
                InheritedSourceLabel: inheritedSourceLabel,
                HarnessId: effectiveHarness,
                IsAcp: isAcp,
                ModelName: effectiveModel,
                ThinkingEffort: effectiveEffort,
                ThinkingTokenBudget: effectiveBudget,
                RoutingTarget: effectiveRouting,
                ContextWindowTokens: effectiveContextWindow,
                SummaryText: summaryText));
        }

        return result;
    }

    public static int GetActiveOverrideCount(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id) ||
            profile.DifficultyOverrides == null ||
            profile.DifficultyOverrides.Count == 0)
        {
            return 0;
        }

        var count = 0;
        if (profile.DifficultyOverrides.TryGetValue(TaskDifficulty.Difficult, out var diffOv) && diffOv != null)
        {
            count++;
        }

        if (profile.DifficultyOverrides.TryGetValue(TaskDifficulty.Expert, out var expOv) && expOv != null)
        {
            count++;
        }

        return count;
    }

    public static void CustomizeTier(
        AgentProfile profile,
        TaskDifficulty difficulty,
        AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (difficulty == TaskDifficulty.Standard ||
            !AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return;
        }

        var resolved = profile.ResolveForDifficulty(difficulty);
        var normalizedHarness = NormalizeHarnessId(resolved.HarnessId);
        var isAcp = string.Equals(normalizedHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase);

        profile.DifficultyOverrides ??= new Dictionary<TaskDifficulty, DifficultyStageOverride>();
        profile.DifficultyOverrides[difficulty] = new DifficultyStageOverride
        {
            HarnessId = normalizedHarness,
            ModelName = string.IsNullOrWhiteSpace(resolved.ModelName) ? string.Empty : resolved.ModelName.Trim(),
            ThinkingEffort = isAcp
                ? AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(acpStatus, resolved.ModelName, resolved.ThinkingEffort)
                : resolved.ThinkingEffort,
            ThinkingTokenBudget = isAcp ? null : resolved.ThinkingTokenBudget,
            RoutingTarget = isAcp ? OllamaRoutingTarget.Auto : resolved.RoutingTarget,
            ContextWindowTokens = isAcp ? null : resolved.ContextWindowTokens,
            HarnessConfigurationJson = resolved.HarnessConfigurationJson
        };

        EnforceHarnessInvariants(profile);
    }

    public static void InheritTier(AgentProfile profile, TaskDifficulty difficulty)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (difficulty == TaskDifficulty.Standard || profile.DifficultyOverrides == null)
        {
            return;
        }

        profile.DifficultyOverrides.Remove(difficulty);
        if (profile.DifficultyOverrides.Count == 0)
        {
            profile.DifficultyOverrides = null;
        }

        EnforceHarnessInvariants(profile);
    }

    public static void ApplyTierHarnessChange(
        AgentProfile profile,
        TaskDifficulty difficulty,
        string? selectedHarnessId,
        string? fallbackCrucibleModel,
        LlmProviderType providerType,
        IReadOnlyDictionary<string, int> discoveredContextWindows,
        AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(discoveredContextWindows);

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            profile.HarnessId = StandardHarnessIds.Crucible;
            return;
        }

        if (difficulty == TaskDifficulty.Standard)
        {
            AgentProfileAcpPresentationHelper.ApplyHarnessChange(profile, selectedHarnessId, acpStatus, fallbackCrucibleModel);
            var isStdAcp = AgentProfileAcpPresentationHelper.IsAcpProfile(profile);
            if (isStdAcp || providerType != LlmProviderType.OllamaRouter)
            {
                profile.RoutingTarget = OllamaRoutingTarget.Auto;
            }

            if (!isStdAcp)
            {
                profile.ContextWindowTokens = !string.IsNullOrWhiteSpace(profile.ModelName) &&
                                              discoveredContextWindows.TryGetValue(profile.ModelName, out var stdTokens) &&
                                              stdTokens > 0
                    ? stdTokens
                    : null;
            }

            EnforceHarnessInvariants(profile);
            return;
        }

        var ov = EnsureOverride(profile, difficulty, acpStatus);
        var normalizedHarness = NormalizeHarnessId(selectedHarnessId);
        var harnessChanged = !string.Equals(ov.HarnessId, normalizedHarness, StringComparison.OrdinalIgnoreCase);
        ov.HarnessId = normalizedHarness;

        var acpModels = AgentProfileAcpPresentationHelper.GetEffectiveAcpModels(acpStatus);
        if (normalizedHarness == StandardHarnessIds.Acp)
        {
            if (string.IsNullOrWhiteSpace(ov.ModelName) ||
                !acpModels.Any(m => string.Equals(m.ModelId, ov.ModelName, StringComparison.OrdinalIgnoreCase)))
            {
                ov.ModelName = acpModels[0].ModelId;
            }

            ov.RoutingTarget = OllamaRoutingTarget.Auto;
            ov.ThinkingTokenBudget = null;
            ov.ContextWindowTokens = null;
            ov.ThinkingEffort = AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(acpStatus, ov.ModelName, ov.ThinkingEffort);
        }
        else
        {
            if (acpModels.Any(m => string.Equals(m.ModelId, ov.ModelName, StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(fallbackCrucibleModel))
            {
                ov.ModelName = fallbackCrucibleModel;
                ov.ContextWindowTokens = null;
            }
            else if (harnessChanged)
            {
                ov.ContextWindowTokens = null;
            }

            if (providerType != LlmProviderType.OllamaRouter)
            {
                ov.RoutingTarget = OllamaRoutingTarget.Auto;
            }

            if (!string.IsNullOrWhiteSpace(ov.ModelName) &&
                discoveredContextWindows.TryGetValue(ov.ModelName, out var ovTokens) &&
                ovTokens > 0)
            {
                ov.ContextWindowTokens = ovTokens;
            }
        }

        EnforceHarnessInvariants(profile);
    }

    public static void ApplyTierModelChange(
        AgentProfile profile,
        TaskDifficulty difficulty,
        string? modelName,
        IReadOnlyDictionary<string, int> discoveredContextWindows,
        AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(discoveredContextWindows);

        var updatedModel = modelName?.Trim() ?? string.Empty;

        if (difficulty == TaskDifficulty.Standard)
        {
            profile.ModelName = updatedModel;
            profile.ContextWindowTokens = null;

            if (AgentProfileAcpPresentationHelper.IsAcpProfile(profile))
            {
                AgentProfileAcpPresentationHelper.NormalizeAcpProfileSettings(profile, acpStatus);
            }
            else if (!string.IsNullOrWhiteSpace(profile.ModelName) &&
                     discoveredContextWindows.TryGetValue(profile.ModelName, out var ctxTokens) &&
                     ctxTokens > 0)
            {
                profile.ContextWindowTokens = ctxTokens;
            }

            EnforceHarnessInvariants(profile);
            return;
        }

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return;
        }

        var ov = EnsureOverride(profile, difficulty, acpStatus);
        ov.ModelName = updatedModel;
        ov.ContextWindowTokens = null;

        if (string.Equals(ov.HarnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase))
        {
            ov.ThinkingTokenBudget = null;
            ov.RoutingTarget = OllamaRoutingTarget.Auto;
            ov.ThinkingEffort = AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(acpStatus, ov.ModelName, ov.ThinkingEffort);
        }
        else if (!string.IsNullOrWhiteSpace(ov.ModelName) &&
                 discoveredContextWindows.TryGetValue(ov.ModelName, out var ctxTokens) &&
                 ctxTokens > 0)
        {
            ov.ContextWindowTokens = ctxTokens;
        }

        EnforceHarnessInvariants(profile);
    }

    public static void ApplyTierThinkingEffortChange(
        AgentProfile profile,
        TaskDifficulty difficulty,
        ThinkingEffort effort,
        AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (difficulty == TaskDifficulty.Standard)
        {
            profile.ThinkingEffort = AgentProfileAcpPresentationHelper.IsAcpProfile(profile)
                ? AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(acpStatus, profile.ModelName, effort)
                : effort;
            if (AgentProfileAcpPresentationHelper.IsAcpProfile(profile))
            {
                profile.ThinkingTokenBudget = null;
            }
            return;
        }

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return;
        }

        var ov = EnsureOverride(profile, difficulty, acpStatus);
        if (string.Equals(ov.HarnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase))
        {
            ov.ThinkingEffort = AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(acpStatus, ov.ModelName, effort);
            ov.ThinkingTokenBudget = null;
        }
        else
        {
            ov.ThinkingEffort = effort;
        }
    }

    public static void ApplyTierThinkingBudgetChange(
        AgentProfile profile,
        TaskDifficulty difficulty,
        int? budget)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (difficulty == TaskDifficulty.Standard)
        {
            if (AgentProfileAcpPresentationHelper.IsAcpProfile(profile))
            {
                return;
            }

            profile.ThinkingTokenBudget = budget;
            return;
        }

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return;
        }

        if (profile.DifficultyOverrides != null &&
            profile.DifficultyOverrides.TryGetValue(difficulty, out var ov) &&
            ov != null)
        {
            var effectiveHarness = string.IsNullOrWhiteSpace(ov.HarnessId) ? profile.HarnessId : ov.HarnessId;
            if (!string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase))
            {
                ov.ThinkingTokenBudget = budget;
            }
        }
    }

    public static void ApplyTierRoutingTargetChange(
        AgentProfile profile,
        TaskDifficulty difficulty,
        OllamaRoutingTarget target,
        LlmProviderType providerType)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (difficulty == TaskDifficulty.Standard)
        {
            profile.RoutingTarget = AgentProfileAcpPresentationHelper.IsAcpProfile(profile) ||
                                    providerType != LlmProviderType.OllamaRouter
                ? OllamaRoutingTarget.Auto
                : target;
            return;
        }

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return;
        }

        if (profile.DifficultyOverrides != null &&
            profile.DifficultyOverrides.TryGetValue(difficulty, out var ov) &&
            ov != null)
        {
            var effectiveHarness = string.IsNullOrWhiteSpace(ov.HarnessId) ? profile.HarnessId : ov.HarnessId;
            var isAcp = string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase);
            ov.RoutingTarget = isAcp || providerType != LlmProviderType.OllamaRouter
                ? OllamaRoutingTarget.Auto
                : target;
        }
    }

    public static TierHarnessSummary GetTierHarnessSummary(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var hasAnyAcp = false;
        var hasAnyCrucible = false;

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            return new TierHarnessSummary(HasAnyAcp: false, HasAnyCrucible: true, AllAcp: false);
        }

        foreach (var difficulty in TaskDifficultyPresentationHelper.AllDifficulties)
        {
            var resolved = profile.ResolveForDifficulty(difficulty);
            if (string.Equals(resolved.HarnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase))
            {
                hasAnyAcp = true;
            }
            else
            {
                hasAnyCrucible = true;
            }
        }

        return new TierHarnessSummary(
            HasAnyAcp: hasAnyAcp,
            HasAnyCrucible: hasAnyCrucible,
            AllAcp: hasAnyAcp && !hasAnyCrucible);
    }

    public static ProfileDrawerSummary BuildDrawerSummary(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var harnessSummary = GetTierHarnessSummary(profile);
        var turns = profile.MaxTurns ?? AgentProfile.DefaultMaxTurns;
        var turnsLabel = $"{turns} turns";

        var tempLabel = profile.Temperature.HasValue
            ? $"Temp: {profile.Temperature.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
            : "Temp: model default";

        var effectiveSecurityTier = harnessSummary.HasAnyAcp
            ? SandboxSecurityTier.Standard
            : profile.SecurityTier;

        var securityLabel = effectiveSecurityTier == SandboxSecurityTier.RestrictedReadOnly
            ? "Restricted Read-Only"
            : "Standard Sandbox";

        var optimizationsLabel = harnessSummary.AllAcp
            ? "ACP Managed"
            : profile.OptimizationFlags == null
                ? "Global Optimizations"
                : "Custom Optimizations";

        return new ProfileDrawerSummary(
            TurnsLabel: turnsLabel,
            TemperatureLabel: tempLabel,
            SecurityTierLabel: securityLabel,
            OptimizationsLabel: optimizationsLabel,
            IsSecurityLockedByAcp: harnessSummary.HasAnyAcp,
            IsMixedHarness: harnessSummary.HasAnyAcp && harnessSummary.HasAnyCrucible,
            IsAllAcp: harnessSummary.AllAcp);
    }

    public static IReadOnlyList<string> GetDistinctCrucibleModelNames(IEnumerable<AgentProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void TryAdd(string? harnessId, string? modelName)
        {
            if (string.Equals(harnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(modelName))
            {
                return;
            }

            var trimmed = modelName.Trim();
            if (distinct.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        foreach (var profile in profiles)
        {
            if (profile == null)
            {
                continue;
            }

            TryAdd(profile.HarnessId, profile.ModelName);

            if (profile.DifficultyOverrides == null)
            {
                continue;
            }

            foreach (var stageOverride in profile.DifficultyOverrides.Values)
            {
                if (stageOverride == null)
                {
                    continue;
                }

                var effectiveHarness = string.IsNullOrWhiteSpace(stageOverride.HarnessId)
                    ? profile.HarnessId
                    : stageOverride.HarnessId;
                TryAdd(effectiveHarness, stageOverride.ModelName);
            }
        }

        return result;
    }

    public static void NormalizeLoadedProfile(AgentProfile profile, AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            profile.HarnessId = StandardHarnessIds.Crucible;
            profile.DifficultyOverrides = null;
            return;
        }

        profile.HarnessId = NormalizeHarnessId(profile.HarnessId);

        if (AgentProfileAcpPresentationHelper.IsAcpProfile(profile))
        {
            AgentProfileAcpPresentationHelper.NormalizeAcpProfileSettings(profile, acpStatus);
        }

        if (profile.DifficultyOverrides is { Count: > 0 })
        {
            foreach (var difficulty in profile.DifficultyOverrides.Keys.ToList())
            {
                if (difficulty == TaskDifficulty.Standard)
                {
                    profile.DifficultyOverrides.Remove(difficulty);
                    continue;
                }

                var ov = profile.DifficultyOverrides[difficulty];
                if (ov == null || string.IsNullOrWhiteSpace(ov.ModelName) ||
                    string.Equals(ov.ModelName, AgentProfileAcpPresentationHelper.CustomModelSentinel, StringComparison.Ordinal))
                {
                    profile.DifficultyOverrides.Remove(difficulty);
                    continue;
                }

                var effectiveHarness = string.IsNullOrWhiteSpace(ov.HarnessId) ? profile.HarnessId : ov.HarnessId;
                if (string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase))
                {
                    ov.HarnessId = StandardHarnessIds.Acp;
                    ov.RoutingTarget = OllamaRoutingTarget.Auto;
                    ov.ThinkingTokenBudget = null;
                    ov.ContextWindowTokens = null;
                    ov.ThinkingEffort = AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(
                        acpStatus,
                        ov.ModelName,
                        ov.ThinkingEffort);
                }
                else
                {
                    ov.HarnessId = StandardHarnessIds.Crucible;
                }
            }

            if (profile.DifficultyOverrides.Count == 0)
            {
                profile.DifficultyOverrides = null;
            }
        }

        EnforceHarnessInvariants(profile);
    }

    public static void NormalizeDifficultyOverridesForSave(
        AgentProfile profile,
        LlmProviderType providerType,
        IReadOnlyDictionary<string, int> discoveredContextWindows,
        AcpCatalogProviderStatus? acpStatus)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(discoveredContextWindows);

        if (!AgentProfileAcpPresentationHelper.IsStageHarnessSelectable(profile.Id))
        {
            profile.DifficultyOverrides = null;
            return;
        }

        if (profile.DifficultyOverrides == null || profile.DifficultyOverrides.Count == 0)
        {
            profile.DifficultyOverrides = null;
            return;
        }

        foreach (var difficulty in profile.DifficultyOverrides.Keys.ToList())
        {
            if (difficulty == TaskDifficulty.Standard)
            {
                profile.DifficultyOverrides.Remove(difficulty);
                continue;
            }

            var ov = profile.DifficultyOverrides[difficulty];
            if (ov == null || string.IsNullOrWhiteSpace(ov.ModelName) ||
                string.Equals(ov.ModelName, AgentProfileAcpPresentationHelper.CustomModelSentinel, StringComparison.Ordinal))
            {
                profile.DifficultyOverrides.Remove(difficulty);
                continue;
            }

            ov.ModelName = ov.ModelName.Trim();
            var effectiveHarness = string.IsNullOrWhiteSpace(ov.HarnessId) ? profile.HarnessId : ov.HarnessId;
            var isAcp = string.Equals(effectiveHarness, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase);
            ov.HarnessId = isAcp ? StandardHarnessIds.Acp : StandardHarnessIds.Crucible;

            if (isAcp || providerType != LlmProviderType.OllamaRouter)
            {
                ov.RoutingTarget = OllamaRoutingTarget.Auto;
            }

            if (isAcp)
            {
                ov.ThinkingTokenBudget = null;
                ov.ContextWindowTokens = null;
                ov.ThinkingEffort = AgentProfileAcpPresentationHelper.NormalizeAcpThinkingEffort(
                    acpStatus,
                    ov.ModelName,
                    ov.ThinkingEffort);
            }
            else if (discoveredContextWindows.TryGetValue(ov.ModelName, out var ctxTokens) && ctxTokens > 0)
            {
                ov.ContextWindowTokens = ctxTokens;
            }
        }

        if (profile.DifficultyOverrides.Count == 0)
        {
            profile.DifficultyOverrides = null;
        }
    }

    public static AgentProfile CloneProfileForSnapshot(AgentProfile source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new AgentProfile
        {
            Id = source.Id,
            WorkspaceId = source.WorkspaceId,
            Name = source.Name,
            HarnessId = source.HarnessId,
            ModelName = source.ModelName,
            ThinkingEffort = source.ThinkingEffort,
            ThinkingTokenBudget = source.ThinkingTokenBudget,
            Temperature = source.Temperature,
            HarnessConfigurationJson = source.HarnessConfigurationJson,
            OptimizationFlags = source.OptimizationFlags?.Clone(),
            PermittedTools = source.PermittedTools?.ToList(),
            StageDirectives = source.StageDirectives != null ? new Dictionary<string, string>(source.StageDirectives) : null,
            Mode = source.Mode,
            SecurityTier = source.SecurityTier,
            SystemPrompt = source.SystemPrompt,
            MaxTurns = source.MaxTurns,
            AllowNoTests = source.AllowNoTests,
            ContextWindowTokens = source.ContextWindowTokens,
            RoutingTarget = source.RoutingTarget,
            DifficultyOverrides = source.CloneDifficultyOverrides(),
            Workspace = source.Workspace
        };
    }

    public static Dictionary<string, AgentProfile> CreateSnapshot(IEnumerable<AgentProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var snapshot = new Dictionary<string, AgentProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (profile != null && !string.IsNullOrWhiteSpace(profile.Id))
            {
                snapshot[profile.Id] = CloneProfileForSnapshot(profile);
            }
        }

        return snapshot;
    }

    public static bool IsProfileDirty(
        AgentProfile current,
        IReadOnlyDictionary<string, AgentProfile> snapshot)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!snapshot.TryGetValue(current.Id, out var baseline))
        {
            return true;
        }

        if (!string.Equals(NormalizeHarnessId(current.HarnessId), NormalizeHarnessId(baseline.HarnessId), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(NormalizeModel(current.ModelName), NormalizeModel(baseline.ModelName), StringComparison.Ordinal) ||
            current.ThinkingEffort != baseline.ThinkingEffort ||
            !NullableIntEquals(
                current.ThinkingEffort == ThinkingEffort.CustomBudget ? current.ThinkingTokenBudget : null,
                baseline.ThinkingEffort == ThinkingEffort.CustomBudget ? baseline.ThinkingTokenBudget : null) ||
            current.RoutingTarget != baseline.RoutingTarget ||
            current.MaxTurns != baseline.MaxTurns ||
            !NullableDoubleEquals(current.Temperature, baseline.Temperature) ||
            current.SecurityTier != baseline.SecurityTier ||
            !string.Equals(NormalizePrompt(current.SystemPrompt), NormalizePrompt(baseline.SystemPrompt), StringComparison.Ordinal) ||
            !OptimizationFlagsEquals(current.OptimizationFlags, baseline.OptimizationFlags))
        {
            return true;
        }

        return !DifficultyOverridesEqual(
            current.DifficultyOverrides,
            current.HarnessId,
            baseline.DifficultyOverrides,
            baseline.HarnessId);
    }

    public static int CountDirtyProfiles(
        IEnumerable<AgentProfile> profiles,
        IReadOnlyDictionary<string, AgentProfile> snapshot)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(snapshot);

        return profiles.Count(p => p != null && IsProfileDirty(p, snapshot));
    }

    public static List<AgentProfile> RestoreFromSnapshot(
        IReadOnlyList<AgentProfile> currentProfiles,
        IReadOnlyDictionary<string, AgentProfile> snapshot)
    {
        ArgumentNullException.ThrowIfNull(currentProfiles);
        ArgumentNullException.ThrowIfNull(snapshot);

        var restored = new List<AgentProfile>(currentProfiles.Count);
        foreach (var profile in currentProfiles)
        {
            if (profile == null)
            {
                continue;
            }

            restored.Add(snapshot.TryGetValue(profile.Id, out var baseline)
                ? CloneProfileForSnapshot(baseline)
                : CloneProfileForSnapshot(profile));
        }

        return restored;
    }

    private static DifficultyStageOverride EnsureOverride(
        AgentProfile profile,
        TaskDifficulty difficulty,
        AcpCatalogProviderStatus? acpStatus)
    {
        if (profile.DifficultyOverrides == null ||
            !profile.DifficultyOverrides.TryGetValue(difficulty, out var ov) ||
            ov == null)
        {
            CustomizeTier(profile, difficulty, acpStatus);
            ov = profile.DifficultyOverrides![difficulty];
        }

        return ov;
    }

    private static void EnforceHarnessInvariants(AgentProfile profile)
    {
        var summary = GetTierHarnessSummary(profile);
        if (summary.HasAnyAcp)
        {
            profile.SecurityTier = SandboxSecurityTier.Standard;
        }

        if (summary.AllAcp)
        {
            profile.OptimizationFlags = null;
        }
    }

    private static string NormalizeHarnessId(string? harnessId) =>
        string.Equals(harnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase)
            ? StandardHarnessIds.Acp
            : StandardHarnessIds.Crucible;

    private static string FormatTierSummaryText(
        bool isAcp,
        string modelName,
        ThinkingEffort effort,
        int? budget,
        OllamaRoutingTarget routingTarget,
        LlmProviderType providerType)
    {
        var harnessLabel = isAcp ? "Antigravity ACP" : "Crucible";
        var modelLabel = string.IsNullOrWhiteSpace(modelName) ? "(unset)" : modelName.Trim();
        var effortLabel = effort switch
        {
            ThinkingEffort.None => "None",
            ThinkingEffort.Low => "Low",
            ThinkingEffort.Medium => "Medium",
            ThinkingEffort.High => "High",
            ThinkingEffort.CustomBudget => budget is > 0 ? $"Custom ({budget.Value} tok)" : "Custom",
            _ => effort.ToString()
        };

        if (!isAcp && providerType == LlmProviderType.OllamaRouter)
        {
            var routingLabel = routingTarget switch
            {
                OllamaRoutingTarget.Local => "Host GPU",
                OllamaRoutingTarget.Remote => "LAN Server",
                OllamaRoutingTarget.Cloud => "Cloud",
                _ => "Auto"
            };
            return $"{harnessLabel} · {modelLabel} · {effortLabel} · {routingLabel}";
        }

        return $"{harnessLabel} · {modelLabel} · {effortLabel}";
    }

    private static string NormalizeModel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static string NormalizePrompt(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value;

    private static bool NullableIntEquals(int? a, int? b) => a == b;

    private static bool NullableDoubleEquals(double? a, double? b)
    {
        if (!a.HasValue && !b.HasValue)
        {
            return true;
        }

        if (!a.HasValue || !b.HasValue)
        {
            return false;
        }

        return Math.Abs(a.Value - b.Value) < 1e-6;
    }

    private static bool OptimizationFlagsEquals(LocalOptimizationFlags? a, LocalOptimizationFlags? b)
    {
        if (a == null && b == null)
        {
            return true;
        }

        if (a == null || b == null)
        {
            return false;
        }

        return a.GuidedGrammarDecoding == b.GuidedGrammarDecoding &&
               a.DeterministicSymbolMap == b.DeterministicSymbolMap &&
               a.SmartCliOutputFiltering == b.SmartCliOutputFiltering &&
               a.JitModelPreload == b.JitModelPreload &&
               a.SyntheticConversationPriming == b.SyntheticConversationPriming;
    }

    private static bool DifficultyOverridesEqual(
        Dictionary<TaskDifficulty, DifficultyStageOverride>? a,
        string? currentHarnessId,
        Dictionary<TaskDifficulty, DifficultyStageOverride>? b,
        string? baselineHarnessId)
    {
        foreach (var tier in new[] { TaskDifficulty.Difficult, TaskDifficulty.Expert })
        {
            DifficultyStageOverride? ovA = null;
            DifficultyStageOverride? ovB = null;
            a?.TryGetValue(tier, out ovA);
            b?.TryGetValue(tier, out ovB);

            if (ovA == null && ovB == null)
            {
                continue;
            }

            if (ovA == null || ovB == null)
            {
                return false;
            }

            var harnessA = NormalizeHarnessId(string.IsNullOrWhiteSpace(ovA.HarnessId) ? currentHarnessId : ovA.HarnessId);
            var harnessB = NormalizeHarnessId(string.IsNullOrWhiteSpace(ovB.HarnessId) ? baselineHarnessId : ovB.HarnessId);

            if (!string.Equals(harnessA, harnessB, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(NormalizeModel(ovA.ModelName), NormalizeModel(ovB.ModelName), StringComparison.Ordinal) ||
                ovA.ThinkingEffort != ovB.ThinkingEffort ||
                !NullableIntEquals(
                    ovA.ThinkingEffort == ThinkingEffort.CustomBudget ? ovA.ThinkingTokenBudget : null,
                    ovB.ThinkingEffort == ThinkingEffort.CustomBudget ? ovB.ThinkingTokenBudget : null) ||
                ovA.RoutingTarget != ovB.RoutingTarget)
            {
                return false;
            }
        }

        return true;
    }
}
