namespace NightCodeForge.Installer.Core.Services;

using NightCodeForge.Installer.Core.Models;

/// <summary>
/// AOT- and compiled-binding-safe helper for capability filtering, company prefix extraction,
/// and category option construction in the standalone Installer.
/// </summary>
public static class OpenAiDiscoveredModelGroupingHelper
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

    public static bool HasAnyCapabilityMetadata(IEnumerable<OpenAiDiscoveredModel>? models)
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

    public static IReadOnlyList<OpenAiModelCategoryOption> BuildCategoryOptions(
        IReadOnlyList<OpenAiDiscoveredModel> models,
        bool onlyCompatible)
    {
        ArgumentNullException.ThrowIfNull(models);

        var validModels = models.Where(m => m is not null).ToList();
        if (validModels.Count == 0)
        {
            return Array.Empty<OpenAiModelCategoryOption>();
        }

        var eligible = validModels
            .Where(m => !onlyCompatible || m.IsAgentCompatible)
            .ToList();

        var options = new List<OpenAiModelCategoryOption>
        {
            new(AllCategoryKey, AllCategoryLabel, eligible.Count, IsAll: true)
        };

        var freeCount = eligible.Count(m => m.IsFree);
        if (freeCount > 0)
        {
            options.Add(new OpenAiModelCategoryOption(FreeCategoryKey, FreeCategoryLabel, freeCount, IsFree: true));
        }

        var companyCounts = new Dictionary<string, (string CanonicalLabel, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in eligible)
        {
            var prefix = model.CompanyPrefix;
            if (companyCounts.TryGetValue(prefix, out var entry))
            {
                companyCounts[prefix] = (entry.CanonicalLabel, entry.Count + 1);
            }
            else
            {
                var canonical = string.Equals(prefix, OtherCompanyPrefix, StringComparison.OrdinalIgnoreCase)
                    ? OtherCompanyPrefix
                    : prefix;
                companyCounts[prefix] = (canonical, 1);
            }
        }

        var orderedPrefixes = companyCounts.Keys
            .OrderBy(k => string.Equals(k, OtherCompanyPrefix, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase);

        foreach (var key in orderedPrefixes)
        {
            var (label, count) = companyCounts[key];
            options.Add(new OpenAiModelCategoryOption(label, label, count));
        }

        return options;
    }

    public static IReadOnlyList<OpenAiDiscoveredModel> FilterModels(
        IReadOnlyList<OpenAiDiscoveredModel> models,
        bool onlyCompatible,
        OpenAiModelCategoryOption? selectedCategory,
        string? searchText)
    {
        ArgumentNullException.ThrowIfNull(models);

        var trimmedSearch = searchText?.Trim();
        IEnumerable<OpenAiDiscoveredModel> query = models.Where(m => m is not null);

        if (onlyCompatible)
        {
            query = query.Where(m => m.IsAgentCompatible);
        }

        if (selectedCategory is not null && !selectedCategory.IsAll)
        {
            if (selectedCategory.IsFree ||
                string.Equals(selectedCategory.Key, FreeCategoryKey, StringComparison.Ordinal))
            {
                query = query.Where(m => m.IsFree);
            }
            else
            {
                var categoryKey = selectedCategory.Key;
                query = query.Where(m => string.Equals(m.CompanyPrefix, categoryKey, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (!string.IsNullOrWhiteSpace(trimmedSearch))
        {
            query = query.Where(m =>
                m.ModelId.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase));
        }

        return query.ToList();
    }

    public static OpenAiDiscoveredModel? SelectPreferredInitialModel(
        IReadOnlyList<OpenAiDiscoveredModel> filteredModels,
        IReadOnlyList<OpenAiDiscoveredModel> allModels)
    {
        ArgumentNullException.ThrowIfNull(filteredModels);
        ArgumentNullException.ThrowIfNull(allModels);

        return filteredModels.FirstOrDefault(m => m is not null && m.IsAgentCompatible)
            ?? allModels.FirstOrDefault(m => m is not null && m.IsAgentCompatible)
            ?? filteredModels.FirstOrDefault(m => m is not null);
    }
}
