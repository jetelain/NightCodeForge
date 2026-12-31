using Hangfire;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Default Hangfire inference activity probe used in Hangfire-free hosts (tests, CLI).
/// </summary>
public sealed class NoOpHangfireInferenceActivityProbe : IHangfireInferenceActivityProbe, IHangfireInferenceQueueCountsProbe
{
    public static NoOpHangfireInferenceActivityProbe Instance { get; } = new();

    private NoOpHangfireInferenceActivityProbe()
    {
    }

    public Task<IReadOnlyList<string>> GetProcessingInferenceJobIdsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public HangfireInferenceQueueCounts GetInferenceQueueCounts() => new(0, 0);
}

/// <summary>
/// Queries Hangfire <see cref="JobStorage"/> monitoring API for jobs currently in
/// <c>Processing</c> state on active <see cref="HangfireQueues.InferenceQueues"/> servers.
/// </summary>
public sealed class HangfireInferenceActivityProbe : IHangfireInferenceActivityProbe, IHangfireInferenceQueueCountsProbe
{
    private const int MaxProcessingJobsToInspect = 100;
    private const int ProcessingPageSize = 100;

    private static readonly HashSet<string> InferenceQueueSet = new(
        HangfireQueues.InferenceQueues,
        StringComparer.OrdinalIgnoreCase);

    private readonly JobStorage _jobStorage;
    private readonly ILogger<HangfireInferenceActivityProbe> _logger;

    public HangfireInferenceActivityProbe(
        JobStorage jobStorage,
        ILogger<HangfireInferenceActivityProbe> logger)
    {
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<string>> GetProcessingInferenceJobIdsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var monitoring = _jobStorage.GetMonitoringApi();
        var servers = monitoring.Servers();
        if (servers == null || servers.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var activeInferenceServers = servers
            .Where(s => s != null &&
                        !string.IsNullOrWhiteSpace(s.Name) &&
                        s.Queues != null &&
                        s.Queues.Any(q => InferenceQueueSet.Contains(q)))
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (activeInferenceServers.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var processing = monitoring.ProcessingJobs(0, MaxProcessingJobsToInspect);
        if (processing == null || processing.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var activeJobIds = new List<string>();
        foreach (var (jobId, dto) in processing)
        {
            if (dto == null || !dto.InProcessingState)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(dto.ServerId) && activeInferenceServers.Contains(dto.ServerId))
            {
                activeJobIds.Add(jobId);
            }
        }

        if (activeJobIds.Count > 0)
        {
            _logger.LogInformation(
                "Detected {Count} Hangfire inference job(s) currently in Processing state: {JobIds}",
                activeJobIds.Count,
                string.Join(", ", activeJobIds));
        }

        return Task.FromResult<IReadOnlyList<string>>(activeJobIds);
    }

    public HangfireInferenceQueueCounts GetInferenceQueueCounts()
    {
        var monitoring = _jobStorage.GetMonitoringApi();

        long enqueuedCount = 0;
        var queues = monitoring.Queues();
        if (queues != null)
        {
            foreach (var queue in queues)
            {
                if (queue != null &&
                    !string.IsNullOrWhiteSpace(queue.Name) &&
                    InferenceQueueSet.Contains(queue.Name))
                {
                    enqueuedCount += Math.Max(0, queue.Length);
                }
            }
        }

        var servers = monitoring.Servers();
        var activeInferenceServers = servers == null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : servers
                .Where(s => s != null &&
                            !string.IsNullOrWhiteSpace(s.Name) &&
                            s.Queues != null &&
                            s.Queues.Any(q => InferenceQueueSet.Contains(q)))
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var totalProcessing = monitoring.ProcessingCount();
        int processingCount = 0;
        int offset = 0;

        while (offset < totalProcessing)
        {
            var page = monitoring.ProcessingJobs(offset, ProcessingPageSize);
            if (page == null || page.Count == 0)
            {
                break;
            }

            foreach (var (_, dto) in page)
            {
                if (dto == null || !dto.InProcessingState)
                {
                    continue;
                }

                var isInferenceQueue = !string.IsNullOrWhiteSpace(dto.Job?.Queue) &&
                                       InferenceQueueSet.Contains(dto.Job.Queue);
                var isInferenceServer = !string.IsNullOrWhiteSpace(dto.ServerId) &&
                                        activeInferenceServers.Contains(dto.ServerId);

                if (isInferenceQueue || isInferenceServer)
                {
                    processingCount++;
                }
            }

            if (page.Count < ProcessingPageSize)
            {
                break;
            }

            offset += page.Count;
        }

        return new HangfireInferenceQueueCounts(
            ProcessingJobCount: processingCount,
            EnqueuedJobCount: (int)Math.Min(int.MaxValue, enqueuedCount));
    }
}
