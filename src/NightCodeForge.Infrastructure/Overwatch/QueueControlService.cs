using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Overwatch;

/// <summary>
/// Shared Hangfire queue control service backing Web UI <c>DevQueueService</c>,
/// <c>/api/v1/queue</c>, and future autonomous Night Watch.
/// </summary>
public sealed class QueueControlService : IQueueControlService
{
    private const int EnqueuedJobsSnapshotLimit = 100;
    private const int ProcessingJobsSnapshotLimit = 50;
    private const int FailedJobsSnapshotLimit = 50;
    private const int ReorderEnqueuedScanLimit = 1000;
    private const string DeletedStateName = "Deleted";
    private const string EnqueuedStateName = "Enqueued";
    private const string ProcessingQueueName = "processing";
    private const string FailedQueueName = "failed";
    private const string OriginalEnqueuedAtParameter = "OriginalEnqueuedAt";

    private readonly JobStorage _jobStorage;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ITaskJobQueue _taskJobQueue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IControlPlaneEventStreamService _eventStreamService;
    private readonly ILogger<QueueControlService> _logger;

    public QueueControlService(
        JobStorage jobStorage,
        IBackgroundJobClient backgroundJobClient,
        ITaskJobQueue taskJobQueue,
        IServiceScopeFactory scopeFactory,
        IControlPlaneEventStreamService eventStreamService,
        ILogger<QueueControlService> logger)
    {
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _backgroundJobClient = backgroundJobClient ?? throw new ArgumentNullException(nameof(backgroundJobClient));
        _taskJobQueue = taskJobQueue ?? throw new ArgumentNullException(nameof(taskJobQueue));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _eventStreamService = eventStreamService ?? throw new ArgumentNullException(nameof(eventStreamService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<QueueControlSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            return await ReadSnapshotCoreAsync(now, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage was disposed while querying Hangfire monitoring API.");
            return new QueueControlSnapshot(now, [], [], [], [], [], [], [], []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to query Hangfire monitoring API for queue control snapshot.");
            return new QueueControlSnapshot(now, [], [], [], [], [], [], [], []);
        }
    }

    private async Task<QueueControlSnapshot> ReadSnapshotCoreAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var raw = ReadRawSnapshot(EnqueuedJobsSnapshotLimit, ProcessingJobsSnapshotLimit, FailedJobsSnapshotLimit);
        var taskIds = CollectTaskIds(raw);
        var tasks = await LoadTasksAsync(taskIds, cancellationToken).ConfigureAwait(false);

        return new QueueControlSnapshot(
            CapturedAtUtc: now,
            Urgent: MapEnqueued(raw.Urgent, HangfireQueues.LlmUrgent, "Urgent", tasks, now.UtcDateTime),
            CodeReview: MapEnqueued(raw.CodeReview, HangfireQueues.LlmCodeReview, "Code Review", tasks, now.UtcDateTime),
            Implementation: MapEnqueued(raw.Implementation, HangfireQueues.LlmImplementation, "Implementation", tasks, now.UtcDateTime),
            TaskReview: MapEnqueued(raw.TaskReview, HangfireQueues.LlmTaskReview, "Task Review", tasks, now.UtcDateTime),
            Legacy: MapEnqueued(raw.LegacyInference, HangfireQueues.LlmInference, "Queued", tasks, now.UtcDateTime),
            Utility: MapEnqueued(raw.Default, HangfireQueues.Default, "Queued", tasks, now.UtcDateTime),
            Processing: MapProcessing(raw.Processing, tasks, now.UtcDateTime),
            Failed: MapFailed(raw.Failed, tasks, now.UtcDateTime));
    }

    public async Task<PromoteUrgentResult> PromoteUrgentAsync(int taskId, string changedBy, CancellationToken cancellationToken)
    {
        if (taskId <= 0)
        {
            throw new ArgumentException("Task ID must be a positive integer.", nameof(taskId));
        }

        var actor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.System : changedBy.Trim();
        var snapshot = await ReadSnapshotCoreAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);

        var alreadyUrgent = snapshot.Urgent.FirstOrDefault(j => j.TaskId == taskId);
        if (alreadyUrgent is not null)
        {
            await EnsureTaskPriorityEscalatedAsync(taskId, actor, cancellationToken).ConfigureAwait(false);
            return new PromoteUrgentResult(
                TaskId: taskId,
                JobId: alreadyUrgent.JobId,
                TargetQueue: HangfireQueues.LlmUrgent,
                AlreadyUrgent: true,
                Message: $"Task #{taskId} is already queued in '{HangfireQueues.LlmUrgent}'.");
        }

        var queuedJob = snapshot.CodeReview.FirstOrDefault(j => j.TaskId == taskId)
            ?? snapshot.Implementation.FirstOrDefault(j => j.TaskId == taskId)
            ?? snapshot.TaskReview.FirstOrDefault(j => j.TaskId == taskId)
            ?? snapshot.Legacy.FirstOrDefault(j => j.TaskId == taskId)
            ?? snapshot.Utility.FirstOrDefault(j => j.TaskId == taskId);

        if (queuedJob is null || string.IsNullOrWhiteSpace(queuedJob.JobId))
        {
            throw new QueueJobNotFoundException(taskId);
        }

        await EnsureTaskPriorityEscalatedAsync(taskId, actor, cancellationToken).ConfigureAwait(false);

        var moved = MoveJobToUrgent(queuedJob.JobId);
        if (!moved)
        {
            throw new InvalidOperationException($"Failed to move Hangfire job '{queuedJob.JobId}' for Task #{taskId} to '{HangfireQueues.LlmUrgent}'.");
        }

        _eventStreamService.Publish(new ControlPlaneEventRecord(
            EventType: ControlPlaneEventTypes.QueueChanged,
            TimestampUtc: DateTimeOffset.UtcNow,
            WorkspaceId: queuedJob.WorkspaceId,
            TaskId: taskId,
            StageId: queuedJob.StageId,
            Summary: $"Promoted Task #{taskId} (job {queuedJob.JobId}) to {HangfireQueues.LlmUrgent}",
            Metadata: new Dictionary<string, string>
            {
                ["action"] = "promote_urgent",
                ["jobId"] = queuedJob.JobId,
                ["targetQueue"] = HangfireQueues.LlmUrgent,
                ["changedBy"] = actor
            }));

        return new PromoteUrgentResult(
            TaskId: taskId,
            JobId: queuedJob.JobId,
            TargetQueue: HangfireQueues.LlmUrgent,
            AlreadyUrgent: false,
            Message: $"Promoted Task #{taskId} (job '{queuedJob.JobId}') to '{HangfireQueues.LlmUrgent}'.");
    }

    public Task<QueueReorderResult> ReorderAsync(string changedBy, CancellationToken cancellationToken) =>
        ReorderWithCallbacksAsync(changedBy, new QueueReorderCallbacks((_, _, _, _, _) => { }, _ => { }), cancellationToken);

    public async Task<QueueReorderResult> ReorderWithCallbacksAsync(
        string changedBy,
        QueueReorderCallbacks callbacks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        var actor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.System : changedBy.Trim();

        try
        {
            var monitoring = _jobStorage.GetMonitoringApi();
            var targetQueues = new[]
            {
                HangfireQueues.LlmCodeReview,
                HangfireQueues.LlmImplementation,
                HangfireQueues.LlmTaskReview,
                HangfireQueues.LlmInference
            };

            var allRawJobs = new List<(string CurrentQueue, string JobId, EnqueuedJobDto Dto)>();
            var taskIds = new HashSet<int>();

            foreach (var q in targetQueues)
            {
                var enqueued = monitoring.EnqueuedJobs(q, 0, ReorderEnqueuedScanLimit);
                foreach (var (key, dto) in enqueued)
                {
                    if (string.Equals(dto.State, DeletedStateName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var (taskId, _, _) = ParseJobInfo(dto.Job);
                    if (taskId <= 0) continue;

                    allRawJobs.Add((q, key, dto));
                    taskIds.Add(taskId);
                }
            }

            if (allRawJobs.Count == 0)
            {
                return new QueueReorderResult(0, 0, "No waiting inference jobs to reorder.");
            }

            var tasks = await LoadTasksAsync(taskIds, cancellationToken).ConfigureAwait(false);
            using var scope = _scopeFactory.CreateScope();
            var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            var pipelineProvider = scope.ServiceProvider.GetRequiredService<IWorkflowPipelineProvider>();

            var candidateJobs = new List<(string JobId, string CurrentQueue, int TaskId, ForgeTask Task, StageQueueTier Tier, DateTime OriginalEnqueuedAt)>();
            var skippedCount = 0;

            using (var conn = _jobStorage.GetConnection())
            {
                foreach (var (currentQueue, jobId, dto) in allRawJobs)
                {
                    var (taskId, _, _) = ParseJobInfo(dto.Job);
                    if (!tasks.TryGetValue(taskId, out var task) || task is null)
                    {
                        _logger.LogCritical(
                            "Orphaned Hangfire job {JobId} in queue {Queue} references Task #{TaskId} which does not exist in the task repository; deleting orphaned job.",
                            jobId, currentQueue, taskId);
                        _backgroundJobClient.ChangeState(jobId, new DeletedState(), EnqueuedStateName);
                        callbacks.OnClearedSkip(jobId);
                        continue;
                    }

                    var originalEnqueuedStr = conn.GetJobParameter(jobId, OriginalEnqueuedAtParameter);
                    var originalEnqueuedAt = !string.IsNullOrWhiteSpace(originalEnqueuedStr) && DateTimeOffset.TryParse(originalEnqueuedStr, out var parsedOffset)
                        ? parsedOffset.UtcDateTime
                        : NormalizeUtc(dto.EnqueuedAt ?? DateTime.UtcNow);

                    IWorkflowPipeline pipeline;
                    try
                    {
                        pipeline = await pipelineProvider.GetPipelineAsync(task, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogCritical(ex, "Failed to resolve workflow pipeline for Task #{TaskId} during queue reordering; skipping job {JobId}.", task.Id, jobId);
                        callbacks.OnSkipped(jobId, currentQueue, task.Id, $"Pipeline resolution failed: {ex.Message}", originalEnqueuedAt);
                        skippedCount++;
                        continue;
                    }

                    var stage = string.IsNullOrWhiteSpace(task.CurrentStageId)
                        ? pipeline.InitialStage
                        : pipeline.GetStage(task.CurrentStageId);

                    if (stage is null)
                    {
                        _logger.LogCritical("No workflow stage resolved for Task #{TaskId} (CurrentStageId: '{StageId}') during queue reordering; skipping job {JobId}.", task.Id, task.CurrentStageId, jobId);
                        callbacks.OnSkipped(jobId, currentQueue, task.Id, $"Stage '{task.CurrentStageId}' could not be resolved in workflow pipeline", originalEnqueuedAt);
                        skippedCount++;
                        continue;
                    }

                    callbacks.OnClearedSkip(jobId);
                    candidateJobs.Add((jobId, currentQueue, task.Id, task, stage.QueueTier, originalEnqueuedAt));
                }
            }

            var reorderedCount = 0;
            var reorderExceptions = new List<Exception>();

            var jobsByTargetQueue = candidateJobs
                .GroupBy(j => j.Task.Priority <= TaskPriority.Critical
                    ? HangfireQueues.LlmUrgent
                    : j.Tier switch
                    {
                        StageQueueTier.CodeReview => HangfireQueues.LlmCodeReview,
                        StageQueueTier.Implementation => HangfireQueues.LlmImplementation,
                        StageQueueTier.TaskReview => HangfireQueues.LlmTaskReview,
                        _ => throw new ArgumentOutOfRangeException(nameof(j.Tier), j.Tier, $"Unsupported stage queue tier: {j.Tier}")
                    })
                .ToDictionary(g => g.Key, g => g.OrderBy(j => j.Task.Priority).ThenBy(j => j.OriginalEnqueuedAt).ToList());

            foreach (var (targetQueue, targetJobs) in jobsByTargetQueue)
            {
                var currentJobsInQueue = candidateJobs.Where(j => j.CurrentQueue == targetQueue).ToList();
                var needsReorder = targetJobs.Any(j => j.CurrentQueue != targetQueue);

                if (!needsReorder && currentJobsInQueue.Count == targetJobs.Count)
                {
                    for (var i = 0; i < targetJobs.Count; i++)
                    {
                        if (currentJobsInQueue[i].JobId != targetJobs[i].JobId)
                        {
                            needsReorder = true;
                            break;
                        }
                    }
                }
                else
                {
                    needsReorder = true;
                }

                if (!needsReorder)
                {
                    continue;
                }

                foreach (var item in targetJobs)
                {
                    string newJobId;
                    try
                    {
                        newJobId = item.Task.Priority <= TaskPriority.Critical
                            ? EnqueueUrgentTask(item.TaskId, item.OriginalEnqueuedAt)
                            : EnqueueStageTask(item.TaskId, item.Tier, item.Task.Priority, item.OriginalEnqueuedAt);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Failed to re-enqueue Task #{TaskId} (Tier {Tier}, Priority {Priority}) to queue {TargetQueue}. Old job {JobId} remains untouched.",
                            item.TaskId, item.Tier, item.Task.Priority, targetQueue, item.JobId);
                        reorderExceptions.Add(ex);
                        continue;
                    }

                    var oldJobDeleted = DeleteEnqueuedJob(item.JobId);
                    if (!oldJobDeleted)
                    {
                        var newJobDeleted = DeleteEnqueuedJob(newJobId);
                        if (!newJobDeleted)
                        {
                            _logger.LogError("CRITICAL: Old job {OldJobId} for Task #{TaskId} was already fetched by a worker, and rollback cancellation of newly enqueued job {NewJobId} failed.",
                                item.JobId, item.TaskId, newJobId);
                        }
                        else
                        {
                            _logger.LogInformation("Old job {OldJobId} for Task #{TaskId} was already fetched by a worker; cancelled newly enqueued job {NewJobId}.",
                                item.JobId, item.TaskId, newJobId);
                        }
                        continue;
                    }

                    try
                    {
                        await taskRepo.UpdateLastHangfireJobIdAsync(item.TaskId, newJobId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to update LastHangfireJobId for Task #{TaskId} to {NewJobId} after reorder.", item.TaskId, newJobId);
                        throw;
                    }

                    reorderedCount++;
                    _logger.LogInformation("Reordered/migrated Task #{TaskId} (Priority {Priority}, Tier {Tier}) to {Queue} (JobId: {JobId})",
                        item.TaskId, item.Task.Priority, item.Tier, targetQueue, newJobId);
                }
            }

            if (reorderExceptions.Count > 0)
            {
                throw new AggregateException("One or more jobs failed to re-enqueue during queue reordering.", reorderExceptions);
            }

            if (reorderedCount > 0)
            {
                _eventStreamService.Publish(new ControlPlaneEventRecord(
                    EventType: ControlPlaneEventTypes.QueueChanged,
                    TimestampUtc: DateTimeOffset.UtcNow,
                    WorkspaceId: null,
                    TaskId: null,
                    StageId: null,
                    Summary: $"Reordered {reorderedCount} queued inference job(s) by priority ({skippedCount} skipped).",
                    Metadata: new Dictionary<string, string>
                    {
                        ["action"] = "reorder",
                        ["reorderedCount"] = reorderedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["skippedCount"] = skippedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["changedBy"] = actor
                    }));
            }

            _logger.LogInformation("Reordered/migrated {Count} queue jobs by priority ({Skipped} skipped).", reorderedCount, skippedCount);
            return new QueueReorderResult(
                ReorderedCount: reorderedCount,
                SkippedCount: skippedCount,
                Message: $"Reordered {reorderedCount} queued inference job(s) ({skippedCount} skipped).");
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage was disposed while reordering inference queue.");
            return new QueueReorderResult(0, 0, "JobStorage was disposed during reorder.");
        }
    }

    public QueueRawSnapshot ReadRawSnapshot(int enqueuedLimit, int processingLimit, int failedLimit)
    {
        var monitoring = _jobStorage.GetMonitoringApi();
        var rawServers = monitoring.Servers();
        var activeServerIds = rawServers is { Count: > 0 }
            ? new HashSet<string>(
                rawServers.Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Name)).Select(s => s.Name),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return new QueueRawSnapshot(
            Urgent: monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, enqueuedLimit),
            CodeReview: monitoring.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, enqueuedLimit),
            Implementation: monitoring.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, enqueuedLimit),
            TaskReview: monitoring.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, enqueuedLimit),
            LegacyInference: monitoring.EnqueuedJobs(HangfireQueues.LlmInference, 0, enqueuedLimit),
            Default: monitoring.EnqueuedJobs(HangfireQueues.Default, 0, enqueuedLimit),
            Processing: monitoring.ProcessingJobs(0, processingLimit),
            Failed: monitoring.FailedJobs(0, failedLimit),
            ActiveServerIds: activeServerIds);
    }

    public bool MoveJobToUrgent(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        return _backgroundJobClient.ChangeState(jobId, new EnqueuedState(HangfireQueues.LlmUrgent));
    }

    public string EnqueueUrgentTask(int taskId, DateTime? originalEnqueuedAtUtc) =>
        _taskJobQueue.EnqueueUrgent(taskId, originalEnqueuedAtUtc);

    public string EnqueueStageTask(int taskId, StageQueueTier tier, int priority, DateTime? originalEnqueuedAtUtc) =>
        _taskJobQueue.EnqueueStage(taskId, tier, priority, originalEnqueuedAtUtc);

    public bool DeleteJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        return _backgroundJobClient.Delete(jobId);
    }

    public bool DeleteEnqueuedJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        return _backgroundJobClient.ChangeState(jobId, new DeletedState(), EnqueuedStateName);
    }

    public bool RequeueJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        return _backgroundJobClient.Requeue(jobId);
    }

    public string? GetJobParameter(string jobId, string name)
    {
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        using var conn = _jobStorage.GetConnection();
        return conn.GetJobParameter(jobId, name);
    }

    private async Task EnsureTaskPriorityEscalatedAsync(int taskId, string changedBy, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var task = await taskRepo.GetByIdAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (task is null || task.Priority == TaskPriority.Critical)
        {
            return;
        }

        var oldPriority = task.Priority;
        task.Priority = TaskPriority.Critical;
        task.UpdatedAt = DateTime.UtcNow;

        await taskRepo.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: changedBy,
            reason: $"Updated Priority from P{oldPriority} to P{TaskPriority.Critical} (llm-urgent promotion)",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var workspaceRepo = scope.ServiceProvider.GetService<IWorkspaceRepository>();
        var markdownSync = scope.ServiceProvider.GetService<ITaskMarkdownSyncService>();
        if (workspaceRepo is not null && markdownSync is not null)
        {
            var workspace = await workspaceRepo.GetByIdAsync(task.WorkspaceId, cancellationToken).ConfigureAwait(false);
            if (workspace is not null && !string.IsNullOrWhiteSpace(workspace.RepositoryPath))
            {
                var deps = await taskRepo.GetDependenciesAsync(task.Id, cancellationToken).ConfigureAwait(false);
                await markdownSync.SyncTaskToDiskAsync(task, workspace.RepositoryPath, deps, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<Dictionary<int, ForgeTask>> LoadTasksAsync(IEnumerable<int> taskIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, ForgeTask>();
        var idList = taskIds.Where(id => id > 0).Distinct().ToList();
        if (idList.Count == 0)
        {
            return result;
        }

        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var tasks = await taskRepo.GetByIdsAsync(idList, cancellationToken).ConfigureAwait(false);
        foreach (var task in tasks)
        {
            result[task.Id] = task;
        }

        return result;
    }

    private static HashSet<int> CollectTaskIds(QueueRawSnapshot raw)
    {
        var taskIds = new HashSet<int>();
        AddTaskIds(raw.Urgent, taskIds);
        AddTaskIds(raw.CodeReview, taskIds);
        AddTaskIds(raw.Implementation, taskIds);
        AddTaskIds(raw.TaskReview, taskIds);
        AddTaskIds(raw.LegacyInference, taskIds);
        AddTaskIds(raw.Default, taskIds);
        foreach (var (_, dto) in raw.Processing)
        {
            var (taskId, _, _) = ParseJobInfo(dto?.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
        foreach (var (_, dto) in raw.Failed)
        {
            var (taskId, _, _) = ParseJobInfo(dto?.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
        return taskIds;
    }

    private static void AddTaskIds(JobList<EnqueuedJobDto> jobs, HashSet<int> taskIds)
    {
        foreach (var (_, dto) in jobs)
        {
            if (string.Equals(dto?.State, DeletedStateName, StringComparison.OrdinalIgnoreCase)) continue;
            var (taskId, _, _) = ParseJobInfo(dto?.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
    }

    private static List<QueueJobEntry> MapEnqueued(
        JobList<EnqueuedJobDto> jobs,
        string queueName,
        string status,
        IReadOnlyDictionary<int, ForgeTask> tasks,
        DateTime nowUtc)
    {
        var result = new List<QueueJobEntry>();
        foreach (var (key, dto) in jobs)
        {
            if (dto is null || string.Equals(dto.State, DeletedStateName, StringComparison.OrdinalIgnoreCase)) continue;
            var (taskId, fallbackTitle, fallbackStage) = ParseJobInfo(dto.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = queueName == HangfireQueues.LlmUrgent ? TaskPriority.Critical : TaskPriority.Normal;
            int? workspaceId = null;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task))
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : "Queued";
                priority = task.Priority;
                workspaceId = task.WorkspaceId;
            }

            var enqueuedAtUtc = NormalizeUtc(dto.EnqueuedAt ?? nowUtc);
            var ageSeconds = Math.Max(0L, (long)(nowUtc - enqueuedAtUtc).TotalSeconds);
            result.Add(new QueueJobEntry(key, taskId, workspaceId, title, stage, queueName, priority, status, enqueuedAtUtc, ageSeconds));
        }

        return result;
    }

    private static List<QueueJobEntry> MapProcessing(
        JobList<ProcessingJobDto> jobs,
        IReadOnlyDictionary<int, ForgeTask> tasks,
        DateTime nowUtc)
    {
        var result = new List<QueueJobEntry>();
        foreach (var (key, dto) in jobs)
        {
            if (dto is null || !dto.InProcessingState) continue;
            var (taskId, fallbackTitle, fallbackStage) = ParseJobInfo(dto.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;
            int? workspaceId = null;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task))
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : "Processing";
                priority = task.Priority;
                workspaceId = task.WorkspaceId;
            }

            var startedAtUtc = NormalizeUtc(dto.StartedAt ?? nowUtc);
            var ageSeconds = Math.Max(0L, (long)(nowUtc - startedAtUtc).TotalSeconds);
            result.Add(new QueueJobEntry(key, taskId, workspaceId, title, stage, ProcessingQueueName, priority, "Running", startedAtUtc, ageSeconds));
        }

        return result;
    }

    private static List<QueueJobEntry> MapFailed(
        JobList<FailedJobDto> jobs,
        IReadOnlyDictionary<int, ForgeTask> tasks,
        DateTime nowUtc)
    {
        var result = new List<QueueJobEntry>();
        foreach (var (key, dto) in jobs)
        {
            var (taskId, fallbackTitle, fallbackStage) = ParseJobInfo(dto?.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;
            int? workspaceId = null;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task))
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : "Failed";
                priority = task.Priority;
                workspaceId = task.WorkspaceId;
            }

            var failedAtUtc = NormalizeUtc(dto?.FailedAt ?? nowUtc);
            var ageSeconds = Math.Max(0L, (long)(nowUtc - failedAtUtc).TotalSeconds);
            result.Add(new QueueJobEntry(key, taskId, workspaceId, title, stage, FailedQueueName, priority, "Failed", failedAtUtc, ageSeconds));
        }

        return result;
    }

    private static (int TaskId, string FallbackTitle, string FallbackStage) ParseJobInfo(Job? job)
    {
        if (job is null) return (0, "Background Job", "System");

        var taskId = 0;
        if (job.Args is { Count: > 0 } && job.Args[0] is not null &&
            int.TryParse(job.Args[0].ToString(), out var parsedId))
        {
            taskId = parsedId;
        }

        var fallbackTitle = taskId > 0 ? $"ForgeTask #{taskId}" : job.Method.Name;
        var fallbackStage = job.Type is not null ? job.Type.Name : "Utility";
        return (taskId, fallbackTitle, fallbackStage);
    }

    private static DateTime NormalizeUtc(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Utc => timestamp,
        DateTimeKind.Local => timestamp.ToUniversalTime(),
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
    };
}
