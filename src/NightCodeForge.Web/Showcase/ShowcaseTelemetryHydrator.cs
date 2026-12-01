using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Hydrates in-memory runtime telemetry (<see cref="IOperationsTelemetryService"/> and
/// <see cref="WorkerStateService"/>) at showcase startup from <c>showcase-overlay.json</c>
/// or deterministic database derivation.
/// </summary>
public interface IShowcaseTelemetryHydrator
{
    Task HydrateAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ShowcaseTelemetryHydrator : IShowcaseTelemetryHydrator
{
    private const int DefaultRecentLimit = 25;
    private const int PreviewMaxLength = 240;
    private const string DefaultQueueType = "default";
    private const string DefaultStageId = "Executing";
    private const string DefaultHardwareTarget = "Local GPU";
    private const string DefaultTargetBackend = "Local";
    private const string DefaultFallbackModel = "local-llm";
    private const double DefaultTurnDurationMs = 1_250.0;
    private const int DefaultPromptTokens = 1_024;
    private const double DefaultStageDurationMs = 1_500.0;
    private const string DefaultShellWorkingDirectory = "/workspace";
    private const string ActiveLlmCallIdPrefix = "showcase-llm-active-";
    private const string RecentLlmCallIdPrefix = "showcase-llm-recent-";
    private const string ActiveShellCommandIdPrefix = "showcase-cmd-active-";
    private const string RecentShellCommandIdPrefix = "showcase-cmd-recent-";

    private readonly AppDbContext _dbContext;
    private readonly ITaskRepository _taskRepository;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly WorkerStateService _workerStateService;
    private readonly IShowcaseOverlayProvider _overlayProvider;
    private readonly IOptions<LlmProviderOptions> _llmOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ShowcaseTelemetryHydrator> _logger;

    public ShowcaseTelemetryHydrator(
        AppDbContext dbContext,
        ITaskRepository taskRepository,
        IOperationsTelemetryService telemetryService,
        WorkerStateService workerStateService,
        IShowcaseOverlayProvider overlayProvider,
        IOptions<LlmProviderOptions> llmOptions,
        TimeProvider timeProvider,
        ILogger<ShowcaseTelemetryHydrator> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _workerStateService = workerStateService ?? throw new ArgumentNullException(nameof(workerStateService));
        _overlayProvider = overlayProvider ?? throw new ArgumentNullException(nameof(overlayProvider));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task HydrateAsync(CancellationToken cancellationToken = default)
    {
        var overlay = _overlayProvider.CurrentOverlay;
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        await HydrateActiveTasksAsync(overlay, utcNow, cancellationToken);
        await HydratePendingCountsAndWorkerAsync(overlay, cancellationToken);
        await HydrateLlmCallsAsync(overlay, utcNow, cancellationToken);
        await HydrateShellCommandsAsync(overlay, utcNow, cancellationToken);
        HydrateModelPreload(overlay, utcNow);

        _logger.LogInformation(
            "Showcase telemetry hydration completed (OverlayPresent: {HasOverlay}, ActiveTasks: {ActiveTaskCount}, RecentLlmCalls: {LlmCount}, RecentShellCommands: {ShellCount}).",
            overlay != null,
            _telemetryService.GetActiveTasks().Count,
            _telemetryService.GetRecentLlmCalls().Count,
            _telemetryService.GetRecentShellCommands().Count);
    }

    private async Task HydrateActiveTasksAsync(
        ShowcaseOverlay? overlay,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        List<ActiveTaskSummary> activeTasks;
        if (overlay?.ActiveTasks != null)
        {
            activeTasks = overlay.ActiveTasks
                .Select(item => new ActiveTaskSummary(
                    TaskId: item.TaskId,
                    TaskTitle: item.TaskTitle,
                    CurrentStageId: string.IsNullOrWhiteSpace(item.CurrentStageId) ? DefaultStageId : item.CurrentStageId,
                    Priority: item.Priority > 0 ? item.Priority : TaskPriority.Normal,
                    QueueType: string.IsNullOrWhiteSpace(item.QueueType) ? DefaultQueueType : item.QueueType,
                    StartedAt: ShowcaseTimestampParser.ResolveUtc(item.StartedAt, item.StartedAtOffsetSeconds, utcNow, utcNow.AddMinutes(-2)),
                    HardwareTarget: string.IsNullOrWhiteSpace(item.HardwareTarget) ? DefaultHardwareTarget : item.HardwareTarget))
                .Where(AutonomousTaskClassifier.IsAutonomousTask)
                .OrderBy(t => t.StartedAt)
                .ToList();
        }
        else
        {
            activeTasks = await DeriveActiveTasksFromDatabaseAsync(cancellationToken);
        }

        foreach (var summary in activeTasks)
        {
            _telemetryService.RecordActiveTask(summary);
        }
    }

    private async Task<List<ActiveTaskSummary>> DeriveActiveTasksFromDatabaseAsync(CancellationToken cancellationToken)
    {
        var runningStageRecords = await _dbContext.StageExecutionRecords
            .AsNoTracking()
            .Include(r => r.ForgeTask)
            .Where(r => r.Status == StageExecutionStatus.Running && r.ForgeTask != null)
            .ToListAsync(cancellationToken);

        // Strictly filter to TaskStage/StageRun conversations with TaskId != null so Ideation sessions are never treated as active tasks.
        var runningConversations = await _dbContext.Conversations
            .AsNoTracking()
            .Include(c => c.ForgeTask)
            .Where(c => c.ConversationType == ConversationType.StageRun &&
                        c.TaskId != null &&
                        c.Status == StageExecutionStatus.Running &&
                        c.ForgeTask != null)
            .ToListAsync(cancellationToken);

        var byTaskId = new Dictionary<int, ActiveTaskSummary>();

        foreach (var rec in runningStageRecords)
        {
            var task = rec.ForgeTask!;
            if (!IsEligibleActiveTask(task))
            {
                continue;
            }

            var stageId = !string.IsNullOrWhiteSpace(rec.StageId) ? rec.StageId : task.CurrentStageId;
            if (!AutonomousTaskClassifier.IsAutonomousTask(task.Id, stageId))
            {
                continue;
            }

            byTaskId[task.Id] = new ActiveTaskSummary(
                TaskId: task.Id,
                TaskTitle: task.Title,
                CurrentStageId: string.IsNullOrWhiteSpace(stageId) ? DefaultStageId : stageId,
                Priority: task.Priority,
                QueueType: DefaultQueueType,
                StartedAt: EnsureUtc(rec.StartedAt),
                HardwareTarget: string.IsNullOrWhiteSpace(rec.TargetRouting) ? DefaultHardwareTarget : rec.TargetRouting);
        }

        foreach (var conv in runningConversations)
        {
            var task = conv.ForgeTask!;
            if (!IsEligibleActiveTask(task) || byTaskId.ContainsKey(task.Id))
            {
                continue;
            }

            var stageId = !string.IsNullOrWhiteSpace(conv.StageId) ? conv.StageId : task.CurrentStageId;
            if (!AutonomousTaskClassifier.IsAutonomousTask(task.Id, stageId))
            {
                continue;
            }

            byTaskId[task.Id] = new ActiveTaskSummary(
                TaskId: task.Id,
                TaskTitle: task.Title,
                CurrentStageId: string.IsNullOrWhiteSpace(stageId) ? DefaultStageId : stageId,
                Priority: task.Priority,
                QueueType: DefaultQueueType,
                StartedAt: EnsureUtc(conv.StartedAt),
                HardwareTarget: DefaultHardwareTarget);
        }

        return byTaskId.Values.OrderBy(t => t.StartedAt).ToList();
    }

    private static bool IsEligibleActiveTask(ForgeTask task) =>
        !task.IsWaitingForHuman &&
        task.Status is not (TaskOverallStatus.Closed or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected or TaskOverallStatus.Failed);

    private async Task HydratePendingCountsAndWorkerAsync(
        ShowcaseOverlay? overlay,
        CancellationToken cancellationToken)
    {
        var (dbQuestions, dbReviews) = await TaskBadgeCounter.ComputeCountsAsync(_taskRepository, cancellationToken);
        var pendingQuestions = overlay?.Worker?.PendingQuestionCount ?? dbQuestions;
        var pendingReviews = overlay?.Worker?.PendingReviewCount ?? dbReviews;

        _workerStateService.SetPendingCountOverrides(
            overlay?.Worker?.PendingQuestionCount,
            overlay?.Worker?.PendingReviewCount);

        if (overlay?.Worker?.ConfiguredWorkerCount is > 0)
        {
            _workerStateService.SetConfiguredWorkerCountOverride(overlay.Worker.ConfiguredWorkerCount.Value);
        }

        _telemetryService.RecordPendingCounts(pendingQuestions, pendingReviews);
        _workerStateService.UpdatePendingCounts(pendingQuestions, pendingReviews);

        if (overlay?.Worker is { } worker)
        {
            var current = _workerStateService.Current;
            var configuredWorkers = worker.ConfiguredWorkerCount is > 0
                ? worker.ConfiguredWorkerCount.Value
                : current.ConfiguredWorkerCount;
            _workerStateService.UpdateStatus(current with
            {
                BranchName = worker.BranchName ?? current.BranchName,
                Harness = string.IsNullOrWhiteSpace(worker.Harness) ? current.Harness : worker.Harness,
                Model = string.IsNullOrWhiteSpace(worker.Model) ? current.Model : worker.Model,
                HardwareTarget = string.IsNullOrWhiteSpace(worker.HardwareTarget) ? current.HardwareTarget : worker.HardwareTarget,
                PendingQuestionCount = pendingQuestions,
                PendingReviewCount = pendingReviews,
                ConfiguredWorkerCount = configuredWorkers
            });
        }
    }

    private async Task HydrateLlmCallsAsync(
        ShowcaseOverlay? overlay,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        List<LlmCallRecord> recentCalls;
        if (overlay?.RecentLlmCalls != null)
        {
            recentCalls = overlay.RecentLlmCalls
                .Select((c, idx) => MapLlmCall(c, idx, utcNow, LlmCallStatus.Completed, RecentLlmCallIdPrefix))
                .OrderBy(c => c.StartTime)
                .ToList();
        }
        else
        {
            recentCalls = await DeriveRecentLlmCallsFromDatabaseAsync(cancellationToken);
        }

        // Insert oldest-to-newest so newest call ends up at index 0 in the ring buffer.
        foreach (var call in recentCalls)
        {
            if (call.Status == LlmCallStatus.Running)
            {
                _telemetryService.RecordLlmCallStarted(call);
            }
            else
            {
                _telemetryService.RecordLlmCallCompleted(call);
            }
        }

        if (overlay?.ActiveLlmCalls != null)
        {
            var activeCalls = overlay.ActiveLlmCalls
                .Select((c, idx) => MapLlmCall(c, idx, utcNow, LlmCallStatus.Running, ActiveLlmCallIdPrefix))
                .OrderBy(c => c.StartTime);
            foreach (var activeCall in activeCalls)
            {
                _telemetryService.RecordLlmCallStarted(activeCall);
            }
        }
    }

    private async Task<List<LlmCallRecord>> DeriveRecentLlmCallsFromDatabaseAsync(
        CancellationToken cancellationToken)
    {
        var fallbackModel = !string.IsNullOrWhiteSpace(_llmOptions.Value.DefaultModelId)
            ? _llmOptions.Value.DefaultModelId!
            : DefaultFallbackModel;

        var derived = new List<LlmCallRecord>();

        var turns = await _dbContext.ConversationTurns
            .AsNoTracking()
            .Include(t => t.Conversation)
            .Where(t => t.Role == StageTurnRole.Assistant && t.Conversation != null)
            .OrderByDescending(t => t.Timestamp)
            .Take(DefaultRecentLimit)
            .ToListAsync(cancellationToken);

        foreach (var turn in turns)
        {
            var conv = turn.Conversation!;
            var durationMs = turn.DurationMs.HasValue && turn.DurationMs.Value > 0
                ? (double)turn.DurationMs.Value
                : DefaultTurnDurationMs;
            var completionTokens = conv.OutputTokens is > 0 ? conv.OutputTokens.Value : EstimateTokens(turn.Content);
            var promptTokens = conv.InputTokens is > 0 ? conv.InputTokens.Value : DefaultPromptTokens;
            var tps = durationMs > 0 && completionTokens > 0
                ? Math.Round(completionTokens / (durationMs / 1000.0), 1)
                : 0.0;

            derived.Add(new LlmCallRecord(
                CallId: $"showcase-turn-{turn.Id}",
                Model: string.IsNullOrWhiteSpace(conv.ModelName) ? fallbackModel : conv.ModelName,
                TargetBackend: DefaultTargetBackend,
                StartTime: EnsureUtc(turn.Timestamp),
                DurationMs: durationMs,
                PromptTokens: promptTokens,
                CompletionTokens: completionTokens,
                TokensPerSecond: tps,
                PromptPreview: string.IsNullOrWhiteSpace(conv.Title)
                    ? $"Stage {conv.StageId}"
                    : conv.Title,
                CompletionPreview: Truncate(turn.Content, PreviewMaxLength),
                Status: turn.IsError ? LlmCallStatus.Failed : LlmCallStatus.Completed,
                ErrorMessage: turn.IsError ? Truncate(turn.Content, PreviewMaxLength) : null,
                ReasoningTokens: EstimateTokens(turn.ThinkingTrace),
                Endpoint: _llmOptions.Value.EffectiveEndpoint,
                SessionId: $"conv-{conv.Id}",
                TaskId: conv.TaskId,
                StageId: conv.StageId));
        }

        if (derived.Count < DefaultRecentLimit)
        {
            var existingKeys = derived
                .Where(d => d.TaskId.HasValue && !string.IsNullOrWhiteSpace(d.StageId))
                .Select(d => (d.TaskId!.Value, d.StageId!))
                .ToHashSet();

            var stageRecords = await _dbContext.StageExecutionRecords
                .AsNoTracking()
                .Where(r => r.StageKind == nameof(WorkflowStageKind.Agentic) || r.PromptTokens > 0 || r.CompletionTokens > 0)
                .OrderByDescending(r => r.StartedAt)
                .Take(DefaultRecentLimit)
                .ToListAsync(cancellationToken);

            foreach (var rec in stageRecords)
            {
                if (derived.Count >= DefaultRecentLimit)
                {
                    break;
                }

                if (existingKeys.Contains((rec.TaskId, rec.StageId)))
                {
                    continue;
                }

                var durationMs = rec.DurationMs > 0 ? (double)rec.DurationMs : DefaultStageDurationMs;
                var tps = durationMs > 0 && rec.CompletionTokens > 0
                    ? Math.Round(rec.CompletionTokens / (durationMs / 1000.0), 1)
                    : 0.0;

                derived.Add(new LlmCallRecord(
                    CallId: $"showcase-stage-{rec.Id}",
                    Model: string.IsNullOrWhiteSpace(rec.ModelName) ? fallbackModel : rec.ModelName,
                    TargetBackend: string.IsNullOrWhiteSpace(rec.TargetRouting) ? DefaultTargetBackend : rec.TargetRouting,
                    StartTime: EnsureUtc(rec.StartedAt),
                    DurationMs: durationMs,
                    PromptTokens: rec.PromptTokens,
                    CompletionTokens: rec.CompletionTokens,
                    TokensPerSecond: tps,
                    PromptPreview: $"Task #{rec.TaskId} · {rec.StageId}",
                    CompletionPreview: null,
                    Status: MapStageStatusToLlmStatus(rec.Status),
                    ErrorMessage: null,
                    Endpoint: _llmOptions.Value.EffectiveEndpoint,
                    TaskId: rec.TaskId,
                    StageId: rec.StageId));
            }
        }

        return derived
            .OrderBy(c => c.StartTime)
            .TakeLast(DefaultRecentLimit)
            .ToList();
    }

    private async Task HydrateShellCommandsAsync(
        ShowcaseOverlay? overlay,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        List<ShellCommandRecord> recentCommands;
        if (overlay?.RecentShellCommands != null)
        {
            recentCommands = overlay.RecentShellCommands
                .Select((c, idx) => MapShellCommand(c, idx, utcNow, ShellCommandStatus.Completed, RecentShellCommandIdPrefix))
                .OrderBy(c => c.StartTime)
                .ToList();
        }
        else
        {
            recentCommands = await DeriveRecentShellCommandsFromDatabaseAsync(cancellationToken);
        }

        foreach (var cmd in recentCommands)
        {
            if (cmd.Status == ShellCommandStatus.Running)
            {
                _telemetryService.RecordShellCommandStarted(cmd);
            }
            else
            {
                _telemetryService.RecordShellCommandCompleted(cmd);
            }
        }

        if (overlay?.ActiveShellCommands != null)
        {
            var activeCommands = overlay.ActiveShellCommands
                .Select((c, idx) => MapShellCommand(c, idx, utcNow, ShellCommandStatus.Running, ActiveShellCommandIdPrefix))
                .OrderBy(c => c.StartTime);
            foreach (var activeCmd in activeCommands)
            {
                _telemetryService.RecordShellCommandStarted(activeCmd);
            }
        }
    }

    private async Task<List<ShellCommandRecord>> DeriveRecentShellCommandsFromDatabaseAsync(CancellationToken cancellationToken)
    {
        var derived = new List<ShellCommandRecord>();

        var deterministicStages = await _dbContext.StageExecutionRecords
            .AsNoTracking()
            .Where(r => r.StageKind == nameof(WorkflowStageKind.Deterministic))
            .OrderByDescending(r => r.StartedAt)
            .Take(DefaultRecentLimit)
            .ToListAsync(cancellationToken);

        foreach (var rec in deterministicStages)
        {
            var status = rec.Status switch
            {
                StageExecutionStatus.Running => ShellCommandStatus.Running,
                StageExecutionStatus.Failed => ShellCommandStatus.Failed,
                _ => ShellCommandStatus.Completed
            };
            derived.Add(new ShellCommandRecord(
                CommandId: $"showcase-det-{rec.Id}",
                CommandLine: $"{rec.StageId} (Task #{rec.TaskId})",
                WorkingDirectory: DefaultShellWorkingDirectory,
                StartTime: EnsureUtc(rec.StartedAt),
                DurationMs: rec.DurationMs,
                ExitCode: status == ShellCommandStatus.Running ? null : (status == ShellCommandStatus.Failed ? 1 : 0),
                Status: status,
                OutputPreview: status == ShellCommandStatus.Failed ? null : Truncate(rec.OutputDataJson, PreviewMaxLength),
                ErrorPreview: status == ShellCommandStatus.Failed ? Truncate(rec.OutputDataJson, PreviewMaxLength) : null));
        }

        if (derived.Count < DefaultRecentLimit)
        {
            var logs = await _dbContext.ExecutionLogs
                .AsNoTracking()
                .OrderByDescending(l => l.Timestamp)
                .Take(DefaultRecentLimit - derived.Count)
                .ToListAsync(cancellationToken);

            foreach (var log in logs)
            {
                var isError = log.Level >= LogLevel.Error;
                derived.Add(new ShellCommandRecord(
                    CommandId: $"showcase-log-{log.Id}",
                    CommandLine: string.IsNullOrWhiteSpace(log.Source)
                        ? $"task-{log.TaskId} {(log.StageId ?? "exec")}"
                        : $"{log.Source} --task {log.TaskId}",
                    WorkingDirectory: DefaultShellWorkingDirectory,
                    StartTime: EnsureUtc(log.Timestamp),
                    DurationMs: 0,
                    ExitCode: isError ? 1 : 0,
                    Status: isError ? ShellCommandStatus.Failed : ShellCommandStatus.Completed,
                    OutputPreview: isError ? null : Truncate(log.Message, PreviewMaxLength),
                    ErrorPreview: isError ? Truncate(log.Message, PreviewMaxLength) : null));
            }
        }

        return derived
            .OrderBy(c => c.StartTime)
            .TakeLast(DefaultRecentLimit)
            .ToList();
    }

    private void HydrateModelPreload(ShowcaseOverlay? overlay, DateTime utcNow)
    {
        var preload = overlay?.LatestModelPreload;
        if (preload == null)
        {
            return;
        }

        var timestamp = ShowcaseTimestampParser.ResolveUtc(
            preload.Timestamp,
            preload.TimestampOffsetSeconds,
            utcNow,
            utcNow.AddMinutes(-1));

        _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
            Model: preload.Model,
            SelectedTarget: preload.SelectedTarget,
            Success: preload.Success,
            NumCtx: preload.NumCtx,
            KeepAliveSeconds: preload.KeepAliveSeconds,
            DurationMs: preload.DurationMs,
            Reason: preload.Reason,
            Timestamp: timestamp,
            IsActive: preload.IsActive));
    }

    private LlmCallRecord MapLlmCall(
        ShowcaseLlmCallOverlay source,
        int index,
        DateTime utcNow,
        LlmCallStatus defaultStatus,
        string fallbackCallIdPrefix)
    {
        var startTime = ShowcaseTimestampParser.ResolveUtc(
            source.StartTime,
            source.StartTimeOffsetSeconds,
            utcNow,
            utcNow.AddMinutes(-(index + 1)));

        return new LlmCallRecord(
            CallId: string.IsNullOrWhiteSpace(source.CallId)
                ? string.Create(CultureInfo.InvariantCulture, $"{fallbackCallIdPrefix}{index + 1}")
                : source.CallId,
            Model: source.Model,
            TargetBackend: string.IsNullOrWhiteSpace(source.TargetBackend) ? DefaultTargetBackend : source.TargetBackend,
            StartTime: startTime,
            DurationMs: source.DurationMs,
            PromptTokens: source.PromptTokens,
            CompletionTokens: source.CompletionTokens,
            TokensPerSecond: source.TokensPerSecond,
            PromptPreview: source.PromptPreview ?? string.Empty,
            CompletionPreview: source.CompletionPreview,
            Status: source.Status ?? defaultStatus,
            ErrorMessage: source.ErrorMessage,
            ReasoningTokens: source.ReasoningTokens,
            Endpoint: source.Endpoint ?? _llmOptions.Value.EffectiveEndpoint,
            ThinkingEffort: source.ThinkingEffort,
            RetryAttempt: source.RetryAttempt,
            MaxRetries: source.MaxRetries,
            LastRetryReason: source.LastRetryReason,
            SessionId: source.SessionId,
            TaskId: source.TaskId,
            StageId: source.StageId);
    }

    private static ShellCommandRecord MapShellCommand(
        ShowcaseShellCommandOverlay source,
        int index,
        DateTime utcNow,
        ShellCommandStatus defaultStatus,
        string fallbackCommandIdPrefix)
    {
        var startTime = ShowcaseTimestampParser.ResolveUtc(
            source.StartTime,
            source.StartTimeOffsetSeconds,
            utcNow,
            utcNow.AddMinutes(-(index + 1)));

        return new ShellCommandRecord(
            CommandId: string.IsNullOrWhiteSpace(source.CommandId)
                ? string.Create(CultureInfo.InvariantCulture, $"{fallbackCommandIdPrefix}{index + 1}")
                : source.CommandId,
            CommandLine: source.CommandLine,
            WorkingDirectory: string.IsNullOrWhiteSpace(source.WorkingDirectory) ? DefaultShellWorkingDirectory : source.WorkingDirectory,
            StartTime: startTime,
            DurationMs: source.DurationMs,
            ExitCode: source.ExitCode,
            Status: source.Status ?? defaultStatus,
            OutputPreview: source.OutputPreview,
            ErrorPreview: source.ErrorPreview,
            RecoveryStage: source.RecoveryStage);
    }

    private static LlmCallStatus MapStageStatusToLlmStatus(StageExecutionStatus status) => status switch
    {
        StageExecutionStatus.Running => LlmCallStatus.Running,
        StageExecutionStatus.Failed => LlmCallStatus.Failed,
        StageExecutionStatus.Cancelled or StageExecutionStatus.Interrupted or StageExecutionStatus.Superseded => LlmCallStatus.Cancelled,
        _ => LlmCallStatus.Completed
    };

    private static int EstimateTokens(string? text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : Math.Max(1, text.Length / 4);

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
