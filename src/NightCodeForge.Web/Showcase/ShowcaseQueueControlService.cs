using Hangfire;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Read-only showcase <see cref="IQueueControlService"/> that safely suppresses Hangfire mutations.
/// </summary>
public sealed class ShowcaseQueueControlService : IQueueControlService
{
    private const int EnqueuedJobsSnapshotLimit = 100;
    private const int ProcessingJobsSnapshotLimit = 50;
    private const int FailedJobsSnapshotLimit = 50;

    private readonly JobStorage _jobStorage;
    private readonly ILogger<ShowcaseQueueControlService> _logger;

    public ShowcaseQueueControlService(JobStorage jobStorage, ILogger<ShowcaseQueueControlService> logger)
    {
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<QueueControlSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new QueueControlSnapshot(now, [], [], [], [], [], [], [], []));
    }

    public Task<PromoteUrgentResult> PromoteUrgentAsync(int taskId, string changedBy, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Suppressed PromoteUrgentAsync (TaskId: {TaskId}) in showcase mode.", taskId);
        return Task.FromResult(new PromoteUrgentResult(taskId, null, HangfireQueues.LlmUrgent, false, "Suppressed in showcase mode."));
    }

    public Task<QueueReorderResult> ReorderAsync(string changedBy, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Suppressed ReorderAsync in showcase mode.");
        return Task.FromResult(new QueueReorderResult(0, 0, "Suppressed in showcase mode."));
    }

    public QueueRawSnapshot ReadRawSnapshot(int enqueuedLimit, int processingLimit, int failedLimit)
    {
        var monitoring = _jobStorage.GetMonitoringApi();
        return new QueueRawSnapshot(
            monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmInference, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.EnqueuedJobs(HangfireQueues.Default, 0, enqueuedLimit > 0 ? enqueuedLimit : EnqueuedJobsSnapshotLimit),
            monitoring.ProcessingJobs(0, processingLimit > 0 ? processingLimit : ProcessingJobsSnapshotLimit),
            monitoring.FailedJobs(0, failedLimit > 0 ? failedLimit : FailedJobsSnapshotLimit),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    public bool MoveJobToUrgent(string jobId) => false;
    public string EnqueueUrgentTask(int taskId, DateTime? originalEnqueuedAtUtc) => string.Empty;
    public string EnqueueStageTask(int taskId, StageQueueTier tier, int priority, DateTime? originalEnqueuedAtUtc) => string.Empty;
    public bool DeleteJob(string jobId) => false;
    public bool DeleteEnqueuedJob(string jobId) => false;
    public bool RequeueJob(string jobId) => false;
    public string? GetJobParameter(string jobId, string name) => null;

    public Task<QueueReorderResult> ReorderWithCallbacksAsync(string changedBy, QueueReorderCallbacks callbacks, CancellationToken cancellationToken) =>
        ReorderAsync(changedBy, cancellationToken);
}
