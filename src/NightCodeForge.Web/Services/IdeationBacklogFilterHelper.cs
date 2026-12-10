using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation and filtering helpers for the Ideation Backlog / Suggestions tab.
/// </summary>
public static class IdeationBacklogFilterHelper
{
    public const int DefaultDescriptionPreviewMaxLength = 180;

    /// <summary>
    /// Filters workspace tasks strictly to <see cref="TaskOverallStatus.Suggested"/>,
    /// applies search and priority filters, and orders deterministically (Priority ascending, then newest first).
    /// </summary>
    public static IReadOnlyList<ForgeTask> FilterSuggestions(
        IEnumerable<ForgeTask>? tasks,
        string? searchQuery,
        int? priorityFilter)
    {
        if (tasks == null)
        {
            return Array.Empty<ForgeTask>();
        }

        IEnumerable<ForgeTask> query = tasks.Where(t => t.Status == TaskOverallStatus.Suggested);

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            if (int.TryParse(q.TrimStart('#'), out var searchId))
            {
                query = query.Where(t =>
                    t.Id == searchId ||
                    t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(t.Description) && t.Description.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }
            else
            {
                query = query.Where(t =>
                    t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(t.Description) && t.Description.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }
        }

        if (priorityFilter is >= TaskPriority.Critical and <= TaskPriority.Trivial)
        {
            query = query.Where(t => t.Priority == priorityFilter.Value);
        }

        return query
            .OrderBy(t => t.Priority)
            .ThenByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .ToList();
    }

    public static int CountSuggestions(IEnumerable<ForgeTask>? tasks) =>
        tasks?.Count(t => t.Status == TaskOverallStatus.Suggested) ?? 0;

    public static string BuildDescriptionPreview(string? description, int maxLength = DefaultDescriptionPreviewMaxLength)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return "No additional notes provided.";
        }

        var collapsed = string.Join(
            ' ',
            description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength)
        {
            return collapsed;
        }

        return collapsed[..(maxLength - 1)].TrimEnd() + "…";
    }

    public static string GetOriginLabel(TaskOrigin origin) => origin switch
    {
        TaskOrigin.Ideation => "Ideation",
        TaskOrigin.UntrustedIntake => "Intake",
        TaskOrigin.Import => "Import",
        TaskOrigin.GitHubIssue => "GitHub",
        _ => "Manual"
    };

    public static string GetOriginIcon(TaskOrigin origin) => origin switch
    {
        TaskOrigin.Ideation => "💡",
        TaskOrigin.UntrustedIntake => "🛡️",
        TaskOrigin.Import => "📥",
        TaskOrigin.GitHubIssue => "🐙",
        _ => "📝"
    };

    public static string GetPriorityBadgeClass(int priority) => priority switch
    {
        TaskPriority.Critical => "badge-crimson",
        TaskPriority.High => "badge-amber",
        TaskPriority.Normal => "badge-indigo",
        _ => "badge-gray"
    };
}
