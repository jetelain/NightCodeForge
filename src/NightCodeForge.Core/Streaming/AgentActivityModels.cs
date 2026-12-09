namespace NightCodeForge.Core.Streaming;

/// <summary>
/// Categories of live agent events streamed to the UI and listeners.
/// </summary>
public enum AgentActivityKind
{
    ThinkingDelta,
    MessageDelta,
    ToolStarted,
    ToolCompleted,
    TurnCompleted,
    StageStarted,
    StageCompleted,
    Interrupted,
    Error,
    OptimizationAction,
    Notice,
    DeterministicGateResult
}

/// <summary>
/// A real-time telemetry event emitted during agent reasoning and tool execution.
/// </summary>
public record AgentActivityEvent(
    string SessionId,
    int TaskId,
    string StageId,
    AgentActivityKind Kind,
    string Content,
    DateTime Timestamp,
    IReadOnlyDictionary<string, object?>? Metadata = null);

/// <summary>
/// Contract for broadcasting and subscribing to live agent activity streams.
/// </summary>
public interface IAgentActivityStreamer
{
    Task BroadcastAsync(AgentActivityEvent activityEvent, CancellationToken cancellationToken = default);
    IAsyncEnumerable<AgentActivityEvent> SubscribeAsync(int? taskId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Canonical metadata key constants used in <see cref="AgentActivityEvent.Metadata"/>.
/// </summary>
public static class AgentActivityMetadataKeys
{
    public const string TaskTitle = "TaskTitle";
    public const string Priority = "Priority";
    public const string QueueType = "QueueType";
    public const string StageKind = "StageKind";
    public const string ToolName = "ToolName";
    public const string DurationMs = "DurationMs";
    public const string ActionType = "ActionType";
    public const string TokensSaved = "TokensSaved";
    public const string TokensOrBytesSaved = "TokensOrBytesSaved";
    public const string BranchName = "BranchName";
    public const string Attempt = "Attempt";
    public const string MaxRetries = "MaxRetries";
    public const string ActionTypeJitModelPreload = "JitModelPreload";
    public const string Model = "Model";
    public const string SelectedTarget = "SelectedTarget";
    public const string NumCtx = "NumCtx";
    public const string KeepAliveSeconds = "KeepAliveSeconds";
    public const string KeepAlive = "KeepAlive";
    public const string Reason = "Reason";
    public const string Warning = "Warning";
    public const string Cost = "cost";
    public const string Currency = "currency";
    public const string ElectricityCost = "electricityCost";
    public const string ActualCloudCost = "actualCloudCost";
    public const string CloudSavings = "cloudSavings";
    public const string CachedInputTokens = "cachedInputTokens";
    public const string Difficulty = "difficulty";
    public const string HarnessId = "harnessId";
    public const string ModelName = "modelName";
    public const string WorkspaceId = "workspaceId";
    public const string ConversationId = "conversationId";
    public const string AgentProfile = "agentProfile";
    public const string ModelKey = "model";
    public const string ActionTypeMemoryUpdated = "MemoryUpdated";
    public const string MemoryScope = "memoryScope";
    public const string MemoryRelativePath = "memoryRelativePath";
    public const string MemoryChangeKind = "memoryChangeKind";
    public const string GateName = "GateName";
    public const string GatePassed = "GatePassed";
    public const string MetricsSummary = "MetricsSummary";
}
