using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Telemetry;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Showcase;
using Xunit;

namespace NightCodeForge.Web.Tests.Showcase;

public class ShowcaseTelemetryHydratorTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public ShowcaseTelemetryHydratorTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"ncf-hydrator-{Guid.NewGuid():N}.db");
        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False;")
            .Options;
        _dbFactory = new SimpleDbContextFactory(_dbOptions);

        using var db = _dbFactory.CreateDbContext();
        db.EnsureDatabaseCreatedAndWalAsync().GetAwaiter().GetResult();
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    [Fact]
    public async Task HydrateAsync_WithOverlay_PopulatesWorkerTelemetryLlmShellAndPreload()
    {
        await using var db = new AppDbContext(_dbOptions);
        var ws = new Workspace { Name = "Showcase", RepositoryPath = "/missing/repo" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        db.Tasks.Add(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Waiting Task",
            Status = TaskOverallStatus.Implemented,
            IsWaitingForHuman = true,
            Questions = { new Question { Prompt = "Choose target", Status = QuestionStatus.Pending } }
        });
        await db.SaveChangesAsync();

        var overlay = new ShowcaseOverlay
        {
            ActiveTasks =
            [
                new ShowcaseActiveTaskOverlay
                {
                    TaskId = 77,
                    TaskTitle = "Build Telemetry Pipeline",
                    CurrentStageId = "implementation",
                    Priority = 1,
                    QueueType = "llm-urgent",
                    StartedAt = "-2m",
                    HardwareTarget = "RTX-4090"
                }
            ],
            Worker = new ShowcaseWorkerOverlay
            {
                ConfiguredWorkerCount = 4,
                BranchName = "feature/task-77",
                Harness = "Crucible",
                Model = "qwen3-coder:32b",
                PendingQuestionCount = 3,
                PendingReviewCount = 2,
                HardwareTarget = "RTX-4090"
            },
            ActiveLlmCalls =
            [
                new ShowcaseLlmCallOverlay
                {
                    CallId = "active-llm-1",
                    Model = "qwen3-coder:32b",
                    TargetBackend = "Local",
                    StartTime = "-15s",
                    PromptTokens = 16000,
                    CompletionTokens = 420,
                    TokensPerSecond = 48.2,
                    PromptPreview = "Implement feature",
                    TaskId = 77,
                    StageId = "implementation"
                }
            ],
            RecentLlmCalls =
            [
                new ShowcaseLlmCallOverlay
                {
                    CallId = "recent-llm-1",
                    Model = "qwen3-coder:32b",
                    TargetBackend = "Local",
                    StartTime = "-10m",
                    DurationMs = 2400,
                    PromptTokens = 8000,
                    CompletionTokens = 200,
                    TokensPerSecond = 83.3,
                    PromptPreview = "Task review",
                    Status = LlmCallStatus.Completed
                }
            ],
            ActiveShellCommands =
            [
                new ShowcaseShellCommandOverlay
                {
                    CommandId = "active-cmd-1",
                    CommandLine = "dotnet test --no-build",
                    WorkingDirectory = "/workspace",
                    StartTime = "-5s",
                    OutputPreview = "Passed: 42"
                }
            ],
            RecentShellCommands =
            [
                new ShowcaseShellCommandOverlay
                {
                    CommandId = "recent-cmd-1",
                    CommandLine = "dotnet build",
                    WorkingDirectory = "/workspace",
                    StartTime = "-6m",
                    DurationMs = 3100,
                    ExitCode = 0,
                    Status = ShellCommandStatus.Completed,
                    OutputPreview = "Build succeeded"
                }
            ],
            LatestModelPreload = new ShowcaseModelPreloadOverlay
            {
                Model = "qwen3-coder:32b",
                SelectedTarget = "RTX-4090",
                Success = true,
                NumCtx = 65536,
                KeepAliveSeconds = 1800,
                DurationMs = 820,
                Timestamp = "-3m"
            }
        };

        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        var llmOptions = Options.Create(new LlmProviderOptions { MaxConcurrentInferenceTasks = 4 });
        using var workerState = new WorkerStateService(telemetry, new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(llmOptions.Value));
        var taskRepo = new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly());
        var hydrator = new ShowcaseTelemetryHydrator(
            db,
            taskRepo,
            telemetry,
            workerState,
            new ShowcaseOverlayProvider(true, null, null, overlay),
            llmOptions,
            TimeProvider.System,
            NullLogger<ShowcaseTelemetryHydrator>.Instance);

        await hydrator.HydrateAsync();

        Assert.Equal(WorkerExecutionStatus.Running, workerState.Current.Status);
        Assert.Equal(77, workerState.Current.ActiveTaskId);
        Assert.Equal(4, workerState.Current.ConfiguredWorkerCount);
        Assert.Equal("feature/task-77", workerState.Current.BranchName);
        Assert.Equal(3, workerState.Current.PendingQuestionCount);
        Assert.Equal(2, workerState.Current.PendingReviewCount);

        Assert.Single(telemetry.GetActiveLlmCalls());
        Assert.Equal("active-llm-1", telemetry.GetActiveLlmCall()!.CallId);
        Assert.Equal(2, telemetry.GetRecentLlmCalls().Count);

        Assert.Single(telemetry.GetActiveShellCommands());
        Assert.Equal("active-cmd-1", telemetry.GetActiveShellCommand()!.CommandId);
        Assert.Equal(2, telemetry.GetRecentShellCommands().Count);

        var preload = telemetry.GetLatestModelPreload();
        Assert.NotNull(preload);
        Assert.Equal("qwen3-coder:32b", preload.Model);
    }

    [Fact]
    public async Task HydrateAsync_PreservesOverlayBadgeAndWorkerCountOverridesAcrossRepoRefresh()
    {
        await using var db = new AppDbContext(_dbOptions);
        var ws = new Workspace { Name = "Override Test", RepositoryPath = "/missing/repo" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        // DB has 0 questions and 0 reviews, and LlmProviderOptions has MaxConcurrentInferenceTasks = 1
        var overlay = new ShowcaseOverlay
        {
            ActiveTasks =
            [
                new ShowcaseActiveTaskOverlay
                {
                    TaskId = 88,
                    TaskTitle = "Active Overlay Task",
                    CurrentStageId = "implementation",
                    StartedAt = "-1m"
                }
            ],
            Worker = new ShowcaseWorkerOverlay
            {
                ConfiguredWorkerCount = 4,
                PendingQuestionCount = 3,
                PendingReviewCount = 5
            },
            ActiveLlmCalls =
            [
                new ShowcaseLlmCallOverlay { Model = "model-a", PromptPreview = "active" }
            ],
            RecentLlmCalls =
            [
                new ShowcaseLlmCallOverlay { Model = "model-a", PromptPreview = "recent" }
            ],
            ActiveShellCommands =
            [
                new ShowcaseShellCommandOverlay { CommandLine = "dotnet test" }
            ],
            RecentShellCommands =
            [
                new ShowcaseShellCommandOverlay { CommandLine = "dotnet build" }
            ]
        };

        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        var llmOptions = Options.Create(new LlmProviderOptions { MaxConcurrentInferenceTasks = 1 });
        using var workerState = new WorkerStateService(telemetry, new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(llmOptions.Value));
        var taskRepo = new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly());
        var hydrator = new ShowcaseTelemetryHydrator(
            db,
            taskRepo,
            telemetry,
            workerState,
            new ShowcaseOverlayProvider(true, null, null, overlay),
            llmOptions,
            TimeProvider.System,
            NullLogger<ShowcaseTelemetryHydrator>.Instance);

        await hydrator.HydrateAsync();

        // Simulate MainLayout.OnInitializedAsync / OnTabForegrounded refreshing counts from DB
        await workerState.RefreshCountsFromRepositoryAsync(taskRepo);

        Assert.Equal(3, workerState.Current.PendingQuestionCount);
        Assert.Equal(5, workerState.Current.PendingReviewCount);
        Assert.Equal(4, workerState.Current.ConfiguredWorkerCount);
        Assert.Equal(4, workerState.ConfiguredWorkerCount);

        // Verify omitted IDs on Active* and Recent* do not collide in ring buffers
        var recentLlm = telemetry.GetRecentLlmCalls();
        Assert.Equal(2, recentLlm.Count);
        Assert.Equal(2, recentLlm.Select(c => c.CallId).Distinct(StringComparer.Ordinal).Count());

        var recentShell = telemetry.GetRecentShellCommands();
        Assert.Equal(2, recentShell.Count);
        Assert.Equal(2, recentShell.Select(c => c.CommandId).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task HydrateAsync_WithoutOverlay_RecordsRunningDbStagesAsActiveTelemetry()
    {
        await using var db = new AppDbContext(_dbOptions);
        var ws = new Workspace { Name = "Running Stages", RepositoryPath = "/missing/repo" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        var task = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "In-Flight Task",
            Status = TaskOverallStatus.Implemented,
            CurrentStageId = "deterministic-test"
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        db.StageExecutionRecords.AddRange(
            new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = "implementation",
                StageKind = nameof(WorkflowStageKind.Agentic),
                ModelName = "qwen3-coder:32b",
                Status = StageExecutionStatus.Running,
                StartedAt = DateTime.UtcNow.AddMinutes(-2)
            },
            new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = "deterministic-test",
                StageKind = nameof(WorkflowStageKind.Deterministic),
                Status = StageExecutionStatus.Running,
                StartedAt = DateTime.UtcNow.AddMinutes(-1)
            });
        await db.SaveChangesAsync();

        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        var llmOptions = Options.Create(new LlmProviderOptions { DefaultModelId = "qwen3-coder:32b" });
        using var workerState = new WorkerStateService(telemetry, new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(llmOptions.Value));
        var hydrator = new ShowcaseTelemetryHydrator(
            db,
            new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly()),
            telemetry,
            workerState,
            ShowcaseOverlayProvider.Disabled,
            llmOptions,
            TimeProvider.System,
            NullLogger<ShowcaseTelemetryHydrator>.Instance);

        await hydrator.HydrateAsync();

        var activeLlm = telemetry.GetActiveLlmCalls();
        Assert.Single(activeLlm);
        Assert.Equal(LlmCallStatus.Running, activeLlm[0].Status);

        var activeShell = telemetry.GetActiveShellCommands();
        Assert.Single(activeShell);
        Assert.Equal(ShellCommandStatus.Running, activeShell[0].Status);
        Assert.Null(activeShell[0].ExitCode);
    }

    [Fact]
    public async Task HydrateAsync_WithoutOverlay_DerivesAutonomousRunningTasksAndExcludesIdeationSessions()
    {
        await using var db = new AppDbContext(_dbOptions);
        var ws = new Workspace { Name = "Derived", RepositoryPath = "/missing/repo" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        var runningTask = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Autonomous Running Task",
            Status = TaskOverallStatus.Implemented,
            CurrentStageId = "implementation",
            Priority = TaskPriority.High
        };
        var readyTask = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Ready Review Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true
        };
        db.Tasks.AddRange(runningTask, readyTask);
        await db.SaveChangesAsync();

        db.StageExecutionRecords.AddRange(
            new StageExecutionRecord
            {
                TaskId = runningTask.Id,
                StageId = "implementation",
                StageKind = nameof(WorkflowStageKind.Agentic),
                ModelName = "qwen3-coder:32b",
                Status = StageExecutionStatus.Running,
                StartedAt = DateTime.UtcNow.AddMinutes(-3)
            },
            new StageExecutionRecord
            {
                TaskId = readyTask.Id,
                StageId = "deterministic-test",
                StageKind = nameof(WorkflowStageKind.Deterministic),
                Status = StageExecutionStatus.Completed,
                DurationMs = 2100,
                StartedAt = DateTime.UtcNow.AddMinutes(-10),
                OutputDataJson = "{\"passed\":42}"
            });

        // Ideation conversation in Running status must NOT be derived as an autonomous active task
        var ideationConv = new Conversation
        {
            WorkspaceId = ws.Id,
            TaskId = null,
            ConversationType = ConversationType.Ideation,
            StageId = StandardStageIds.Ideation,
            Status = StageExecutionStatus.Running,
            Title = "Discovery Chat",
            ModelName = "qwen3-coder:32b",
            InputTokens = 1500,
            OutputTokens = 300,
            StartedAt = DateTime.UtcNow.AddMinutes(-4)
        };
        var taskConv = new Conversation
        {
            WorkspaceId = ws.Id,
            TaskId = readyTask.Id,
            ConversationType = ConversationType.StageRun,
            StageId = "code-review-fix",
            Status = StageExecutionStatus.Completed,
            ModelName = "qwen3-coder:32b",
            InputTokens = 2000,
            OutputTokens = 450,
            StartedAt = DateTime.UtcNow.AddMinutes(-8)
        };
        db.Conversations.AddRange(ideationConv, taskConv);
        await db.SaveChangesAsync();

        db.ConversationTurns.Add(new ConversationTurn
        {
            ConversationId = taskConv.Id,
            TurnIndex = 0,
            Role = StageTurnRole.Assistant,
            Content = "Reviewed diff and verified tests.",
            DurationMs = 1400,
            Timestamp = DateTime.UtcNow.AddMinutes(-7)
        });
        db.ExecutionLogs.Add(new ExecutionLog
        {
            TaskId = readyTask.Id,
            StageId = "deterministic-test",
            Level = Microsoft.Extensions.Logging.LogLevel.Information,
            Source = "dotnet-test",
            Message = "All 42 tests passed.",
            Timestamp = DateTime.UtcNow.AddMinutes(-9)
        });
        await db.SaveChangesAsync();

        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        var llmOptions = Options.Create(new LlmProviderOptions { DefaultModelId = "qwen3-coder:32b" });
        using var workerState = new WorkerStateService(telemetry, new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(llmOptions.Value));
        var hydrator = new ShowcaseTelemetryHydrator(
            db,
            new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly()),
            telemetry,
            workerState,
            ShowcaseOverlayProvider.Disabled,
            llmOptions,
            TimeProvider.System,
            NullLogger<ShowcaseTelemetryHydrator>.Instance);

        await hydrator.HydrateAsync();

        Assert.Single(workerState.ActiveTasks);
        Assert.Equal(runningTask.Id, workerState.Current.ActiveTaskId);
        Assert.Equal(1, workerState.Current.PendingReviewCount);
        Assert.NotEmpty(telemetry.GetRecentLlmCalls());
        Assert.NotEmpty(telemetry.GetRecentShellCommands());
    }
}
