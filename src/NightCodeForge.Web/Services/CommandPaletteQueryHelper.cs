using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure, stateless filtering, ranking, task eligibility, and smart routing helper
/// for the global Command Palette.
/// </summary>
public static class CommandPaletteQueryHelper
{
    private const int ExactTaskIdHashBonus = 50;
    private const int ExactTaskIdScore = 1000;
    private const int PrefixTaskIdBaseScore = 800;
    private const int ExactLabelScore = 700;
    private const int PrefixLabelScore = 600;
    private const int WordBoundaryLabelScore = 500;
    private const int SubstringLabelScore = 400;
    private const int ExactKeywordScore = 380;
    private const int PrefixKeywordScore = 320;
    private const int SubstringKeywordScore = 260;
    private const int SubstringSubtitleScore = 180;
    private const int SubstringCategoryScore = 120;
    private const int MultiTokenBaseScore = 100;

    private static readonly CommandPaletteCategory[] CanonicalCategoryOrder =
    [
        CommandPaletteCategory.Navigation,
        CommandPaletteCategory.Workspace,
        CommandPaletteCategory.Tasks,
        CommandPaletteCategory.Actions
    ];

    /// <summary>
    /// Returns false for internal <see cref="TaskOverallStatus.Triage"/> and <see cref="TaskOverallStatus.Draft"/>
    /// records so they never pollute the global Command Palette.
    /// </summary>
    public static bool IsTaskEligibleForPalette(ForgeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Status is not TaskOverallStatus.Triage and not TaskOverallStatus.Draft;
    }

    /// <summary>
    /// Determines whether a task is considered actively running in the pipeline.
    /// </summary>
    public static bool IsTaskActivelyRunning(ForgeTask task, IReadOnlySet<int> activeTaskIds)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(activeTaskIds);

        if (activeTaskIds.Contains(task.Id))
        {
            return true;
        }

        return task.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
               !string.IsNullOrWhiteSpace(task.CurrentStageId);
    }

    /// <summary>
    /// Computes the smart-routed workspace-scoped path for a task:
    /// Ready -> review/{id}, actively running -> inspector/{id}, otherwise -> tasks/{id}.
    /// </summary>
    public static string ResolveTaskRoute(
        ForgeTask task,
        IReadOnlySet<int> activeTaskIds,
        int? activeWorkspaceId)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(activeTaskIds);

        string subPath;
        if (task.Status == TaskOverallStatus.Ready)
        {
            subPath = $"review/{task.Id}";
        }
        else if (IsTaskActivelyRunning(task, activeTaskIds))
        {
            subPath = $"inspector/{task.Id}";
        }
        else
        {
            subPath = $"tasks/{task.Id}";
        }

        return WorkspaceUrlHelper.BuildPath(activeWorkspaceId, subPath);
    }

    /// <summary>
    /// Filters, scores, ranks, groups, and caps Command Palette items for the supplied query.
    /// </summary>
    public static CommandPaletteQueryResult FilterAndRank(
        IReadOnlyList<CommandPaletteItem> allItems,
        string? query,
        int defaultMaxPerCategory = CommandPaletteConstants.DefaultMaxItemsPerCategory,
        int maxPerCategory = CommandPaletteConstants.MaxItemsPerCategory,
        int maxTotal = CommandPaletteConstants.MaxTotalItems)
    {
        ArgumentNullException.ThrowIfNull(allItems);

        if (string.IsNullOrWhiteSpace(query))
        {
            return BuildDefaultResult(allItems, defaultMaxPerCategory, maxTotal);
        }

        var trimmed = query.Trim();
        var hasNumericQuery = TryParseNumericTaskQuery(trimmed, out var numericText, out var hasHashPrefix, out var exactId);

        var scoredMatches = new List<(CommandPaletteItem Item, int Score)>();
        foreach (var item in allItems)
        {
            var score = ScoreItem(item, trimmed, hasNumericQuery, numericText, hasHashPrefix, exactId);
            if (score > 0)
            {
                scoredMatches.Add((item, score));
            }
        }

        if (scoredMatches.Count == 0)
        {
            return new CommandPaletteQueryResult(
                Array.Empty<CommandPaletteGroup>(),
                Array.Empty<CommandPaletteItem>(),
                0);
        }

        var totalMatches = scoredMatches.Count;

        var grouped = scoredMatches
            .GroupBy(x => x.Item.Category)
            .Select(g =>
            {
                var ordered = g
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Item.DefaultSortOrder)
                    .ThenBy(x => x.Item.Label, StringComparer.OrdinalIgnoreCase)
                    .Take(maxPerCategory)
                    .ToList();

                return new
                {
                    Category = g.Key,
                    TopScore = ordered[0].Score,
                    CanonicalIndex = Array.IndexOf(CanonicalCategoryOrder, g.Key),
                    Items = ordered.Select(x => x.Item).ToList()
                };
            })
            .OrderByDescending(g => g.TopScore)
            .ThenBy(g => g.CanonicalIndex)
            .ToList();

        var groups = new List<CommandPaletteGroup>(grouped.Count);
        var flatItems = new List<CommandPaletteItem>();
        var remaining = maxTotal;

        foreach (var g in grouped)
        {
            if (remaining <= 0)
            {
                break;
            }

            var capped = g.Items.Count <= remaining ? g.Items : g.Items.Take(remaining).ToList();
            if (capped.Count == 0)
            {
                continue;
            }

            groups.Add(new CommandPaletteGroup(
                g.Category,
                CommandPaletteConstants.GetCategoryTitle(g.Category),
                capped));
            flatItems.AddRange(capped);
            remaining -= capped.Count;
        }

        return new CommandPaletteQueryResult(groups, flatItems, totalMatches);
    }

    /// <summary>
    /// Computes the display badge text and CSS modifier class for a task item.
    /// </summary>
    public static (string BadgeText, string BadgeCssClass) ResolveTaskBadge(
        ForgeTask task,
        bool isActivelyRunning)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (task.Status == TaskOverallStatus.Ready)
        {
            return ("Ready", CommandPaletteConstants.BadgeClassReady);
        }

        if (isActivelyRunning)
        {
            return (CommandPaletteConstants.RunningBadgeText, CommandPaletteConstants.BadgeClassRunning);
        }

        return task.Status switch
        {
            TaskOverallStatus.Open => ("Open", CommandPaletteConstants.BadgeClassRunning),
            TaskOverallStatus.Reviewed => ("Reviewed", CommandPaletteConstants.BadgeClassRunning),
            TaskOverallStatus.Implemented => ("Implemented", CommandPaletteConstants.BadgeClassRunning),
            TaskOverallStatus.Failed => ("Failed", CommandPaletteConstants.BadgeClassError),
            TaskOverallStatus.Closed => ("Closed", CommandPaletteConstants.BadgeClassMuted),
            TaskOverallStatus.Cancelled => ("Cancelled", CommandPaletteConstants.BadgeClassMuted),
            TaskOverallStatus.Rejected => ("Rejected", CommandPaletteConstants.BadgeClassMuted),
            TaskOverallStatus.Suggested => ("Suggested", CommandPaletteConstants.BadgeClassWarning),
            _ => (task.Status.ToString(), CommandPaletteConstants.BadgeClassMuted)
        };
    }

    private static CommandPaletteQueryResult BuildDefaultResult(
        IReadOnlyList<CommandPaletteItem> allItems,
        int defaultMaxPerCategory,
        int maxTotal)
    {
        var groups = new List<CommandPaletteGroup>();
        var flatItems = new List<CommandPaletteItem>();
        var remaining = maxTotal;

        foreach (var category in CanonicalCategoryOrder)
        {
            if (remaining <= 0)
            {
                break;
            }

            var categoryItems = allItems
                .Where(item => item.Category == category && item.IsDefaultVisible)
                .OrderBy(item => item.DefaultSortOrder)
                .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Min(defaultMaxPerCategory, remaining))
                .ToList();

            if (categoryItems.Count == 0)
            {
                continue;
            }

            groups.Add(new CommandPaletteGroup(
                category,
                CommandPaletteConstants.GetCategoryTitle(category),
                categoryItems));
            flatItems.AddRange(categoryItems);
            remaining -= categoryItems.Count;
        }

        return new CommandPaletteQueryResult(groups, flatItems, flatItems.Count);
    }

    private static bool TryParseNumericTaskQuery(
        string trimmedQuery,
        out string numericText,
        out bool hasHashPrefix,
        out int exactId)
    {
        hasHashPrefix = trimmedQuery.StartsWith('#');
        numericText = hasHashPrefix ? trimmedQuery[1..].Trim() : trimmedQuery;
        exactId = 0;

        if (numericText.Length == 0 || !numericText.All(char.IsAsciiDigit))
        {
            return false;
        }

        return int.TryParse(numericText, out exactId) && exactId > 0;
    }

    private static int ScoreItem(
        CommandPaletteItem item,
        string query,
        bool hasNumericQuery,
        string numericText,
        bool hasHashPrefix,
        int exactId)
    {
        var bestScore = 0;

        if (hasNumericQuery && item.TargetTaskId is int taskId)
        {
            if (taskId == exactId)
            {
                return ExactTaskIdScore + (hasHashPrefix ? ExactTaskIdHashBonus : 0);
            }

            var taskIdText = taskId.ToString();
            if (taskIdText.StartsWith(numericText, StringComparison.Ordinal))
            {
                var lengthPenalty = Math.Min(taskIdText.Length - numericText.Length, 40);
                bestScore = Math.Max(bestScore, PrefixTaskIdBaseScore - lengthPenalty);
            }
        }

        var label = item.Label ?? string.Empty;
        if (label.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            bestScore = Math.Max(bestScore, ExactLabelScore);
        }
        else if (label.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            bestScore = Math.Max(bestScore, PrefixLabelScore);
        }
        else if (ContainsWordPrefix(label, query))
        {
            bestScore = Math.Max(bestScore, WordBoundaryLabelScore);
        }
        else if (label.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            bestScore = Math.Max(bestScore, SubstringLabelScore);
        }

        if (item.Keywords.Count > 0)
        {
            foreach (var keyword in item.Keywords)
            {
                if (keyword.Equals(query, StringComparison.OrdinalIgnoreCase))
                {
                    bestScore = Math.Max(bestScore, ExactKeywordScore);
                }
                else if (keyword.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                {
                    bestScore = Math.Max(bestScore, PrefixKeywordScore);
                }
                else if (keyword.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    bestScore = Math.Max(bestScore, SubstringKeywordScore);
                }
            }
        }

        if (!string.IsNullOrEmpty(item.Subtitle) &&
            item.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            bestScore = Math.Max(bestScore, SubstringSubtitleScore);
        }

        var categoryTitle = CommandPaletteConstants.GetCategoryTitle(item.Category);
        if (categoryTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            bestScore = Math.Max(bestScore, SubstringCategoryScore);
        }

        if (bestScore > 0)
        {
            return bestScore;
        }

        // Multi-word fallback: all space-separated tokens must match somewhere on the item.
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length > 1 && tokens.All(token => MatchesAnyField(item, categoryTitle, token)))
        {
            return MultiTokenBaseScore + Math.Min(tokens.Length * 10, 50);
        }

        return 0;
    }

    private static bool ContainsWordPrefix(string text, string query)
    {
        var searchIndex = 0;
        while (searchIndex < text.Length)
        {
            var matchIndex = text.IndexOf(query, searchIndex, StringComparison.OrdinalIgnoreCase);
            if (matchIndex < 0)
            {
                return false;
            }

            if (matchIndex == 0 || !char.IsLetterOrDigit(text[matchIndex - 1]))
            {
                return true;
            }

            searchIndex = matchIndex + 1;
        }

        return false;
    }

    private static bool MatchesAnyField(CommandPaletteItem item, string categoryTitle, string token)
    {
        if (item.Label.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(item.Subtitle) &&
            item.Subtitle.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (categoryTitle.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var keyword in item.Keywords)
        {
            if (keyword.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
