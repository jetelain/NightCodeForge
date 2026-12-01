using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Result of workspace/task selection and database pruning.
/// </summary>
public sealed record PrunedSelectionResult(
    int PrimaryWorkspaceId,
    IReadOnlyList<int> RetainedWorkspaceIds,
    IReadOnlyList<int> RetainedTaskIds);

/// <summary>
/// Filters and prunes unselected workspaces, tasks, dependencies, conversations, and orphaned
/// attachments from a cloned showcase <see cref="AppDbContext"/> in FK-safe order.
/// </summary>
public static class ShowcaseDatabasePruner
{
    private const int DistinctStatusRichnessWeight = 10;
    private const int ExecutionRunRichnessWeight = 3;
    private const int IdeationSessionRichnessWeight = 5;

    public static async Task<PrunedSelectionResult> PruneAsync(
        AppDbContext db,
        ShowcaseRecipe recipe,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(recipe);

        var allWorkspaces = await db.Workspaces
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (allWorkspaces.Count == 0)
        {
            throw new ShowcaseCliException("Source database contains zero workspaces; cannot curate showcase bundle.");
        }

        var allTasks = await db.Tasks
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var allIdeationConvs = await db.Conversations
            .AsNoTracking()
            .Where(c => c.ConversationType == ConversationType.Ideation && c.WorkspaceId.HasValue)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var selectedWorkspaces = SelectWorkspaces(allWorkspaces, allTasks, allIdeationConvs, recipe);
        var retainedWorkspaceIds = selectedWorkspaces.Select(w => w.Id).ToHashSet();
        var primaryWorkspaceId = ResolvePrimaryWorkspaceId(selectedWorkspaces, allTasks, allIdeationConvs, recipe);

        var allDependencies = await db.TaskDependencies
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var taskIdsWithQuestions = (await db.Questions
            .AsNoTracking()
            .Select(q => q.TaskId)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false)).ToHashSet();

        var retainedTaskIds = SelectTasks(
            allTasks,
            allDependencies,
            taskIdsWithQuestions,
            retainedWorkspaceIds,
            primaryWorkspaceId,
            recipe);

        // 1. Delete TaskDependencies pointing outside retained tasks (FK DeleteBehavior.Restrict on DependsOnTaskId)
        await db.TaskDependencies
            .Where(d => !retainedTaskIds.Contains(d.TaskId) || !retainedTaskIds.Contains(d.DependsOnTaskId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        // 2. Delete unselected ForgeTasks (cascades Questions, Checkpoints, ExecutionRecords, ExecutionLogs, TaskStage Conversations, History, AttachmentLinks)
        await db.Tasks
            .Where(t => !retainedTaskIds.Contains(t.Id))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        // 3. Delete unselected Conversations (non-retained workspace or task conversations; cascades ConversationTurns)
        await db.Conversations
            .Where(c =>
                (c.WorkspaceId.HasValue && !retainedWorkspaceIds.Contains(c.WorkspaceId.Value)) ||
                (c.TaskId.HasValue && !retainedTaskIds.Contains(c.TaskId.Value)))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        // 4. Identify attachment IDs still linked to retained tasks or referenced in retained conversation turns (Ideation & StageRun)
        var linkedAttachmentIds = await db.TaskAttachmentLinks
            .Where(l => retainedTaskIds.Contains(l.TaskId))
            .Select(l => l.TaskAttachmentId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var retainedAttachmentIds = linkedAttachmentIds.ToHashSet();

        var retainedTurnsWithMetadata = await db.ConversationTurns
            .AsNoTracking()
            .Where(t => !string.IsNullOrEmpty(t.MetadataJson))
            .Select(t => t.MetadataJson)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var metadataJson in retainedTurnsWithMetadata)
        {
            foreach (var id in ConversationHistorySerializer.ExtractAttachmentIds(metadataJson))
            {
                retainedAttachmentIds.Add(id);
            }
        }

        await db.TaskAttachments
            .Where(a => !retainedWorkspaceIds.Contains(a.WorkspaceId) || !retainedAttachmentIds.Contains(a.Id))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        // 5. Prune unreferenced workspace-scoped WorkflowDefinitions and AgentProfiles BEFORE deleting unselected Workspaces
        //    (their WorkspaceId FK uses DeleteBehavior.SetNull, so deleting Workspaces first would orphan them as global records).
        var referencedWorkflowIds = await db.Tasks
            .Where(t => t.WorkflowId.HasValue)
            .Select(t => t.WorkflowId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var wsDefaultWorkflowIds = selectedWorkspaces
            .Where(w => w.DefaultWorkflowId.HasValue)
            .Select(w => w.DefaultWorkflowId!.Value)
            .ToList();
        var keptWorkflowIds = referencedWorkflowIds.Concat(wsDefaultWorkflowIds).ToHashSet();

        await db.WorkflowDefinitions
            .Where(wf => wf.WorkspaceId.HasValue &&
                         !retainedWorkspaceIds.Contains(wf.WorkspaceId.Value) &&
                         !keptWorkflowIds.Contains(wf.Id))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        await db.AgentProfiles
            .Where(p => p.WorkspaceId.HasValue && !retainedWorkspaceIds.Contains(p.WorkspaceId.Value))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        await db.Workspaces
            .Where(w => !retainedWorkspaceIds.Contains(w.Id))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return new PrunedSelectionResult(
            PrimaryWorkspaceId: primaryWorkspaceId,
            RetainedWorkspaceIds: selectedWorkspaces.Select(w => w.Id).ToList(),
            RetainedTaskIds: retainedTaskIds.OrderBy(id => id).ToList());
    }

    private static List<Workspace> SelectWorkspaces(
        IReadOnlyList<Workspace> allWorkspaces,
        IReadOnlyList<ForgeTask> allTasks,
        IReadOnlyList<Conversation> allIdeationConvs,
        ShowcaseRecipe recipe)
    {
        var sel = recipe.WorkspaceSelection;
        var selected = new List<Workspace>();
        var selectedIds = new HashSet<int>();

        void AddWorkspace(Workspace? ws)
        {
            if (ws != null && selectedIds.Add(ws.Id))
            {
                selected.Add(ws);
            }
        }

        if (sel.PrimaryWorkspaceId.HasValue)
        {
            var match = allWorkspaces.FirstOrDefault(w => w.Id == sel.PrimaryWorkspaceId.Value)
                ?? throw new ShowcaseCliException($"Recipe primaryWorkspaceId '{sel.PrimaryWorkspaceId.Value}' was not found in the source database.");
            AddWorkspace(match);
        }

        if (!string.IsNullOrWhiteSpace(sel.PrimaryWorkspaceName))
        {
            var match = allWorkspaces.FirstOrDefault(w =>
                string.Equals(w.Name, sel.PrimaryWorkspaceName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ShowcaseCliException($"Recipe primaryWorkspaceName '{sel.PrimaryWorkspaceName}' was not found in the source database.");
            AddWorkspace(match);
        }

        foreach (var id in sel.WorkspaceIds)
        {
            AddWorkspace(allWorkspaces.FirstOrDefault(w => w.Id == id));
        }

        foreach (var name in sel.WorkspaceNames)
        {
            AddWorkspace(allWorkspaces.FirstOrDefault(w =>
                string.Equals(w.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        var hasExplicitSelection = sel.PrimaryWorkspaceId.HasValue ||
                                   !string.IsNullOrWhiteSpace(sel.PrimaryWorkspaceName) ||
                                   sel.WorkspaceIds.Count > 0 ||
                                   sel.WorkspaceNames.Count > 0;

        if (hasExplicitSelection && selected.Count == 0)
        {
            throw new ShowcaseCliException("Recipe workspaceSelection did not match any workspace in the source database.");
        }

        var maxWorkspaces = sel.MaxWorkspaces > 0 ? sel.MaxWorkspaces : ShowcaseCliConstants.DefaultMaxWorkspaces;
        if (!hasExplicitSelection && selected.Count == 0)
        {
            var ranked = allWorkspaces
                .OrderByDescending(w => ScoreWorkspaceRichness(w.Id, allTasks, allIdeationConvs))
                .ThenBy(w => w.Id)
                .Take(maxWorkspaces);
            foreach (var ws in ranked)
            {
                AddWorkspace(ws);
            }
        }

        return selected;
    }

    private static int ResolvePrimaryWorkspaceId(
        IReadOnlyList<Workspace> selectedWorkspaces,
        IReadOnlyList<ForgeTask> allTasks,
        IReadOnlyList<Conversation> allIdeationConvs,
        ShowcaseRecipe recipe)
    {
        var sel = recipe.WorkspaceSelection;
        if (sel.PrimaryWorkspaceId.HasValue && selectedWorkspaces.Any(w => w.Id == sel.PrimaryWorkspaceId.Value))
        {
            return sel.PrimaryWorkspaceId.Value;
        }

        if (!string.IsNullOrWhiteSpace(sel.PrimaryWorkspaceName))
        {
            var byName = selectedWorkspaces.FirstOrDefault(w =>
                string.Equals(w.Name, sel.PrimaryWorkspaceName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                return byName.Id;
            }
        }

        return selectedWorkspaces
            .OrderByDescending(w => ScoreWorkspaceRichness(w.Id, allTasks, allIdeationConvs))
            .ThenBy(w => w.Id)
            .First()
            .Id;
    }

    private static int ScoreWorkspaceRichness(
        int workspaceId,
        IReadOnlyList<ForgeTask> allTasks,
        IReadOnlyList<Conversation> allIdeationConvs)
    {
        var wsTasks = allTasks.Where(t => t.WorkspaceId == workspaceId).ToList();
        var distinctStatuses = wsTasks.Select(t => t.Status).Distinct().Count();
        var executionBonus = wsTasks.Count(t => t.HasExecutionRun) * ExecutionRunRichnessWeight;
        var ideationBonus = allIdeationConvs.Count(c => c.WorkspaceId == workspaceId) * IdeationSessionRichnessWeight;
        return (distinctStatuses * DistinctStatusRichnessWeight) + wsTasks.Count + executionBonus + ideationBonus;
    }

    private static HashSet<int> SelectTasks(
        IReadOnlyList<ForgeTask> allTasks,
        IReadOnlyList<TaskDependency> allDependencies,
        IReadOnlySet<int> taskIdsWithQuestions,
        IReadOnlySet<int> retainedWorkspaceIds,
        int primaryWorkspaceId,
        ShowcaseRecipe recipe)
    {
        var retained = new HashSet<int>();
        var wsTasksByWs = allTasks
            .Where(t => retainedWorkspaceIds.Contains(t.WorkspaceId))
            .GroupBy(t => t.WorkspaceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var validTaskIds = wsTasksByWs.Values.SelectMany(list => list).Select(t => t.Id).ToHashSet();

        // Always keep explicitly selected and pinned tasks (if they belong to retained workspaces)
        foreach (var id in recipe.TaskSelection.TaskIds)
        {
            if (validTaskIds.Contains(id))
            {
                retained.Add(id);
            }
        }

        foreach (var id in GetPinnedTaskIds(recipe.RolePins))
        {
            if (validTaskIds.Contains(id))
            {
                retained.Add(id);
            }
        }

        var maxPerWs = recipe.TaskSelection.MaxTasksPerWorkspace > 0
            ? recipe.TaskSelection.MaxTasksPerWorkspace
            : ShowcaseCliConstants.DefaultMaxTasksPerWorkspace;

        var hasExplicitSelection = recipe.TaskSelection.TaskIds.Count > 0;
        if (!hasExplicitSelection || recipe.TaskSelection.AutoFillRichTasks)
        {
            foreach (var wsId in retainedWorkspaceIds.OrderBy(id => id == primaryWorkspaceId ? 0 : 1).ThenBy(id => id))
            {
                if (!wsTasksByWs.TryGetValue(wsId, out var tasks))
                {
                    continue;
                }

                var currentWsCount = tasks.Count(t => retained.Contains(t.Id));
                var remaining = Math.Max(0, maxPerWs - currentWsCount);
                if (remaining == 0)
                {
                    continue;
                }

                // Prefer status diversity first, prioritizing tasks with real execution telemetry,
                // frozen diffs/commits, or real clarification questions.
                var chosen = new List<ForgeTask>();
                if (wsId == primaryWorkspaceId && !tasks.Any(t => retained.Contains(t.Id) && taskIdsWithQuestions.Contains(t.Id)))
                {
                    var questionTask = tasks
                        .Where(t => !retained.Contains(t.Id) && taskIdsWithQuestions.Contains(t.Id))
                        .OrderByDescending(t => t.HasExecutionRun)
                        .ThenByDescending(t => t.UpdatedAt)
                        .FirstOrDefault();
                    if (questionTask != null && chosen.Count < remaining)
                    {
                        chosen.Add(questionTask);
                        retained.Add(questionTask.Id);
                    }
                }

                foreach (var statusGroup in tasks
                    .Where(t => !retained.Contains(t.Id))
                    .GroupBy(t => t.Status)
                    .OrderBy(g => g.Key))
                {
                    if (chosen.Count >= remaining)
                    {
                        break;
                    }

                    var best = statusGroup
                        .OrderByDescending(t => t.HasExecutionRun)
                        .ThenByDescending(HasDiffOrCommit)
                        .ThenByDescending(t => t.UpdatedAt)
                        .First();
                    chosen.Add(best);
                    retained.Add(best.Id);
                }

                foreach (var extra in tasks
                    .Where(t => !retained.Contains(t.Id))
                    .OrderByDescending(t => t.HasExecutionRun)
                    .ThenByDescending(HasDiffOrCommit)
                    .ThenByDescending(t => t.UpdatedAt))
                {
                    if (chosen.Count >= remaining)
                    {
                        break;
                    }
                    chosen.Add(extra);
                    retained.Add(extra.Id);
                }
            }
        }

        // Preserve prerequisite chain tasks inside the same retained workspace so DAG edges stay intact
        var added = true;
        while (added)
        {
            added = false;
            foreach (var dep in allDependencies)
            {
                if (retained.Contains(dep.TaskId) &&
                    validTaskIds.Contains(dep.DependsOnTaskId) &&
                    retained.Add(dep.DependsOnTaskId))
                {
                    added = true;
                }
            }
        }

        return retained;
    }

    private static bool HasDiffOrCommit(ForgeTask task) =>
        !string.IsNullOrWhiteSpace(task.SquashCommitSha) ||
        (!string.IsNullOrWhiteSpace(task.PipelineDataJson) &&
         (task.PipelineDataJson.Contains(PipelineDataBagKeys.ReviewFiles, StringComparison.Ordinal) ||
          task.PipelineDataJson.Contains(PipelineDataBagKeys.ReviewDiff, StringComparison.Ordinal)));

    private static IEnumerable<int> GetPinnedTaskIds(ShowcaseRolePins pins)
    {
        foreach (var id in pins.SuggestedTaskIds) yield return id;
        foreach (var id in pins.OpenTaskIds) yield return id;
        if (pins.DagParentTaskId.HasValue) yield return pins.DagParentTaskId.Value;
        if (pins.DagChildTaskId.HasValue) yield return pins.DagChildTaskId.Value;
        if (pins.RunningTaskId.HasValue) yield return pins.RunningTaskId.Value;
        if (pins.WaitingForHumanTaskId.HasValue) yield return pins.WaitingForHumanTaskId.Value;
        if (pins.ReadyTaskId.HasValue) yield return pins.ReadyTaskId.Value;
        foreach (var id in pins.ClosedTaskIds) yield return id;
        if (pins.FailedTaskId.HasValue) yield return pins.FailedTaskId.Value;
    }
}
