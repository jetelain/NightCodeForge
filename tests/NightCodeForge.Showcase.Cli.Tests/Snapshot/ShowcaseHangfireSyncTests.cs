using Hangfire.Storage.SQLite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Models;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Tests.Snapshot;

[Collection("HangfireGlobalState")]
public class ShowcaseHangfireSyncTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseHangfireSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-hg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Snapshot_SeedsSynchronizedHangfireDbWithProcessingEnqueuedAndFailedJobs()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source.db");
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace { Name = "Queue Sync Ws", RepositoryPath = "/repo/queue" };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            db.Tasks.AddRange(
                new ForgeTask { WorkspaceId = ws.Id, Title = "Urgent Open 1", Status = TaskOverallStatus.Open, Priority = TaskPriority.Critical },
                new ForgeTask { WorkspaceId = ws.Id, Title = "Review Open 2", Status = TaskOverallStatus.Open, Priority = TaskPriority.High },
                new ForgeTask { WorkspaceId = ws.Id, Title = "Impl Open 3", Status = TaskOverallStatus.Open, Priority = TaskPriority.Normal },
                new ForgeTask { WorkspaceId = ws.Id, Title = "TaskRev Open 4", Status = TaskOverallStatus.Open, Priority = TaskPriority.Low });
            await db.SaveChangesAsync();
        }

        var result = await ShowcaseSnapshotPipeline.ExecuteAsync(
            new SnapshotCommandOptions(sourceDbPath, bundleDir, null, null, null, referenceNow),
            TimeProvider.System,
            _ => { },
            _ => { });

        var verifyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={result.MainDbPath};Pooling=False;")
            .Options;

        ForgeTask runningTask;
        await using (var verifyDb = new AppDbContext(verifyOptions))
        {
            runningTask = await verifyDb.Tasks.SingleAsync(t => t.Id == result.CuratedRoles.RunningTaskId);
        }

        Assert.False(string.IsNullOrWhiteSpace(runningTask.LastHangfireJobId));
        Assert.False(File.Exists($"{result.HangfireDbPath}-wal"));

        using var storage = new SQLiteStorage(result.HangfireDbPath, HangfireConfigurationExtensions.CreateDefaultStorageOptions());
        var monitoring = storage.GetMonitoringApi();

        var processing = monitoring.ProcessingJobs(0, 20);
        Assert.Single(processing);
        Assert.Equal(runningTask.LastHangfireJobId, processing[0].Key);
        Assert.True(processing[0].Value.InProcessingState);
        Assert.NotNull(processing[0].Value.StartedAt);

        var failed = monitoring.FailedJobs(0, 20);
        Assert.Single(failed);

        var urgent = monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, 20);
        var defaultQueue = monitoring.EnqueuedJobs(HangfireQueues.Default, 0, 20);
        Assert.NotEmpty(urgent);
        Assert.NotEmpty(defaultQueue);

        using var conn = storage.GetConnection();
        var originalEnqueuedAt = conn.GetJobParameter(urgent[0].Key, ShowcaseHangfireSeeder.OriginalEnqueuedAtParameter);
        Assert.False(string.IsNullOrWhiteSpace(originalEnqueuedAt));

        // Verify State.CreatedAt was stored as .NET Ticks (near referenceNow, NOT year 0001)
        var jobDetails = monitoring.JobDetails(urgent[0].Key);
        Assert.NotNull(jobDetails);
        Assert.NotEmpty(jobDetails.History);
        Assert.Equal(2026, jobDetails.History[0].CreatedAt.Year);
        Assert.True(jobDetails.History[0].CreatedAt <= referenceNow);

        // Verify FailedAt <= referenceNow
        Assert.NotNull(failed[0].Value.FailedAt);
        Assert.True(failed[0].Value.FailedAt <= referenceNow);
    }

    [Fact]
    public void Seeder_ClearsStaleLastHangfireJobIds_SupportsLocalTime_AndAlignsFailedJobId()
    {
        var bundleDir = Path.Combine(_tempDir, "bundle-local");
        Directory.CreateDirectory(bundleDir);
        var localRef = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Local);

        var runningTask = new ForgeTask
        {
            Id = 50,
            Title = "Running Stage",
            Status = TaskOverallStatus.Implemented,
            CurrentStageId = StandardStageIds.Implementation,
            Priority = TaskPriority.High,
            LastHangfireJobId = "stale-live-999"
        };
        var failedTask = new ForgeTask
        {
            Id = 51,
            Title = "Failed Stage",
            Status = TaskOverallStatus.Failed,
            LastHangfireJobId = "stale-live-888"
        };
        var queuedTask = new ForgeTask
        {
            Id = 52,
            Title = "Queued Stage",
            Status = TaskOverallStatus.Open,
            LastHangfireJobId = "stale-live-777"
        };
        var roles = new ShowcaseCuratedRoles(1, [], [52], 52, 52, 50, 50, 50, [], 51, 1);

        var seedResult = ShowcaseHangfireSeeder.Seed(bundleDir, [runningTask, failedTask, queuedTask], [], roles, localRef);

        Assert.Equal(seedResult.ProcessingJobId, runningTask.LastHangfireJobId);
        Assert.Equal(seedResult.FailedJobId, failedTask.LastHangfireJobId);
        Assert.NotEqual("stale-live-777", queuedTask.LastHangfireJobId);
    }

    [Fact]
    public void Seeder_ExcludesBlockedAndWaitingTasks_AndMatchesTaskStageQueues()
    {
        var bundleDir = Path.Combine(_tempDir, "bundle-queues");
        Directory.CreateDirectory(bundleDir);
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var openPrereq = new ForgeTask { Id = 177, Title = "Open Prerequisite", Status = TaskOverallStatus.Open, Priority = TaskPriority.Normal };
        var blockedChild = new ForgeTask { Id = 178, Title = "Blocked Child", Status = TaskOverallStatus.Open, Priority = TaskPriority.High };
        var waitingTask = new ForgeTask { Id = 63, Title = "Paused HITL Task", Status = TaskOverallStatus.Reviewed, IsWaitingForHuman = true, Priority = TaskPriority.High };
        var runningTask = new ForgeTask { Id = 123, Title = "Running Task", Status = TaskOverallStatus.Implemented, Priority = TaskPriority.High };
        var failedTask = new ForgeTask { Id = 179, Title = "Failed Task", Status = TaskOverallStatus.Failed, Priority = TaskPriority.Normal };
        var closedTask = new ForgeTask { Id = 181, Title = "Closed Task", Status = TaskOverallStatus.Closed, Priority = TaskPriority.Normal };

        var tasks = new List<ForgeTask> { openPrereq, blockedChild, waitingTask, runningTask, failedTask, closedTask };
        var deps = new List<TaskDependency>
        {
            new() { TaskId = blockedChild.Id, DependsOnTaskId = openPrereq.Id }
        };

        var roles = new ShowcaseCuratedRoles(
            PrimaryWorkspaceId: 1,
            SuggestedTaskIds: [],
            OpenTaskIds: [openPrereq.Id, blockedChild.Id],
            DagParentTaskId: openPrereq.Id,
            DagChildTaskId: blockedChild.Id,
            RunningTaskId: runningTask.Id,
            WaitingForHumanTaskId: waitingTask.Id,
            ReadyTaskId: closedTask.Id,
            ClosedTaskIds: [closedTask.Id],
            FailedTaskId: failedTask.Id,
            IdeationConversationId: 1);

        var result = ShowcaseHangfireSeeder.Seed(bundleDir, tasks, deps, roles, referenceNow);

        using var storage = new SQLiteStorage(
            Path.Combine(bundleDir, ShowcaseOptions.DefaultHangfireDbFileName),
            HangfireConfigurationExtensions.CreateDefaultStorageOptions());
        var monitoring = storage.GetMonitoringApi();

        Assert.Empty(monitoring.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, 20));
        Assert.Empty(monitoring.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, 20));
        Assert.Empty(monitoring.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, 20));

        var taskReviewJobs = monitoring.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, 20);
        var single = Assert.Single(taskReviewJobs);
        Assert.Equal(openPrereq.Id, Convert.ToInt32(single.Value.Job.Args[0]));
        Assert.Equal(HangfireQueues.LlmImplementation, result.ProcessingQueueName);
    }

    [Fact]
    public async Task OverlayGenerator_UsesProbedGatewayTarget_AndExcludesDeterministicRecentCalls()
    {
        var dbPath = Path.Combine(_tempDir, "overlay-target.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-overlay");
        Directory.CreateDirectory(bundleDir);
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False;")
            .Options;

        await using var db = new AppDbContext(dbOptions);
        await db.EnsureDatabaseCreatedAndWalAsync();

        var ws = new Workspace { Name = "OllamaRouter", RepositoryPath = "/repo/or", DefaultBaseBranch = "main" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        var task = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Cartography update",
            Status = TaskOverallStatus.Implemented,
            HasExecutionRun = true,
            CurrentStageId = StandardStageIds.Implementation
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        var detConv = new Conversation
        {
            WorkspaceId = ws.Id,
            TaskId = task.Id,
            ConversationType = ConversationType.StageRun,
            StageKind = WorkflowStageKind.Deterministic,
            ModelName = "deterministic-cpu",
            StageId = StandardStageIds.PostReviewVerification,
            StartedAt = referenceNow.AddMinutes(-5)
        };
        var agentConv = new Conversation
        {
            WorkspaceId = ws.Id,
            TaskId = task.Id,
            ConversationType = ConversationType.StageRun,
            StageKind = WorkflowStageKind.Agentic,
            ModelName = "Qwen3.8-27B:latest",
            StageId = StandardStageIds.Implementation,
            InputTokens = 10_000,
            OutputTokens = 14_858,
            StartedAt = referenceNow.AddMinutes(-3)
        };
        db.Conversations.AddRange(detConv, agentConv);
        await db.SaveChangesAsync();

        db.ConversationTurns.AddRange(
            new ConversationTurn
            {
                ConversationId = detConv.Id,
                TurnIndex = 1,
                Role = StageTurnRole.Assistant,
                Content = "Deterministic gate passed.",
                Timestamp = referenceNow.AddMinutes(-4)
            },
            new ConversationTurn
            {
                ConversationId = agentConv.Id,
                TurnIndex = 1,
                Role = StageTurnRole.Assistant,
                Content = "Refactored grid columns for target selection.",
                DurationMs = 0,
                Timestamp = referenceNow.AddMinutes(-1)
            });
        await db.SaveChangesAsync();

        var roles = new ShowcaseCuratedRoles(ws.Id, [], [], task.Id, task.Id, task.Id, task.Id, task.Id, [], task.Id, 1);
        var hangfireSeed = new ShowcaseHangfireSeedResult("1", HangfireQueues.LlmImplementation, null, []);
        var probedGateway = new ShowcaseGatewayOverlay
        {
            ProviderType = LlmProviderType.OllamaRouter,
            IsConnected = true,
            BaseUrl = "http://probed-router.local:11434",
            FleetTargets =
            [
                new ShowcaseFleetTargetOverlay { Name = "Local", Enabled = true, Liveness = FleetLiveness.Online },
                new ShowcaseFleetTargetOverlay { Name = "Remote", Enabled = true, Liveness = FleetLiveness.Online }
            ]
        };

        // Add matching Agentic StageExecutionRecord to verify (< 4 turns) fallback deduplication
        db.StageExecutionRecords.Add(new StageExecutionRecord
        {
            TaskId = task.Id,
            StageId = StandardStageIds.Implementation,
            StageKind = nameof(WorkflowStageKind.Agentic),
            Status = StageExecutionStatus.Completed,
            StartedAt = referenceNow.AddMinutes(-2)
        });
        await db.SaveChangesAsync();

        var overlay = await ShowcaseOverlayGenerator.GenerateAndWriteAsync(
            db, bundleDir, new ShowcaseRecipe(), roles, hangfireSeed, probedGateway, referenceNow);

        Assert.Equal("Local", overlay.ActiveTasks![0].HardwareTarget);
        Assert.Equal("Local", overlay.Worker!.HardwareTarget);
        Assert.Equal("Local", overlay.LatestModelPreload!.SelectedTarget);
        Assert.Equal("Local", overlay.ActiveLlmCalls![0].TargetBackend);
        Assert.Equal("http://probed-router.local:11434", overlay.ActiveLlmCalls[0].Endpoint);
        Assert.DoesNotContain(overlay.RecentLlmCalls!, c => c.Model == "deterministic-cpu");
        var turnCall = Assert.Single(overlay.RecentLlmCalls!);
        Assert.Equal("http://probed-router.local:11434", turnCall.Endpoint);
        Assert.InRange(turnCall.TokensPerSecond, 1.0, 200.0);
    }
}
