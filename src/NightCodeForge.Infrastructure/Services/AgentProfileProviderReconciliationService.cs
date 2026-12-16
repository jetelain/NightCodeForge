using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Services;

/// <summary>
/// Reconciles global and workspace-scoped Crucible <see cref="AgentProfile"/> records (including
/// difficulty overrides) against the active <see cref="LlmProviderOptions"/> when switching providers,
/// saving gateway settings, or syncing recommended models.
/// </summary>
public sealed class AgentProfileProviderReconciliationService : IAgentProfileProviderReconciliationService
{
    public const string LastReconciledProviderTypeSettingKey = "LlmProvider:LastReconciledProviderType";

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly ILogger<AgentProfileProviderReconciliationService> _logger;

    public AgentProfileProviderReconciliationService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IOpenAiModelAllowlistCache allowlistCache,
        ILogger<AgentProfileProviderReconciliationService> logger)
    {
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AgentProfileReconciliationResult> ReconcileAsync(
        AgentProfileReconciliationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.TargetOptions);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await ReconcileAsync(dbContext, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentProfileReconciliationResult> ReconcileAsync(
        AppDbContext dbContext,
        AgentProfileReconciliationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.TargetOptions);

        var targetOptions = request.TargetOptions;
        var previousOptions = request.PreviousOptions;

        var providerSetting = await dbContext.SystemSettings
            .FirstOrDefaultAsync(s => s.Key == LastReconciledProviderTypeSettingKey, cancellationToken)
            .ConfigureAwait(false);

        LlmProviderType? previousProvider = previousOptions?.ProviderType;
        if (!previousProvider.HasValue &&
            providerSetting != null &&
            Enum.TryParse<LlmProviderType>(providerSetting.Value, ignoreCase: true, out var persistedProvider))
        {
            previousProvider = persistedProvider;
        }

        var isProviderFamilySwitch = previousProvider.HasValue &&
            IsOllamaFamily(previousProvider.Value) != IsOllamaFamily(targetOptions.ProviderType);
        var isOpenAiEndpointSwitch = previousOptions != null &&
            previousOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
            targetOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
            !string.Equals(
                NormalizeEndpointOrRaw(previousOptions.EffectiveEndpoint),
                NormalizeEndpointOrRaw(targetOptions.EffectiveEndpoint),
                StringComparison.OrdinalIgnoreCase);
        var isProviderOrEndpointSwitch = isProviderFamilySwitch || isOpenAiEndpointSwitch;
        var effectiveAllowlistCache = isProviderOrEndpointSwitch
            ? EmptyOpenAiAllowlistCache.Instance
            : _allowlistCache;

        var targetDefaults = RoleModelTargets.FromOptions(targetOptions);
        var previousDefaults = previousOptions != null ? RoleModelTargets.FromOptions(previousOptions) : (RoleModelTargets?)null;

        var profiles = await dbContext.AgentProfiles
            .OrderBy(p => p.WorkspaceId)
            .ThenBy(p => p.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var updatedProfileIds = new List<string>();
        var difficultyOverridesUpdated = 0;

        foreach (var profile in profiles)
        {
            var profileModified = false;

            if (IsCrucibleHarness(profile.HarnessId))
            {
                var roleTargetModel = ResolveTargetModelForProfile(profile, targetDefaults);
                var previousRoleTargetModel = previousDefaults.HasValue
                    ? ResolveTargetModelForProfile(profile, previousDefaults.Value)
                    : null;

                if (ShouldReconcileModel(
                        currentModel: profile.ModelName,
                        targetModel: roleTargetModel,
                        previousTrackedTargetModel: previousRoleTargetModel,
                        mode: request.Mode,
                        isProviderOrEndpointSwitch: isProviderOrEndpointSwitch,
                        isProviderFamilySwitch: isProviderFamilySwitch,
                        targetOptions: targetOptions,
                        previousOptions: previousOptions,
                        effectiveAllowlistCache: effectiveAllowlistCache,
                        knownAvailableModels: request.KnownAvailableModels))
                {
                    if (!string.Equals(profile.ModelName, roleTargetModel, StringComparison.Ordinal))
                    {
                        profile.ModelName = roleTargetModel;
                        profile.ContextWindowTokens = null;
                        profileModified = true;
                    }
                }

                if (targetOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
                    profile.RoutingTarget != OllamaRoutingTarget.Auto)
                {
                    profile.RoutingTarget = OllamaRoutingTarget.Auto;
                    profileModified = true;
                }
            }

            if (profile.DifficultyOverrides is { Count: > 0 })
            {
                Dictionary<TaskDifficulty, DifficultyStageOverride>? clonedOverrides = null;
                var overridesModifiedHere = 0;

                foreach (var (difficulty, existingOverride) in profile.DifficultyOverrides)
                {
                    if (existingOverride == null)
                    {
                        continue;
                    }

                    var effectiveHarness = !string.IsNullOrWhiteSpace(existingOverride.HarnessId)
                        ? existingOverride.HarnessId.Trim()
                        : profile.HarnessId;

                    if (!IsCrucibleHarness(effectiveHarness))
                    {
                        continue;
                    }

                    var overrideTargetModel = ResolveTargetModelForDifficultyOverride(
                        difficulty,
                        targetOptions,
                        targetDefaults,
                        previousOptions,
                        isProviderFamilySwitch,
                        effectiveAllowlistCache,
                        request.KnownAvailableModels);
                    var previousOverrideTargetModel = previousOptions != null && previousDefaults.HasValue
                        ? ResolveTargetModelForDifficultyOverride(
                            difficulty,
                            previousOptions,
                            previousDefaults.Value,
                            previousOptions: null,
                            isProviderFamilySwitch: false,
                            effectiveAllowlistCache: EmptyOpenAiAllowlistCache.Instance,
                            knownAvailableModels: null)
                        : null;

                    var modelShouldChange = ShouldReconcileModel(
                        currentModel: existingOverride.ModelName,
                        targetModel: overrideTargetModel,
                        previousTrackedTargetModel: previousOverrideTargetModel,
                        mode: request.Mode,
                        isProviderOrEndpointSwitch: isProviderOrEndpointSwitch,
                        isProviderFamilySwitch: isProviderFamilySwitch,
                        targetOptions: targetOptions,
                        previousOptions: previousOptions,
                        effectiveAllowlistCache: effectiveAllowlistCache,
                        knownAvailableModels: request.KnownAvailableModels);

                    var routingNeedsReset = targetOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
                        existingOverride.RoutingTarget != OllamaRoutingTarget.Auto;

                    var modelDiffers = modelShouldChange &&
                        !string.Equals(existingOverride.ModelName, overrideTargetModel, StringComparison.Ordinal);

                    if (!modelDiffers && !routingNeedsReset)
                    {
                        continue;
                    }

                    clonedOverrides ??= profile.CloneDifficultyOverrides()!;
                    var updatedOverride = clonedOverrides[difficulty];

                    if (modelDiffers)
                    {
                        updatedOverride.ModelName = overrideTargetModel;
                        updatedOverride.ContextWindowTokens = null;
                        overridesModifiedHere++;
                    }

                    if (routingNeedsReset)
                    {
                        updatedOverride.RoutingTarget = OllamaRoutingTarget.Auto;
                    }
                }

                if (clonedOverrides != null)
                {
                    profile.DifficultyOverrides = clonedOverrides;
                    difficultyOverridesUpdated += overridesModifiedHere;
                    profileModified = true;
                }
            }

            if (profileModified)
            {
                updatedProfileIds.Add(profile.Id);
            }
        }

        var providerTypeName = targetOptions.ProviderType.ToString();
        if (providerSetting == null)
        {
            dbContext.SystemSettings.Add(new SystemSetting
            {
                Key = LastReconciledProviderTypeSettingKey,
                Value = providerTypeName,
                UpdatedAt = DateTime.UtcNow
            });
        }
        else if (!string.Equals(providerSetting.Value, providerTypeName, StringComparison.OrdinalIgnoreCase))
        {
            providerSetting.Value = providerTypeName;
            providerSetting.UpdatedAt = DateTime.UtcNow;
        }

        if (dbContext.ChangeTracker.HasChanges())
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (updatedProfileIds.Count > 0)
        {
            _logger.LogInformation(
                "Reconciled {Count} AgentProfile(s) ({OverrideCount} difficulty override(s)) for provider {ProviderType} (Mode: {Mode}).",
                updatedProfileIds.Count,
                difficultyOverridesUpdated,
                targetOptions.ProviderType,
                request.Mode);
        }

        return new AgentProfileReconciliationResult(
            ProfilesUpdatedCount: updatedProfileIds.Count,
            DifficultyOverridesUpdatedCount: difficultyOverridesUpdated,
            UpdatedProfileIds: updatedProfileIds);
    }

    private static bool ShouldReconcileModel(
        string? currentModel,
        string targetModel,
        string? previousTrackedTargetModel,
        AgentProfileReconciliationMode mode,
        bool isProviderOrEndpointSwitch,
        bool isProviderFamilySwitch,
        LlmProviderOptions targetOptions,
        LlmProviderOptions? previousOptions,
        IOpenAiModelAllowlistCache effectiveAllowlistCache,
        IReadOnlyList<AvailableModelInfo>? knownAvailableModels)
    {
        var trimmedCurrent = currentModel?.Trim() ?? string.Empty;

        if (mode == AgentProfileReconciliationMode.SyncRecommendedModels)
        {
            return !string.IsNullOrWhiteSpace(targetModel);
        }

        if (string.IsNullOrWhiteSpace(trimmedCurrent))
        {
            return !string.IsNullOrWhiteSpace(targetModel);
        }

        if (targetOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
            HasActiveOpenAiAllowlist(targetOptions, effectiveAllowlistCache, knownAvailableModels))
        {
            if (!OpenAiModelAllowlistValidator.IsModelAllowed(
                    targetOptions,
                    effectiveAllowlistCache,
                    trimmedCurrent,
                    knownAvailableModels))
            {
                return true;
            }
        }

        if (isProviderOrEndpointSwitch &&
            !IsModelValidForTargetProvider(
                trimmedCurrent,
                targetOptions,
                previousOptions,
                isProviderFamilySwitch,
                effectiveAllowlistCache,
                knownAvailableModels))
        {
            return true;
        }

        if (mode == AgentProfileReconciliationMode.GatewaySave &&
            previousTrackedTargetModel != null &&
            string.Equals(trimmedCurrent, previousTrackedTargetModel, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(previousTrackedTargetModel, targetModel, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool HasActiveOpenAiAllowlist(
        LlmProviderOptions targetOptions,
        IOpenAiModelAllowlistCache effectiveAllowlistCache,
        IReadOnlyList<AvailableModelInfo>? knownAvailableModels)
    {
        if (targetOptions.OpenAiCompatible?.AllowedModels?.Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)) == true)
        {
            return true;
        }

        if (effectiveAllowlistCache.GetDiscoveredModels().Count > 0)
        {
            return true;
        }

        return knownAvailableModels is { Count: > 0 };
    }

    private static bool IsModelValidForTargetProvider(
        string modelId,
        LlmProviderOptions targetOptions,
        LlmProviderOptions? previousOptions,
        bool isProviderFamilySwitch,
        IOpenAiModelAllowlistCache effectiveAllowlistCache,
        IReadOnlyList<AvailableModelInfo>? knownAvailableModels)
    {
        if (targetOptions.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            if (HasActiveOpenAiAllowlist(targetOptions, effectiveAllowlistCache, knownAvailableModels))
            {
                return OpenAiModelAllowlistValidator.IsModelAllowed(
                    targetOptions,
                    effectiveAllowlistCache,
                    modelId,
                    knownAvailableModels);
            }

            return MatchesConfiguredTargetModel(modelId, targetOptions, previousOptions, isProviderFamilySwitch);
        }

        if (knownAvailableModels is { Count: > 0 })
        {
            return knownAvailableModels.Any(m =>
                m != null && string.Equals(m.ModelId?.Trim(), modelId, StringComparison.OrdinalIgnoreCase));
        }

        return MatchesConfiguredTargetModel(modelId, targetOptions, previousOptions, isProviderFamilySwitch);
    }

    private static bool MatchesConfiguredTargetModel(
        string modelId,
        LlmProviderOptions options,
        LlmProviderOptions? previousOptions,
        bool isProviderFamilySwitch)
    {
        if (EqualsTrimmed(modelId, options.DefaultModelId) ||
            EqualsTrimmed(modelId, options.CoderModelId) ||
            EqualsTrimmed(modelId, options.ArchitectModelId))
        {
            return true;
        }

        var isLeftoverExpertModel = isProviderFamilySwitch &&
            previousOptions != null &&
            EqualsTrimmed(options.ExpertModelId, previousOptions.ExpertModelId);
        return !isLeftoverExpertModel && EqualsTrimmed(modelId, options.ExpertModelId);
    }

    private static bool EqualsTrimmed(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ResolveTargetModelForProfile(AgentProfile profile, RoleModelTargets targets)
    {
        if (profile.MatchesStage(StandardStageIds.Implementation, profile.WorkspaceId))
        {
            return targets.CoderModel;
        }

        if (profile.MatchesStage(StandardStageIds.Triage, profile.WorkspaceId) ||
            profile.MatchesStage(StandardStageIds.Ideation, profile.WorkspaceId) ||
            profile.MatchesStage(StandardStageIds.TaskReview, profile.WorkspaceId) ||
            profile.MatchesStage(StandardStageIds.CodeReviewAndFix, profile.WorkspaceId))
        {
            return targets.ArchitectModel;
        }

        return targets.DefaultModel;
    }

    private static string ResolveTargetModelForDifficultyOverride(
        TaskDifficulty difficulty,
        LlmProviderOptions options,
        RoleModelTargets targets,
        LlmProviderOptions? previousOptions,
        bool isProviderFamilySwitch,
        IOpenAiModelAllowlistCache effectiveAllowlistCache,
        IReadOnlyList<AvailableModelInfo>? knownAvailableModels)
    {
        if (difficulty == TaskDifficulty.Expert &&
            !string.IsNullOrWhiteSpace(options.ExpertModelId) &&
            (string.IsNullOrWhiteSpace(options.ExpertHarnessId) || IsCrucibleHarness(options.ExpertHarnessId)))
        {
            var expertModel = options.ExpertModelId.Trim();
            var isExpertModelValid = true;
            if (options.ProviderType == LlmProviderType.OpenAiCompatible &&
                HasActiveOpenAiAllowlist(options, effectiveAllowlistCache, knownAvailableModels))
            {
                isExpertModelValid = OpenAiModelAllowlistValidator.IsModelAllowed(
                    options,
                    effectiveAllowlistCache,
                    expertModel,
                    knownAvailableModels);
            }
            else if (isProviderFamilySwitch &&
                     previousOptions != null &&
                     EqualsTrimmed(expertModel, previousOptions.ExpertModelId))
            {
                isExpertModelValid = knownAvailableModels is { Count: > 0 } &&
                    knownAvailableModels.Any(m =>
                        m != null && string.Equals(m.ModelId?.Trim(), expertModel, StringComparison.OrdinalIgnoreCase));
            }

            if (isExpertModelValid)
            {
                return expertModel;
            }
        }

        return targets.ArchitectModel;
    }

    private static string NormalizeEndpointOrRaw(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return string.Empty;
        }

        return ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalized)
            ? normalized
            : endpoint.Trim().TrimEnd('/');
    }

    private sealed class EmptyOpenAiAllowlistCache : IOpenAiModelAllowlistCache
    {
        public static readonly EmptyOpenAiAllowlistCache Instance = new();

        public bool IsModelAllowed(string modelId) => false;

        public bool TryGetModel(string modelId, out AvailableModelInfo? modelInfo)
        {
            modelInfo = null;
            return false;
        }

        public void SetDiscoveredModels(IEnumerable<AvailableModelInfo> discoveredModels)
        {
        }

        public IReadOnlyList<AvailableModelInfo> GetDiscoveredModels() => Array.Empty<AvailableModelInfo>();
    }

    private static bool IsOllamaFamily(LlmProviderType providerType) =>
        providerType is LlmProviderType.Ollama or LlmProviderType.OllamaRouter;

    private static bool IsCrucibleHarness(string? harnessId) =>
        string.IsNullOrWhiteSpace(harnessId) ||
        string.Equals(harnessId.Trim(), StandardHarnessIds.Crucible, StringComparison.OrdinalIgnoreCase);

    private readonly record struct RoleModelTargets(string DefaultModel, string CoderModel, string ArchitectModel)
    {
        public static RoleModelTargets FromOptions(LlmProviderOptions options)
        {
            var defaultModel = !string.IsNullOrWhiteSpace(options.DefaultModelId)
                ? options.DefaultModelId.Trim()
                : string.Empty;
            var coderModel = !string.IsNullOrWhiteSpace(options.CoderModelId)
                ? options.CoderModelId.Trim()
                : defaultModel;
            var archModel = !string.IsNullOrWhiteSpace(options.ArchitectModelId)
                ? options.ArchitectModelId.Trim()
                : defaultModel;

            return new RoleModelTargets(defaultModel, coderModel, archModel);
        }
    }
}
