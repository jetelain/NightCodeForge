using Hangfire;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Snapshot of active Hangfire workers and per-queue counts for <c>GET /api/v1/status</c>.
/// </summary>
public sealed record ControlPlaneQueueSnapshot(
    bool HangfireAvailable,
    int ActiveWorkerCount,
    IReadOnlyList<ControlPlaneQueueTierDto> Queues);

/// <summary>
/// Probes Hangfire runtime queue telemetry in a Standby-safe manner.
/// </summary>
public interface IControlPlaneQueueProbe
{
    ControlPlaneQueueSnapshot GetSnapshot();
}

/// <summary>
/// Fallback probe used in Hangfire-free test hosts.
/// </summary>
public sealed class UnavailableControlPlaneQueueProbe : IControlPlaneQueueProbe
{
    public static UnavailableControlPlaneQueueProbe Instance { get; } = new();

    private static readonly ControlPlaneQueueSnapshot EmptySnapshot = new(
        HangfireAvailable: false,
        ActiveWorkerCount: 0,
        Queues: HangfireQueues.All
            .Select(q => new ControlPlaneQueueTierDto(q, 0, 0, 0))
            .ToArray());

    private UnavailableControlPlaneQueueProbe()
    {
    }

    public ControlPlaneQueueSnapshot GetSnapshot() => EmptySnapshot;
}

/// <summary>
/// Reads active worker and queue tier metrics from Hangfire <see cref="JobStorage"/>.
/// </summary>
public sealed class HangfireControlPlaneQueueProbe : IControlPlaneQueueProbe
{
    private const int MaxJobsToInspect = 200;

    private readonly JobStorage _jobStorage;
    private readonly ILogger<HangfireControlPlaneQueueProbe> _logger;

    public HangfireControlPlaneQueueProbe(
        JobStorage jobStorage,
        ILogger<HangfireControlPlaneQueueProbe> logger)
    {
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ControlPlaneQueueSnapshot GetSnapshot()
    {
        try
        {
            var monitoring = _jobStorage.GetMonitoringApi();
            var servers = monitoring.Servers();
            var activeWorkers = servers?.Sum(s => s?.WorkersCount ?? 0) ?? 0;

            var enqueuedByQueue = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var processingByQueue = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var scheduledByQueue = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            var queues = monitoring.Queues();
            if (queues != null)
            {
                foreach (var queue in queues)
                {
                    if (!string.IsNullOrWhiteSpace(queue?.Name))
                    {
                        enqueuedByQueue[queue.Name] = queue.Length;
                    }
                }
            }

            var processingJobs = monitoring.ProcessingJobs(0, MaxJobsToInspect);
            var processingTotal = monitoring.ProcessingCount();
            if (processingJobs != null && processingJobs.Count > 0)
            {
                foreach (var (_, dto) in processingJobs)
                {
                    var queueName = dto?.Job?.Queue;
                    if (!string.IsNullOrWhiteSpace(queueName))
                    {
                        processingByQueue[queueName] = processingByQueue.GetValueOrDefault(queueName) + 1;
                    }
                }
            }

            var scheduledJobs = monitoring.ScheduledJobs(0, MaxJobsToInspect);
            if (scheduledJobs != null && scheduledJobs.Count > 0)
            {
                foreach (var (_, dto) in scheduledJobs)
                {
                    var queueName = dto?.Job?.Queue;
                    if (!string.IsNullOrWhiteSpace(queueName))
                    {
                        scheduledByQueue[queueName] = scheduledByQueue.GetValueOrDefault(queueName) + 1;
                    }
                }
            }

            // If we inspected fewer processing jobs than total count (very large backlog), attribute remainder to default.
            var attributedProcessing = processingByQueue.Values.Sum();
            if (processingTotal > attributedProcessing)
            {
                processingByQueue[HangfireQueues.Default] =
                    processingByQueue.GetValueOrDefault(HangfireQueues.Default) + (processingTotal - attributedProcessing);
            }

            var orderedQueueNames = HangfireQueues.All
                .Concat(enqueuedByQueue.Keys)
                .Concat(processingByQueue.Keys)
                .Concat(scheduledByQueue.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var tiers = orderedQueueNames
                .Select(name => new ControlPlaneQueueTierDto(
                    Name: name,
                    Enqueued: enqueuedByQueue.GetValueOrDefault(name),
                    Processing: processingByQueue.GetValueOrDefault(name),
                    Scheduled: scheduledByQueue.GetValueOrDefault(name)))
                .ToList();

            return new ControlPlaneQueueSnapshot(
                HangfireAvailable: true,
                ActiveWorkerCount: activeWorkers,
                Queues: tiers);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to query Hangfire monitoring API for control-plane status snapshot.");
            return UnavailableControlPlaneQueueProbe.Instance.GetSnapshot();
        }
    }
}
