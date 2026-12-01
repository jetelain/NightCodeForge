using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Read-only showcase <see cref="IDevQueueService"/> preserving frozen Hangfire processing jobs
/// without active server heartbeats and merging optional overlay jobs/locks.
/// </summary>
public sealed class ShowcaseDevQueueService : IDevQueueService
{
    private const int EnqueuedJobsSnapshotLimit = 100;
    private const int ProcessingJobsSnapshotLimit = 50;
    private const int FailedJobsSnapshotLimit = 50;
    private const string ProcessingQueueName = QueuedJobItem.ProcessingQueueName;
    private const string ProcessingFallbackStage = "Processing";
    private const string RunningJobStatus = "Running";

    private readonly IWorkspaceLockProvider _lockProvider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JobStorage _jobStorage;
    private readonly IDevQueueSkippedJobRegistry _skippedJobRegistry;
    private readonly IShowcaseOverlayProvider _overlayProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ShowcaseDevQueueService> _logger;

    public ShowcaseDevQueueService(
        IWorkspaceLockProvider lockProvider,
        IServiceScopeFactory scopeFactory,
        JobStorage jobStorage,
        IDevQueueSkippedJobRegistry skippedJobRegistry,
        IShowcaseOverlayProvider overlayProvider,
        TimeProvider timeProvider,
        ILogger<ShowcaseDevQueueService> logger)
    {
        _lockProvider = lockProvider ?? throw new ArgumentNullException(nameof(lockProvider));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _skippedJobRegistry = skippedJobRegistry ?? throw new ArgumentNullException(nameof(skippedJobRegistry));
        _overlayProvider = overlayProvider ?? throw new ArgumentNullException(nameof(overlayProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DevQueueSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var activeLocks = _lockProvider.GetActiveLocks();

        var urgentJobs = new List<QueuedJobItem>();
        var codeReviewJobs = new List<QueuedJobItem>();
        var implementationJobs = new List<QueuedJobItem>();
        var taskReviewJobs = new List<QueuedJobItem>();
        var inferenceJobs = new List<QueuedJobItem>();
        var utilityJobs = new List<QueuedJobItem>();
        var processingJobs = new List<QueuedJobItem>();
        var failedJobs = new List<QueuedJobItem>();

        try
        {
            var monitoring = _jobStorage.GetMonitoringApi();

            var rawUrgent = monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, EnqueuedJobsSnapshotLimit);
            var rawCodeReview = monitoring.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, EnqueuedJobsSnapshotLimit);
            var rawImplementation = monitoring.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, EnqueuedJobsSnapshotLimit);
            var rawTaskReview = monitoring.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, EnqueuedJobsSnapshotLimit);
            var rawInference = monitoring.EnqueuedJobs(HangfireQueues.LlmInference, 0, EnqueuedJobsSnapshotLimit);
            var rawDefault = monitoring.EnqueuedJobs(HangfireQueues.Default, 0, EnqueuedJobsSnapshotLimit);
            var rawProcessing = monitoring.ProcessingJobs(0, ProcessingJobsSnapshotLimit);
            var rawFailed = monitoring.FailedJobs(0, FailedJobsSnapshotLimit);

            var taskIds = new HashSet<int>();
            DevQueueMappingHelper.ExtractTaskIds(rawUrgent, taskIds);
            DevQueueMappingHelper.ExtractTaskIds(rawCodeReview, taskIds);
            DevQueueMappingHelper.ExtractTaskIds(rawImplementation, taskIds);
            DevQueueMappingHelper.ExtractTaskIds(rawTaskReview, taskIds);
            DevQueueMappingHelper.ExtractTaskIds(rawInference, taskIds);
            DevQueueMappingHelper.ExtractTaskIds(rawDefault, taskIds);
            DevQueueMappingHelper.ExtractTaskIdsFromProcessing(rawProcessing, taskIds);
            DevQueueMappingHelper.ExtractTaskIdsFromFailed(rawFailed, taskIds);

            var taskLookup = await LoadTasksAsync(taskIds, cancellationToken);

            urgentJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawUrgent, HangfireQueues.LlmUrgent, "Urgent", taskLookup));
            codeReviewJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawCodeReview, HangfireQueues.LlmCodeReview, "Code Review", taskLookup));
            implementationJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawImplementation, HangfireQueues.LlmImplementation, "Implementation", taskLookup));
            taskReviewJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawTaskReview, HangfireQueues.LlmTaskReview, "Task Review", taskLookup));
            inferenceJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawInference, HangfireQueues.LlmInference, "Queued", taskLookup));
            utilityJobs.AddRange(DevQueueMappingHelper.MapEnqueued(rawDefault, HangfireQueues.Default, "Queued", taskLookup));
            processingJobs.AddRange(MapShowcaseProcessing(rawProcessing, taskLookup));
            failedJobs.AddRange(DevQueueMappingHelper.MapFailed(rawFailed, taskLookup));
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage was disposed while querying Hangfire monitoring API in showcase mode.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to query Hangfire monitoring API in showcase mode.");
        }

        AppendOverlayProcessingJobs(processingJobs);

        return new DevQueueSnapshot(
            urgentJobs,
            codeReviewJobs,
            implementationJobs,
            taskReviewJobs,
            inferenceJobs,
            utilityJobs,
            processingJobs,
            failedJobs,
            activeLocks,
            _skippedJobRegistry.GetSkippedJobs());
    }

    public Task<bool> PromoteToUrgentAsync(string jobId, int taskId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed PromoteToUrgentAsync (JobId: {JobId}, TaskId: {TaskId}) in showcase mode.", jobId, taskId);
        return Task.FromResult(false);
    }

    public Task<bool> PromoteToUrgentAsync(int taskId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed PromoteToUrgentAsync (TaskId: {TaskId}) in showcase mode.", taskId);
        return Task.FromResult(false);
    }

    public Task<bool> CancelJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed CancelJobAsync (JobId: {JobId}, TaskId: {TaskId}) in showcase mode.", jobId, taskId);
        return Task.FromResult(false);
    }

    public Task<bool> RequeueJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed RequeueJobAsync (JobId: {JobId}, TaskId: {TaskId}) in showcase mode.", jobId, taskId);
        return Task.FromResult(false);
    }

    public Task<bool> EmergencyReleaseLockAsync(int workspaceId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed EmergencyReleaseLockAsync (WorkspaceId: {WorkspaceId}, TaskId: {TaskId}) in showcase mode.", workspaceId, taskId);
        return Task.FromResult(false);
    }

    public Task<bool> RetryCurrentStageAsync(int taskId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed RetryCurrentStageAsync (TaskId: {TaskId}) in showcase mode.", taskId);
        return Task.FromResult(false);
    }

    public Task<bool> RestartPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed RestartPipelineAsync (TaskId: {TaskId}, GitMode: {GitMode}) in showcase mode.", taskId, gitMode);
        return Task.FromResult(false);
    }

    public Task<int> ReorderInferenceQueueByPriorityAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed ReorderInferenceQueueByPriorityAsync in showcase mode.");
        return Task.FromResult(0);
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
        var tasks = await taskRepo.GetByIdsAsync(idList, cancellationToken);
        foreach (var task in tasks)
        {
            result[task.Id] = task;
        }

        return result;
    }

    private IEnumerable<QueuedJobItem> MapShowcaseProcessing(
        JobList<ProcessingJobDto> jobs,
        IReadOnlyDictionary<int, ForgeTask> tasks)
    {
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var (key, dto) in jobs)
        {
            if (dto == null || !dto.InProcessingState)
            {
                continue;
            }

            var (taskId, fallbackTitle, fallbackStage) = DevQueueMappingHelper.ParseJobInfo(dto.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task) && task != null)
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : ProcessingFallbackStage;
                priority = task.Priority;
            }

            yield return new QueuedJobItem(
                key,
                ProcessingQueueName,
                taskId,
                title,
                stage,
                dto.StartedAt ?? utcNow,
                RunningJobStatus,
                priority);
        }
    }

    private void AppendOverlayProcessingJobs(List<QueuedJobItem> processingJobs)
    {
        var overlayJobs = _overlayProvider.CurrentOverlay?.DevQueue?.ProcessingJobs;
        if (overlayJobs == null || overlayJobs.Count == 0)
        {
            return;
        }

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var overlayJob in overlayJobs)
        {
            var isDuplicate = processingJobs.Any(existing =>
                (!string.IsNullOrWhiteSpace(overlayJob.JobId) && string.Equals(existing.JobId, overlayJob.JobId, StringComparison.Ordinal)) ||
                (overlayJob.TaskId > 0 && existing.TaskId == overlayJob.TaskId));
            if (isDuplicate)
            {
                continue;
            }

            var startedAt = ShowcaseTimestampParser.ResolveUtc(
                overlayJob.StartedAt,
                overlayJob.StartedAtOffsetSeconds,
                utcNow,
                utcNow.AddMinutes(-2));

            processingJobs.Add(new QueuedJobItem(
                JobId: string.IsNullOrWhiteSpace(overlayJob.JobId) ? $"showcase-proc-{overlayJob.TaskId}" : overlayJob.JobId,
                QueueName: string.IsNullOrWhiteSpace(overlayJob.QueueName) ? ProcessingQueueName : overlayJob.QueueName,
                TaskId: overlayJob.TaskId,
                TaskTitle: overlayJob.TaskTitle,
                StageId: string.IsNullOrWhiteSpace(overlayJob.StageId) ? ProcessingFallbackStage : overlayJob.StageId,
                EnqueuedAt: startedAt,
                Status: string.IsNullOrWhiteSpace(overlayJob.Status) ? RunningJobStatus : overlayJob.Status,
                Priority: overlayJob.Priority));
        }
    }
}
