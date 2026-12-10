using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Dependencies;

/// <summary>
/// Shared helper for resolving dependent tasks across <see cref="ITaskDependencyStore"/> and
/// <see cref="ITaskRepository"/> before deleting or pruning a prerequisite task.
/// </summary>
public static class TaskDependentLookupHelper
{
    public static async Task<IReadOnlyList<ForgeTask>> GetBlockingDependentsAsync(
        ITaskDependencyStore dependencyStore,
        ITaskRepository taskRepository,
        int workspaceId,
        int targetTaskId,
        Func<TaskOverallStatus, bool> isBlockingStatus,
        IDictionary<int, IReadOnlyDictionary<int, IReadOnlyList<int>>>? workspaceDependencyCache = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dependencyStore);
        ArgumentNullException.ThrowIfNull(taskRepository);
        ArgumentNullException.ThrowIfNull(isBlockingStatus);

        var dependentIds = new HashSet<int>();

        var storeDependents = await dependencyStore.GetDependentTaskIdsAsync(targetTaskId, cancellationToken)
            .ConfigureAwait(false);
        if (storeDependents != null)
        {
            foreach (var id in storeDependents)
            {
                if (id > 0 && id != targetTaskId)
                {
                    dependentIds.Add(id);
                }
            }
        }

        if (workspaceId > 0)
        {
            IReadOnlyDictionary<int, IReadOnlyList<int>>? workspaceDeps = null;
            if (workspaceDependencyCache == null || !workspaceDependencyCache.TryGetValue(workspaceId, out workspaceDeps))
            {
                workspaceDeps = await taskRepository.GetWorkspaceDependenciesAsync(workspaceId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? new Dictionary<int, IReadOnlyList<int>>();

                if (workspaceDependencyCache != null)
                {
                    workspaceDependencyCache[workspaceId] = workspaceDeps;
                }
            }

            foreach (var kvp in workspaceDeps)
            {
                if (kvp.Key != targetTaskId && kvp.Value != null && kvp.Value.Contains(targetTaskId))
                {
                    dependentIds.Add(kvp.Key);
                }
            }
        }

        if (dependentIds.Count == 0)
        {
            return Array.Empty<ForgeTask>();
        }

        var dependentTasks = await taskRepository.GetByIdsAsync(dependentIds, cancellationToken)
            .ConfigureAwait(false);
        if (dependentTasks == null || dependentTasks.Count == 0)
        {
            return Array.Empty<ForgeTask>();
        }

        return dependentTasks
            .Where(t => isBlockingStatus(t.Status))
            .OrderBy(t => t.Id)
            .ToList();
    }
}
