using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Tests.Snapshot;

public class ShowcaseLifecycleAndTimestampTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseLifecycleAndTimestampTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-life-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Snapshot_GuaranteesAllLifecycleStates_FreezesRealGitDiff_ReanchorsTimestampsAndEnforces7DayClosedWindow()
    {
        // Create a real temporary git repository with a feature branch diff for the Ready task
        var repoDir = Path.Combine(_tempDir, "sample-repo");
        Directory.CreateDirectory(repoDir);
        await RunGitAsync(repoDir, "init", "-b", "main");
        await RunGitAsync(repoDir, "config", "user.email", "dev@example.com");
        await RunGitAsync(repoDir, "config", "user.name", "Dev");

        await File.WriteAllTextAsync(Path.Combine(repoDir, "Program.cs"), "Console.WriteLine(\"v1\");\n");
        await RunGitAsync(repoDir, "add", ".");
        await RunGitAsync(repoDir, "commit", "-m", "initial");

        await RunGitAsync(repoDir, "checkout", "-b", "feature/task-ready");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Program.cs"), "Console.WriteLine(\"v2\");\nConsole.WriteLine(\"telemetry\");\n");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Telemetry.cs"), "public record TelemetryPoint(string Name, double Value);\n");
        await RunGitAsync(repoDir, "add", ".");
        await RunGitAsync(repoDir, "commit", "-m", "add telemetry");
        await RunGitAsync(repoDir, "checkout", "main");

        var sourceDbPath = Path.Combine(_tempDir, "live.db");
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var staleAnchor = new DateTime(2025, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var veryOldClosedAnchor = new DateTime(2024, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int readyTaskId;
        int oldClosedTaskId;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();

            var ws = new Workspace
            {
                Name = "Real Repo Workspace",
                RepositoryPath = repoDir,
                DefaultBaseBranch = "main",
                CreatedAt = veryOldClosedAnchor.AddDays(-5)
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var readyTask = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Real Git Diff Task",
                Status = TaskOverallStatus.Ready,
                HasExecutionRun = true,
                BaseBranch = "main",
                FeatureBranch = "feature/task-ready",
                CreatedAt = staleAnchor.AddHours(-3),
                UpdatedAt = staleAnchor
            };
            var closedTask = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Ancient Closed Task",
                Status = TaskOverallStatus.Closed,
                HasExecutionRun = true,
                SquashCommitSha = "1111222233334444555566667777888899990000",
                CreatedAt = veryOldClosedAnchor.AddHours(-2),
                UpdatedAt = veryOldClosedAnchor
            };
            db.Tasks.AddRange(readyTask, closedTask);
            await db.SaveChangesAsync();
            readyTaskId = readyTask.Id;
            oldClosedTaskId = closedTask.Id;

            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = closedTask.Id,
                StageId = StandardStageIds.Implementation,
                StageKind = nameof(WorkflowStageKind.Agentic),
                AgentProfileId = "architect",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "qwen3-coder:32b",
                StartedAt = veryOldClosedAnchor.AddMinutes(-30),
                CompletedAt = veryOldClosedAnchor.AddMinutes(-10),
                DurationMs = 1_200_000,
                Status = StageExecutionStatus.Completed
            });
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

        await using var verifyDb = new AppDbContext(verifyOptions);
        var tasks = await verifyDb.Tasks
            .Include(t => t.ExecutionRecords)
            .Include(t => t.Questions)
            .Include(t => t.ExecutionLogs)
            .Include(t => t.Conversations)
                .ThenInclude(c => c.Turns)
            .ToListAsync();

        // All 8 required states exist simultaneously
        Assert.Contains(tasks, t => t.Status == TaskOverallStatus.Suggested);
        Assert.True(tasks.Count(t => t.Status == TaskOverallStatus.Open) >= 2);
        Assert.Contains(tasks, t =>
            t.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
            !t.IsWaitingForHuman &&
            t.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Running));
        Assert.Contains(tasks, t =>
            t.IsWaitingForHuman &&
            t.Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
            t.Questions.Any(q => q.Status == QuestionStatus.Pending));
        Assert.DoesNotContain(tasks, t => t.Status == TaskOverallStatus.Suggested && t.IsWaitingForHuman);
        Assert.Contains(tasks, t => t.Status == TaskOverallStatus.Ready && t.HasExecutionRun);
        Assert.Contains(tasks, t => t.Status == TaskOverallStatus.Closed && !string.IsNullOrWhiteSpace(t.SquashCommitSha));
        Assert.Contains(tasks, t => t.Status == TaskOverallStatus.Failed && t.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Failed));

        // DAG edges exist
        var deps = await verifyDb.TaskDependencies.ToListAsync();
        Assert.NotEmpty(deps);

        // Active Ideation conversation exists with turns & proposals
        var ideation = await verifyDb.Conversations
            .Include(c => c.Turns)
            .FirstOrDefaultAsync(c => c.ConversationType == ConversationType.Ideation);
        Assert.NotNull(ideation);
        Assert.Equal(StageExecutionStatus.Running, ideation.Status);
        Assert.NotEmpty(ideation.Turns);

        // Real git diff was frozen into PipelineDataBagKeys.ReviewFiles for the Ready task
        var ready = tasks.Single(t => t.Id == readyTaskId);
        var readyBag = PipelineDataBag.FromJson(ready.PipelineDataJson);
        Assert.True(readyBag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var reviewFiles));
        Assert.NotNull(reviewFiles);
        Assert.Contains(reviewFiles, f => f.Path == "Program.cs" && f.ChangeType == FileChangeType.Modified);
        Assert.Contains(reviewFiles, f => f.Path == "Telemetry.cs" && f.ChangeType == FileChangeType.Added);

        // Timestamp re-anchoring & 7-day retention window on Closed task
        var closed = tasks.Single(t => t.Id == oldClosedTaskId);
        Assert.True(closed.UpdatedAt >= referenceNow.AddDays(-7), $"Closed UpdatedAt {closed.UpdatedAt:O} must be within 7d of {referenceNow:O}");
        Assert.True(closed.UpdatedAt <= referenceNow);

        // Internal duration / chronological ordering on closed stage preserved (20 minutes apart)
        var closedStage = Assert.Single(closed.ExecutionRecords);
        Assert.NotNull(closedStage.CompletedAt);
        Assert.Equal(TimeSpan.FromMinutes(20), closedStage.CompletedAt.Value - closedStage.StartedAt);
    }

    [Fact]
    public async Task Snapshot_NeverMarksSuggestedTaskAsWaitingForHuman_AndAvoidsDependencyCycles()
    {
        var sourceDbPath = Path.Combine(_tempDir, "cycle-hitl.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-cycle-hitl");
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int openFirstId;
        int openSecondId;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();

            var ws = new Workspace { Name = "Cycle & HITL Ws", RepositoryPath = "/repo/cycle" };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var openFirst = new ForgeTask { WorkspaceId = ws.Id, Title = "Open First", Status = TaskOverallStatus.Open, Priority = TaskPriority.High };
            var openSecond = new ForgeTask { WorkspaceId = ws.Id, Title = "Open Second", Status = TaskOverallStatus.Open, Priority = TaskPriority.Normal };
            var suggestedStaleWaiting = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Stale Suggested Task",
                Status = TaskOverallStatus.Suggested,
                IsWaitingForHuman = true
            };
            var suggestedClean = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Clean Suggested Task",
                Status = TaskOverallStatus.Suggested
            };
            db.Tasks.AddRange(openFirst, openSecond, suggestedStaleWaiting, suggestedClean);
            await db.SaveChangesAsync();
            openFirstId = openFirst.Id;
            openSecondId = openSecond.Id;

            // Existing edge: openFirst depends on openSecond (reverse of ID order)
            db.TaskDependencies.Add(new TaskDependency
            {
                TaskId = openFirst.Id,
                DependsOnTaskId = openSecond.Id
            });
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

        await using var verifyDb = new AppDbContext(verifyOptions);
        var curatedTasks = await verifyDb.Tasks.ToListAsync();

        // No Suggested task may ever have IsWaitingForHuman = true
        Assert.DoesNotContain(curatedTasks, t => t.Status == TaskOverallStatus.Suggested && t.IsWaitingForHuman);

        // WaitingForHuman task must be in Open or In-Flight (Reviewed/Implemented)
        var waitingTask = curatedTasks.Single(t => t.Id == result.CuratedRoles.WaitingForHumanTaskId);
        Assert.True(waitingTask.IsWaitingForHuman);
        Assert.Contains(waitingTask.Status, new[] { TaskOverallStatus.Open, TaskOverallStatus.Reviewed, TaskOverallStatus.Implemented });

        // Must preserve acyclic dependency (no reverse cycle between openFirst and openSecond)
        var deps = await verifyDb.TaskDependencies.ToListAsync();
        Assert.Contains(deps, d => d.TaskId == openFirstId && d.DependsOnTaskId == openSecondId);
        Assert.DoesNotContain(deps, d => d.TaskId == openSecondId && d.DependsOnTaskId == openFirstId);
    }

    [Fact]
    public async Task Snapshot_PrefersRealDiffQuestionsStageTurnsAndProposalIdeationOverSyntheticFallbacks()
    {
        var sourceDbPath = Path.Combine(_tempDir, "authentic-roles.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-authentic");
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);
        var staleTime = referenceNow.AddDays(-12);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int closedWithDiffId;
        int taskWithQuestionId;
        int taskWithStageTurnsId;
        int realIdeationId;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();

            var ws = new Workspace { Name = "OllamaRouter", RepositoryPath = "/nonexistent/ollama-router" };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var bag = PipelineDataBag.FromJson(null);
            bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
            {
                new("src/OllamaRouter/Probe/RocmProbe.cs", FileChangeType.Modified, 8, 2, "old", "new")
            });

            var emptyReadyTask = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Stale ready without diff",
                Status = TaskOverallStatus.Ready,
                HasExecutionRun = true,
                CreatedAt = staleTime.AddHours(-2),
                UpdatedAt = staleTime
            };
            var closedWithDiff = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Real ROCm JSON probe update",
                Status = TaskOverallStatus.Closed,
                HasExecutionRun = true,
                SquashCommitSha = "aaaabbbbccccddddeeeeffff1111222233334444",
                PipelineDataJson = bag.ToJson(),
                CreatedAt = staleTime.AddDays(-2),
                UpdatedAt = staleTime.AddDays(-1)
            };
            var secondClosed = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Keep at least one closed task",
                Status = TaskOverallStatus.Closed,
                HasExecutionRun = true,
                SquashCommitSha = "9999888877776666555544443333222211110000",
                CreatedAt = staleTime.AddDays(-3),
                UpdatedAt = staleTime.AddDays(-2)
            };
            var taskWithQuestion = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Windows ML inference adapter",
                Status = TaskOverallStatus.Open,
                HasExecutionRun = true,
                CreatedAt = referenceNow.AddHours(-5),
                UpdatedAt = referenceNow.AddHours(-4)
            };
            var taskWithStageTurns = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Model cartography cleanup",
                Status = TaskOverallStatus.Implemented,
                HasExecutionRun = true,
                CreatedAt = referenceNow.AddHours(-3),
                UpdatedAt = referenceNow.AddHours(-2)
            };

            db.Tasks.AddRange(emptyReadyTask, closedWithDiff, secondClosed, taskWithQuestion, taskWithStageTurns);
            await db.SaveChangesAsync();

            closedWithDiffId = closedWithDiff.Id;
            taskWithQuestionId = taskWithQuestion.Id;
            taskWithStageTurnsId = taskWithStageTurns.Id;

            db.Questions.Add(new Question
            {
                TaskId = taskWithQuestion.Id,
                StageId = StandardStageIds.TaskReview,
                Prompt = "Should Windows ML target only register when WinML EP is present?",
                Rationale = "Avoid advertising unavailable runtime EPs on headless hosts.",
                QuestionType = QuestionType.SingleChoice,
                AskedAt = staleTime,
                AnsweredAt = staleTime.AddMinutes(5),
                Answer = "Yes",
                Status = QuestionStatus.Answered,
                AgentProfileId = "architect-default",
                BatchId = "real-q-1"
            });

            var realStageConv = new Conversation
            {
                WorkspaceId = ws.Id,
                TaskId = taskWithStageTurns.Id,
                ConversationType = ConversationType.StageRun,
                StageKind = WorkflowStageKind.Agentic,
                StageId = StandardStageIds.Implementation,
                ModelName = "Qwen3.8-27B:latest",
                Status = StageExecutionStatus.Completed,
                StartedAt = referenceNow.AddHours(-2),
                CompletedAt = referenceNow.AddHours(-1)
            };
            var futureStageConv = new Conversation
            {
                WorkspaceId = ws.Id,
                TaskId = taskWithStageTurns.Id,
                ConversationType = ConversationType.StageRun,
                StageKind = WorkflowStageKind.Agentic,
                StageId = StandardStageIds.CodeReviewAndFix,
                ModelName = "Qwen3.8-27B:latest",
                Status = StageExecutionStatus.Completed,
                StartedAt = referenceNow.AddMinutes(-30),
                CompletedAt = referenceNow.AddMinutes(-20)
            };
            db.Conversations.AddRange(realStageConv, futureStageConv);
            db.StageExecutionRecords.AddRange(
                new StageExecutionRecord
                {
                    TaskId = taskWithStageTurns.Id,
                    StageId = StandardStageIds.Implementation,
                    StageKind = nameof(WorkflowStageKind.Agentic),
                    Status = StageExecutionStatus.Completed,
                    StartedAt = referenceNow.AddHours(-2),
                    CompletedAt = referenceNow.AddHours(-1)
                },
                new StageExecutionRecord
                {
                    TaskId = taskWithStageTurns.Id,
                    StageId = StandardStageIds.CodeReviewAndFix,
                    StageKind = nameof(WorkflowStageKind.Agentic),
                    Status = StageExecutionStatus.Completed,
                    StartedAt = referenceNow.AddMinutes(-30),
                    CompletedAt = referenceNow.AddMinutes(-20)
                });
            await db.SaveChangesAsync();

            db.ConversationTurns.AddRange(
                new ConversationTurn
                {
                    ConversationId = realStageConv.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.Assistant,
                    Content = "Removing Cloud pseudo-target column from ModelCartographyGrid.",
                    Timestamp = referenceNow.AddHours(-1)
                },
                new ConversationTurn
                {
                    ConversationId = futureStageConv.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.Assistant,
                    Content = "Code review approved.",
                    Timestamp = referenceNow.AddMinutes(-20)
                });

            var realIdeation = new Conversation
            {
                WorkspaceId = ws.Id,
                ConversationType = ConversationType.Ideation,
                Title = "Per-model pricing & cost tracking",
                StageId = StandardStageIds.Ideation,
                Status = StageExecutionStatus.Completed,
                StartedAt = referenceNow.AddDays(-2),
                CompletedAt = referenceNow.AddDays(-2).AddMinutes(15)
            };
            var memoryIdeation = new Conversation
            {
                WorkspaceId = ws.Id,
                ConversationType = ConversationType.Ideation,
                Title = "Memory Cleanup: Deduplicate & Prune",
                StageId = StandardStageIds.Ideation,
                Status = StageExecutionStatus.Running,
                StartedAt = referenceNow.AddMinutes(-10)
            };
            db.Conversations.AddRange(realIdeation, memoryIdeation);
            await db.SaveChangesAsync();
            realIdeationId = realIdeation.Id;

            db.ConversationTurns.AddRange(
                new ConversationTurn
                {
                    ConversationId = realIdeation.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.Assistant,
                    Content = "Proposed pricing discovery tasks.",
                    MetadataJson = "[{\"title\":\"Discover pricing from /models\",\"description\":\"Parse pricing metadata\",\"priority\":3,\"taskId\":null}]",
                    Timestamp = referenceNow.AddDays(-2).AddMinutes(5)
                },
                new ConversationTurn
                {
                    ConversationId = memoryIdeation.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.Assistant,
                    Content = "Consolidated memory notes.",
                    Timestamp = referenceNow.AddMinutes(-5)
                });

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

        await using var verifyDb = new AppDbContext(verifyOptions);
        var tasks = await verifyDb.Tasks
            .Include(t => t.ExecutionRecords)
            .Include(t => t.Questions)
            .Include(t => t.Conversations).ThenInclude(c => c.Turns)
            .ToListAsync();

        // Diff-bearing task is promoted to Ready with fresh UpdatedAt and no merged commit SHA
        Assert.Equal(closedWithDiffId, result.CuratedRoles.ReadyTaskId);
        var ready = tasks.Single(t => t.Id == closedWithDiffId);
        Assert.Equal(TaskOverallStatus.Ready, ready.Status);
        Assert.Null(ready.SquashCommitSha);
        Assert.True(ready.UpdatedAt >= referenceNow.AddHours(-24));

        // Authentic historical question is reopened instead of synthesizing OAuth token text
        Assert.Equal(taskWithQuestionId, result.CuratedRoles.WaitingForHumanTaskId);
        var waiting = tasks.Single(t => t.Id == taskWithQuestionId);
        Assert.Null(waiting.SquashCommitSha);
        Assert.Single(waiting.Questions, q => q.Status == QuestionStatus.Pending && q.Prompt.Contains("WinML EP"));
        Assert.DoesNotContain(waiting.Questions, q => q.Prompt.Contains("token renewal", StringComparison.OrdinalIgnoreCase));

        // Authentic stage turns are promoted, no SquashCommitSha, and future completed stages are pruned
        Assert.Equal(taskWithStageTurnsId, result.CuratedRoles.RunningTaskId);
        var running = tasks.Single(t => t.Id == taskWithStageTurnsId);
        Assert.Null(running.SquashCommitSha);
        Assert.DoesNotContain(running.ExecutionRecords, r => r.StageId == StandardStageIds.CodeReviewAndFix);
        Assert.DoesNotContain(running.Conversations, c => c.StageId == StandardStageIds.CodeReviewAndFix);
        Assert.Contains(running.Conversations, c =>
            c.Status == StageExecutionStatus.Running &&
            c.Turns.Any(turn => (turn.Content ?? string.Empty).Contains("ModelCartographyGrid")));
        Assert.DoesNotContain(running.Conversations.SelectMany(c => c.Turns),
            turn => (turn.ToolArguments ?? string.Empty).Contains("DiffViewer.razor"));

        // Contradictory Ready/Closed -> non-Closed dependencies are absent
        var taskById = tasks.ToDictionary(t => t.Id);
        var deps = await verifyDb.TaskDependencies.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(deps, d =>
            taskById.TryGetValue(d.TaskId, out var dep) &&
            taskById.TryGetValue(d.DependsOnTaskId, out var pre) &&
            dep.Status is TaskOverallStatus.Closed or TaskOverallStatus.Ready &&
            pre.Status != TaskOverallStatus.Closed);

        // Proposal-bearing Ideation session is active instead of Memory Cleanup session
        Assert.Equal(realIdeationId, result.CuratedRoles.IdeationConversationId);
        var ideations = await verifyDb.Conversations.Where(c => c.ConversationType == ConversationType.Ideation).ToListAsync();
        Assert.Equal(StageExecutionStatus.Running, ideations.Single(c => c.Id == realIdeationId).Status);
        Assert.All(ideations.Where(c => c.Id != realIdeationId), c => Assert.NotEqual(StageExecutionStatus.Running, c.Status));
    }

    [Fact]
    public async Task Snapshot_ReanchorsAllHistoricalNonOverriddenTasks_CleansStaleRunningAndQuestions_AndChecksProposals()
    {
        var sourceDbPath = Path.Combine(_tempDir, "reanchor-all.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-reanchor-all");
        var historicalAnchor = new DateTime(2024, 5, 10, 12, 0, 0, DateTimeKind.Utc);
        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int staleOpenId;
        int staleClosedWithOldRunningId;
        int nonProposalIdeationId;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace
            {
                Name = "Historical Reanchor Ws",
                RepositoryPath = "/repo/hist",
                CreatedAt = historicalAnchor.AddDays(-10)
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var staleOpen = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Stale Open Task",
                Status = TaskOverallStatus.Open,
                CreatedAt = historicalAnchor.AddHours(-4),
                UpdatedAt = historicalAnchor.AddHours(-1)
            };
            var staleClosedWithStaleRunning = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Closed With Orphan Running Record",
                Status = TaskOverallStatus.Closed,
                HasExecutionRun = true,
                SquashCommitSha = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef",
                CreatedAt = historicalAnchor.AddHours(-5),
                UpdatedAt = historicalAnchor
            };
            db.Tasks.AddRange(staleOpen, staleClosedWithStaleRunning);
            await db.SaveChangesAsync();
            staleOpenId = staleOpen.Id;
            staleClosedWithOldRunningId = staleClosedWithStaleRunning.Id;

            // Seed stale Running stage + orphan Pending question on the Closed task
            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = staleClosedWithStaleRunning.Id,
                StageId = StandardStageIds.Implementation,
                StageKind = nameof(WorkflowStageKind.Agentic),
                Status = StageExecutionStatus.Running,
                StartedAt = historicalAnchor.AddMinutes(-20)
            });
            db.Questions.Add(new Question
            {
                TaskId = staleClosedWithStaleRunning.Id,
                StageId = StandardStageIds.TaskReview,
                Prompt = "Orphan pending question on closed task",
                Status = QuestionStatus.Pending,
                AskedAt = historicalAnchor.AddMinutes(-30)
            });

            // Ideation session with non-proposal JSON containing "title" and only a user turn
            var ideation = new Conversation
            {
                WorkspaceId = ws.Id,
                ConversationType = ConversationType.Ideation,
                Title = "Real Discovery Session",
                StageId = StandardStageIds.Ideation,
                Status = StageExecutionStatus.Completed,
                StartedAt = historicalAnchor.AddHours(-2)
            };
            db.Conversations.Add(ideation);
            await db.SaveChangesAsync();
            nonProposalIdeationId = ideation.Id;

            db.ConversationTurns.Add(new ConversationTurn
            {
                ConversationId = ideation.Id,
                TurnIndex = 1,
                Role = StageTurnRole.User,
                Content = "Explore architecture",
                MetadataJson = "{\"title\":\"not-a-proposal-array\"}",
                Timestamp = historicalAnchor.AddHours(-1)
            });
            await db.SaveChangesAsync();
        }

        // Execute snapshot (curator creates supplementary Ready/Running/Waiting/Failed/Suggested tasks)
        var result = await ShowcaseSnapshotPipeline.ExecuteAsync(
            new SnapshotCommandOptions(sourceDbPath, bundleDir, null, null, null, referenceNow),
            TimeProvider.System,
            _ => { },
            _ => { });

        var verifyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={result.MainDbPath};Pooling=False;")
            .Options;
        await using var verifyDb = new AppDbContext(verifyOptions);

        // Authentic historical Open task and Workspace.CreatedAt must have shifted from 2024 to 2026!
        var reanchoredOpen = await verifyDb.Tasks.SingleAsync(t => t.Id == staleOpenId);
        Assert.Equal(2026, reanchoredOpen.UpdatedAt.Year);
        Assert.True(reanchoredOpen.UpdatedAt >= referenceNow.AddDays(-1));

        var reanchoredWs = await verifyDb.Workspaces.SingleAsync();
        Assert.Equal(2026, reanchoredWs.CreatedAt.Year);

        // Stale Running record and orphan Pending question on non-designated task must be resolved
        var staleTaskRecords = await verifyDb.StageExecutionRecords
            .Where(r => r.TaskId == staleClosedWithOldRunningId)
            .ToListAsync();
        Assert.All(staleTaskRecords, r => Assert.NotEqual(StageExecutionStatus.Running, r.Status));

        var orphanQuestions = await verifyDb.Questions
            .Where(q => q.TaskId == staleClosedWithOldRunningId && q.Status == QuestionStatus.Pending)
            .ToListAsync();
        Assert.Empty(orphanQuestions);

        // User-only ideation turn with non-array metadata gets a real assistant proposal turn appended
        var curatedIdeation = await verifyDb.Conversations
            .Include(c => c.Turns)
            .SingleAsync(c => c.Id == nonProposalIdeationId);
        Assert.Contains(curatedIdeation.Turns, t => t.Role == StageTurnRole.Assistant && !string.IsNullOrWhiteSpace(t.MetadataJson));

        // Main DB must have no lingering -wal sidecar after CheckpointAndCompactBundleAsync
        Assert.False(File.Exists($"{result.MainDbPath}-wal"));
    }

    [Fact]
    public async Task GitDiffFreezer_RejectsUnsafeRefs_FreezesMergeCommit_AndLiveGatewayProbeRejectsNonHttp()
    {
        Assert.False(ShowcaseGitDiffFreezer.IsSafeGitRef("--output=/tmp/pwn"));
        Assert.False(ShowcaseGitDiffFreezer.IsSafeGitRef("main branch"));
        Assert.True(ShowcaseGitDiffFreezer.IsSafeGitRef("feature/task-42"));

        var repoDir = Path.Combine(_tempDir, "merge-repo");
        Directory.CreateDirectory(repoDir);
        await RunGitAsync(repoDir, "init", "-b", "main");
        await RunGitAsync(repoDir, "config", "user.email", "dev@example.com");
        await RunGitAsync(repoDir, "config", "user.name", "Dev");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Base.txt"), "base\n");
        await RunGitAsync(repoDir, "add", ".");
        await RunGitAsync(repoDir, "commit", "-m", "base");

        await RunGitAsync(repoDir, "checkout", "-b", "feat");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "Feature.txt"), "feat\n");
        await RunGitAsync(repoDir, "add", ".");
        await RunGitAsync(repoDir, "commit", "-m", "feat commit");

        await RunGitAsync(repoDir, "checkout", "main");
        await RunGitAsync(repoDir, "merge", "--no-ff", "feat", "-m", "merge feat");

        string mergeSha;
        var shaPsi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoDir,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        shaPsi.ArgumentList.Add("rev-parse");
        shaPsi.ArgumentList.Add("HEAD");
        using (var p = Process.Start(shaPsi)!)
        {
            mergeSha = (await p.StandardOutput.ReadToEndAsync()).Trim();
            await p.WaitForExitAsync();
        }

        var dbPath = Path.Combine(_tempDir, "merge-freeze.db");
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath};Pooling=False;").Options;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace { Name = "MergeWs", RepositoryPath = repoDir, DefaultBaseBranch = "main" };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var task = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Merge commit diff",
                Status = TaskOverallStatus.Closed,
                HasExecutionRun = true,
                SquashCommitSha = mergeSha
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();

            await ShowcaseGitDiffFreezer.FreezeDiffsAsync(db, new Models.ShowcaseRecipe(), _ => { });
            var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
            Assert.True(bag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var files));
            Assert.NotNull(files);
            Assert.Contains(files, f => f.Path == "Feature.txt");
        }

        var warnings = new List<string>();
        var invalidProbe = await ShowcaseLiveGatewayProbe.TryCaptureAsync("file:///etc/passwd", warnings.Add);
        Assert.Null(invalidProbe);
        Assert.Contains(warnings, w => w.Contains("invalid --gateway-url", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task RunGitAsync(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var p = Process.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {err}");
        }
    }
}
