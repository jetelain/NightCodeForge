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

    bool HasActiveJobsForTasks(IReadOnlySet<int> taskIds);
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

    public bool HasActiveJobsForTasks(IReadOnlySet<int> taskIds) => false;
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

    private static readonly HashSet<string> TaskJobDeclaringTypeNames = new(StringComparer.Ordinal)
    {
        nameof(NightCodeForge.Core.Workflow.ITaskOrchestrator),
        nameof(NightCodeForge.Core.Workflow.TaskOrchestrator),
        nameof(NightCodeForge.Core.Workflow.ITaskJobQueue),
        "HangfireTaskJobQueue",
        "IDevQueueService",
        "DevQueueService",
        "TaskExecutionJob",
        "TaskExecutionBackgroundJob",
        "TriageJob"
    };

    public bool HasActiveJobsForTasks(IReadOnlySet<int> taskIds)
    {
        if (taskIds is null || taskIds.Count == 0)
        {
            return false;
        }

        try
        {
            var monitoring = _jobStorage.GetMonitoringApi();

            var processingJobs = monitoring.ProcessingJobs(0, MaxJobsToInspect);
            if (processingJobs != null)
            {
                foreach (var (_, dto) in processingJobs)
                {
                    if (JobReferencesAnyTask(dto?.Job, taskIds))
                    {
                        return true;
                    }
                }
            }

            var scheduledJobs = monitoring.ScheduledJobs(0, MaxJobsToInspect);
            if (scheduledJobs != null)
            {
                foreach (var (_, dto) in scheduledJobs)
                {
                    if (JobReferencesAnyTask(dto?.Job, taskIds))
                    {
                        return true;
                    }
                }
            }

            foreach (var queue in HangfireQueues.All)
            {
                var enqueuedJobs = monitoring.EnqueuedJobs(queue, 0, MaxJobsToInspect);
                if (enqueuedJobs != null)
                {
                    foreach (var (_, dto) in enqueuedJobs)
                    {
                        if (JobReferencesAnyTask(dto?.Job, taskIds))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to inspect Hangfire jobs for workspace deletion guard; failing closed.");
            throw new InvalidOperationException(
                "Unable to verify whether Hangfire has active jobs for this workspace. Refusing deletion until queue state can be inspected.",
                ex);
        }
    }

    internal static bool JobReferencesAnyTask(Hangfire.Common.Job? job, IReadOnlySet<int> taskIds)
    {
        if (job?.Method is null || job.Args is null || job.Args.Count == 0)
        {
            return false;
        }

        var declaringTypeName = job.Type?.Name ?? job.Method.DeclaringType?.Name;
        var isKnownTaskJobType = declaringTypeName is not null && TaskJobDeclaringTypeNames.Contains(declaringTypeName);

        var parameters = job.Method.GetParameters();
        var count = Math.Min(parameters.Length, job.Args.Count);
        for (var i = 0; i < count; i++)
        {
            var param = parameters[i];
            if (param.ParameterType != typeof(int) && param.ParameterType != typeof(int?))
            {
                continue;
            }

            var isTaskIdParam = string.Equals(param.Name, "taskId", StringComparison.OrdinalIgnoreCase);
            if (!isTaskIdParam && !isKnownTaskJobType)
            {
                continue;
            }

            if (isTaskIdParam && job.Args[i] is int taskIdVal && taskIds.Contains(taskIdVal))
            {
                return true;
            }

            if (isKnownTaskJobType &&
                !string.Equals(param.Name, "workspaceId", StringComparison.OrdinalIgnoreCase) &&
                job.Args[i] is int knownJobArg &&
                taskIds.Contains(knownJobArg))
            {
                return true;
            }
        }

        return false;
    }
}
