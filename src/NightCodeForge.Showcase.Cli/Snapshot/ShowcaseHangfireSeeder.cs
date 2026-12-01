using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage.SQLite;
using Microsoft.Data.Sqlite;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Result of seeding <c>nightcodeforge_hangfire.db</c> for a showcase bundle.
/// </summary>
public sealed record ShowcaseHangfireSeedResult(
    string ProcessingJobId,
    string ProcessingQueueName,
    string? FailedJobId,
    IReadOnlyList<string> EnqueuedJobIds);

/// <summary>
/// Seeds a fresh <c>nightcodeforge_hangfire.db</c> referencing curated showcase task IDs across
/// <see cref="HangfireQueues"/>, including a <c>Processing</c> job matching the active <c>Running</c> task
/// and an optional <c>Failed</c> job.
/// </summary>
public static class ShowcaseHangfireSeeder
{
    public const string DefaultServerId = "ncf-showcase-worker:1";
    public const string DefaultWorkerId = "worker-01";
    public const string OriginalEnqueuedAtParameter = "OriginalEnqueuedAt";

    private const int ProcessingOffsetMinutes = 2;
    private const int FailedOffsetMinutes = 43;
    private const int UtilityOffsetMinutes = 4;
    private const int MaxCandidateQueuedTasks = 4;

    public static ShowcaseHangfireSeedResult Seed(
        string bundleDirectory,
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlyList<TaskDependency> dependencies,
        ShowcaseCuratedRoles curatedRoles,
        DateTime referenceNowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(curatedRoles);

        var refUtc = EnsureUtc(referenceNowUtc);
        var hangfireDbPath = Path.Combine(bundleDirectory, ShowcaseOptions.DefaultHangfireDbFileName);
        DeleteSqliteFiles(hangfireDbPath);

        // Clear stale live Hangfire job IDs before seeding fresh showcase jobs so IDs never collide or stay stale.
        foreach (var task in tasks)
        {
            task.LastHangfireJobId = null;
        }

        string processingJobId;
        string processingQueueName;
        string? failedJobId = null;
        var enqueuedJobIds = new List<string>();
        var tasksById = tasks.ToDictionary(t => t.Id);
        var blockedTaskIds = dependencies
            .Where(d => tasksById.TryGetValue(d.DependsOnTaskId, out var prereq) &&
                        prereq.Status != TaskOverallStatus.Closed)
            .Select(d => d.TaskId)
            .ToHashSet();

        var backdateEntries = new List<JobBackdateEntry>();

        using (var storage = new SQLiteStorage(hangfireDbPath, HangfireConfigurationExtensions.CreateDefaultStorageOptions()))
        {
            var client = new BackgroundJobClient(storage);

            // 1. Seed Processing job for the active Running task
            var runningTask = tasks.FirstOrDefault(t => t.Id == curatedRoles.RunningTaskId);
            processingQueueName = runningTask != null
                ? ResolveProcessingQueue(runningTask)
                : HangfireQueues.LlmImplementation;
            var runningStartedAt = refUtc.AddMinutes(-ProcessingOffsetMinutes);
            processingJobId = client.Create<ITaskOrchestrator>(
                o => o.ProcessTaskAsync(curatedRoles.RunningTaskId, CancellationToken.None),
                new ShowcaseProcessingState(runningStartedAt, DefaultServerId, DefaultWorkerId));

            if (runningTask != null)
            {
                runningTask.LastHangfireJobId = processingJobId;
            }
            backdateEntries.Add(new JobBackdateEntry(processingJobId, ProcessingState.StateName, null, runningStartedAt));

            // 2. Seed Failed job for the curated Failed task
            var failedTask = tasks.FirstOrDefault(t => t.Id == curatedRoles.FailedTaskId);
            if (failedTask != null)
            {
                var failedAt = refUtc.AddMinutes(-FailedOffsetMinutes);
                failedJobId = client.Create<ITaskOrchestrator>(
                    o => o.ProcessTaskAsync(failedTask.Id, CancellationToken.None),
                    new FailedState(new InvalidOperationException("Container readiness probe timed out on port 8080.")));
                failedTask.LastHangfireJobId = failedJobId;
                backdateEntries.Add(new JobBackdateEntry(failedJobId, FailedState.StateName, "FailedAt", failedAt));
            }

            // 3. Seed Enqueued jobs strictly for unblocked, non-paused, runnable tasks in their matching stage queues
            var queuedTaskCandidates = tasks
                .Where(t => t.Id != curatedRoles.RunningTaskId &&
                            t.Id != curatedRoles.FailedTaskId &&
                            !t.IsWaitingForHuman &&
                            !blockedTaskIds.Contains(t.Id) &&
                            t.Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented)
                .OrderBy(t => t.Priority)
                .ThenBy(t => t.Id)
                .Take(MaxCandidateQueuedTasks)
                .ToList();

            var queueAssignments = new List<(int TaskId, string QueueName, DateTime EnqueuedAt)>();
            int[] offsetMinutes = [6, 11, 15, 21];

            for (int idx = 0; idx < queuedTaskCandidates.Count; idx++)
            {
                var candidate = queuedTaskCandidates[idx];
                var queueName = ResolveMatchingQueue(candidate);
                queueAssignments.Add((candidate.Id, queueName, refUtc.AddMinutes(-offsetMinutes[idx])));
            }

            // Always include one default utility job referencing a curated task so utility metrics stay populated
            var utilityTaskId = curatedRoles.ClosedTaskIds.FirstOrDefault(id => id > 0);
            if (utilityTaskId <= 0)
            {
                utilityTaskId = curatedRoles.ReadyTaskId;
            }
            queueAssignments.Add((utilityTaskId, HangfireQueues.Default, refUtc.AddMinutes(-UtilityOffsetMinutes)));

            using var connection = storage.GetConnection();
            foreach (var (taskId, queueName, enqueuedAt) in queueAssignments)
            {
                var jobId = client.Create<ITaskOrchestrator>(
                    o => o.ProcessTaskAsync(taskId, CancellationToken.None),
                    new EnqueuedState(queueName));

                connection.SetJobParameter(
                    jobId,
                    OriginalEnqueuedAtParameter,
                    new DateTimeOffset(enqueuedAt, TimeSpan.Zero).ToString("O"));

                var targetTask = tasks.FirstOrDefault(t => t.Id == taskId);
                if (targetTask != null && string.IsNullOrWhiteSpace(targetTask.LastHangfireJobId))
                {
                    targetTask.LastHangfireJobId = jobId;
                }

                enqueuedJobIds.Add(jobId);
                backdateEntries.Add(new JobBackdateEntry(jobId, EnqueuedState.StateName, "EnqueuedAt", enqueuedAt));
            }
        }

        BackdateJobStates(hangfireDbPath, backdateEntries);
        SqliteConnection.ClearAllPools();

        return new ShowcaseHangfireSeedResult(
            ProcessingJobId: processingJobId,
            ProcessingQueueName: processingQueueName,
            FailedJobId: failedJobId,
            EnqueuedJobIds: enqueuedJobIds);
    }

    private static void BackdateJobStates(
        string hangfireDbPath,
        IReadOnlyList<JobBackdateEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        SqliteConnection.ClearAllPools();
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = hangfireDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();

        string? stateTable;
        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND (name='State' OR name='HangFire.State') LIMIT 1;";
            stateTable = checkCmd.ExecuteScalar() as string;
        }

        if (string.IsNullOrWhiteSpace(stateTable))
        {
            throw new ShowcaseCliException($"Hangfire SQLite storage '{hangfireDbPath}' is missing expected 'State' table.");
        }

        string? jobTable;
        using (var checkJobCmd = conn.CreateCommand())
        {
            checkJobCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND (name='Job' OR name='HangFire.Job') LIMIT 1;";
            jobTable = checkJobCmd.ExecuteScalar() as string;
        }

        var quotedStateTable = $"\"{stateTable}\"";
        var quotedJobTable = string.IsNullOrWhiteSpace(jobTable) ? null : $"\"{jobTable}\"";

        foreach (var entry in entries)
        {
            if (!long.TryParse(entry.JobId, out var numericJobId))
            {
                continue;
            }

            var targetTicks = EnsureUtc(entry.TargetUtc).Ticks;

            if (entry.DataTimestampKey != null)
            {
                string? existingJson;
                using (var selectCmd = conn.CreateCommand())
                {
                    selectCmd.CommandText = $"SELECT Data FROM {quotedStateTable} WHERE JobId = @jobId AND Name = @name ORDER BY Id DESC LIMIT 1;";
                    selectCmd.Parameters.AddWithValue("@jobId", numericJobId);
                    selectCmd.Parameters.AddWithValue("@name", entry.StateName);
                    existingJson = selectCmd.ExecuteScalar() as string;
                }

                var data = string.IsNullOrWhiteSpace(existingJson)
                    ? new Dictionary<string, string>()
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(existingJson) ?? new Dictionary<string, string>();
                data[entry.DataTimestampKey] = JobHelper.SerializeDateTime(EnsureUtc(entry.TargetUtc));
                var updatedJson = JsonSerializer.Serialize(data);

                using var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = $"UPDATE {quotedStateTable} SET Data = @data, CreatedAt = @createdAt WHERE JobId = @jobId AND Name = @name;";
                updateCmd.Parameters.AddWithValue("@data", updatedJson);
                updateCmd.Parameters.AddWithValue("@createdAt", targetTicks);
                updateCmd.Parameters.AddWithValue("@jobId", numericJobId);
                updateCmd.Parameters.AddWithValue("@name", entry.StateName);
                updateCmd.ExecuteNonQuery();
            }
            else
            {
                using var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = $"UPDATE {quotedStateTable} SET CreatedAt = @createdAt WHERE JobId = @jobId AND Name = @name;";
                updateCmd.Parameters.AddWithValue("@createdAt", targetTicks);
                updateCmd.Parameters.AddWithValue("@jobId", numericJobId);
                updateCmd.Parameters.AddWithValue("@name", entry.StateName);
                updateCmd.ExecuteNonQuery();
            }

            if (quotedJobTable != null)
            {
                using var updateJobCmd = conn.CreateCommand();
                updateJobCmd.CommandText = $"UPDATE {quotedJobTable} SET CreatedAt = @createdAt WHERE Id = @jobId;";
                updateJobCmd.Parameters.AddWithValue("@createdAt", targetTicks);
                updateJobCmd.Parameters.AddWithValue("@jobId", numericJobId);
                updateJobCmd.ExecuteNonQuery();
            }
        }
    }

    private static string ResolveProcessingQueue(ForgeTask runningTask)
    {
        if (runningTask.Priority <= TaskPriority.Critical)
        {
            return HangfireQueues.LlmUrgent;
        }

        return runningTask.CurrentStageId switch
        {
            StandardStageIds.CodeReviewAndFix or StandardStageIds.PostReviewVerification => HangfireQueues.LlmCodeReview,
            StandardStageIds.TaskReview or StandardStageIds.Triage => HangfireQueues.LlmTaskReview,
            _ => HangfireQueues.LlmImplementation
        };
    }

    private static string ResolveMatchingQueue(ForgeTask candidate)
    {
        if (candidate.Priority <= TaskPriority.Critical)
        {
            return HangfireQueues.LlmUrgent;
        }

        return candidate.Status switch
        {
            TaskOverallStatus.Implemented => HangfireQueues.LlmCodeReview,
            TaskOverallStatus.Reviewed => HangfireQueues.LlmImplementation,
            _ => HangfireQueues.LlmTaskReview
        };
    }

    private static void DeleteSqliteFiles(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { dbPath, $"{dbPath}-wal", $"{dbPath}-shm", $"{dbPath}-journal" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private sealed record JobBackdateEntry(
        string JobId,
        string StateName,
        string? DataTimestampKey,
        DateTime TargetUtc);

    /// <summary>
    /// Custom <see cref="IState"/> mirroring Hangfire 1.8's internal <c>ProcessingState</c> serialization
    /// so seeded jobs appear in <c>IMonitoringApi.ProcessingJobs</c> with valid <c>StartedAt</c> and <c>ServerId</c>.
    /// </summary>
    private sealed class ShowcaseProcessingState : IState
    {
        private readonly DateTime _startedAtUtc;
        private readonly string _serverId;
        private readonly string _workerId;

        public ShowcaseProcessingState(DateTime startedAtUtc, string serverId, string workerId)
        {
            _startedAtUtc = EnsureUtc(startedAtUtc);
            _serverId = serverId;
            _workerId = workerId;
        }

        public string Name => ProcessingState.StateName;
        public string Reason => "Executing in showcase snapshot";
        public bool IsFinal => false;
        public bool IgnoreJobLoadException => false;

        public Dictionary<string, string> SerializeData() => new()
        {
            ["StartedAt"] = JobHelper.SerializeDateTime(_startedAtUtc),
            ["ServerId"] = _serverId,
            ["WorkerId"] = _workerId
        };
    }
}
