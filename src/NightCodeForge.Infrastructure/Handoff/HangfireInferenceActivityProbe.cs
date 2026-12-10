using Hangfire;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Default Hangfire inference activity probe used in Hangfire-free hosts (tests, CLI).
/// </summary>
public sealed class NoOpHangfireInferenceActivityProbe : IHangfireInferenceActivityProbe
{
    public static NoOpHangfireInferenceActivityProbe Instance { get; } = new();

    private NoOpHangfireInferenceActivityProbe()
    {
    }

    public Task<IReadOnlyList<string>> GetProcessingInferenceJobIdsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>
/// Queries Hangfire <see cref="JobStorage"/> monitoring API for jobs currently in
/// <c>Processing</c> state on active <see cref="HangfireQueues.InferenceQueues"/> servers.
/// </summary>
public sealed class HangfireInferenceActivityProbe : IHangfireInferenceActivityProbe
{
    private const int MaxProcessingJobsToInspect = 100;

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
}
