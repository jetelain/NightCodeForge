using Hangfire;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Recurring maintenance service that purges abandoned Ideation <see cref="TaskOverallStatus.Draft"/> tasks
/// older than 24 hours, preserving <see cref="TaskOverallStatus.Suggested"/> tasks indefinitely and skipping
/// drafts referenced by active non-Draft tasks.
/// </summary>
public sealed class IdeationDraftPruningService : IIdeationDraftPruningService
{
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskDependencyStore _dependencyStore;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly IIdeationConversationCoordinator _coordinator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IdeationDraftPruningService> _logger;

    public IdeationDraftPruningService(
        ITaskRepository taskRepository,
        ITaskDependencyStore dependencyStore,
        IWorkspaceRepository workspaceRepository,
        ITaskMarkdownSyncService markdownSyncService,
        IIdeationConversationCoordinator coordinator,
        TimeProvider timeProvider,
        ILogger<IdeationDraftPruningService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _dependencyStore = dependencyStore ?? throw new ArgumentNullException(nameof(dependencyStore));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Registers or updates the daily Hangfire recurring job for abandoned draft pruning on <see cref="HangfireQueues.Default"/>.
    /// </summary>
    public static void RegisterRecurringJob(IRecurringJobManager recurringJobManager)
    {
        ArgumentNullException.ThrowIfNull(recurringJobManager);

        recurringJobManager.AddOrUpdate<IIdeationDraftPruningService>(
            IdeationLifecycleConstants.DraftPruningRecurringJobId,
            HangfireQueues.Default,
            service => service.PruneExpiredDraftsAsync(CancellationToken.None),
            IdeationLifecycleConstants.DraftPruningCronSchedule,
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.Utc
            });
    }

    /// <inheritdoc />
    [DisableConcurrentExecution(timeoutInSeconds: IdeationLifecycleConstants.DraftPruningConcurrentTimeoutSeconds)]
    public async Task<int> PruneExpiredDraftsAsync(CancellationToken cancellationToken = default)
    {
        var cutoffUtc = _timeProvider.GetUtcNow().UtcDateTime - IdeationLifecycleConstants.DefaultDraftTtl;
        var drafts = await _taskRepository.GetByStatusAsync(TaskOverallStatus.Draft, cancellationToken);
        if (drafts.Count == 0)
        {
            return 0;
        }

        var workspaceCache = new Dictionary<int, Workspace?>();
        var workspaceDependencyCache = new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<int>>>();
        var affectedWorkspaceIds = new HashSet<int>();
        var prunedCount = 0;

        try
        {
            foreach (var draft in drafts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (draft.Status != TaskOverallStatus.Draft || draft.HasExecutionRun)
                {
                    continue;
                }

                // Preserve drafts created or edited within the last 24 hours.
                if (draft.CreatedAt >= cutoffUtc || draft.UpdatedAt >= cutoffUtc)
                {
                    continue;
                }

                if (await HasActiveNonDraftDependentsAsync(draft, workspaceDependencyCache, cancellationToken))
                {
                    continue;
                }

                var workspace = await ResolveWorkspaceAsync(draft, workspaceCache, cancellationToken);

                await _taskRepository.DeleteAsync(draft.Id, cancellationToken);
                prunedCount++;
                affectedWorkspaceIds.Add(draft.WorkspaceId);

                if (workspace != null &&
                    !string.IsNullOrWhiteSpace(workspace.RepositoryPath) &&
                    Directory.Exists(workspace.RepositoryPath))
                {
                    try
                    {
                        await _markdownSyncService.ArchiveOrCleanupTaskFileAsync(
                            draft,
                            workspace.RepositoryPath,
                            archive: false,
                            cancellationToken: cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Pruned expired Draft task #{TaskId} ('{Title}') from DB, but failed removing its markdown file in '{RepositoryPath}'.",
                            draft.Id,
                            draft.Title,
                            workspace.RepositoryPath);
                    }
                }

                _logger.LogInformation(
                    "Pruned abandoned Draft task #{TaskId} ('{Title}') in workspace #{WorkspaceId} (CreatedAt={CreatedAt:O}, UpdatedAt={UpdatedAt:O}, Cutoff={Cutoff:O}).",
                    draft.Id,
                    draft.Title,
                    draft.WorkspaceId,
                    draft.CreatedAt,
                    draft.UpdatedAt,
                    cutoffUtc);
            }
        }
        finally
        {
            foreach (var workspaceId in affectedWorkspaceIds)
            {
                _coordinator.MarkWorkspaceContextDirty(workspaceId);
            }
        }

        return prunedCount;
    }

    private async Task<bool> HasActiveNonDraftDependentsAsync(
        ForgeTask draft,
        Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<int>>> workspaceDependencyCache,
        CancellationToken cancellationToken)
    {
        var blockingDependents = await TaskDependentLookupHelper.GetBlockingDependentsAsync(
            _dependencyStore,
            _taskRepository,
            draft.WorkspaceId,
            draft.Id,
            IdeationLifecycleConstants.IsActiveDependentBlockingDraftPruning,
            workspaceDependencyCache,
            cancellationToken);

        if (blockingDependents.Count == 0)
        {
            return false;
        }

        _logger.LogWarning(
            "Skipping pruning of expired Draft task #{DraftId} ('{Title}') because it is referenced as a prerequisite by active task(s): {Dependents}.",
            draft.Id,
            draft.Title,
            string.Join(", ", blockingDependents.Select(t => $"#{t.Id} ({t.Status})")));

        return true;
    }

    private async Task<Workspace?> ResolveWorkspaceAsync(
        ForgeTask draft,
        Dictionary<int, Workspace?> workspaceCache,
        CancellationToken cancellationToken)
    {
        if (draft.Workspace != null)
        {
            workspaceCache[draft.WorkspaceId] = draft.Workspace;
            return draft.Workspace;
        }

        if (draft.WorkspaceId <= 0)
        {
            return null;
        }

        if (workspaceCache.TryGetValue(draft.WorkspaceId, out var cached))
        {
            return cached;
        }

        var loaded = await _workspaceRepository.GetByIdAsync(draft.WorkspaceId, cancellationToken);
        workspaceCache[draft.WorkspaceId] = loaded;
        return loaded;
    }
}
