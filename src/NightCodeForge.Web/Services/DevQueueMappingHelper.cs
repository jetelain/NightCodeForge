using Hangfire.Common;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using NightCodeForge.Core.Domain;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Shared pure Hangfire job-mapping helpers reused by <see cref="DevQueueService"/>
/// and <see cref="Showcase.ShowcaseDevQueueService"/>.
/// </summary>
internal static class DevQueueMappingHelper
{
    public const string DeletedStateName = "Deleted";

    public static (int TaskId, string FallbackTitle, string FallbackStage) ParseJobInfo(Job? job)
    {
        if (job == null) return (0, "Background Job", "System");

        int taskId = 0;
        if (job.Args != null && job.Args.Count > 0 && job.Args[0] != null)
        {
            if (int.TryParse(job.Args[0].ToString(), out var parsedId))
            {
                taskId = parsedId;
            }
        }

        var fallbackTitle = taskId > 0 ? $"ForgeTask #{taskId}" : job.Method.Name;
        var fallbackStage = job.Type != null ? job.Type.Name : "Utility";
        return (taskId, fallbackTitle, fallbackStage);
    }

    public static void ExtractTaskIds(JobList<EnqueuedJobDto> jobs, HashSet<int> taskIds)
    {
        foreach (var (_, jobDto) in jobs)
        {
            if (string.Equals(jobDto.State, DeletedStateName, StringComparison.OrdinalIgnoreCase)) continue;
            var (taskId, _, _) = ParseJobInfo(jobDto.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
    }

    public static void ExtractTaskIdsFromProcessing(JobList<ProcessingJobDto> jobs, HashSet<int> taskIds)
    {
        foreach (var (_, jobDto) in jobs)
        {
            var (taskId, _, _) = ParseJobInfo(jobDto.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
    }

    public static void ExtractTaskIdsFromFailed(JobList<FailedJobDto> jobs, HashSet<int> taskIds)
    {
        foreach (var (_, jobDto) in jobs)
        {
            var (taskId, _, _) = ParseJobInfo(jobDto.Job);
            if (taskId > 0) taskIds.Add(taskId);
        }
    }

    public static IEnumerable<QueuedJobItem> MapEnqueued(
        JobList<EnqueuedJobDto> jobs,
        string queueName,
        string status,
        IReadOnlyDictionary<int, ForgeTask> tasks)
    {
        foreach (var (key, dto) in jobs)
        {
            if (string.Equals(dto.State, DeletedStateName, StringComparison.OrdinalIgnoreCase)) continue;
            var (taskId, fallbackTitle, fallbackStage) = ParseJobInfo(dto.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task))
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : "Queued";
                priority = task.Priority;
            }
            else if (queueName == HangfireQueues.LlmUrgent)
            {
                priority = TaskPriority.Critical;
            }

            yield return new QueuedJobItem(
                key,
                queueName,
                taskId,
                title,
                stage,
                dto.EnqueuedAt ?? DateTime.UtcNow,
                status,
                priority);
        }
    }

    public static IEnumerable<QueuedJobItem> MapFailed(
        JobList<FailedJobDto> jobs,
        IReadOnlyDictionary<int, ForgeTask> tasks)
    {
        foreach (var (key, dto) in jobs)
        {
            var (taskId, fallbackTitle, fallbackStage) = ParseJobInfo(dto.Job);
            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;

            if (taskId > 0 && tasks.TryGetValue(taskId, out var task))
            {
                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : "Failed";
                priority = task.Priority;
            }

            yield return new QueuedJobItem(
                key,
                "failed",
                taskId,
                title,
                stage,
                dto.FailedAt ?? DateTime.UtcNow,
                "Failed",
                priority);
        }
    }
}
