using System.Globalization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Derived portfolio lifecycle states for an Epic task.
/// </summary>
public enum EpicLifecycleState
{
    Maturing,
    InDelivery,
    Verifying,
    GapsFound,
    ReadyForSignOff,
    Closed
}

/// <summary>
/// Filter scope applied to the Backlog Kanban and Visual DAG views.
/// </summary>
public enum EpicScopeMode
{
    AllWork,
    Standalone,
    SpecificEpic
}

/// <summary>
/// Top-level Backlog view mode.
/// </summary>
public enum BacklogViewMode
{
    Epics,
    Kanban,
    Dag
}

/// <summary>
/// Segmented child-task progress rollup for an Epic.
/// Terminal non-delivered statuses (<see cref="TaskOverallStatus.Rejected"/>, <see cref="TaskOverallStatus.Cancelled"/>)
/// are excluded from <see cref="TotalActive"/> and tracked in <see cref="ExcludedTerminal"/>.
/// </summary>
public sealed record EpicChildProgress(
    int TotalActive,
    int Closed,
    int Ready,
    int InFlight,
    int Open,
    int Suggested,
    int ExcludedTerminal)
{
    public double Percent(int count) =>
        TotalActive <= 0 ? 0.0 : Math.Round((double)count * 100.0 / TotalActive, 2);

    public string FormatWidthStyle(int count) =>
        FormattableString.Invariant($"width: {Percent(count):0.##}%;");
}

/// <summary>
/// Display-ready summary of an automated Epic verification round.
/// </summary>
public sealed record EpicVerificationRoundSummary(
    int RoundIndex,
    DateTime CompletedAtUtc,
    string StageId,
    string? ModelId,
    bool BuildSucceeded,
    int TestsTotal,
    int TestsPassed,
    int TestsFailed,
    string BaselineSummary,
    EpicVerificationVerdict Verdict,
    string ReportBody,
    IReadOnlyList<int> ProposedTaskIds)
{
    public string VerdictLabel => Verdict == EpicVerificationVerdict.GapsFound ? "Gaps Found" : "Passed";
    public string VerdictBadgeCssClass => Verdict == EpicVerificationVerdict.GapsFound ? "badge-amber" : "badge-emerald";
    public string ReportExcerpt => EpicPresentationHelper.BuildExcerpt(ReportBody, 220);

    public static EpicVerificationRoundSummary FromRecord(EpicVerificationRoundRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new EpicVerificationRoundSummary(
            record.RoundIndex,
            record.CompletedAtUtc,
            record.StageId,
            record.ModelId,
            record.BuildSucceeded,
            record.TestsTotal,
            record.TestsPassed,
            record.TestsFailed,
            record.BaselineSummary,
            record.Verdict,
            record.ReportBody,
            record.ProposedTaskIds ?? Array.Empty<int>());
    }
}

/// <summary>
/// Aggregated portfolio card model for an Epic and its child tasks.
/// </summary>
public sealed record EpicOverviewItem(
    ForgeTask Epic,
    EpicLifecycleState LifecycleState,
    string LifecycleLabel,
    string LifecycleBadgeCssClass,
    string ObjectiveExcerpt,
    EpicChildProgress Progress,
    IReadOnlyList<ForgeTask> Children,
    IReadOnlyList<EpicVerificationRoundSummary> VerificationRounds,
    int CurrentRoundNumber,
    int SuggestedChildCount,
    IReadOnlyList<int> ActiveFollowUpIds)
{
    public EpicVerificationRoundSummary? LatestRound =>
        VerificationRounds.Count > 0 ? VerificationRounds[^1] : null;
}

/// <summary>
/// Kanban swimlane grouping when "Group by Epic" is enabled in All Work mode.
/// </summary>
public sealed record EpicSwimlaneGroup(
    int? EpicId,
    string Title,
    ForgeTask? Epic,
    IReadOnlyList<ForgeTask> Tasks)
{
    public bool IsStandalone => !EpicId.HasValue;
}

/// <summary>
/// Pure static presentation and rollup helper for Epics, portfolio cards, verification rounds,
/// Kanban scope filtering, and Group-by-Epic swimlanes.
/// </summary>
public static class EpicPresentationHelper
{
    public const int DefaultObjectiveExcerptLength = 180;
    public const string EpicRouteParameter = "epicId";
    public const string ViewQueryParameter = "view";
    public const string ScopeValueAll = "ALL";
    public const string ScopeValueStandalone = "STANDALONE";

    public static bool TryParseViewMode(string? rawView, out BacklogViewMode mode)
    {
        mode = BacklogViewMode.Kanban;
        if (string.IsNullOrWhiteSpace(rawView))
        {
            return false;
        }

        switch (rawView.Trim().ToLowerInvariant())
        {
            case "epics":
                mode = BacklogViewMode.Epics;
                return true;
            case "kanban":
                mode = BacklogViewMode.Kanban;
                return true;
            case "dag":
                mode = BacklogViewMode.Dag;
                return true;
            default:
                return false;
        }
    }

    public static string FormatScopeValue(EpicScopeMode mode, int? epicId) => mode switch
    {
        EpicScopeMode.Standalone => ScopeValueStandalone,
        EpicScopeMode.SpecificEpic when epicId is > 0 => epicId.Value.ToString(CultureInfo.InvariantCulture),
        _ => ScopeValueAll
    };

    public static (EpicScopeMode Mode, int? EpicId) ParseScopeValue(string? rawScope)
    {
        if (string.IsNullOrWhiteSpace(rawScope) ||
            string.Equals(rawScope, ScopeValueAll, StringComparison.OrdinalIgnoreCase))
        {
            return (EpicScopeMode.AllWork, null);
        }

        if (string.Equals(rawScope, ScopeValueStandalone, StringComparison.OrdinalIgnoreCase))
        {
            return (EpicScopeMode.Standalone, null);
        }

        if (int.TryParse(rawScope.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0)
        {
            return (EpicScopeMode.SpecificEpic, parsedId);
        }

        return (EpicScopeMode.AllWork, null);
    }

    public static IReadOnlyList<ForgeTask> GetWorkspaceEpics(
        IEnumerable<ForgeTask> tasks,
        bool includeArchivedCutoff = false)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return tasks
            .Where(t => t.Kind == TaskKind.Epic &&
                        t.Status is not (TaskOverallStatus.Triage or TaskOverallStatus.Draft) &&
                        (includeArchivedCutoff || TaskRecencyAndRetentionHelper.IsRetainedInBacklog(t)))
            .OrderBy(t => t.Status == TaskOverallStatus.Closed ? 1 : 0)
            .ThenBy(t => t.Priority)
            .ThenBy(t => t.Id)
            .ToList();
    }

    public static IReadOnlyList<EpicOverviewItem> BuildPortfolioItems(
        IReadOnlyList<ForgeTask> retainedTasks,
        IReadOnlyList<ForgeTask> allLookupTasks,
        int? activeTaskId = null,
        IReadOnlyCollection<int>? runningTaskIds = null,
        IReadOnlyDictionary<int, IReadOnlyList<int>>? dependenciesMap = null)
    {
        ArgumentNullException.ThrowIfNull(retainedTasks);
        ArgumentNullException.ThrowIfNull(allLookupTasks);

        var epics = GetWorkspaceEpics(retainedTasks, includeArchivedCutoff: false);
        return epics
            .Select(epic => BuildEpicOverviewItem(epic, allLookupTasks, activeTaskId, runningTaskIds, dependenciesMap))
            .ToList();
    }

    public static IReadOnlyList<ForgeTask> GetVisibleChildren(
        int epicId,
        IReadOnlyList<ForgeTask> allWorkspaceTasks)
    {
        ArgumentNullException.ThrowIfNull(allWorkspaceTasks);
        return allWorkspaceTasks
            .Where(t => t.ParentTaskId == epicId && t.Status != TaskOverallStatus.Triage)
            .OrderBy(t => t.Priority)
            .ThenBy(t => t.Id)
            .ToList();
    }

    public static EpicOverviewItem BuildEpicOverviewItem(
        ForgeTask epic,
        IReadOnlyList<ForgeTask> allWorkspaceTasks,
        int? activeTaskId = null,
        IReadOnlyCollection<int>? runningTaskIds = null,
        IReadOnlyDictionary<int, IReadOnlyList<int>>? dependenciesMap = null)
    {
        ArgumentNullException.ThrowIfNull(epic);
        ArgumentNullException.ThrowIfNull(allWorkspaceTasks);

        var children = GetVisibleChildren(epic.Id, allWorkspaceTasks);

        var progress = ComputeChildProgress(children, allWorkspaceTasks, activeTaskId, runningTaskIds, dependenciesMap);
        var rounds = ReadVerificationRounds(epic);
        var currentRound = GetCurrentVerificationRound(epic, rounds);
        var latestRound = rounds.Count > 0 ? rounds[^1] : null;
        var activeFollowUpIds = ResolveActiveFollowUpIds(latestRound, children);

        var lifecycleState = DeriveLifecycleState(epic, children, progress, rounds, activeFollowUpIds, activeTaskId, runningTaskIds);
        var (label, badgeClass) = FormatLifecycleBadge(lifecycleState, progress, currentRound, latestRound?.RoundIndex ?? currentRound);
        var suggestedChildCount = children.Count(c => c.Status == TaskOverallStatus.Suggested);

        return new EpicOverviewItem(
            Epic: epic,
            LifecycleState: lifecycleState,
            LifecycleLabel: label,
            LifecycleBadgeCssClass: badgeClass,
            ObjectiveExcerpt: BuildExcerpt(epic.Description, DefaultObjectiveExcerptLength),
            Progress: progress,
            Children: children,
            VerificationRounds: rounds,
            CurrentRoundNumber: currentRound,
            SuggestedChildCount: suggestedChildCount,
            ActiveFollowUpIds: activeFollowUpIds);
    }

    public static EpicChildProgress ComputeChildProgress(
        IReadOnlyList<ForgeTask> children,
        IReadOnlyList<ForgeTask> allWorkspaceTasks,
        int? activeTaskId = null,
        IReadOnlyCollection<int>? runningTaskIds = null,
        IReadOnlyDictionary<int, IReadOnlyList<int>>? dependenciesMap = null)
    {
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(allWorkspaceTasks);

        int closed = 0;
        int ready = 0;
        int inFlight = 0;
        int open = 0;
        int suggested = 0;
        int excluded = 0;

        foreach (var child in children)
        {
            if (child.Status is TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled or TaskOverallStatus.Triage)
            {
                excluded++;
                continue;
            }

            if (child.Status == TaskOverallStatus.Draft)
            {
                suggested++;
                continue;
            }

            IReadOnlyList<int>? prereqs = null;
            dependenciesMap?.TryGetValue(child.Id, out prereqs);

            var column = BacklogStatusClassifier.GetColumn(
                child,
                activeTaskId: activeTaskId,
                runningTaskIds: runningTaskIds,
                allTasks: allWorkspaceTasks,
                prerequisiteIds: prereqs);

            switch (column)
            {
                case BacklogKanbanColumn.Closed:
                    // Failed counts toward active total as non-closed open/attention unless rejected/cancelled.
                    if (child.Status == TaskOverallStatus.Closed)
                    {
                        closed++;
                    }
                    else
                    {
                        open++;
                    }
                    break;
                case BacklogKanbanColumn.ReadyForReview:
                    ready++;
                    break;
                case BacklogKanbanColumn.InFlight:
                    inFlight++;
                    break;
                case BacklogKanbanColumn.Suggested:
                    suggested++;
                    break;
                default:
                    open++;
                    break;
            }
        }

        var totalActive = closed + ready + inFlight + open + suggested;
        return new EpicChildProgress(
            TotalActive: totalActive,
            Closed: closed,
            Ready: ready,
            InFlight: inFlight,
            Open: open,
            Suggested: suggested,
            ExcludedTerminal: excluded);
    }

    public static EpicLifecycleState DeriveLifecycleState(
        ForgeTask epic,
        IReadOnlyList<ForgeTask> children,
        EpicChildProgress progress,
        IReadOnlyList<EpicVerificationRoundSummary> rounds,
        IReadOnlyList<int> activeFollowUpIds,
        int? activeTaskId = null,
        IReadOnlyCollection<int>? runningTaskIds = null)
    {
        ArgumentNullException.ThrowIfNull(epic);
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(rounds);
        ArgumentNullException.ThrowIfNull(activeFollowUpIds);

        if (epic.Status == TaskOverallStatus.Closed)
        {
            return EpicLifecycleState.Closed;
        }

        if (epic.Status == TaskOverallStatus.Ready)
        {
            return EpicLifecycleState.ReadyForSignOff;
        }

        var isEpicRunning = BacklogStatusClassifier.IsRunning(epic, activeTaskId, runningTaskIds) ||
                            BacklogStatusClassifier.IsInFlight(epic, activeTaskId, runningTaskIds);
        if (isEpicRunning)
        {
            return EpicLifecycleState.Verifying;
        }

        var latestRound = rounds.Count > 0 ? rounds[^1] : null;
        if (latestRound?.Verdict == EpicVerificationVerdict.GapsFound || activeFollowUpIds.Count > 0)
        {
            return EpicLifecycleState.GapsFound;
        }

        if (epic.Status is TaskOverallStatus.Suggested or TaskOverallStatus.Draft)
        {
            return EpicLifecycleState.Maturing;
        }

        if (progress.TotalActive == 0)
        {
            return EpicLifecycleState.Maturing;
        }

        if (progress.Suggested == progress.TotalActive)
        {
            return EpicLifecycleState.Maturing;
        }

        return EpicLifecycleState.InDelivery;
    }

    public static (string Label, string BadgeCssClass) FormatLifecycleBadge(
        EpicLifecycleState state,
        EpicChildProgress progress,
        int currentRound,
        int latestRoundIndex) => state switch
    {
        EpicLifecycleState.Maturing => ("Maturing", "badge-amber"),
        EpicLifecycleState.InDelivery => (
            progress.TotalActive > 0
                ? $"In Delivery ({progress.Closed}/{progress.TotalActive} Closed)"
                : "In Delivery",
            "badge-indigo"),
        EpicLifecycleState.Verifying => (
            currentRound > 0 ? $"Verifying (Round {currentRound})" : "Verifying",
            "badge-purple"),
        EpicLifecycleState.GapsFound => (
            latestRoundIndex > 0 ? $"Gaps Found (Round {latestRoundIndex})" : "Gaps Found",
            "badge-amber"),
        EpicLifecycleState.ReadyForSignOff => ("Ready for Sign-Off", "badge-teal"),
        EpicLifecycleState.Closed => ("Closed", "badge-emerald"),
        _ => ("In Delivery", "badge-indigo")
    };

    public static IReadOnlyList<EpicVerificationRoundSummary> ReadVerificationRounds(ForgeTask epic)
    {
        ArgumentNullException.ThrowIfNull(epic);
        var records = EpicVerificationContextBuilder.ReadPriorRounds(epic);
        return records
            .OrderBy(r => r.RoundIndex)
            .Select(EpicVerificationRoundSummary.FromRecord)
            .ToList();
    }

    public static int GetCurrentVerificationRound(
        ForgeTask epic,
        IReadOnlyList<EpicVerificationRoundSummary>? parsedRounds = null)
    {
        ArgumentNullException.ThrowIfNull(epic);
        var bag = PipelineDataBag.FromJson(epic.PipelineDataJson);
        var roundFromBag = bag.Get<int?>(PipelineDataBagKeys.EpicVerificationRound);
        if (roundFromBag is > 0)
        {
            return roundFromBag.Value;
        }

        var rounds = parsedRounds ?? ReadVerificationRounds(epic);
        return rounds.Count > 0 ? rounds[^1].RoundIndex : 1;
    }

    public static string BuildIdeationUrl(int? workspaceId, int epicId) =>
        WorkspaceUrlHelper.BuildPath(workspaceId, $"ideation?{EpicRouteParameter}={epicId}");

    public static string BuildEpicRouteUrl(int? workspaceId, int epicId, BacklogViewMode? view = null)
    {
        var basePath = $"{WorkspaceUrlHelper.EpicRouteSegment}/{epicId}";
        if (view is BacklogViewMode.Dag)
        {
            return WorkspaceUrlHelper.BuildPath(workspaceId, $"{basePath}?{ViewQueryParameter}=dag");
        }
        if (view is BacklogViewMode.Kanban)
        {
            return WorkspaceUrlHelper.BuildPath(workspaceId, $"{basePath}?{ViewQueryParameter}=kanban");
        }
        return WorkspaceUrlHelper.BuildPath(workspaceId, basePath);
    }

    public static string BuildNewChildTaskUrl(int? workspaceId, int epicId) =>
        WorkspaceUrlHelper.BuildPath(workspaceId, $"tasks/new?parentTaskId={epicId}");

    public static IReadOnlyList<ForgeTask> FilterTasksForKanban(
        IEnumerable<ForgeTask> tasks,
        EpicScopeMode scopeMode,
        int? scopedEpicId)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        // Mergeable Kanban columns never contain TaskKind.Epic rows.
        var nonEpic = tasks.Where(t => t.Kind != TaskKind.Epic);

        return scopeMode switch
        {
            EpicScopeMode.Standalone => nonEpic.Where(t => !t.ParentTaskId.HasValue).ToList(),
            EpicScopeMode.SpecificEpic when scopedEpicId is > 0 => nonEpic.Where(t => t.ParentTaskId == scopedEpicId.Value).ToList(),
            _ => nonEpic.ToList()
        };
    }

    public static IReadOnlyList<ForgeTask> FilterTasksForDag(
        IEnumerable<ForgeTask> tasks,
        EpicScopeMode scopeMode,
        int? scopedEpicId)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        return scopeMode switch
        {
            EpicScopeMode.Standalone => tasks.Where(t => t.Kind != TaskKind.Epic && !t.ParentTaskId.HasValue).ToList(),
            EpicScopeMode.SpecificEpic when scopedEpicId is > 0 => tasks.Where(t => t.ParentTaskId == scopedEpicId.Value && t.Kind != TaskKind.Epic).ToList(),
            _ => tasks.ToList()
        };
    }

    public static IReadOnlyList<EpicSwimlaneGroup> GroupTasksByEpicSwimlanes(
        IReadOnlyList<ForgeTask> kanbanTasks,
        IReadOnlyList<ForgeTask> allWorkspaceTasks)
    {
        ArgumentNullException.ThrowIfNull(kanbanTasks);
        ArgumentNullException.ThrowIfNull(allWorkspaceTasks);

        var epicMap = allWorkspaceTasks
            .Where(t => t.Kind == TaskKind.Epic)
            .ToDictionary(t => t.Id);

        var groups = new List<EpicSwimlaneGroup>();
        var groupedByParent = kanbanTasks
            .Where(t => t.ParentTaskId.HasValue)
            .GroupBy(t => t.ParentTaskId!.Value)
            .OrderBy(g => epicMap.TryGetValue(g.Key, out var epic) ? epic.Priority : int.MaxValue)
            .ThenBy(g => g.Key);

        foreach (var group in groupedByParent)
        {
            epicMap.TryGetValue(group.Key, out var epic);
            var title = epic != null ? $"#{epic.Id} {epic.Title}" : $"Epic #{group.Key}";
            groups.Add(new EpicSwimlaneGroup(group.Key, title, epic, group.ToList()));
        }

        var standalone = kanbanTasks.Where(t => !t.ParentTaskId.HasValue).ToList();
        if (standalone.Count > 0 || groups.Count == 0)
        {
            groups.Add(new EpicSwimlaneGroup(null, "Standalone Tasks", null, standalone));
        }

        return groups;
    }

    public static string BuildExcerpt(string? markdown, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxLength <= 0)
        {
            return string.Empty;
        }

        var cleaned = string.Join(' ', markdown.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length <= maxLength)
        {
            return cleaned;
        }

        return cleaned[..Math.Max(1, maxLength - 1)].TrimEnd() + "…";
    }

    private static IReadOnlyList<int> ResolveActiveFollowUpIds(
        EpicVerificationRoundSummary? latestRound,
        IReadOnlyList<ForgeTask> children)
    {
        if (latestRound == null || latestRound.ProposedTaskIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var activeChildIds = children
            .Where(c => c.Status is not (TaskOverallStatus.Closed or TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled))
            .Select(c => c.Id)
            .ToHashSet();

        return latestRound.ProposedTaskIds
            .Where(activeChildIds.Contains)
            .Distinct()
            .ToList();
    }
}
