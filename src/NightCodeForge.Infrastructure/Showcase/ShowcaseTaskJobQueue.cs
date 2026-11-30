using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Read-only showcase <see cref="ITaskJobQueue"/> that queries Hangfire storage without
/// enqueueing or deleting jobs.
/// </summary>
public sealed class ShowcaseTaskJobQueue : ITaskJobQueue
{
    private static readonly HashSet<string> ActiveJobStates = new(StringComparer.OrdinalIgnoreCase)
    {
        EnqueuedState.StateName,
        ScheduledState.StateName,
        ProcessingState.StateName,
        AwaitingState.StateName
    };

    private readonly JobStorage _jobStorage;
    private readonly ILogger<ShowcaseTaskJobQueue> _logger;

    public ShowcaseTaskJobQueue(
        JobStorage jobStorage,
        ILogger<ShowcaseTaskJobQueue> logger)
    {
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string EnqueueUrgent(int taskId, DateTime? originalEnqueuedAt = null)
    {
        _logger.LogWarning("Suppressed EnqueueUrgent for Task #{TaskId} in showcase mode.", taskId);
        return string.Empty;
    }

    public string EnqueueStage(int taskId, StageQueueTier tier, int priority, DateTime? originalEnqueuedAt = null)
    {
        _logger.LogWarning("Suppressed EnqueueStage for Task #{TaskId} (Tier: {Tier}, Priority: {Priority}) in showcase mode.", taskId, tier, priority);
        return string.Empty;
    }

    public bool Delete(string jobId)
    {
        _logger.LogWarning("Suppressed Hangfire job deletion for JobId '{JobId}' in showcase mode.", jobId);
        return false;
    }

    public Task<bool> HasUrgentJobsWaitingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var monitoring = _jobStorage.GetMonitoringApi();
            return Task.FromResult(monitoring.EnqueuedCount(HangfireQueues.LlmUrgent) > 0);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage disposed while querying urgent queue in showcase mode.");
            return Task.FromResult(false);
        }
    }

    public bool IsJobActive(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        try
        {
            using var connection = _jobStorage.GetConnection();
            var jobData = connection.GetJobData(jobId);
            return jobData != null &&
                   !string.IsNullOrWhiteSpace(jobData.State) &&
                   ActiveJobStates.Contains(jobData.State);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Unable to inspect Hangfire job '{JobId}' in showcase mode; treating as inactive.", jobId);
            return false;
        }
    }
}
