using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Data.Repositories;

/// <summary>
/// EF Core SQLite implementation of ITaskRepository creating short-lived AppDbContext instances on demand.
/// </summary>
public class EfCoreTaskRepository : ITaskRepository
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ISecretRedactor _secretRedactor;

    public EfCoreTaskRepository(IDbContextFactory<AppDbContext> contextFactory, ISecretRedactor secretRedactor)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
    }

    public async Task<TaskOverallStatus?> GetStatusAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .Where(t => t.Id == id)
            .Select(t => (TaskOverallStatus?)t.Status)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<ForgeTask?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Workspace)
            .Include(i => i.Workflow)
                .ThenInclude(w => w!.Stages)
            .Include(i => i.Dependencies)
            .Include(i => i.DependentTasks)
            .Include(i => i.ChildTasks)
            .Include(i => i.Questions)
            .Include(i => i.Checkpoints)
            .Include(i => i.ExecutionRecords)
            .Include(i => i.ExecutionLogs)
            .Include(i => i.Conversations.Where(c => c.ConversationType == ConversationType.StageRun))
            .Include(i => i.History)
            .Include(i => i.AttachmentLinks)
                .ThenInclude(l => l.TaskAttachment)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<ForgeTask>> GetByIdsAsync(IEnumerable<int> ids, CancellationToken cancellationToken = default)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return Array.Empty<ForgeTask>();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Workflow)
            .Include(i => i.Dependencies)
            .Include(i => i.DependentTasks)
            .Include(i => i.Questions)
            .Include(i => i.ExecutionRecords)
            .Include(i => i.ExecutionLogs)
            .Include(i => i.AttachmentLinks)
                .ThenInclude(l => l.TaskAttachment)
            .Where(i => idList.Contains(i.Id))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ForgeTask>> GetByWorkspaceIdAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Workflow)
            .Include(i => i.Dependencies)
            .Include(i => i.DependentTasks)
            .Include(i => i.Questions)
            .Include(i => i.ExecutionRecords)
            .Include(i => i.ExecutionLogs)
            .Include(i => i.AttachmentLinks)
                .ThenInclude(l => l.TaskAttachment)
            .Where(i => i.WorkspaceId == workspaceId)
            .OrderBy(i => i.Priority)
            .ThenBy(i => i.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ForgeTask>> GetExecutedTasksByWorkspaceIdAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Workflow)
            .Include(i => i.Dependencies)
            .Include(i => i.DependentTasks)
            .Include(i => i.Questions)
            .Include(i => i.ExecutionRecords)
            .Include(i => i.ExecutionLogs)
            .Include(i => i.AttachmentLinks)
                .ThenInclude(l => l.TaskAttachment)
            .Where(t => t.WorkspaceId == workspaceId && t.HasExecutionRun)
            .OrderByDescending(t => t.UpdatedAt)
            .ToListAsync(cancellationToken);
    }

    public Task<ForgeTask> CreateAsync(ForgeTask task, IEnumerable<int>? dependsOn = null, CancellationToken cancellationToken = default)
    {
        return CreateWithBaselineAsync(task, dependsOn, AuditActors.System, TaskSyncConstants.InitialTaskCreation, cancellationToken);
    }

    public async Task<ForgeTask> CreateWithBaselineAsync(ForgeTask task, IEnumerable<int>? dependsOn, string createdBy, string? reason, CancellationToken cancellationToken = default)
    {
        if (task.Version <= 0)
        {
            task.Version = 1;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Task, dependencies and Version 1 baseline must be one atomic unit.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        RedactTaskMutablePayloads(task);
        context.Tasks.Add(task);
        await context.SaveChangesAsync(cancellationToken);

        if (task.Status != TaskOverallStatus.Triage && string.IsNullOrWhiteSpace(task.FeatureBranch))
        {
            task.FeatureBranch = $"feature/task-{task.Id}";
        }

        var depList = dependsOn != null
            ? dependsOn.Distinct().ToList()
            : (task.Dependencies?.Select(d => d.DependsOnTaskId).Distinct().ToList() ?? new List<int>());

        if (depList.Count > 0)
        {
            foreach (var depId in depList)
            {
                context.TaskDependencies.Add(new TaskDependency
                {
                    TaskId = task.Id,
                    DependsOnTaskId = depId
                });
            }
            await context.SaveChangesAsync(cancellationToken);
        }

        task.Dependencies = depList.Select(d => new TaskDependency { TaskId = task.Id, DependsOnTaskId = d }).ToList();

        var baselineHistory = new ForgeTaskHistory
        {
            TaskId = task.Id,
            Version = task.Version,
            Title = task.Title,
            Description = task.Description,
            Status = task.Status,
            Priority = task.Priority,
            MergeMode = task.MergeMode,
            Difficulty = task.Difficulty,
            BaseBranch = task.BaseBranch,
            FeatureBranch = task.FeatureBranch,
            CurrentStageId = task.CurrentStageId,
            ExternalSource = task.ExternalSource,
            ExternalReferenceId = task.ExternalReferenceId,
            PullRequestNumber = task.PullRequestNumber,
            PullRequestUrl = task.PullRequestUrl,
            SerializedDependencies = System.Text.Json.JsonSerializer.Serialize(depList),
            ChangedAt = task.CreatedAt != default ? task.CreatedAt : DateTime.UtcNow,
            ChangedBy = createdBy,
            ChangeReason = reason
        };

        context.TaskHistories.Add(baselineHistory);
        task.History?.Add(baselineHistory);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return task;
    }

    public async Task UpdateAsync(ForgeTask task, IEnumerable<int>? dependsOn = null, CancellationToken cancellationToken = default)
    {
        RedactTaskMutablePayloads(task);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await context.Tasks.FindAsync(new object[] { task.Id }, cancellationToken);
        if (existing != null)
        {
            // The version token and maintainer-controlled fields are owned by UpdateWithHistoryAsync:
            // a background execution state update must never regress them.
            var authoritativeVersion = existing.Version;
            var authoritativeMergeMode = existing.MergeMode;
            var authoritativeDifficulty = existing.Difficulty;
            var authoritativeKind = existing.Kind;
            var authoritativeParentTaskId = existing.ParentTaskId;
            var authoritativePriority = existing.Priority;
            var authoritativeTitle = existing.Title;
            var authoritativeDescription = existing.Description;
            var authoritativeExternalSource = existing.ExternalSource;
            var authoritativeExternalReferenceId = existing.ExternalReferenceId;
            var existingPullRequestNumber = existing.PullRequestNumber;
            var existingPullRequestUrl = existing.PullRequestUrl;

            context.Entry(existing).CurrentValues.SetValues(task);

            // Never overwrite a populated PullRequestNumber / PullRequestUrl with null from a stale execution snapshot
            if (task.PullRequestNumber.HasValue)
            {
                existing.PullRequestNumber = task.PullRequestNumber;
            }
            else if (existingPullRequestNumber.HasValue)
            {
                existing.PullRequestNumber = existingPullRequestNumber;
                task.PullRequestNumber = existingPullRequestNumber;
            }

            if (!string.IsNullOrWhiteSpace(task.PullRequestUrl))
            {
                existing.PullRequestUrl = task.PullRequestUrl;
            }
            else if (!string.IsNullOrWhiteSpace(existingPullRequestUrl))
            {
                existing.PullRequestUrl = existingPullRequestUrl;
                task.PullRequestUrl = existingPullRequestUrl;
            }

            // If the database has a newer version than the incoming in-memory task,
            // maintainer properties owned by UpdateWithHistoryAsync were modified concurrently.
            // A background execution state update must not regress them.
            if (authoritativeVersion > task.Version)
            {
                void ApplyAuthoritativeFields(ForgeTask target)
                {
                    target.Version = authoritativeVersion;
                    target.MergeMode = authoritativeMergeMode;
                    target.Difficulty = authoritativeDifficulty;
                    target.Kind = authoritativeKind;
                    if (target.ParentTaskId != authoritativeParentTaskId)
                    {
                        target.ParentTaskId = authoritativeParentTaskId;
                        target.ParentTask = null;
                    }
                    target.Priority = authoritativePriority;
                    target.Title = authoritativeTitle;
                    target.Description = authoritativeDescription;
                    target.ExternalSource = authoritativeExternalSource;
                    target.ExternalReferenceId = authoritativeExternalReferenceId;
                }

                ApplyAuthoritativeFields(existing);
                // Sync latest maintainer values back to caller's in-memory instance
                ApplyAuthoritativeFields(task);
            }
            else
            {
                // Version token is strictly owned by UpdateWithHistoryAsync
                existing.Version = authoritativeVersion;
            }

            context.Entry(existing).State = EntityState.Modified;
        }
        else
        {
            context.Tasks.Update(task);
        }

        if (dependsOn != null)
        {
            var existingDeps = await context.TaskDependencies
                .Where(d => d.TaskId == task.Id)
                .ToListAsync(cancellationToken);

            context.TaskDependencies.RemoveRange(existingDeps);

            var newDeps = dependsOn.Distinct().Select(depId => new TaskDependency
            {
                TaskId = task.Id,
                DependsOnTaskId = depId
            }).ToList();

            foreach (var dep in newDeps)
            {
                context.TaskDependencies.Add(dep);
            }

            task.Dependencies = newDeps;
        }

        await SyncQuestionsAsync(context, task, existing ?? task, _secretRedactor, cancellationToken);
        await SyncCheckpointsAsync(context, task, existing ?? task, _secretRedactor, cancellationToken);

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateLastHangfireJobIdAsync(int taskId, string? jobId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await context.Tasks.FindAsync(new object[] { taskId }, cancellationToken);
        if (existing == null)
        {
            throw new TaskNotFoundException(taskId, $"ForgeTask #{taskId} was not found when updating Hangfire job ID.");
        }

        existing.LastHangfireJobId = jobId;
        context.Entry(existing).Property(t => t.LastHangfireJobId).IsModified = true;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateSchedulingStateAsync(int taskId, string? jobId, bool isDeferredByPause, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var updatedRows = await context.Tasks
            .Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.LastHangfireJobId, jobId)
                .SetProperty(t => t.IsDeferredByPause, isDeferredByPause),
                cancellationToken);

        if (updatedRows == 0)
        {
            throw new TaskNotFoundException(taskId, $"ForgeTask #{taskId} was not found when updating scheduling state.");
        }
    }

    public async Task UpdateWithHistoryAsync(ForgeTask task, IEnumerable<int>? dependsOn, string changedBy, string? reason, CancellationToken cancellationToken = default)
    {
        RedactTaskMutablePayloads(task);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var currentMaxVersion = await context.TaskHistories
            .Where(h => h.TaskId == task.Id)
            .Select(h => (int?)h.Version)
            .MaxAsync(cancellationToken) ?? 0;

        task.Version = Math.Max(task.Version + 1, currentMaxVersion + 1);

        var existing = await context.Tasks.FindAsync(new object[] { task.Id }, cancellationToken);
        if (existing != null)
        {
            context.Entry(existing).CurrentValues.SetValues(task);
            context.Entry(existing).State = EntityState.Modified;
        }
        else
        {
            context.Tasks.Update(task);
        }

        List<int> depList;
        if (dependsOn != null)
        {
            depList = dependsOn.Distinct().ToList();
            var existingDeps = await context.TaskDependencies
                .Where(d => d.TaskId == task.Id)
                .ToListAsync(cancellationToken);

            context.TaskDependencies.RemoveRange(existingDeps);

            var newDeps = depList.Select(depId => new TaskDependency
            {
                TaskId = task.Id,
                DependsOnTaskId = depId
            }).ToList();

            foreach (var dep in newDeps)
            {
                context.TaskDependencies.Add(dep);
            }

            task.Dependencies = newDeps;
        }
        else
        {
            depList = await context.TaskDependencies
                .Where(d => d.TaskId == task.Id)
                .Select(d => d.DependsOnTaskId)
                .ToListAsync(cancellationToken);
        }

        var history = new ForgeTaskHistory
        {
            TaskId = task.Id,
            Version = task.Version,
            Title = task.Title,
            Description = task.Description,
            Status = task.Status,
            Priority = task.Priority,
            MergeMode = task.MergeMode,
            Difficulty = task.Difficulty,
            BaseBranch = task.BaseBranch,
            FeatureBranch = task.FeatureBranch,
            CurrentStageId = task.CurrentStageId,
            ExternalSource = task.ExternalSource,
            ExternalReferenceId = task.ExternalReferenceId,
            PullRequestNumber = task.PullRequestNumber,
            PullRequestUrl = task.PullRequestUrl,
            SerializedDependencies = System.Text.Json.JsonSerializer.Serialize(depList),
            ChangedAt = DateTime.UtcNow,
            ChangedBy = changedBy,
            ChangeReason = reason
        };

        context.TaskHistories.Add(history);
        task.History?.Add(history);
        await SyncQuestionsAsync(context, task, existing ?? task, _secretRedactor, cancellationToken);
        await SyncCheckpointsAsync(context, task, existing ?? task, _secretRedactor, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task SyncCheckpointsAsync(AppDbContext context, ForgeTask task, ForgeTask trackedTask, ISecretRedactor secretRedactor, CancellationToken cancellationToken = default)
    {
        if (task.Checkpoints == null || task.Checkpoints.Count == 0) return;

        var existingIds = task.Checkpoints.Where(c => c.Id > 0).Select(c => c.Id).Distinct().ToList();
        if (existingIds.Count > 0)
        {
            var missingIds = existingIds.Where(id => context.StageCheckpoints.Local.All(x => x.Id != id)).ToList();
            if (missingIds.Count > 0)
            {
                await context.StageCheckpoints
                    .Where(c => missingIds.Contains(c.Id))
                    .ToListAsync(cancellationToken);
            }
        }

        foreach (var c in task.Checkpoints.ToList())
        {
            if (!string.IsNullOrEmpty(c.SerializedMemory))
            {
                c.SerializedMemory = SecretRedactor.RedactJson(secretRedactor, c.SerializedMemory);
            }

            if (c.Id <= 0)
            {
                if (c.TaskId <= 0)
                {
                    c.TaskId = task.Id;
                }
                c.ForgeTask = trackedTask;
                var tracked = context.StageCheckpoints.Local.FirstOrDefault(x => ReferenceEquals(x, c));
                if (tracked == null)
                {
                    context.StageCheckpoints.Add(c);
                }
            }
            else
            {
                var existingC = context.StageCheckpoints.Local.FirstOrDefault(x => x.Id == c.Id);
                if (existingC != null)
                {
                    if (!ReferenceEquals(existingC, c))
                    {
                        context.Entry(existingC).CurrentValues.SetValues(c);
                    }
                    existingC.ForgeTask = trackedTask;
                }
                else
                {
                    c.ForgeTask = trackedTask;
                    context.StageCheckpoints.Attach(c);
                    context.Entry(c).State = EntityState.Modified;
                }
            }
        }
    }

    private static async Task SyncQuestionsAsync(AppDbContext context, ForgeTask task, ForgeTask trackedTask, ISecretRedactor secretRedactor, CancellationToken cancellationToken = default)
    {
        if (task.Questions == null || task.Questions.Count == 0) return;

        var existingIds = task.Questions.Where(q => q.Id > 0).Select(q => q.Id).Distinct().ToList();
        if (existingIds.Count > 0)
        {
            var missingIds = existingIds.Where(id => context.Questions.Local.All(x => x.Id != id)).ToList();
            if (missingIds.Count > 0)
            {
                await context.Questions
                    .Where(q => missingIds.Contains(q.Id))
                    .ToListAsync(cancellationToken);
            }
        }

        foreach (var q in task.Questions.ToList())
        {
            q.Prompt = secretRedactor.Redact(q.Prompt) ?? string.Empty;
            q.Rationale = secretRedactor.Redact(q.Rationale) ?? string.Empty;
            q.OptionsJson = SecretRedactor.RedactJson(secretRedactor, q.OptionsJson);
            q.Answer = secretRedactor.Redact(q.Answer);

            if (q.Id <= 0)
            {
                if (q.TaskId <= 0)
                {
                    q.TaskId = task.Id;
                }
                q.ForgeTask = trackedTask;
                var tracked = context.Questions.Local.FirstOrDefault(x => ReferenceEquals(x, q));
                if (tracked == null)
                {
                    context.Questions.Add(q);
                }
            }
            else
            {
                var existingQ = context.Questions.Local.FirstOrDefault(x => x.Id == q.Id);
                if (existingQ != null)
                {
                    if (!ReferenceEquals(existingQ, q))
                    {
                        context.Entry(existingQ).CurrentValues.SetValues(q);
                    }
                    existingQ.ForgeTask = trackedTask;
                }
                else
                {
                    q.ForgeTask = trackedTask;
                    context.Questions.Attach(q);
                    context.Entry(q).State = EntityState.Modified;
                }
            }
        }
    }

    public async Task<IReadOnlyList<ForgeTaskHistory>> GetHistoryAsync(int taskId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TaskHistories
            .AsNoTracking()
            .Where(h => h.TaskId == taskId)
            .OrderBy(h => h.Version)
            .ToListAsync(cancellationToken);
    }

    public Task<IReadOnlyList<ForgeTaskHistory>> GetHistoryByTaskIdAsync(int taskId, CancellationToken cancellationToken = default)
    {
        return GetHistoryAsync(taskId, cancellationToken);
    }

    public async Task<int> GetMaxHistoryVersionAsync(int taskId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TaskHistories
            .Where(h => h.TaskId == taskId)
            .Select(h => (int?)h.Version)
            .MaxAsync(cancellationToken) ?? 0;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetWorkspaceDependenciesAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var taskIds = await context.Tasks
            .AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        var deps = await context.TaskDependencies
            .AsNoTracking()
            .Where(d => taskIds.Contains(d.TaskId))
            .Select(d => new { d.TaskId, d.DependsOnTaskId })
            .ToListAsync(cancellationToken);

        var dict = taskIds.ToDictionary(id => id, id => (IReadOnlyList<int>)new List<int>());
        foreach (var dep in deps)
        {
            if (dict.TryGetValue(dep.TaskId, out var list) && list is List<int> mutableList)
            {
                mutableList.Add(dep.DependsOnTaskId);
            }
        }
        return dict;
    }

    public async Task<IReadOnlyList<int>> GetDependenciesAsync(int taskId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TaskDependencies
            .AsNoTracking()
            .Where(d => d.TaskId == taskId)
            .Select(d => d.DependsOnTaskId)
            .ToListAsync(cancellationToken);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var task = await context.Tasks.FindAsync(new object[] { id }, cancellationToken);
        if (task != null)
        {
            var links = await context.TaskDependencies
                .Where(d => d.TaskId == id || d.DependsOnTaskId == id)
                .ToListAsync(cancellationToken);
            if (links.Count > 0)
            {
                context.TaskDependencies.RemoveRange(links);
            }

            context.Tasks.Remove(task);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<Question?> GetQuestionByIdAsync(int questionId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Questions
            .AsNoTracking()
            .Include(q => q.ForgeTask)
            .FirstOrDefaultAsync(q => q.Id == questionId, cancellationToken);
    }

    public async Task<IReadOnlyList<Question>> GetQuestionsByStatusAsync(QuestionStatus status, int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Questions
            .AsNoTracking()
            .Include(q => q.ForgeTask)
            .Where(q => q.Status == status);

        if (workspaceId.HasValue)
        {
            query = query.Where(q => q.ForgeTask != null && q.ForgeTask.WorkspaceId == workspaceId.Value);
        }

        return await query
            .OrderByDescending(q => q.AskedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ForgeTask>> GetByStatusAsync(TaskOverallStatus status, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Tasks
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Workspace)
            .Include(i => i.Checkpoints)
            .Include(i => i.ExecutionRecords)
            .Include(i => i.AttachmentLinks)
                .ThenInclude(l => l.TaskAttachment)
            .Where(i => i.Status == status)
            .ToListAsync(cancellationToken);
    }

    public async Task AddExecutionRecordAsync(StageExecutionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!string.IsNullOrEmpty(record.OutputDataJson))
        {
            record.OutputDataJson = SecretRedactor.RedactJson(_secretRedactor, record.OutputDataJson);
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.StageExecutionRecords.Add(record);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task AddCheckpointAsync(StageCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (!string.IsNullOrEmpty(checkpoint.SerializedMemory))
        {
            checkpoint.SerializedMemory = SecretRedactor.RedactJson(_secretRedactor, checkpoint.SerializedMemory);
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.StageCheckpoints.Add(checkpoint);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task AddExecutionLogAsync(ExecutionLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        log.Message = _secretRedactor.Redact(log.Message) ?? string.Empty;
        if (!string.IsNullOrEmpty(log.PayloadJson))
        {
            log.PayloadJson = SecretRedactor.RedactJson(_secretRedactor, log.PayloadJson);
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.ExecutionLogs.Add(log);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<Conversation> StartConversationAsync(
        int? taskId,
        string stageId,
        WorkflowStageKind stageKind,
        int attemptIndex,
        string? agentProfileId = null,
        string? harnessId = null,
        string? modelName = null,
        int? workspaceId = null,
        ConversationType conversationType = ConversationType.StageRun,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = new Conversation
        {
            TaskId = taskId,
            WorkspaceId = workspaceId,
            ConversationType = conversationType,
            Title = title,
            StageId = stageId,
            StageKind = stageKind,
            AttemptIndex = attemptIndex,
            AgentProfileId = agentProfileId,
            HarnessId = harnessId,
            ModelName = modelName,
            StartedAt = DateTime.UtcNow,
            Status = StageExecutionStatus.Running
        };

        context.Conversations.Add(conversation);
        await context.SaveChangesAsync(cancellationToken);
        return conversation;
    }

    public async Task CompleteConversationAsync(
        int conversationId,
        StageExecutionStatus status,
        string? summary = null,
        string? transcriptFileName = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = await context.Conversations.FindAsync(new object[] { conversationId }, cancellationToken);
        if (conversation != null)
        {
            conversation.Status = status;
            conversation.CompletedAt = status is StageExecutionStatus.WaitingForHuman or StageExecutionStatus.Interrupted
                ? null
                : DateTime.UtcNow;
            if (summary != null) conversation.Summary = _secretRedactor.Redact(summary);
            if (transcriptFileName != null) conversation.TranscriptFileName = transcriptFileName;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task UpdateConversationUsageAsync(
        int conversationId,
        SessionUsageDelta usageDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(usageDelta);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = await context.Conversations.FindAsync(new object[] { conversationId }, cancellationToken);
        if (conversation != null)
        {
            usageDelta.ApplyTo(conversation);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<ConversationTurn> AddConversationTurnAsync(
        int conversationId,
        StageTurnRole role,
        string? content = null,
        string? thinkingTrace = null,
        string? toolName = null,
        string? toolArguments = null,
        string? toolResult = null,
        long? durationMs = null,
        bool isError = false,
        string? metadataJson = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var maxIndex = await context.ConversationTurns
            .Where(t => t.ConversationId == conversationId)
            .MaxAsync(t => (int?)t.TurnIndex, cancellationToken);
        var nextIndex = (maxIndex ?? -1) + 1;

        var turn = new ConversationTurn
        {
            ConversationId = conversationId,
            TurnIndex = nextIndex,
            Role = role,
            Content = _secretRedactor.Redact(content),
            ThinkingTrace = _secretRedactor.Redact(thinkingTrace),
            ToolName = toolName,
            ToolArguments = SecretRedactor.RedactJson(_secretRedactor, toolArguments),
            ToolResult = SecretRedactor.RedactJson(_secretRedactor, toolResult),
            DurationMs = durationMs,
            IsError = isError,
            MetadataJson = SecretRedactor.RedactJson(_secretRedactor, metadataJson),
            Timestamp = DateTime.UtcNow
        };

        context.ConversationTurns.Add(turn);
        await context.SaveChangesAsync(cancellationToken);
        return turn;
    }

    public async Task<IReadOnlyList<Conversation>> GetConversationsAsync(
        int taskId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Where(c => c.TaskId == taskId && c.ConversationType == ConversationType.StageRun)
            .OrderBy(c => c.StartedAt)
            .ThenBy(c => c.AttemptIndex)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Conversation>> GetStageConversationsWithTurnsAsync(
        int taskId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .AsSplitQuery()
            .Include(c => c.Turns.OrderBy(t => t.TurnIndex))
            .Where(c => c.TaskId == taskId && c.ConversationType == ConversationType.StageRun)
            .OrderBy(c => c.StartedAt)
            .ThenBy(c => c.AttemptIndex)
            .ToListAsync(cancellationToken);
    }

    public async Task<Conversation?> GetConversationWithTurnsAsync(
        int conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Include(c => c.Turns.OrderBy(t => t.TurnIndex))
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);
    }

    public async Task<Conversation?> GetWaitingConversationAsync(
        int taskId,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Include(c => c.Turns.OrderBy(t => t.TurnIndex))
            .Where(c => c.TaskId == taskId
                     && c.ConversationType == ConversationType.StageRun
                     && c.StageId == stageId
                     && c.Status == StageExecutionStatus.WaitingForHuman)
            .OrderByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<Conversation?> GetResumableConversationAsync(
        int taskId,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Include(c => c.Turns.OrderBy(t => t.TurnIndex))
            .Where(c => c.TaskId == taskId
                     && c.ConversationType == ConversationType.StageRun
                     && c.StageId == stageId
                     && (c.Status == StageExecutionStatus.WaitingForHuman || c.Status == StageExecutionStatus.Interrupted))
            .OrderByDescending(c => c.AttemptIndex)
            .ThenByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task ResumeConversationAsync(
        int conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = await context.Conversations.FindAsync(new object[] { conversationId }, cancellationToken)
            ?? throw new KeyNotFoundException($"Conversation #{conversationId} not found.");

        conversation.Status = StageExecutionStatus.Running;
        conversation.CompletedAt = null;
        conversation.Summary = null;
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task SanitizeTrailingInterruptedTurnsAsync(
        int conversationId,
        CancellationToken cancellationToken = default) =>
        SanitizeTrailingInterruptedTurnsAsync(
            conversationId,
            includeUnansweredAsk: false,
            removeTrailingUserTurnIndex: null,
            cancellationToken);

    public async Task SanitizeTrailingInterruptedTurnsAsync(
        int conversationId,
        bool includeUnansweredAsk,
        int? removeTrailingUserTurnIndex = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var turns = await context.ConversationTurns
            .Where(t => t.ConversationId == conversationId)
            .OrderBy(t => t.TurnIndex)
            .ToListAsync(cancellationToken);

        var toRemove = NightCodeForge.Core.Workflow.ConversationHistorySerializer.GetTrailingInterruptedTurns(
            turns,
            includeUnansweredAsk).ToList();

        if (removeTrailingUserTurnIndex.HasValue)
        {
            var remaining = toRemove.Count > 0
                ? turns.Where(t => !toRemove.Contains(t)).ToList()
                : turns;
            var orphanUsers = NightCodeForge.Core.Workflow.ConversationHistorySerializer.GetTrailingOrphanUserTurn(
                remaining,
                removeTrailingUserTurnIndex.Value);
            toRemove.AddRange(orphanUsers);
        }

        if (toRemove.Count > 0)
        {
            context.ConversationTurns.RemoveRange(toRemove);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<Conversation> StartIdeationConversationAsync(
        int workspaceId,
        string? title = null,
        string? modelName = null,
        string? agentProfileId = null,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        if (taskId.HasValue)
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var task = await context.Tasks
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == taskId.Value && t.WorkspaceId == workspaceId, cancellationToken)
                ?? throw new TaskNotFoundException(taskId.Value, $"Epic task #{taskId.Value} was not found in workspace #{workspaceId}.");

            if (task.Kind != TaskKind.Epic)
            {
                throw new TaskHierarchyValidationException(
                    $"Ideation sessions can only be linked to Epic tasks, but task #{taskId.Value} has kind '{task.Kind}'.",
                    taskId: taskId.Value);
            }
        }

        return await StartConversationAsync(
            taskId: taskId,
            stageId: StandardStageIds.Ideation,
            stageKind: WorkflowStageKind.Agentic,
            attemptIndex: 1,
            agentProfileId: agentProfileId,
            harnessId: StandardHarnessIds.Crucible,
            modelName: modelName,
            workspaceId: workspaceId,
            conversationType: ConversationType.Ideation,
            title: string.IsNullOrWhiteSpace(title) ? "Ideation Session" : title,
            cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<Conversation>> GetIdeationConversationsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId
                     && c.ConversationType == ConversationType.Ideation
                     && (taskId.HasValue ? c.TaskId == taskId.Value : c.TaskId == null))
            .OrderByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<IdeationConversationSummary>> GetAllIdeationConversationSummariesAsync(
        int workspaceId,
        int? taskId = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Conversations
            .AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId
                     && c.ConversationType == ConversationType.Ideation);

        if (taskId.HasValue)
        {
            query = query.Where(c => c.TaskId == taskId.Value);
        }

        var rows = await query
            .Select(c => new
            {
                Conversation = c,
                LatestTurnTimestamp = c.Turns
                    .Select(t => (DateTime?)t.Timestamp)
                    .Max()
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new IdeationConversationSummary(
                r.Conversation,
                r.LatestTurnTimestamp ?? r.Conversation.StartedAt))
            .OrderByDescending(s => s.UpdatedAt)
            .ThenByDescending(s => s.Conversation.Id)
            .ToList();
    }

    public async Task<Conversation?> GetActiveIdeationConversationAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Include(c => c.Turns.OrderBy(t => t.TurnIndex))
            .Where(c => c.WorkspaceId == workspaceId
                     && c.ConversationType == ConversationType.Ideation
                     && c.Status == StageExecutionStatus.Running
                     && (taskId.HasValue ? c.TaskId == taskId.Value : c.TaskId == null))
            .OrderByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, int>> GetIdeationConversationTurnCountsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Conversations
            .AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId
                     && c.ConversationType == ConversationType.Ideation
                     && (taskId.HasValue ? c.TaskId == taskId.Value : c.TaskId == null))
            .Select(c => new { c.Id, TurnCount = c.Turns.Count })
            .ToDictionaryAsync(x => x.Id, x => x.TurnCount, cancellationToken);
    }

    public async Task<Conversation> RenameIdeationConversationAsync(
        int workspaceId,
        int conversationId,
        string title,
        CancellationToken cancellationToken = default)
    {
        var normalizedTitle = Conversation.ValidateAndNormalizeTitle(title);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await context.Conversations
            .FirstOrDefaultAsync(
                c => c.Id == conversationId
                  && c.WorkspaceId == workspaceId
                  && c.ConversationType == ConversationType.Ideation,
                cancellationToken)
            ?? throw new ConversationNotFoundException(
                conversationId,
                $"Ideation conversation #{conversationId} was not found in workspace #{workspaceId}.");

        conversation.Title = normalizedTitle;
        await context.SaveChangesAsync(cancellationToken);
        return conversation;
    }

    public async Task DeleteIdeationConversationAsync(
        int workspaceId,
        int conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await context.Conversations
            .FirstOrDefaultAsync(
                c => c.Id == conversationId
                  && c.WorkspaceId == workspaceId
                  && c.ConversationType == ConversationType.Ideation,
                cancellationToken)
            ?? throw new ConversationNotFoundException(
                conversationId,
                $"Ideation conversation #{conversationId} was not found in workspace #{workspaceId}.");

        context.Conversations.Remove(conversation);
        await context.SaveChangesAsync(cancellationToken);
    }

    private void RedactTaskMutablePayloads(ForgeTask task)
    {
        if (!string.IsNullOrEmpty(task.PipelineDataJson))
        {
            task.PipelineDataJson = SecretRedactor.RedactJson(_secretRedactor, task.PipelineDataJson);
        }
    }
}
