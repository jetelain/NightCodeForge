using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Presentation formatting helpers for <see cref="TaskPriority"/> selectors and compact proposal summary rows.
/// Keeps Razor UI components free of hardcoded priority label strings.
/// </summary>
public static class TaskPriorityPresentationHelper
{
    public const int DefaultCollapsedTitleMaxLength = 72;

    public static IReadOnlyList<int> AllPriorities { get; } =
    [
        TaskPriority.Critical,
        TaskPriority.High,
        TaskPriority.Normal,
        TaskPriority.Low,
        TaskPriority.Trivial
    ];

    public static string GetCompactLabel(int priority) => priority switch
    {
        TaskPriority.Critical => "P1 · Critical",
        TaskPriority.High => "P2 · High",
        TaskPriority.Normal => "P3 · Normal",
        TaskPriority.Low => "P4 · Low",
        TaskPriority.Trivial => "P5 · Trivial",
        _ => TaskPriority.GetShortLabel(priority)
    };

    public static string FormatCollapsedProposalBadgeLabel(bool isApprovedState, int? createdTaskId)
    {
        var prefix = isApprovedState ? "Queued" : "Saved";
        return createdTaskId.HasValue ? $"{prefix} #{createdTaskId.Value}" : prefix;
    }

    public static string FormatCollapsedProposalTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "Untitled Proposal";
        }

        var trimmed = title.Trim();
        return trimmed.Length <= DefaultCollapsedTitleMaxLength
            ? trimmed
            : $"{trimmed[..(DefaultCollapsedTitleMaxLength - 1)].TrimEnd()}…";
    }
}
