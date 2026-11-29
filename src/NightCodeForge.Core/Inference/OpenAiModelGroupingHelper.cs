using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Grouped model section used by UI selectors and toolbars.
/// </summary>
public sealed record OpenAiModelGroup(
    string Key,
    string Label,
    bool IsFreeCategory,
    IReadOnlyList<AvailableModelInfo> Models)
{
    public string DisplayLabel => $"{Label} ({Models.Count})";
}

/// <summary>
/// Shared helper for capability filtering, company prefix extraction, and grouping of discovered OpenAI-compatible models.
/// </summary>
public static class OpenAiModelGroupingHelper
{
    public const string AllCategoryKey = "__all__";
    public const string AllCategoryLabel = "All Models";
    public const string FreeCategoryKey = "__free__";
    public const string FreeCategoryLabel = "Free";
    public const string OtherCompanyPrefix = "Other";

    public static string ExtractCompanyPrefix(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return OtherCompanyPrefix;
        }

        var slashIndex = modelId.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex <= 0)
        {
            return OtherCompanyPrefix;
        }

        var prefix = modelId[..slashIndex].Trim();
        return string.IsNullOrEmpty(prefix) ? OtherCompanyPrefix : prefix;
    }

    public static bool HasAnyCapabilityMetadata(IEnumerable<AvailableModelInfo>? models)
    {
        if (models is null)
        {
            return false;
        }

        foreach (var model in models)
        {
            if (model is not null && model.HasCapabilityMetadata)
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<AvailableModelInfo> FilterModels(
        IEnumerable<AvailableModelInfo>? models,
        bool onlyCompatible,
        string? selectedCategoryKey = null)
    {
        if (models is null)
        {
            return Array.Empty<AvailableModelInfo>();
        }

        var query = models.Where(m => m is not null);
        if (onlyCompatible)
        {
            query = query.Where(m => m.IsAgentCompatible);
        }

        var trimmedCategoryKey = selectedCategoryKey?.Trim();
        if (!string.IsNullOrEmpty(trimmedCategoryKey) &&
            !string.Equals(trimmedCategoryKey, AllCategoryKey, StringComparison.Ordinal))
        {
            if (IsFreeKey(trimmedCategoryKey))
            {
                query = query.Where(m => m.IsFree);
            }
            else
            {
                query = query.Where(m => string.Equals(m.CompanyPrefix, trimmedCategoryKey, StringComparison.OrdinalIgnoreCase));
            }
        }

        return query.ToList();
    }

    public static IReadOnlyList<OpenAiModelGroup> BuildGroups(
        IEnumerable<AvailableModelInfo>? models,
        bool onlyCompatible,
        string? selectedCategoryKey = null)
    {
        if (models is null)
        {
            return Array.Empty<OpenAiModelGroup>();
        }

        var eligible = models
            .Where(m => m is not null && (!onlyCompatible || m.IsAgentCompatible))
            .ToList();

        if (eligible.Count == 0)
        {
            return Array.Empty<OpenAiModelGroup>();
        }

        var trimmedCategoryKey = selectedCategoryKey?.Trim();
        if (!string.IsNullOrEmpty(trimmedCategoryKey) &&
            !string.Equals(trimmedCategoryKey, AllCategoryKey, StringComparison.Ordinal))
        {
            if (IsFreeKey(trimmedCategoryKey))
            {
                var freeOnly = eligible.Where(m => m.IsFree).ToList();
                return freeOnly.Count > 0
                    ? [new OpenAiModelGroup(FreeCategoryKey, FreeCategoryLabel, IsFreeCategory: true, freeOnly)]
                    : Array.Empty<OpenAiModelGroup>();
            }

            var matched = eligible
                .Where(m => string.Equals(m.CompanyPrefix, trimmedCategoryKey, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matched.Count == 0)
            {
                return Array.Empty<OpenAiModelGroup>();
            }

            var canonicalLabel = string.Equals(matched[0].CompanyPrefix, OtherCompanyPrefix, StringComparison.OrdinalIgnoreCase)
                ? OtherCompanyPrefix
                : matched[0].CompanyPrefix;

            return [new OpenAiModelGroup(canonicalLabel, canonicalLabel, IsFreeCategory: false, matched)];
        }

        var groups = new List<OpenAiModelGroup>();

        var freeModels = eligible.Where(m => m.IsFree).ToList();
        if (freeModels.Count > 0)
        {
            groups.Add(new OpenAiModelGroup(FreeCategoryKey, FreeCategoryLabel, IsFreeCategory: true, freeModels));
        }

        var companyBuckets = new Dictionary<string, List<AvailableModelInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in eligible)
        {
            var prefix = model.CompanyPrefix;
            if (!companyBuckets.TryGetValue(prefix, out var bucket))
            {
                bucket = [];
                companyBuckets[prefix] = bucket;
            }

            bucket.Add(model);
        }

        var orderedPrefixes = companyBuckets.Keys
            .OrderBy(k => string.Equals(k, OtherCompanyPrefix, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase);

        foreach (var key in orderedPrefixes)
        {
            var bucket = companyBuckets[key];
            var label = string.Equals(key, OtherCompanyPrefix, StringComparison.OrdinalIgnoreCase)
                ? OtherCompanyPrefix
                : bucket[0].CompanyPrefix;

            groups.Add(new OpenAiModelGroup(label, label, IsFreeCategory: false, bucket));
        }

        return groups;
    }

    private static bool IsFreeKey(string key) =>
        string.Equals(key, FreeCategoryKey, StringComparison.Ordinal);
}
