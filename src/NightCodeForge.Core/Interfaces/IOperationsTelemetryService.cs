using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Thread-safe ring buffer and real-time dispatcher for system-wide LLM inference calls
/// and operating system shell / CLI executions.
/// </summary>
public interface IOperationsTelemetryService
{
    /// <summary>
    /// Records the start of an in-flight LLM inference call.
    /// </summary>
    void RecordLlmCallStarted(LlmCallRecord record);

    /// <summary>
    /// Updates real-time streaming progress of an active LLM inference call.
    /// </summary>
    void UpdateLlmCallProgress(string callId, int completionTokens, double durationMs, double tokensPerSecond, int reasoningTokens = 0);

    /// <summary>
    /// Records an HTTP-level retry attempt on an active in-flight LLM inference call.
    /// </summary>
    void RecordLlmCallRetry(RetryNotificationContext context, int? taskId = null, string? stageId = null, string? sessionId = null);

    /// <summary>
    /// Event fired whenever an LLM call record starts, retries, or completes.
    /// </summary>
    event Action<LlmCallRecord>? OnLlmCallChanged;

    /// <summary>
    /// Records the completion, failure, or cancellation of an LLM inference call.
    /// </summary>
    void RecordLlmCallCompleted(LlmCallRecord record);

    /// <summary>
    /// Records the start of a system shell or CLI process execution.
    /// </summary>
    void RecordShellCommandStarted(ShellCommandRecord record);

    /// <summary>
    /// Appends real-time output text to an active shell command preview.
    /// </summary>
    void UpdateShellCommandOutput(string commandId, string outputChunk, bool isError);

    /// <summary>
    /// Records the exit or failure of a shell command execution.
    /// </summary>
    void RecordShellCommandCompleted(ShellCommandRecord record);

    /// <summary>
    /// Event fired whenever a shell command starts or completes.
    /// </summary>
    event Action<ShellCommandRecord>? OnShellCommandChanged;

    /// <summary>
    /// Event fired whenever a shell command emits a stdout or stderr output chunk (<c>commandId</c>, <c>outputChunk</c>, <c>isError</c>).
    /// </summary>
    event Action<string, string, bool>? OnShellCommandOutput;

    /// <summary>
    /// Retrieves a chronological snapshot of the most recent LLM inference calls (newest first).
    /// </summary>
    IReadOnlyList<LlmCallRecord> GetRecentLlmCalls(int count = 25);

    /// <summary>
    /// Retrieves the currently active in-flight LLM call, if any.
    /// </summary>
    LlmCallRecord? GetActiveLlmCall();

    /// <summary>
    /// Retrieves all currently running LLM calls ordered by start time ascending.
    /// </summary>
    IReadOnlyList<LlmCallRecord> GetActiveLlmCalls();

    /// <summary>
    /// Retrieves a chronological snapshot of the most recent shell commands (newest first).
    /// </summary>
    IReadOnlyList<ShellCommandRecord> GetRecentShellCommands(int count = 25);

    /// <summary>
    /// Retrieves the currently active in-flight shell command, if any.
    /// </summary>
    ShellCommandRecord? GetActiveShellCommand();

    /// <summary>
    /// Retrieves all currently running shell commands ordered by start time ascending.
    /// </summary>
    IReadOnlyList<ShellCommandRecord> GetActiveShellCommands();

    /// <summary>
    /// Records an active task currently executing in the system.
    /// </summary>
    void RecordActiveTask(ActiveTaskSummary summary);

    /// <summary>
    /// Clears the active task, optionally verifying the task ID.
    /// </summary>
    void ClearActiveTask(int? taskId = null);

    /// <summary>
    /// Retrieves the active task summary, optionally querying for a specific task ID.
    /// If no task ID is specified, returns the most recently started active task.
    /// </summary>
    ActiveTaskSummary? GetActiveTask(int? taskId = null);

    /// <summary>
    /// Retrieves all currently active autonomous tasks ordered by start time ascending.
    /// </summary>
    IReadOnlyList<ActiveTaskSummary> GetActiveTasks();

    /// <summary>
    /// Event fired whenever the set of active tasks is mutated (task recorded or cleared), carrying the full snapshot.
    /// </summary>
    event Action<IReadOnlyList<ActiveTaskSummary>>? OnActiveTasksChanged;

    /// <summary>
    /// Event fired whenever the active task changes (starts, advances, or clears).
    /// </summary>
    event Action<ActiveTaskSummary?>? OnActiveTaskChanged;

    /// <summary>
    /// Records the authoritative count of pending clarification questions and pending code reviews,
    /// notifying local event subscribers and connected SignalR clients.
    /// </summary>
    void RecordPendingCounts(int pendingQuestionCount, int pendingReviewCount);

    /// <summary>
    /// Event fired whenever pending question or review counts change.
    /// </summary>
    event Action<int, int>? OnPendingCountsChanged;

    /// <summary>
    /// Records the initiation or completion of a JIT model preload.
    /// </summary>
    void RecordModelPreload(ModelPreloadTelemetryRecord record);

    /// <summary>
    /// Retrieves the most recent model preload telemetry record, if any.
    /// </summary>
    ModelPreloadTelemetryRecord? GetLatestModelPreload();

    /// <summary>
    /// Event fired whenever model preload telemetry changes.
    /// </summary>
    event Action<ModelPreloadTelemetryRecord?>? OnModelPreloadChanged;

    /// <summary>
    /// Records a blocked outbound container egress attempt and dispatches real-time security alerts.
    /// </summary>
    void RecordEgressBlocked(EgressBlockedEvent blockedEvent);

    /// <summary>
    /// Retrieves a chronological snapshot of the most recent blocked egress attempts (newest first).
    /// </summary>
    IReadOnlyList<EgressBlockedEvent> GetRecentEgressBlockedEvents(int count = 25);

    /// <summary>
    /// Event fired whenever an outbound container connection is blocked by the Envoy egress policy.
    /// </summary>
    event Action<EgressBlockedEvent>? OnEgressBlocked;
}

/// <summary>
/// Telemetry record capturing JIT model preload and hardware residency events.
/// </summary>
public record ModelPreloadTelemetryRecord(
    string Model,
    string? SelectedTarget,
    bool Success,
    int? NumCtx,
    int? KeepAliveSeconds,
    long? DurationMs,
    string? Reason,
    DateTime Timestamp,
    bool IsActive = false);

