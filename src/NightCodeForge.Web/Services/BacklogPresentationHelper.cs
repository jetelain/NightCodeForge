namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation helpers for the Backlog page empty-state discovery hero and compact archive summary.
/// </summary>
public static class BacklogPresentationHelper
{
    public const int ArchiveCutoffDays = 7;

    /// <summary>
    /// Gates the zero-task discovery empty state so active workspaces never flash onboarding during loading.
    /// </summary>
    public static bool ShouldShowEmptyHero(bool isLoading, int retainedCount, int archivedCutoffCount) =>
        !isLoading && retainedCount == 0 && archivedCutoffCount == 0;

    /// <summary>
    /// Formats the compact toolbar archive link summary (e.g. "45 active · 107 archived (&gt;7d) →").
    /// </summary>
    public static string FormatArchiveSummary(int activeCount, int archivedCutoffCount)
    {
        var safeActive = Math.Max(0, activeCount);
        var safeArchived = Math.Max(0, archivedCutoffCount);

        return safeArchived > 0
            ? $"{safeActive} active · {safeArchived} archived (>{ArchiveCutoffDays}d) →"
            : $"{safeActive} active →";
    }
}
