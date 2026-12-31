using System.Globalization;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Default implementation of IDagLayoutEngine.
/// Performs topological ranking, node placement, and culture-invariant SVG path generation.
/// </summary>
public class DagLayoutEngine : IDagLayoutEngine
{
    public const double NodeWidth = 220;
    public const double NodeHeight = 76;
    public const double ColSpacing = 280;
    public const double RowSpacing = 100;
    public const double PadLeft = 40;
    public const double PadTop = 40;

    public DagGraphLayout ComputeLayout(
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlyList<(int TaskId, int DependsOnTaskId)> dependencies,
        int? activeTaskId = null,
        IReadOnlyList<ForgeTask>? allWorkspaceTasks = null,
        IReadOnlyCollection<int>? runningTaskIds = null)
    {
        var layout = new DagGraphLayout();
        if (tasks == null || tasks.Count == 0)
        {
            return layout;
        }

        var runningSet = new HashSet<int>(runningTaskIds ?? Array.Empty<int>());
        if (activeTaskId.HasValue && activeTaskId.Value > 0)
        {
            runningSet.Add(activeTaskId.Value);
        }

        var taskMap = tasks.ToDictionary(t => t.Id);
        var fullTaskMap = (allWorkspaceTasks ?? tasks).ToDictionary(t => t.Id);
        var lookupTasks = fullTaskMap.Values.ToList();

        // Filter valid dependencies where both endpoints exist in the visible task set (for layout ranking and SVG edges)
        var validDeps = (dependencies ?? Array.Empty<(int, int)>())
            .Where(d => taskMap.ContainsKey(d.TaskId) && taskMap.ContainsKey(d.DependsOnTaskId))
            .ToList();

        // Build prereq map: TaskId -> List of visible DependsOnTaskId (for topological ranking)
        // Build dependent map: DependsOnTaskId -> List of visible TaskId
        // Build allPrereqMap: TaskId -> List of all DependsOnTaskId (for blocker evaluation against fullTaskMap)
        var prereqMap = new Dictionary<int, List<int>>();
        var dependentMap = new Dictionary<int, List<int>>();
        var allPrereqMap = new Dictionary<int, List<int>>();
        foreach (var task in tasks)
        {
            prereqMap[task.Id] = new List<int>();
            dependentMap[task.Id] = new List<int>();
            allPrereqMap[task.Id] = new List<int>();
        }

        foreach (var (taskId, dependsOnId) in validDeps)
        {
            prereqMap[taskId].Add(dependsOnId);
            dependentMap[dependsOnId].Add(taskId);
        }

        foreach (var (taskId, dependsOnId) in dependencies ?? Array.Empty<(int, int)>())
        {
            if (allPrereqMap.TryGetValue(taskId, out var allPrereqs))
            {
                allPrereqs.Add(dependsOnId);
            }
        }

        // Identify connected tasks (tasks that have prerequisites or dependents)
        var connectedTaskIds = new HashSet<int>(
            tasks.Where(t => prereqMap[t.Id].Count > 0 || dependentMap[t.Id].Count > 0)
                 .Select(t => t.Id));

        var connectedTasks = tasks.Where(t => connectedTaskIds.Contains(t.Id)).ToList();
        var independentTasks = tasks.Where(t => !connectedTaskIds.Contains(t.Id)).ToList();

        // Compute rank per node: Rank = max(prereqs rank) + 1, root = 0
        var ranks = new Dictionary<int, int>();

        int GetRank(int id, HashSet<int> visiting)
        {
            if (ranks.TryGetValue(id, out var r)) return r;
            if (visiting.Contains(id)) return 0; // Cycle safety

            visiting.Add(id);
            int maxPrereqRank = -1;

            if (prereqMap.TryGetValue(id, out var prereqs))
            {
                foreach (var p in prereqs)
                {
                    var pr = GetRank(p, visiting);
                    if (pr > maxPrereqRank) maxPrereqRank = pr;
                }
            }

            visiting.Remove(id);
            var computed = maxPrereqRank + 1;
            ranks[id] = computed;
            return computed;
        }

        foreach (var task in connectedTasks)
        {
            GetRank(task.Id, new HashSet<int>());
        }

        var nodePositions = new Dictionary<int, (double X, double Y)>();
        double currentMaxX = PadLeft;
        double currentMaxY = PadTop;

        int maxConnectedRank = 0;
        int maxConnectedRowCount = 0;

        // 1. Layout connected tasks by rank
        if (connectedTasks.Count > 0)
        {
            var rankGroups = connectedTasks
                .GroupBy(t => ranks[t.Id])
                .OrderBy(g => g.Key)
                .ToList();

            foreach (var group in rankGroups)
            {
                var rank = group.Key;
                if (rank > maxConnectedRank) maxConnectedRank = rank;

                var items = group.OrderBy(t => t.Priority).ThenBy(t => t.Id).ToList();
                if (items.Count > maxConnectedRowCount) maxConnectedRowCount = items.Count;

                for (int i = 0; i < items.Count; i++)
                {
                    var t = items[i];
                    var x = PadLeft + rank * ColSpacing;
                    var y = PadTop + i * RowSpacing;
                    nodePositions[t.Id] = (x, y);

                    if (x + NodeWidth > currentMaxX) currentMaxX = x + NodeWidth;
                    if (y + NodeHeight > currentMaxY) currentMaxY = y + NodeHeight;

                    var node = CreateLayoutNode(t, x, y, rank, allPrereqMap[t.Id], lookupTasks, activeTaskId, runningSet);
                    layout.Nodes.Add(node);
                }
            }
        }

        // 2. Layout independent tasks in a neat, balanced multi-column grid
        if (independentTasks.Count > 0)
        {
            double baseIndependentY;
            int independentCols;

            if (connectedTasks.Count > 0)
            {
                // Place below connected pipelines with comfortable section spacing
                baseIndependentY = PadTop + (maxConnectedRowCount * RowSpacing) + 40;
                independentCols = Math.Max(3, maxConnectedRank + 1);
            }
            else
            {
                // Entire workspace has independent tasks (no dependencies defined yet)
                baseIndependentY = PadTop;
                independentCols = Math.Min(4, Math.Max(2, (int)Math.Ceiling(Math.Sqrt(independentTasks.Count * 1.5))));
            }

            var orderedIndependent = independentTasks.OrderBy(t => t.Priority).ThenBy(t => t.Id).ToList();
            for (int i = 0; i < orderedIndependent.Count; i++)
            {
                var t = orderedIndependent[i];
                var col = i % independentCols;
                var row = i / independentCols;

                var x = PadLeft + col * ColSpacing;
                var y = baseIndependentY + row * RowSpacing;
                nodePositions[t.Id] = (x, y);

                if (x + NodeWidth > currentMaxX) currentMaxX = x + NodeWidth;
                if (y + NodeHeight > currentMaxY) currentMaxY = y + NodeHeight;

                var node = CreateLayoutNode(t, x, y, 0, allPrereqMap[t.Id], lookupTasks, activeTaskId, runningSet);
                layout.Nodes.Add(node);
            }
        }

        layout.Width = Math.Max(960, currentMaxX + PadLeft);
        layout.Height = Math.Max(520, currentMaxY + PadTop);
        layout.ViewBox = FormattableString.Invariant($"0 0 {layout.Width:0.##} {layout.Height:0.##}");

        // 3. Layout edges: (DependsOnId -> TaskId) since DependsOnId precedes TaskId
        foreach (var (taskId, dependsOnId) in validDeps)
        {
            if (nodePositions.TryGetValue(dependsOnId, out var src) && nodePositions.TryGetValue(taskId, out var dst))
            {
                var srcTask = taskMap[dependsOnId];
                var isCompleted = srcTask.Status == TaskOverallStatus.Closed;
                var strokeColor = isCompleted ? "#10b981" : "#6366f1";

                var sourceX = src.X + NodeWidth;
                var sourceY = src.Y + NodeHeight / 2.0;
                var targetX = dst.X;
                var targetY = dst.Y + NodeHeight / 2.0;

                string pathData;
                if (targetX > sourceX)
                {
                    var cpOffset = Math.Max(35.0, (targetX - sourceX) * 0.45);
                    pathData = FormattableString.Invariant(
                        $"M {sourceX:0.##} {sourceY:0.##} C {sourceX + cpOffset:0.##} {sourceY:0.##}, {targetX - cpOffset:0.##} {targetY:0.##}, {targetX:0.##} {targetY:0.##}");
                }
                else
                {
                    // Loops around for reverse or same-column edges
                    var cpOffset = 45.0;
                    pathData = FormattableString.Invariant(
                        $"M {sourceX:0.##} {sourceY:0.##} C {sourceX + cpOffset:0.##} {sourceY + 30:0.##}, {targetX - cpOffset:0.##} {targetY - 30:0.##}, {targetX:0.##} {targetY:0.##}");
                }

                // Culture-invariant arrowhead polygon pointing to (targetX, targetY)
                var p1 = FormattableString.Invariant($"{targetX:0.##},{targetY:0.##}");
                var p2 = FormattableString.Invariant($"{targetX - 8:0.##},{targetY - 4.5:0.##}");
                var p3 = FormattableString.Invariant($"{targetX - 8:0.##},{targetY + 4.5:0.##}");
                var arrowPoints = $"{p1} {p2} {p3}";

                layout.Edges.Add(new DagLayoutEdge
                {
                    SourceTaskId = dependsOnId,
                    TargetTaskId = taskId,
                    SourceX = sourceX,
                    SourceY = sourceY,
                    TargetX = targetX,
                    TargetY = targetY,
                    IsCompleted = isCompleted,
                    PathData = pathData,
                    StrokeColor = strokeColor,
                    ArrowPoints = arrowPoints
                });
            }
        }

        return layout;
    }

    public DagGraphLayout ComputeEpicScopedLayout(
        ForgeTask epic,
        IReadOnlyList<ForgeTask> childTasks,
        IReadOnlyList<(int TaskId, int DependsOnTaskId)> allDependencies,
        IReadOnlyList<ForgeTask> allWorkspaceTasks,
        int? activeTaskId = null,
        IReadOnlyCollection<int>? runningTaskIds = null)
    {
        ArgumentNullException.ThrowIfNull(epic);
        ArgumentNullException.ThrowIfNull(childTasks);
        ArgumentNullException.ThrowIfNull(allDependencies);
        ArgumentNullException.ThrowIfNull(allWorkspaceTasks);

        var layout = new DagGraphLayout();
        var runningSet = new HashSet<int>(runningTaskIds ?? Array.Empty<int>());
        if (activeTaskId.HasValue && activeTaskId.Value > 0)
        {
            runningSet.Add(activeTaskId.Value);
        }

        var childMap = childTasks.ToDictionary(t => t.Id);
        var childIds = childMap.Keys.ToHashSet();
        var workspaceTaskMap = allWorkspaceTasks.ToDictionary(t => t.Id);

        // Intra-epic dependencies (both endpoints belong to this Epic).
        var intraDeps = allDependencies
            .Where(d => childIds.Contains(d.TaskId) && childIds.Contains(d.DependsOnTaskId))
            .Distinct()
            .ToList();

        // External prerequisites: child depends on a task whose ParentTaskId != epic.Id.
        var externalDeps = allDependencies
            .Where(d => childIds.Contains(d.TaskId) && !childIds.Contains(d.DependsOnTaskId))
            .Where(d => workspaceTaskMap.TryGetValue(d.DependsOnTaskId, out var ext) && ext.ParentTaskId != epic.Id)
            .Distinct()
            .ToList();

        var externalGhostIds = externalDeps
            .Select(d => d.DependsOnTaskId)
            .Distinct()
            .OrderBy(id => workspaceTaskMap[id].Priority)
            .ThenBy(id => id)
            .ToList();

        var hasGhostColumn = externalGhostIds.Count > 0;
        var childBaseCol = hasGhostColumn ? 1 : 0;

        var prereqMap = new Dictionary<int, List<int>>();
        var dependentMap = new Dictionary<int, List<int>>();
        var allPrereqMap = new Dictionary<int, List<int>>();
        foreach (var child in childTasks)
        {
            prereqMap[child.Id] = [];
            dependentMap[child.Id] = [];
            allPrereqMap[child.Id] = [];
        }

        foreach (var (taskId, dependsOnId) in intraDeps)
        {
            prereqMap[taskId].Add(dependsOnId);
            dependentMap[dependsOnId].Add(taskId);
        }

        foreach (var (taskId, dependsOnId) in allDependencies)
        {
            if (allPrereqMap.TryGetValue(taskId, out var list))
            {
                list.Add(dependsOnId);
            }
        }

        // Cycle-safe topological ranking for child tasks.
        var ranks = new Dictionary<int, int>();
        int GetRank(int id, HashSet<int> visiting)
        {
            if (ranks.TryGetValue(id, out var cached)) return cached;
            if (!visiting.Add(id)) return 0;

            int maxPrereqRank = -1;
            if (prereqMap.TryGetValue(id, out var prereqs))
            {
                foreach (var prereqId in prereqs)
                {
                    var prereqRank = GetRank(prereqId, visiting);
                    if (prereqRank > maxPrereqRank) maxPrereqRank = prereqRank;
                }
            }

            visiting.Remove(id);
            var computed = maxPrereqRank + 1;
            ranks[id] = computed;
            return computed;
        }

        foreach (var child in childTasks)
        {
            GetRank(child.Id, []);
        }

        var nodePositions = new Dictionary<int, (double X, double Y)>();
        var ghostPositions = new Dictionary<int, (double X, double Y)>();
        double currentMaxX = PadLeft + NodeWidth;
        double currentMaxY = PadTop + NodeHeight;

        // 1. Place external prerequisite ghost nodes at leftmost column (rank -1 -> x = PadLeft).
        for (int i = 0; i < externalGhostIds.Count; i++)
        {
            var extTask = workspaceTaskMap[externalGhostIds[i]];
            var x = PadLeft;
            var y = PadTop + i * RowSpacing;
            ghostPositions[extTask.Id] = (x, y);

            if (x + NodeWidth > currentMaxX) currentMaxX = x + NodeWidth;
            if (y + NodeHeight > currentMaxY) currentMaxY = y + NodeHeight;

            var isClosed = extTask.Status == TaskOverallStatus.Closed;
            layout.Nodes.Add(new DagLayoutNode
            {
                Task = extTask,
                NodeKind = DagNodeKind.ExternalPrerequisiteGhost,
                X = x,
                Y = y,
                Transform = FormattableString.Invariant($"translate({x:0.##}, {y:0.##})"),
                Rank = -1,
                IsBlocked = !isClosed,
                InspectorUrl = BuildInspectorUrl(extTask),
                ExternalParentEpicId = extTask.ParentTaskId,
                FillColor = isClosed ? "#112822" : "#1c1f2e",
                StrokeColor = isClosed ? "#10b981" : "#f59e0b",
                StatusTextColor = isClosed ? "#6ee7b7" : "#fde68a",
                StatusLabel = isClosed ? "✅ External (Closed)" : $"↗ External ({extTask.Status})",
                PriorityBg = GetPriorityBg(extTask.Priority),
                PriorityText = GetPriorityText(extTask.Priority),
                TruncatedTitle = TruncateText(extTask.Title, 24)
            });
        }

        // 2. Place child task nodes grouped by rank.
        int maxChildRank = 0;
        var rankGroups = childTasks
            .GroupBy(t => ranks[t.Id])
            .OrderBy(g => g.Key)
            .ToList();

        foreach (var group in rankGroups)
        {
            var rank = group.Key;
            if (rank > maxChildRank) maxChildRank = rank;

            var ordered = group.OrderBy(t => t.Priority).ThenBy(t => t.Id).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                var child = ordered[i];
                var x = PadLeft + (childBaseCol + rank) * ColSpacing;
                var y = PadTop + i * RowSpacing;
                nodePositions[child.Id] = (x, y);

                if (x + NodeWidth > currentMaxX) currentMaxX = x + NodeWidth;
                if (y + NodeHeight > currentMaxY) currentMaxY = y + NodeHeight;

                layout.Nodes.Add(CreateLayoutNode(
                    child,
                    x,
                    y,
                    rank,
                    allPrereqMap[child.Id],
                    allWorkspaceTasks,
                    activeTaskId,
                    runningSet));
            }
        }

        // 3. Place terminal Epic Verification Gate sink node in rightmost column.
        var sinkCol = childTasks.Count > 0 ? childBaseCol + maxChildRank + 1 : childBaseCol;
        var sinkX = PadLeft + sinkCol * ColSpacing;
        var sinkY = Math.Max(PadTop, (currentMaxY + PadTop - NodeHeight) / 2.0);
        if (sinkX + NodeWidth > currentMaxX) currentMaxX = sinkX + NodeWidth;
        if (sinkY + NodeHeight > currentMaxY) currentMaxY = sinkY + NodeHeight;

        var overview = EpicPresentationHelper.BuildEpicOverviewItem(
            epic,
            allWorkspaceTasks,
            activeTaskId,
            runningSet,
            allPrereqMap.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value));

        var unclosedActiveChildren = childTasks.Count(c =>
            c.Status is not (TaskOverallStatus.Closed or TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled or TaskOverallStatus.Triage));

        var (sinkStateLabel, sinkFill, sinkStroke, sinkTextColor) = ResolveEpicSinkAppearance(overview, unclosedActiveChildren);

        layout.Nodes.Add(new DagLayoutNode
        {
            Task = epic,
            NodeKind = DagNodeKind.EpicVerificationSink,
            X = sinkX,
            Y = sinkY,
            Transform = FormattableString.Invariant($"translate({sinkX:0.##}, {sinkY:0.##})"),
            Rank = maxChildRank + 1,
            IsBlocked = unclosedActiveChildren > 0 && epic.Status is not (TaskOverallStatus.Ready or TaskOverallStatus.Closed),
            BlockerCount = unclosedActiveChildren,
            IsInFlight = overview.LifecycleState == EpicLifecycleState.Verifying,
            IsRunning = overview.LifecycleState == EpicLifecycleState.Verifying,
            InspectorUrl = BuildInspectorUrl(epic),
            SinkStateLabel = sinkStateLabel,
            FillColor = sinkFill,
            StrokeColor = sinkStroke,
            StatusTextColor = sinkTextColor,
            StatusLabel = sinkStateLabel,
            PriorityBg = GetPriorityBg(epic.Priority),
            PriorityText = GetPriorityText(epic.Priority),
            TruncatedTitle = TruncateText(epic.Title, 24)
        });

        layout.Width = Math.Max(960, currentMaxX + PadLeft);
        layout.Height = Math.Max(420, currentMaxY + PadTop);
        layout.ViewBox = FormattableString.Invariant($"0 0 {layout.Width:0.##} {layout.Height:0.##}");

        // 4. Intra-epic edges.
        foreach (var (taskId, dependsOnId) in intraDeps)
        {
            if (nodePositions.TryGetValue(dependsOnId, out var src) && nodePositions.TryGetValue(taskId, out var dst))
            {
                var isCompleted = childMap[dependsOnId].Status == TaskOverallStatus.Closed;
                layout.Edges.Add(CreateEdge(
                    dependsOnId,
                    taskId,
                    src,
                    dst,
                    isCompleted,
                    isCompleted ? "#10b981" : "#6366f1",
                    DagEdgeKind.Standard));
            }
        }

        // 5. External prerequisite edges (ghost -> child).
        foreach (var (taskId, dependsOnId) in externalDeps)
        {
            if (ghostPositions.TryGetValue(dependsOnId, out var src) && nodePositions.TryGetValue(taskId, out var dst))
            {
                var isCompleted = workspaceTaskMap[dependsOnId].Status == TaskOverallStatus.Closed;
                layout.Edges.Add(CreateEdge(
                    dependsOnId,
                    taskId,
                    src,
                    dst,
                    isCompleted,
                    isCompleted ? "#10b981" : "#f59e0b",
                    DagEdgeKind.ExternalPrerequisite));
            }
        }

        // 6. Dashed convergence edges from every leaf child (zero intra-epic dependents) to the Epic sink node.
        // If all children participate in a cycle (leafChildren empty), connect the highest-rank child node(s) so the sink is never disconnected.
        var leafChildren = childTasks
            .Where(c => dependentMap[c.Id].Count == 0)
            .ToList();

        if (leafChildren.Count == 0 && childTasks.Count > 0)
        {
            var maxComputedRank = ranks.Count > 0 ? ranks.Values.Max() : 0;
            leafChildren = childTasks
                .Where(c => ranks.TryGetValue(c.Id, out var r) && r == maxComputedRank)
                .ToList();
        }

        foreach (var leaf in leafChildren)
        {
            if (nodePositions.TryGetValue(leaf.Id, out var src))
            {
                var isClosed = leaf.Status == TaskOverallStatus.Closed;
                layout.Edges.Add(CreateEdge(
                    leaf.Id,
                    epic.Id,
                    src,
                    (sinkX, sinkY),
                    isClosed,
                    isClosed ? "#10b981" : "#a855f7",
                    DagEdgeKind.EpicConvergence));
            }
        }

        return layout;
    }

    private static (string Label, string Fill, string Stroke, string TextColor) ResolveEpicSinkAppearance(
        EpicOverviewItem overview,
        int unclosedActiveChildren)
    {
        return overview.LifecycleState switch
        {
            EpicLifecycleState.Closed => ("✅ Closed", "#123324", "#10b981", "#6ee7b7"),
            EpicLifecycleState.ReadyForSignOff => ("🎯 Ready for Sign-Off", "#133331", "#14b8a6", "#5eead4"),
            EpicLifecycleState.Verifying => ($"⚡ Verifying — Round {overview.CurrentRoundNumber}", "#2e1b4d", "#a855f7", "#d8b4fe"),
            EpicLifecycleState.GapsFound => ("⚠️ Gaps Found", "#2d2415", "#f59e0b", "#fde68a"),
            _ when unclosedActiveChildren > 0 => ($"🔒 Blocked on {unclosedActiveChildren} {(unclosedActiveChildren == 1 ? "child" : "children")}", "#241e2b", "#f59e0b", "#fde68a"),
            _ => ("🎯 Ready to Verify", "#1d2238", "#6366f1", "#a5b4fc")
        };
    }

    private static DagLayoutEdge CreateEdge(
        int sourceTaskId,
        int targetTaskId,
        (double X, double Y) src,
        (double X, double Y) dst,
        bool isCompleted,
        string strokeColor,
        DagEdgeKind edgeKind)
    {
        var sourceX = src.X + NodeWidth;
        var sourceY = src.Y + NodeHeight / 2.0;
        var targetX = dst.X;
        var targetY = dst.Y + NodeHeight / 2.0;

        string pathData;
        if (targetX > sourceX)
        {
            var cpOffset = Math.Max(35.0, (targetX - sourceX) * 0.45);
            pathData = FormattableString.Invariant(
                $"M {sourceX:0.##} {sourceY:0.##} C {sourceX + cpOffset:0.##} {sourceY:0.##}, {targetX - cpOffset:0.##} {targetY:0.##}, {targetX:0.##} {targetY:0.##}");
        }
        else
        {
            var cpOffset = 45.0;
            pathData = FormattableString.Invariant(
                $"M {sourceX:0.##} {sourceY:0.##} C {sourceX + cpOffset:0.##} {sourceY + 30:0.##}, {targetX - cpOffset:0.##} {targetY - 30:0.##}, {targetX:0.##} {targetY:0.##}");
        }

        var p1 = FormattableString.Invariant($"{targetX:0.##},{targetY:0.##}");
        var p2 = FormattableString.Invariant($"{targetX - 8:0.##},{targetY - 4.5:0.##}");
        var p3 = FormattableString.Invariant($"{targetX - 8:0.##},{targetY + 4.5:0.##}");

        return new DagLayoutEdge
        {
            SourceTaskId = sourceTaskId,
            TargetTaskId = targetTaskId,
            EdgeKind = edgeKind,
            SourceX = sourceX,
            SourceY = sourceY,
            TargetX = targetX,
            TargetY = targetY,
            IsCompleted = isCompleted,
            PathData = pathData,
            StrokeColor = strokeColor,
            ArrowPoints = $"{p1} {p2} {p3}"
        };
    }

    private static DagLayoutNode CreateLayoutNode(
        ForgeTask task,
        double x,
        double y,
        int rank,
        IReadOnlyList<int> prereqIds,
        IReadOnlyList<ForgeTask> lookupTasks,
        int? activeTaskId = null,
        HashSet<int>? runningTaskIds = null)
    {
        var blockers = TaskDependencyPresentationHelper.GetUnclosedBlockers(task, lookupTasks, prereqIds).Count;
        var isRunning = BacklogStatusClassifier.IsRunning(task, activeTaskId, runningTaskIds);
        var isInFlight = isRunning || IsInFlight(task, activeTaskId, runningTaskIds, lookupTasks, prereqIds);
        var isBlocked = task.Status == TaskOverallStatus.Open && !isInFlight && blockers > 0;
        var isReadyToExecute = task.Status == TaskOverallStatus.Open && !isInFlight && blockers == 0;
        var isRecentTerminal = TaskRecencyAndRetentionHelper.IsRecentTerminal(task);

        return new DagLayoutNode
        {
            Task = task,
            X = x,
            Y = y,
            Transform = FormattableString.Invariant($"translate({x:0.##}, {y:0.##})"),
            Rank = rank,
            IsBlocked = isBlocked,
            BlockerCount = blockers,
            IsInFlight = isInFlight,
            IsRunning = isRunning,
            IsReadyToExecute = isReadyToExecute,
            IsRecentTerminal = isRecentTerminal,
            RecentBadgeText = isRecentTerminal ? TaskRecencyAndRetentionHelper.RecentBadgeText : null,
            InspectorUrl = BuildInspectorUrl(task),
            FillColor = GetNodeFillColor(task, isBlocked, isInFlight, isRunning),
            StrokeColor = GetNodeStrokeColor(task, isBlocked, isInFlight, isRunning),
            StatusTextColor = isRunning ? "#6ee7b7" : GetStatusTextColor(task, isInFlight),
            StatusLabel = isRunning ? "🚀 Running" : GetStatusLabel(task, isBlocked, isReadyToExecute, blockers),
            PriorityBg = GetPriorityBg(task.Priority),
            PriorityText = GetPriorityText(task.Priority),
            TruncatedTitle = TruncateText(task.Title, 26)
        };
    }

    public static string BuildInspectorUrl(ForgeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        int? workspaceId = task.WorkspaceId > 0 ? task.WorkspaceId : null;
        return task.Id > 0
            ? WorkspaceUrlHelper.BuildPath(workspaceId, $"inspector/{task.Id}")
            : WorkspaceUrlHelper.BuildPath(workspaceId, "inspector");
    }

    public static bool IsInFlight(
        ForgeTask task,
        int? activeTaskId = null,
        IEnumerable<int>? runningTaskIds = null,
        IReadOnlyList<ForgeTask>? allTasks = null,
        IReadOnlyList<int>? prerequisiteIds = null) =>
        BacklogStatusClassifier.IsInFlight(task, activeTaskId, runningTaskIds, allTasks, prerequisiteIds);

    public static string GetNodeFillColor(ForgeTask task, bool isBlocked, bool isInFlight, bool isRunning = false)
    {
        if (isRunning) return "#064e3b";
        if (isBlocked) return "#241e2b";
        if (isInFlight) return "#2e1b4d";
        return task.Status switch
        {
            TaskOverallStatus.Suggested => "#2a2416",
            TaskOverallStatus.Open => "#162238",
            TaskOverallStatus.Ready => "#133331",
            TaskOverallStatus.Closed => "#123324",
            TaskOverallStatus.Rejected or TaskOverallStatus.Failed => "#2a151b",
            _ => "#181b24"
        };
    }

    public static string GetNodeStrokeColor(ForgeTask task, bool isBlocked, bool isInFlight, bool isRunning = false)
    {
        if (isRunning) return "#10b981";
        if (isBlocked) return "#f59e0b";
        if (isInFlight) return "#a855f7";
        return task.Status switch
        {
            TaskOverallStatus.Suggested => "#eab308",
            TaskOverallStatus.Open => "#6366f1",
            TaskOverallStatus.Ready => "#14b8a6",
            TaskOverallStatus.Closed => "#10b981",
            TaskOverallStatus.Rejected or TaskOverallStatus.Failed => "#ef4444",
            _ => "#2d3345"
        };
    }

    public static string GetStatusTextColor(ForgeTask task, bool isInFlight)
    {
        if (isInFlight) return "#d8b4fe";
        return task.Status switch
        {
            TaskOverallStatus.Suggested => "#fde047",
            TaskOverallStatus.Open => "#a5b4fc",
            TaskOverallStatus.Ready => "#5eead4",
            TaskOverallStatus.Closed => "#6ee7b7",
            TaskOverallStatus.Rejected or TaskOverallStatus.Failed => "#fca5a5",
            _ => "#94a3b8"
        };
    }

    public static string GetStatusLabel(ForgeTask task, bool isBlocked, bool isReadyToExecute, int blockerCount)
    {
        if (task.IsWaitingForHuman) return "⚠️ Waiting Human";
        if (isBlocked) return $"🔒 Blocked ({blockerCount})";
        if (isReadyToExecute) return "🟢 Ready";
        if (task.Status == TaskOverallStatus.Open && (task.HasExecutionRun || !string.IsNullOrWhiteSpace(task.LastHangfireJobId)) && !string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            return $"In-Flight: {task.CurrentStageId}";
        }
        return task.Status switch
        {
            TaskOverallStatus.Suggested => "💡 Suggested",
            TaskOverallStatus.Reviewed => "Stage 1: Reviewed",
            TaskOverallStatus.Implemented => "Stage 3: Implemented",
            TaskOverallStatus.Ready => "🔍 Ready for Review",
            TaskOverallStatus.Closed => "✅ Closed",
            TaskOverallStatus.Rejected => "🗑️ Rejected",
            TaskOverallStatus.Failed => "❌ Failed",
            _ => task.Status.ToString()
        };
    }

    public static string GetPriorityBg(int priority) => priority switch
    {
        TaskPriority.Critical => "rgba(239, 68, 68, 0.35)",
        TaskPriority.High => "rgba(249, 115, 22, 0.35)",
        TaskPriority.Normal => "rgba(59, 130, 246, 0.35)",
        TaskPriority.Low => "rgba(100, 116, 139, 0.3)",
        _ => "rgba(100, 116, 139, 0.25)"
    };

    public static string GetPriorityText(int priority) => priority switch
    {
        TaskPriority.Critical => "#fca5a5",
        TaskPriority.High => "#fed7aa",
        TaskPriority.Normal => "#93c5fd",
        TaskPriority.Low => "#cbd5e1",
        _ => "#94a3b8"
    };

    public static string TruncateText(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? string.Empty;
        return text.Substring(0, max).TrimEnd() + "…";
    }
}
