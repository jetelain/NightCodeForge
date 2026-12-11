using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Generates a scrubbed, synchronized <c>showcase-overlay.json</c> from curated SQLite telemetry,
/// optional live gateway probes, and <see cref="ShowcaseRecipe"/> overrides.
/// </summary>
public static class ShowcaseOverlayGenerator
{
    private const int RecentHistoryLimit = 20;
    private const int MinTurnCallFallbackThreshold = 4;
    private const int PreviewLimit = 220;
    private const string DefaultShowcaseEndpoint = "http://router.showcase.local:11434";
    private const string DeterministicCpuModel = "deterministic-cpu";
    private const string DefaultLocalTarget = "Local";
    private const string ProcessingQueueName = "processing";
    private const string RunningStatusLabel = "Running";
    private const string DefaultShellWorkingDir = "/workspace";
    private const string RelativeMinus2Minutes = "-2m";
    private const string RelativeMinus24Seconds = "-24s";
    private const string RelativeMinus14Seconds = "-14s";
    private const string DefaultThinkingEffort = "Medium";

    public static async Task<ShowcaseOverlay> GenerateAndWriteAsync(
        AppDbContext db,
        string bundleDirectory,
        ShowcaseRecipe recipe,
        ShowcaseCuratedRoles curatedRoles,
        ShowcaseHangfireSeedResult hangfireSeed,
        ShowcaseGatewayOverlay? probedGateway,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(curatedRoles);
        ArgumentNullException.ThrowIfNull(hangfireSeed);

        _ = referenceNowUtc;

        var runningTask = await db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == curatedRoles.RunningTaskId, cancellationToken)
            .ConfigureAwait(false);

        var primaryWorkspace = await db.Workspaces
            .AsNoTracking()
            .FirstAsync(w => w.Id == curatedRoles.PrimaryWorkspaceId, cancellationToken)
            .ConfigureAwait(false);

        var activeModel = await ResolveActiveModelAsync(db, curatedRoles.RunningTaskId, cancellationToken).ConfigureAwait(false);
        var gatewayOverlay = probedGateway ?? recipe.Gateway ?? BuildDefaultGatewayOverlay(activeModel);
        var primaryHardwareTarget = ResolvePrimaryHardwareTarget(gatewayOverlay);
        var endpointUrl = string.IsNullOrWhiteSpace(gatewayOverlay.BaseUrl)
            ? DefaultShowcaseEndpoint
            : gatewayOverlay.BaseUrl;

        var activeTasks = runningTask == null
            ? new List<ShowcaseActiveTaskOverlay>()
            : new List<ShowcaseActiveTaskOverlay>
            {
                new()
                {
                    TaskId = runningTask.Id,
                    TaskTitle = runningTask.Title,
                    CurrentStageId = string.IsNullOrWhiteSpace(runningTask.CurrentStageId)
                        ? StandardStageIds.Implementation
                        : runningTask.CurrentStageId,
                    Priority = runningTask.Priority,
                    QueueType = hangfireSeed.ProcessingQueueName,
                    StartedAt = RelativeMinus2Minutes,
                    HardwareTarget = primaryHardwareTarget
                }
            };

        var workerOverlay = recipe.Worker ?? new ShowcaseWorkerOverlay
        {
            ConfiguredWorkerCount = 2,
            BranchName = runningTask?.FeatureBranch ?? primaryWorkspace.DefaultBaseBranch,
            Harness = StandardHarnessIds.Crucible,
            Model = activeModel,
            HardwareTarget = primaryHardwareTarget
        };

        var recentLlmCalls = await BuildRecentLlmCallsAsync(
            db,
            activeModel,
            primaryHardwareTarget,
            endpointUrl,
            cancellationToken).ConfigureAwait(false);

        var activeLlmCalls = runningTask == null
            ? new List<ShowcaseLlmCallOverlay>()
            : new List<ShowcaseLlmCallOverlay>
            {
                new()
                {
                    CallId = $"showcase-active-llm-{runningTask.Id}",
                    Model = activeModel,
                    TargetBackend = primaryHardwareTarget,
                    StartTime = RelativeMinus24Seconds,
                    DurationMs = 24_000,
                    PromptTokens = 18_420,
                    CompletionTokens = 940,
                    TokensPerSecond = 54.6,
                    PromptPreview = $"Stage {StandardStageIds.Implementation} — {runningTask.Title}",
                    CompletionPreview = "Streaming implementation diff and unit test coverage...",
                    Status = LlmCallStatus.Running,
                    ReasoningTokens = 310,
                    Endpoint = endpointUrl,
                    ThinkingEffort = DefaultThinkingEffort,
                    TaskId = runningTask.Id,
                    StageId = string.IsNullOrWhiteSpace(runningTask.CurrentStageId)
                        ? StandardStageIds.Implementation
                        : runningTask.CurrentStageId,
                    CachedInputTokens = 12_800,
                    Cost = 0.024
                }
            };

        var recentShellCommands = await BuildRecentShellCommandsAsync(db, cancellationToken).ConfigureAwait(false);
        var activeShellCommands = runningTask == null
            ? new List<ShowcaseShellCommandOverlay>()
            : new List<ShowcaseShellCommandOverlay>
            {
                new()
                {
                    CommandId = $"showcase-active-shell-{runningTask.Id}",
                    CommandLine = "dotnet test --filter \"Category!=E2E\"",
                    WorkingDirectory = DefaultShellWorkingDir,
                    StartTime = RelativeMinus14Seconds,
                    DurationMs = 14_000,
                    Status = ShellCommandStatus.Running,
                    OutputPreview = "Building project and executing unit test suite..."
                }
            };

        var preloadOverlay = recipe.LatestModelPreload ?? new ShowcaseModelPreloadOverlay
        {
            Model = activeModel,
            SelectedTarget = primaryHardwareTarget,
            Success = true,
            NumCtx = 65536,
            KeepAliveSeconds = 1800,
            DurationMs = 680,
            Reason = "Stage implementation warmup",
            Timestamp = RelativeMinus2Minutes,
            IsActive = false
        };

        var devQueueOverlay = new ShowcaseDevQueueOverlay
        {
            ProcessingJobs = runningTask == null
                ? []
                :
                [
                    new ShowcaseProcessingJobOverlay
                    {
                        JobId = hangfireSeed.ProcessingJobId,
                        QueueName = ProcessingQueueName,
                        TaskId = runningTask.Id,
                        TaskTitle = runningTask.Title,
                        StageId = string.IsNullOrWhiteSpace(runningTask.CurrentStageId)
                            ? StandardStageIds.Implementation
                            : runningTask.CurrentStageId,
                        StartedAt = RelativeMinus2Minutes,
                        Status = RunningStatusLabel,
                        Priority = runningTask.Priority
                    }
                ],
            ActiveLocks = runningTask == null
                ? []
                :
                [
                    new ShowcaseActiveLockOverlay
                    {
                        WorkspaceId = curatedRoles.PrimaryWorkspaceId,
                        TaskId = runningTask.Id,
                        LockType = WorkspaceLockTypes.TaskExclusive,
                        AcquiredAt = RelativeMinus2Minutes,
                        DurationHeldSeconds = 120
                    }
                ]
        };

        var overlay = new ShowcaseOverlay
        {
            SchemaVersion = ShowcaseOverlay.CurrentSchemaVersion,
            ActiveTasks = activeTasks,
            Worker = workerOverlay,
            ActiveLlmCalls = activeLlmCalls,
            RecentLlmCalls = recentLlmCalls,
            ActiveShellCommands = activeShellCommands,
            RecentShellCommands = recentShellCommands,
            LatestModelPreload = preloadOverlay,
            Gateway = gatewayOverlay,
            DevQueue = devQueueOverlay
        };

        // Scrub and apply recipe anonymization rules to the overlay before writing
        var scrubbed = ShowcaseScrubber.ScrubOverlay(overlay, recipe);

        var overlayPath = Path.Combine(bundleDirectory, ShowcaseOptions.DefaultOverlayFileName);
        var json = JsonSerializer.Serialize(scrubbed, ShowcaseOverlayLoader.SerializerOptions);
        await File.WriteAllTextAsync(overlayPath, json, cancellationToken).ConfigureAwait(false);

        return scrubbed;
    }

    private static async Task<string> ResolveActiveModelAsync(
        AppDbContext db,
        int runningTaskId,
        CancellationToken cancellationToken)
    {
        var stageModel = await db.StageExecutionRecords
            .AsNoTracking()
            .Where(r => r.TaskId == runningTaskId && !string.IsNullOrWhiteSpace(r.ModelName))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => r.ModelName)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stageModel))
        {
            return stageModel;
        }

        return ShowcaseFixtureDefaults.FallbackModelId;
    }

    private static string ResolvePrimaryHardwareTarget(ShowcaseGatewayOverlay gateway)
    {
        var activeTarget = gateway.FleetTargets?.FirstOrDefault(t =>
            t.Enabled && t.Liveness == FleetLiveness.Online && !string.IsNullOrWhiteSpace(t.Name));
        if (activeTarget != null)
        {
            return activeTarget.Name;
        }

        var firstTarget = gateway.FleetTargets?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name));
        return firstTarget?.Name ?? DefaultLocalTarget;
    }

    private static async Task<List<ShowcaseLlmCallOverlay>> BuildRecentLlmCallsAsync(
        AppDbContext db,
        string fallbackModel,
        string defaultTargetBackend,
        string endpointUrl,
        CancellationToken cancellationToken)
    {
        var result = new List<ShowcaseLlmCallOverlay>();

        var turns = await db.ConversationTurns
            .AsNoTracking()
            .Include(t => t.Conversation)
            .Where(t => t.Role == StageTurnRole.Assistant &&
                        t.Conversation != null &&
                        t.Conversation.StageKind != WorkflowStageKind.Deterministic &&
                        t.Conversation.ModelName != DeterministicCpuModel)
            .OrderByDescending(t => t.Timestamp)
            .Take(RecentHistoryLimit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var turn in turns)
        {
            var conv = turn.Conversation!;
            var turnOutputTokens = Math.Max(48, (turn.Content?.Length ?? 120) / 4);
            var durationMs = turn.DurationMs is > 0
                ? (double)turn.DurationMs.Value
                : Math.Round(Math.Max(900.0, turnOutputTokens / 48.0 * 1000.0));
            var promptTokens = conv.InputTokens is > 0 ? conv.InputTokens.Value : 4_800;
            var tps = Math.Round(turnOutputTokens / (durationMs / 1000.0), 1);

            result.Add(new ShowcaseLlmCallOverlay
            {
                CallId = string.Create(CultureInfo.InvariantCulture, $"showcase-turn-{turn.Id}"),
                Model = string.IsNullOrWhiteSpace(conv.ModelName) ? fallbackModel : conv.ModelName,
                TargetBackend = defaultTargetBackend,
                StartTime = EnsureUtc(turn.Timestamp).ToString("O"),
                DurationMs = durationMs,
                PromptTokens = promptTokens,
                CompletionTokens = turnOutputTokens,
                TokensPerSecond = tps,
                PromptPreview = string.IsNullOrWhiteSpace(conv.Title) ? $"Stage {conv.StageId}" : conv.Title,
                CompletionPreview = Truncate(turn.Content, PreviewLimit),
                Status = turn.IsError ? LlmCallStatus.Failed : LlmCallStatus.Completed,
                ErrorMessage = turn.IsError ? Truncate(turn.Content, PreviewLimit) : null,
                ReasoningTokens = string.IsNullOrWhiteSpace(turn.ThinkingTrace) ? 0 : Math.Max(16, turn.ThinkingTrace.Length / 4),
                Endpoint = endpointUrl,
                SessionId = $"conv-{conv.Id}",
                TaskId = conv.TaskId,
                StageId = conv.StageId,
                Cost = conv.Cost,
                CachedInputTokens = conv.CachedInputTokens
            });
        }

        if (result.Count < MinTurnCallFallbackThreshold)
        {
            var existingKeys = result
                .Where(c => c.TaskId.HasValue && !string.IsNullOrWhiteSpace(c.StageId))
                .Select(c => (c.TaskId!.Value, c.StageId!))
                .ToHashSet();

            var stages = await db.StageExecutionRecords
                .AsNoTracking()
                .Where(r => r.StageKind == nameof(WorkflowStageKind.Agentic))
                .OrderByDescending(r => r.StartedAt)
                .Take(RecentHistoryLimit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var stage in stages)
            {
                if (result.Count >= RecentHistoryLimit) break;
                if (existingKeys.Contains((stage.TaskId, stage.StageId)))
                {
                    continue;
                }

                var durationMs = stage.DurationMs > 0 ? (double)stage.DurationMs : 12_400.0;
                var tps = stage.CompletionTokens > 0 ? Math.Round(stage.CompletionTokens / (durationMs / 1000.0), 1) : 42.5;

                result.Add(new ShowcaseLlmCallOverlay
                {
                    CallId = string.Create(CultureInfo.InvariantCulture, $"showcase-stage-{stage.Id}"),
                    Model = string.IsNullOrWhiteSpace(stage.ModelName) ? fallbackModel : stage.ModelName,
                    TargetBackend = string.IsNullOrWhiteSpace(stage.TargetRouting) ? defaultTargetBackend : stage.TargetRouting,
                    StartTime = EnsureUtc(stage.StartedAt).ToString("O"),
                    DurationMs = durationMs,
                    PromptTokens = stage.PromptTokens > 0 ? stage.PromptTokens : 9_200,
                    CompletionTokens = stage.CompletionTokens > 0 ? stage.CompletionTokens : 680,
                    TokensPerSecond = tps,
                    PromptPreview = $"Task #{stage.TaskId} · {stage.StageId}",
                    Status = stage.Status == StageExecutionStatus.Failed ? LlmCallStatus.Failed : LlmCallStatus.Completed,
                    Endpoint = endpointUrl,
                    TaskId = stage.TaskId,
                    StageId = stage.StageId,
                    Cost = stage.Cost,
                    CachedInputTokens = stage.CachedInputTokens
                });
            }
        }

        return result;
    }

    private static async Task<List<ShowcaseShellCommandOverlay>> BuildRecentShellCommandsAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var result = new List<ShowcaseShellCommandOverlay>();

        var detStages = await db.StageExecutionRecords
            .AsNoTracking()
            .Where(r => r.StageKind == nameof(WorkflowStageKind.Deterministic))
            .OrderByDescending(r => r.StartedAt)
            .Take(RecentHistoryLimit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var stage in detStages)
        {
            var isFailed = stage.Status == StageExecutionStatus.Failed;
            result.Add(new ShowcaseShellCommandOverlay
            {
                CommandId = string.Create(CultureInfo.InvariantCulture, $"showcase-det-{stage.Id}"),
                CommandLine = $"{stage.StageId} --task {stage.TaskId}",
                WorkingDirectory = DefaultShellWorkingDir,
                StartTime = EnsureUtc(stage.StartedAt).ToString("O"),
                DurationMs = stage.DurationMs > 0 ? stage.DurationMs : 2_100,
                ExitCode = isFailed ? 1 : 0,
                Status = isFailed ? ShellCommandStatus.Failed : ShellCommandStatus.Completed,
                OutputPreview = isFailed ? null : Truncate(stage.OutputDataJson, PreviewLimit),
                ErrorPreview = isFailed ? Truncate(stage.OutputDataJson, PreviewLimit) : null
            });
        }

        if (result.Count < RecentHistoryLimit)
        {
            var logs = await db.ExecutionLogs
                .AsNoTracking()
                .OrderByDescending(l => l.Timestamp)
                .Take(RecentHistoryLimit - result.Count)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var log in logs)
            {
                if (result.Count >= RecentHistoryLimit) break;
                var isError = log.Level >= Microsoft.Extensions.Logging.LogLevel.Error;
                result.Add(new ShowcaseShellCommandOverlay
                {
                    CommandId = string.Create(CultureInfo.InvariantCulture, $"showcase-log-{log.Id}"),
                    CommandLine = string.IsNullOrWhiteSpace(log.Source) ? $"task-{log.TaskId} exec" : $"{log.Source} --task {log.TaskId}",
                    WorkingDirectory = DefaultShellWorkingDir,
                    StartTime = EnsureUtc(log.Timestamp).ToString("O"),
                    DurationMs = 450,
                    ExitCode = isError ? 1 : 0,
                    Status = isError ? ShellCommandStatus.Failed : ShellCommandStatus.Completed,
                    OutputPreview = isError ? null : Truncate(log.Message, PreviewLimit),
                    ErrorPreview = isError ? Truncate(log.Message, PreviewLimit) : null
                });
            }
        }

        return result;
    }

    private static ShowcaseGatewayOverlay BuildDefaultGatewayOverlay(string activeModel) =>
        new()
        {
            ProviderType = LlmProviderType.OllamaRouter,
            IsConnected = true,
            BaseUrl = DefaultShowcaseEndpoint,
            Version = "1.4.2",
            FleetTargets =
            [
                new ShowcaseFleetTargetOverlay
                {
                    Name = "rtx-4090",
                    Url = "http://127.0.0.1:11434",
                    Enabled = true,
                    Liveness = FleetLiveness.Online,
                    LatencyMs = 4,
                    Hardware = new ShowcaseFleetTargetHardwareOverlay
                    {
                        HardwareHint = "RTX 4090 (24 GB)",
                        GpuVendor = "NVIDIA",
                        Devices = ["NVIDIA GeForce RTX 4090"],
                        MaxVramMB = 24576,
                        MaxParallel = 2,
                        SpeedFactor = 1.0
                    },
                    Execution = new ShowcaseFleetTargetExecutionOverlay
                    {
                        InFlightRequests = 1,
                        ActiveModel = activeModel,
                        ContextAllocation = "65536 ctx"
                    }
                },
                new ShowcaseFleetTargetOverlay
                {
                    Name = "lan-rig-a6000",
                    Url = "http://10.0.0.24:11434",
                    Enabled = true,
                    Liveness = FleetLiveness.Online,
                    LatencyMs = 11,
                    Hardware = new ShowcaseFleetTargetHardwareOverlay
                    {
                        HardwareHint = "RTX A6000 (48 GB)",
                        GpuVendor = "NVIDIA",
                        Devices = ["NVIDIA RTX A6000"],
                        MaxVramMB = 49152,
                        MaxParallel = 2,
                        SpeedFactor = 0.85
                    },
                    Execution = new ShowcaseFleetTargetExecutionOverlay
                    {
                        InFlightRequests = 0,
                        ActiveModel = activeModel,
                        ContextAllocation = "65536 ctx"
                    }
                }
            ],
            ResidentModels =
            [
                new ShowcaseResidentModelOverlay
                {
                    Name = activeModel,
                    Model = activeModel,
                    Size = 18_790_481_920,
                    SizeVram = 18_790_481_920,
                    ExpiresAt = "+25m",
                    Digest = "sha256:showcase7a9d4e2f"
                }
            ]
        };

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
