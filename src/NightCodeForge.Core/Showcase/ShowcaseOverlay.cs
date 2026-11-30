using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Showcase;

/// <summary>
/// Versioned JSON overlay (<c>showcase-overlay.json</c>) used to hydrate in-memory telemetry,
/// gateway topology, worker status, and dev-queue supplements in showcase mode.
/// </summary>
public sealed record ShowcaseOverlay
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public IReadOnlyList<ShowcaseActiveTaskOverlay>? ActiveTasks { get; init; }
    public ShowcaseWorkerOverlay? Worker { get; init; }
    public IReadOnlyList<ShowcaseLlmCallOverlay>? ActiveLlmCalls { get; init; }
    public IReadOnlyList<ShowcaseLlmCallOverlay>? RecentLlmCalls { get; init; }
    public IReadOnlyList<ShowcaseShellCommandOverlay>? ActiveShellCommands { get; init; }
    public IReadOnlyList<ShowcaseShellCommandOverlay>? RecentShellCommands { get; init; }
    public ShowcaseModelPreloadOverlay? LatestModelPreload { get; init; }
    public ShowcaseGatewayOverlay? Gateway { get; init; }
    public ShowcaseDevQueueOverlay? DevQueue { get; init; }
}

public sealed record ShowcaseActiveTaskOverlay
{
    public int TaskId { get; init; }
    public string TaskTitle { get; init; } = string.Empty;
    public string CurrentStageId { get; init; } = "Executing";
    public int Priority { get; init; } = TaskPriority.Normal;
    public string QueueType { get; init; } = "default";
    public string? StartedAt { get; init; }
    public double? StartedAtOffsetSeconds { get; init; }
    public string HardwareTarget { get; init; } = "Local GPU";
}

public sealed record ShowcaseWorkerOverlay
{
    public int? ConfiguredWorkerCount { get; init; }
    public string? BranchName { get; init; }
    public string? Harness { get; init; }
    public string? Model { get; init; }
    public int? PendingQuestionCount { get; init; }
    public int? PendingReviewCount { get; init; }
    public string? HardwareTarget { get; init; }
}

public sealed record ShowcaseLlmCallOverlay
{
    public string CallId { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string TargetBackend { get; init; } = "Local";
    public string? StartTime { get; init; }
    public double? StartTimeOffsetSeconds { get; init; }
    public double DurationMs { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public double TokensPerSecond { get; init; }
    public string PromptPreview { get; init; } = string.Empty;
    public string? CompletionPreview { get; init; }
    public LlmCallStatus? Status { get; init; }
    public string? ErrorMessage { get; init; }
    public int ReasoningTokens { get; init; }
    public string? Endpoint { get; init; }
    public string? ThinkingEffort { get; init; }
    public int RetryAttempt { get; init; }
    public int MaxRetries { get; init; }
    public string? LastRetryReason { get; init; }
    public string? SessionId { get; init; }
    public int? TaskId { get; init; }
    public string? StageId { get; init; }

    /// <summary>
    /// Forward-compatible optional cost field for Step 12.47 pricing telemetry.
    /// </summary>
    public double? Cost { get; init; }

    /// <summary>
    /// Forward-compatible optional cached input token count for Step 12.47 prompt cache telemetry.
    /// </summary>
    public int? CachedInputTokens { get; init; }
}

public sealed record ShowcaseShellCommandOverlay
{
    public string CommandId { get; init; } = string.Empty;
    public string CommandLine { get; init; } = string.Empty;
    public string WorkingDirectory { get; init; } = string.Empty;
    public string? StartTime { get; init; }
    public double? StartTimeOffsetSeconds { get; init; }
    public double DurationMs { get; init; }
    public int? ExitCode { get; init; }
    public ShellCommandStatus? Status { get; init; }
    public string? OutputPreview { get; init; }
    public string? ErrorPreview { get; init; }
    public ContainerRecoveryStage RecoveryStage { get; init; } = ContainerRecoveryStage.None;
}

public sealed record ShowcaseModelPreloadOverlay
{
    public string Model { get; init; } = string.Empty;
    public string? SelectedTarget { get; init; }
    public bool Success { get; init; } = true;
    public int? NumCtx { get; init; }
    public int? KeepAliveSeconds { get; init; }
    public long? DurationMs { get; init; }
    public string? Reason { get; init; }
    public string? Timestamp { get; init; }
    public double? TimestampOffsetSeconds { get; init; }
    public bool IsActive { get; init; }
}

public sealed record ShowcaseGatewayOverlay
{
    public LlmProviderType? ProviderType { get; init; }
    public bool IsConnected { get; init; } = true;
    public string? BaseUrl { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<ShowcaseFleetTargetOverlay>? FleetTargets { get; init; }
    public IReadOnlyList<ShowcaseResidentModelOverlay>? ResidentModels { get; init; }
}

public sealed record ShowcaseFleetTargetOverlay
{
    public string Name { get; init; } = string.Empty;
    public string? Url { get; init; }
    public bool Enabled { get; init; } = true;
    public string Liveness { get; init; } = FleetLiveness.Online;
    public long? LatencyMs { get; init; }
    public ShowcaseFleetTargetHardwareOverlay? Hardware { get; init; }
    public ShowcaseFleetTargetExecutionOverlay? Execution { get; init; }
}

public sealed record ShowcaseFleetTargetHardwareOverlay
{
    public string? HardwareHint { get; init; }
    public string GpuVendor { get; init; } = FleetTargetHardware.UnknownGpuVendor;
    public IReadOnlyList<string>? Devices { get; init; }
    public int? MaxVramMB { get; init; }
    public int? MaxParallel { get; init; }
    public double? SpeedFactor { get; init; }
}

public sealed record ShowcaseFleetTargetExecutionOverlay
{
    public int InFlightRequests { get; init; }
    public string? ActiveModel { get; init; }
    public string? ContextAllocation { get; init; }
}

public sealed record ShowcaseResidentModelOverlay
{
    public string Name { get; init; } = string.Empty;
    public string? Model { get; init; }
    public long Size { get; init; }
    public long SizeVram { get; init; }
    public string? ExpiresAt { get; init; }
    public double? ExpiresAtOffsetSeconds { get; init; }
    public string? Digest { get; init; }
}

public sealed record ShowcaseDevQueueOverlay
{
    public IReadOnlyList<ShowcaseProcessingJobOverlay>? ProcessingJobs { get; init; }
    public IReadOnlyList<ShowcaseActiveLockOverlay>? ActiveLocks { get; init; }
}

public sealed record ShowcaseProcessingJobOverlay
{
    public string JobId { get; init; } = string.Empty;
    public string QueueName { get; init; } = "processing";
    public int TaskId { get; init; }
    public string TaskTitle { get; init; } = string.Empty;
    public string StageId { get; init; } = "Processing";
    public string? StartedAt { get; init; }
    public double? StartedAtOffsetSeconds { get; init; }
    public string Status { get; init; } = "Running";
    public int Priority { get; init; } = TaskPriority.Normal;
}

public sealed record ShowcaseActiveLockOverlay
{
    public int WorkspaceId { get; init; }
    public int? TaskId { get; init; }
    public string LockType { get; init; } = WorkspaceLockTypes.TaskExclusive;
    public string? AcquiredAt { get; init; }
    public double? AcquiredAtOffsetSeconds { get; init; }
    public double? DurationHeldSeconds { get; init; }
}

/// <summary>
/// Exposes active showcase host state and loaded overlay metadata to services.
/// </summary>
public interface IShowcaseOverlayProvider
{
    bool IsShowcaseEnabled { get; }
    string? ShowcaseDirectory { get; }
    string? OverlayPath { get; }
    ShowcaseOverlay? CurrentOverlay { get; }
}

/// <summary>
/// Immutable implementation of <see cref="IShowcaseOverlayProvider"/> initialized at startup.
/// </summary>
public sealed class ShowcaseOverlayProvider : IShowcaseOverlayProvider
{
    public ShowcaseOverlayProvider(
        bool isShowcaseEnabled,
        string? showcaseDirectory,
        string? overlayPath,
        ShowcaseOverlay? currentOverlay)
    {
        IsShowcaseEnabled = isShowcaseEnabled;
        ShowcaseDirectory = showcaseDirectory;
        OverlayPath = overlayPath;
        CurrentOverlay = currentOverlay;
    }

    public static ShowcaseOverlayProvider Disabled { get; } = new(false, null, null, null);

    public bool IsShowcaseEnabled { get; }
    public string? ShowcaseDirectory { get; }
    public string? OverlayPath { get; }
    public ShowcaseOverlay? CurrentOverlay { get; }
}

/// <summary>
/// Loads and validates <c>showcase-overlay.json</c> files.
/// </summary>
public static class ShowcaseOverlayLoader
{
    public static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>
    /// Loads the overlay from <paramref name="overlayPath"/> when present, returning <c>null</c>
    /// if the path is omitted or the file does not exist. Throws <see cref="InvalidDataException"/>
    /// on malformed JSON or unsupported schema versions.
    /// </summary>
    public static ShowcaseOverlay? LoadIfExists(string? overlayPath)
    {
        if (string.IsNullOrWhiteSpace(overlayPath) || !File.Exists(overlayPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(overlayPath);
            var overlay = JsonSerializer.Deserialize<ShowcaseOverlay>(json, SerializerOptions)
                ?? throw new InvalidDataException($"Showcase overlay file '{overlayPath}' deserialized to null.");

            if (overlay.SchemaVersion <= 0 || overlay.SchemaVersion > ShowcaseOverlay.CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"Unsupported showcase overlay schemaVersion {overlay.SchemaVersion} in '{overlayPath}'. Expected 1..{ShowcaseOverlay.CurrentSchemaVersion}.");
            }

            return overlay;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed showcase overlay JSON in '{overlayPath}': {ex.Message}", ex);
        }
    }
}
