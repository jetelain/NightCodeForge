namespace NightCodeForge.Core.Overwatch;

/// <summary>
/// Shared constants for Step 12.68E overwatch control-plane services, allowlists, and SSE event streams.
/// </summary>
public static class OverwatchConstants
{
    // ---- Log Tailing Allowlist & Bounds ----
    public const string LogSourceApp = "app";
    public const string LogSourceHangfire = "hangfire";
    public const string HangfireSourceContextToken = "Hangfire";
    public const int DefaultLogTail = 100;
    public const int MaxLogTail = 1000;
    public const string LogFilePrefix = "nightcodeforge-";
    public const string LogFileExtension = ".log";
    public const string LogFileSearchPattern = "nightcodeforge-*.log";

    public static readonly IReadOnlyList<string> AllowedLogSources =
    [
        LogSourceApp,
        LogSourceHangfire
    ];

    // ---- Metrics Bounds ----
    public const int DefaultMetricsDays = 7;
    public const int MaxMetricsDays = 90;
    public const int MaxRetryHotspots = 20;

    // ---- Blocked Egress Bounds ----
    public const int DefaultBlockedEgressTail = 50;
    public const int MaxBlockedEgressTail = 200;

    // ---- Event Stream ----
    public const int DefaultEventChannelCapacity = 256;

    // ---- mdfetch-safety Immutable Cloud Metadata Deny Endpoints ----
    public static readonly IReadOnlyList<string> HardcodedMetadataDenyEndpoints =
    [
        "169.254.169.254",
        "100.100.100.200",
        "fd00:ec2::254"
    ];

    // ---- Queue Buckets ----
    public const string QueueBucketUrgent = "urgent";
    public const string QueueBucketCodeReview = "codeReview";
    public const string QueueBucketImplementation = "implementation";
    public const string QueueBucketTaskReview = "taskReview";
    public const string QueueBucketLegacy = "legacy";
    public const string QueueBucketUtility = "utility";
    public const string QueueBucketProcessing = "processing";
    public const string QueueBucketFailed = "failed";
}

/// <summary>
/// Canonical event type identifiers emitted by <see cref="IControlPlaneEventStreamService"/>.
/// </summary>
public static class ControlPlaneEventTypes
{
    public const string TaskStatusChanged = "task_status_changed";
    public const string StageStarted = "stage_started";
    public const string StageCompleted = "stage_completed";
    public const string StageFailed = "stage_failed";
    public const string WaitingForHuman = "waiting_for_human";
    public const string EgressBlocked = "egress_blocked";
    public const string ConcurrencyChanged = "concurrency_changed";
    public const string OperationsPaused = "operations_paused";
    public const string QueueChanged = "queue_changed";

    public static readonly IReadOnlyList<string> All =
    [
        TaskStatusChanged,
        StageStarted,
        StageCompleted,
        StageFailed,
        WaitingForHuman,
        EgressBlocked,
        ConcurrencyChanged,
        OperationsPaused,
        QueueChanged
    ];
}
