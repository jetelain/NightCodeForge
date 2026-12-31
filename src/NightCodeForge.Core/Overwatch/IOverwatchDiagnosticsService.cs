namespace NightCodeForge.Core.Overwatch;

/// <summary>
/// Holder for the resolved rolling Serilog logs directory injected from host startup configuration.
/// </summary>
public sealed class OverwatchLogDirectoryProvider
{
    public string LogsDirectory { get; }

    public OverwatchLogDirectoryProvider(string logsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        LogsDirectory = logsDirectory;
    }
}

/// <summary>
/// Compact per-transcript friction summary correlated to a task.
/// </summary>
public sealed record TranscriptFrictionEntry(
    string FileName,
    string? StageId,
    string? Status,
    int TotalTurns,
    int BashErrors,
    int EditFailures,
    int ToolErrors,
    int CompilerErrors,
    int TestFailures,
    int CompactionEvents,
    int HistoryRewrites,
    int RepeatedLoopCount,
    int MalformedOrTruncatedToolCount,
    IReadOnlyList<string> FrictionCategories,
    IReadOnlyList<string> FrictionPoints);

/// <summary>
/// Deterministic friction digest across all transcripts associated with a task.
/// </summary>
public sealed record TaskFrictionDigest(
    int TaskId,
    int WorkspaceId,
    string TaskTitle,
    int TranscriptCount,
    int TotalBashErrors,
    int TotalEditFailures,
    int TotalToolErrors,
    int TotalCompilerErrors,
    int TotalTestFailures,
    int TotalRepeatedLoops,
    int TotalMalformedOrTruncatedToolCalls,
    int TotalCompactionEvents,
    IReadOnlyList<string> TopFrictionCategories,
    IReadOnlyList<string> AffectedStages,
    IReadOnlyList<TranscriptFrictionEntry> Transcripts);

/// <summary>
/// Aggregated cost and savings metrics scoped to a single currency code.
/// </summary>
public sealed record CurrencyCostSummary(
    string Currency,
    double TotalCost,
    double TotalActualCloudCost,
    double TotalElectricityCost,
    double TotalCloudSavings);

/// <summary>
/// Count of failed stage execution records for a specific stage ID.
/// </summary>
public sealed record StageFailureCount(
    string StageId,
    int FailureCount);

/// <summary>
/// Task/stage combination with repeated stage executions indicating retry friction.
/// </summary>
public sealed record RetryHotspot(
    int TaskId,
    int WorkspaceId,
    string TaskTitle,
    string StageId,
    int AttemptCount,
    int FailureCount);

/// <summary>
/// Bounded window metrics rollup for a workspace or the entire instance.
/// </summary>
public sealed record MetricsSummaryReport(
    int? WorkspaceId,
    int Days,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset WindowEndUtc,
    int TotalTasksInWindow,
    IReadOnlyDictionary<string, int> TaskCountsByOutcome,
    long PromptTokens,
    long CachedInputTokens,
    long CompletionTokens,
    IReadOnlyList<CurrencyCostSummary> CostsByCurrency,
    IReadOnlyList<StageFailureCount> StageFailures,
    IReadOnlyList<RetryHotspot> RetryHotspots);

/// <summary>
/// Single parsed, secret-redacted log line from an allowlisted NightCodeForge log source.
/// </summary>
public sealed record OverwatchLogEntry(
    string? Timestamp,
    string? Level,
    string? SourceContext,
    string Message);

/// <summary>
/// Bounded, redacted tail of an allowlisted log source (<c>app</c> or <c>hangfire</c>).
/// </summary>
public sealed record OverwatchLogsReport(
    string Source,
    string? Level,
    int Tail,
    string? LogFileName,
    int TotalMatchedCount,
    IReadOnlyList<OverwatchLogEntry> Entries);

/// <summary>
/// Blocked outbound connection event returned by overwatch egress telemetry.
/// </summary>
public sealed record BlockedEgressEntry(
    string EntryId,
    DateTimeOffset TimestampUtc,
    int? WorkspaceId,
    int? TaskId,
    string DestinationHost,
    int? Port,
    string Protocol,
    string Profile,
    string Reason,
    string? SidecarContainerName);

/// <summary>
/// Blocked outbound connection telemetry response distinguishing inactive proxying from zero blocks.
/// </summary>
public sealed record BlockedEgressReport(
    bool EgressEnabled,
    string Profile,
    int? WorkspaceId,
    int? TaskId,
    int Tail,
    IReadOnlyList<BlockedEgressEntry> Entries);

/// <summary>
/// Cohesive Core contract for compact transcript friction digests, bounded metrics rollups,
/// allowlisted redacted log tailing, and Envoy blocked-egress telemetry.
/// </summary>
public interface IOverwatchDiagnosticsService
{
    Task<TaskFrictionDigest> GetTaskFrictionAsync(int taskId, CancellationToken cancellationToken);

    Task<MetricsSummaryReport> GetMetricsSummaryAsync(int? workspaceId, int days, CancellationToken cancellationToken);

    Task<OverwatchLogsReport> GetLogsAsync(string source, string? level, int tail, CancellationToken cancellationToken);

    BlockedEgressReport GetBlockedEgress(int? workspaceId, int? taskId, int tail);
}
