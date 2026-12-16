using Hangfire.Common;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using NightCodeForge.Core.Domain;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Web.Services;

internal sealed record RawHangfireQueueSnapshot(
    JobList<EnqueuedJobDto> Urgent,
    JobList<EnqueuedJobDto> CodeReview,
    JobList<EnqueuedJobDto> Implementation,
    JobList<EnqueuedJobDto> TaskReview,
    JobList<EnqueuedJobDto> Inference,
    JobList<EnqueuedJobDto> Default,
    JobList<ProcessingJobDto> Processing,
    JobList<FailedJobDto> Failed);

internal sealed record MappedEnqueuedAndFailedJobs(
    List<QueuedJobItem> Urgent,
    List<QueuedJobItem> CodeReview,
    List<QueuedJobItem> Implementation,
    List<QueuedJobItem> TaskReview,
    List<QueuedJobItem> Inference,
    List<QueuedJobItem> Utility,
    List<QueuedJobItem> Failed)
{
    public static MappedEnqueuedAndFailedJobs CreateEmpty() =>
        new([], [], [], [], [], [], []);
}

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

    public static RawHangfireQueueSnapshot ReadRawQueues(
        IMonitoringApi monitoring,
        int enqueuedLimit,
        int processingLimit,
        int failedLimit) =>
        new(
            monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, enqueuedLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, enqueuedLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, enqueuedLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, enqueuedLimit),
            monitoring.EnqueuedJobs(HangfireQueues.LlmInference, 0, enqueuedLimit),
            monitoring.EnqueuedJobs(HangfireQueues.Default, 0, enqueuedLimit),
            monitoring.ProcessingJobs(0, processingLimit),
            monitoring.FailedJobs(0, failedLimit));

    public static HashSet<int> CollectTaskIds(RawHangfireQueueSnapshot raw)
    {
        var taskIds = new HashSet<int>();
        ExtractTaskIds(raw.Urgent, taskIds);
        ExtractTaskIds(raw.CodeReview, taskIds);
        ExtractTaskIds(raw.Implementation, taskIds);
        ExtractTaskIds(raw.TaskReview, taskIds);
        ExtractTaskIds(raw.Inference, taskIds);
        ExtractTaskIds(raw.Default, taskIds);
        ExtractTaskIdsFromProcessing(raw.Processing, taskIds);
        ExtractTaskIdsFromFailed(raw.Failed, taskIds);
        return taskIds;
    }

    public static HashSet<string> CollectEnqueuedJobIds(RawHangfireQueueSnapshot raw) =>
        new(
            raw.Urgent.Select(j => j.Key)
                .Concat(raw.CodeReview.Select(j => j.Key))
                .Concat(raw.Implementation.Select(j => j.Key))
                .Concat(raw.TaskReview.Select(j => j.Key))
                .Concat(raw.Inference.Select(j => j.Key))
                .Concat(raw.Default.Select(j => j.Key)));

    public static MappedEnqueuedAndFailedJobs MapEnqueuedAndFailedJobs(
        RawHangfireQueueSnapshot raw,
        IReadOnlyDictionary<int, ForgeTask> taskLookup) =>
        new(
            MapEnqueued(raw.Urgent, HangfireQueues.LlmUrgent, "Urgent", taskLookup).ToList(),
            MapEnqueued(raw.CodeReview, HangfireQueues.LlmCodeReview, "Code Review", taskLookup).ToList(),
            MapEnqueued(raw.Implementation, HangfireQueues.LlmImplementation, "Implementation", taskLookup).ToList(),
            MapEnqueued(raw.TaskReview, HangfireQueues.LlmTaskReview, "Task Review", taskLookup).ToList(),
            MapEnqueued(raw.Inference, HangfireQueues.LlmInference, "Queued", taskLookup).ToList(),
            MapEnqueued(raw.Default, HangfireQueues.Default, "Queued", taskLookup).ToList(),
            MapFailed(raw.Failed, taskLookup).ToList());
}
