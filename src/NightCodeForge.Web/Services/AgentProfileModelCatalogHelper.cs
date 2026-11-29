using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Computed presentation state for model filtering and grouping in <see cref="Components.Settings.AgentProfilesTab"/>.
/// </summary>
public sealed record AgentProfileModelCatalogViewState(
    bool IsOpenAiCompatible,
    bool HasCapabilityMetadata,
    bool ShowOnlyCompatibleModels,
    bool IsCapabilityFilterActive,
    int TotalCount,
    int CompatibleCount,
    string SelectedCategoryKey,
    IReadOnlyList<OpenAiModelGroup> AllFilterableGroups,
    IReadOnlyList<OpenAiModelGroup> DisplayedGroups,
    IReadOnlyList<AvailableModelInfo> DisplayedModels,
    bool UseOptGroups,
    bool ShowCategoryFilter);

/// <summary>
/// Pure helper computing capability-filtered and grouped model views, connection strip summaries,
/// and compatible fallback resolution for Agent Profiles settings.
/// </summary>
public static class AgentProfileModelCatalogHelper
{
    public const string CompatibleToggleBaseId = "chk-compatible-models-only";
    public const string CategorySelectBaseId = "select-model-category";

    public static string BuildFilterElementId(string? idPrefix, string baseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseId);
        var trimmedPrefix = idPrefix?.Trim();
        return string.IsNullOrEmpty(trimmedPrefix)
            ? baseId
            : $"{trimmedPrefix}-{baseId}";
    }

    public static AgentProfileModelCatalogViewState BuildViewState(
        IReadOnlyList<AvailableModelInfo> allModels,
        LlmProviderType providerType,
        bool showOnlyCompatibleModels,
        string? selectedCategoryKey)
    {
        ArgumentNullException.ThrowIfNull(allModels);

        var validModels = allModels.Where(m => m is not null).ToList();
        var isOpenAi = providerType == LlmProviderType.OpenAiCompatible;
        var hasMetadata = isOpenAi && OpenAiModelGroupingHelper.HasAnyCapabilityMetadata(validModels);
        var onlyCompatible = hasMetadata && showOnlyCompatibleModels;
        var totalCount = validModels.Count;
        var compatibleCount = validModels.Count(m => m.IsAgentCompatible);

        if (!isOpenAi)
        {
            return new AgentProfileModelCatalogViewState(
                IsOpenAiCompatible: false,
                HasCapabilityMetadata: false,
                ShowOnlyCompatibleModels: showOnlyCompatibleModels,
                IsCapabilityFilterActive: false,
                TotalCount: totalCount,
                CompatibleCount: compatibleCount,
                SelectedCategoryKey: OpenAiModelGroupingHelper.AllCategoryKey,
                AllFilterableGroups: Array.Empty<OpenAiModelGroup>(),
                DisplayedGroups: Array.Empty<OpenAiModelGroup>(),
                DisplayedModels: validModels,
                UseOptGroups: false,
                ShowCategoryFilter: false);
        }

        var allGroups = OpenAiModelGroupingHelper.BuildGroups(validModels, onlyCompatible);
        var normalizedKey = NormalizeSelectedCategoryKey(allGroups, selectedCategoryKey);
        var displayedGroups = OpenAiModelGroupingHelper.BuildGroups(validModels, onlyCompatible, normalizedKey);
        var displayedModels = OpenAiModelGroupingHelper.FilterModels(validModels, onlyCompatible, normalizedKey);
        var showMultipleGroups = allGroups.Count > 1;

        return new AgentProfileModelCatalogViewState(
            IsOpenAiCompatible: true,
            HasCapabilityMetadata: hasMetadata,
            ShowOnlyCompatibleModels: showOnlyCompatibleModels,
            IsCapabilityFilterActive: onlyCompatible,
            TotalCount: totalCount,
            CompatibleCount: compatibleCount,
            SelectedCategoryKey: normalizedKey,
            AllFilterableGroups: allGroups,
            DisplayedGroups: displayedGroups,
            DisplayedModels: displayedModels,
            UseOptGroups: showMultipleGroups,
            ShowCategoryFilter: showMultipleGroups);
    }

    public static string FormatConnectionStatus(string providerTitle, AgentProfileModelCatalogViewState viewState)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        if (viewState.IsCapabilityFilterActive)
        {
            return $"{providerTitle} connected ({viewState.CompatibleCount} compatible / {viewState.TotalCount} total models)";
        }

        return $"{providerTitle} connected ({viewState.TotalCount} models available)";
    }

    public static string FormatAllCategoryOptionLabel(AgentProfileModelCatalogViewState viewState)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        var count = viewState.IsCapabilityFilterActive ? viewState.CompatibleCount : viewState.TotalCount;
        return $"{OpenAiModelGroupingHelper.AllCategoryLabel} ({count})";
    }

    public static bool IsModelInDisplayedCatalog(string? modelName, AgentProfileModelCatalogViewState viewState)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        return viewState.DisplayedModels.Any(m => string.Equals(m.ModelId, modelName, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ResolveFallbackCrucibleModel(
        AgentProfileModelCatalogViewState viewState,
        IReadOnlyList<AvailableModelInfo> allModels,
        string? defaultModelId)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        ArgumentNullException.ThrowIfNull(allModels);

        return viewState.DisplayedModels.FirstOrDefault(m => m is not null && m.IsAgentCompatible)?.ModelId
            ?? allModels.FirstOrDefault(m => m is not null && m.IsAgentCompatible)?.ModelId
            ?? viewState.DisplayedModels.FirstOrDefault(m => m is not null)?.ModelId
            ?? allModels.FirstOrDefault(m => m is not null)?.ModelId
            ?? defaultModelId;
    }

    public static bool ParseCompatibleToggleValue(object? eventValue, bool currentValue) => eventValue switch
    {
        bool b => b,
        string s when bool.TryParse(s, out var parsed) => parsed,
        _ => !currentValue
    };

    public static string ParseSelectedCategoryValue(object? eventValue)
    {
        var raw = eventValue?.ToString();
        return string.IsNullOrWhiteSpace(raw)
            ? OpenAiModelGroupingHelper.AllCategoryKey
            : raw.Trim();
    }

    public static LlmProviderType InferProviderType(IEnumerable<AvailableModelInfo>? models) =>
        models?.Any(m => m is not null && m.ProviderType == LlmProviderType.OpenAiCompatible) == true
            ? LlmProviderType.OpenAiCompatible
            : LlmProviderType.Ollama;

    private static string NormalizeSelectedCategoryKey(IReadOnlyList<OpenAiModelGroup> allGroups, string? selectedCategoryKey)
    {
        var trimmedKey = selectedCategoryKey?.Trim();
        if (allGroups.Count <= 1 ||
            string.IsNullOrEmpty(trimmedKey) ||
            string.Equals(trimmedKey, OpenAiModelGroupingHelper.AllCategoryKey, StringComparison.Ordinal))
        {
            return OpenAiModelGroupingHelper.AllCategoryKey;
        }

        var matched = allGroups.FirstOrDefault(g =>
            string.Equals(g.Key, trimmedKey, StringComparison.OrdinalIgnoreCase));

        return matched is not null ? matched.Key : OpenAiModelGroupingHelper.AllCategoryKey;
    }
}

/// <summary>
/// Stateful filter coordinator shared across settings and wizard views rendering OpenAI-compatible model selectors.
/// </summary>
public sealed class ModelCatalogFilterState
{
    public bool ShowOnlyCompatibleModels { get; private set; } = true;

    public string SelectedCategoryKey { get; private set; } = OpenAiModelGroupingHelper.AllCategoryKey;

    public AgentProfileModelCatalogViewState BuildViewState(
        IReadOnlyList<AvailableModelInfo> models,
        LlmProviderType providerType) =>
        AgentProfileModelCatalogHelper.BuildViewState(models, providerType, ShowOnlyCompatibleModels, SelectedCategoryKey);

    public AgentProfileModelCatalogViewState BuildViewState(IReadOnlyList<AvailableModelInfo> models) =>
        BuildViewState(models, AgentProfileModelCatalogHelper.InferProviderType(models));

    public void SetShowOnlyCompatibleModels(
        bool value,
        IReadOnlyList<AvailableModelInfo> models,
        LlmProviderType providerType)
    {
        ShowOnlyCompatibleModels = value;
        NormalizeCategory(models, providerType);
    }

    public void SetShowOnlyCompatibleModels(bool value, IReadOnlyList<AvailableModelInfo> models) =>
        SetShowOnlyCompatibleModels(value, models, AgentProfileModelCatalogHelper.InferProviderType(models));

    public void SetSelectedCategoryKey(string? categoryKey) =>
        SelectedCategoryKey = AgentProfileModelCatalogHelper.ParseSelectedCategoryValue(categoryKey);

    public void NormalizeCategory(
        IReadOnlyList<AvailableModelInfo> models,
        LlmProviderType providerType) =>
        SelectedCategoryKey = BuildViewState(models, providerType).SelectedCategoryKey;

    public void NormalizeCategory(IReadOnlyList<AvailableModelInfo> models) =>
        NormalizeCategory(models, AgentProfileModelCatalogHelper.InferProviderType(models));

    public void ResetCategory() =>
        SelectedCategoryKey = OpenAiModelGroupingHelper.AllCategoryKey;
}
