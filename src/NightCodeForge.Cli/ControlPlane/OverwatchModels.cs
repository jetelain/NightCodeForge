using System.Text.Json.Serialization;

namespace NightCodeForge.Cli.ControlPlane;

// ---- Queue DTOs ----

public sealed record QueueJobDto(
    [property: JsonPropertyName("jobId")] string JobId,
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskTitle")] string TaskTitle,
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("queueName")] string QueueName,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("enqueuedAtUtc")] DateTime EnqueuedAtUtc,
    [property: JsonPropertyName("ageSeconds")] long AgeSeconds);

public sealed record QueueSnapshotDto(
    [property: JsonPropertyName("capturedAtUtc")] DateTimeOffset CapturedAtUtc,
    [property: JsonPropertyName("urgent")] IReadOnlyList<QueueJobDto> Urgent,
    [property: JsonPropertyName("codeReview")] IReadOnlyList<QueueJobDto> CodeReview,
    [property: JsonPropertyName("implementation")] IReadOnlyList<QueueJobDto> Implementation,
    [property: JsonPropertyName("taskReview")] IReadOnlyList<QueueJobDto> TaskReview,
    [property: JsonPropertyName("legacy")] IReadOnlyList<QueueJobDto> Legacy,
    [property: JsonPropertyName("utility")] IReadOnlyList<QueueJobDto> Utility,
    [property: JsonPropertyName("processing")] IReadOnlyList<QueueJobDto> Processing,
    [property: JsonPropertyName("failed")] IReadOnlyList<QueueJobDto> Failed);

public sealed record PromoteUrgentResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("jobId")] string? JobId,
    [property: JsonPropertyName("targetQueue")] string TargetQueue,
    [property: JsonPropertyName("alreadyUrgent")] bool AlreadyUrgent,
    [property: JsonPropertyName("message")] string Message);

public sealed record QueueReorderResponseDto(
    [property: JsonPropertyName("reorderedCount")] int ReorderedCount,
    [property: JsonPropertyName("skippedCount")] int SkippedCount,
    [property: JsonPropertyName("message")] string Message);

// ---- LLM Runtime DTOs ----

public sealed record LlmResidentModelDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("sizeVramBytes")] long SizeVramBytes,
    [property: JsonPropertyName("vramPercent")] double VramPercent,
    [property: JsonPropertyName("expiresAtUtc")] DateTimeOffset? ExpiresAtUtc,
    [property: JsonPropertyName("digest")] string? Digest);

public sealed record LlmFleetNodeDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("liveness")] string Liveness,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("latencyMs")] long? LatencyMs,
    [property: JsonPropertyName("gpuVendor")] string GpuVendor,
    [property: JsonPropertyName("hardwareHint")] string? HardwareHint,
    [property: JsonPropertyName("maxVramMb")] int? MaxVramMb,
    [property: JsonPropertyName("maxParallel")] int? MaxParallel,
    [property: JsonPropertyName("inFlightRequests")] int InFlightRequests,
    [property: JsonPropertyName("activeModel")] string? ActiveModel,
    [property: JsonPropertyName("contextAllocation")] string? ContextAllocation);

public sealed record LlmStatusDto(
    [property: JsonPropertyName("isConnected")] bool IsConnected,
    [property: JsonPropertyName("providerType")] string ProviderType,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("isRouterProxy")] bool IsRouterProxy,
    [property: JsonPropertyName("residentModels")] IReadOnlyList<LlmResidentModelDto> ResidentModels,
    [property: JsonPropertyName("nodes")] IReadOnlyList<LlmFleetNodeDto> Nodes,
    [property: JsonPropertyName("diagnosticWarning")] string? DiagnosticWarning);

public sealed record LlmModelEntryDto(
    [property: JsonPropertyName("modelId")] string ModelId,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("providerType")] string ProviderType,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("contextWindowTokens")] int? ContextWindowTokens,
    [property: JsonPropertyName("sizeBytes")] long? SizeBytes,
    [property: JsonPropertyName("supportsVision")] bool SupportsVision,
    [property: JsonPropertyName("supportsReasoning")] bool SupportsReasoning,
    [property: JsonPropertyName("supportsTools")] bool? SupportsTools,
    [property: JsonPropertyName("isAgentCompatible")] bool IsAgentCompatible,
    [property: JsonPropertyName("promptCostPerMillion")] decimal? PromptCostPerMillion,
    [property: JsonPropertyName("completionCostPerMillion")] decimal? CompletionCostPerMillion,
    [property: JsonPropertyName("cachedInputCostPerMillion")] decimal? CachedInputCostPerMillion);

public sealed record LlmModelsResponseDto(
    [property: JsonPropertyName("providerType")] string ProviderType,
    [property: JsonPropertyName("search")] string? Search,
    [property: JsonPropertyName("totalCount")] int TotalCount,
    [property: JsonPropertyName("models")] IReadOnlyList<LlmModelEntryDto> Models);

public sealed record LlmPreloadRequestDto(
    [property: JsonPropertyName("modelId")] string ModelId,
    [property: JsonPropertyName("contextTokens")] int? ContextTokens = null);

public sealed record LlmPreloadResponseDto(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("modelId")] string ModelId,
    [property: JsonPropertyName("selectedTarget")] string? SelectedTarget,
    [property: JsonPropertyName("contextTokens")] int? ContextTokens,
    [property: JsonPropertyName("numCtx")] int? NumCtx,
    [property: JsonPropertyName("keepAliveSeconds")] int? KeepAliveSeconds,
    [property: JsonPropertyName("loadAccepted")] bool? LoadAccepted,
    [property: JsonPropertyName("residencyConfirmed")] bool? ResidencyConfirmed,
    [property: JsonPropertyName("durationMs")] long? DurationMs,
    [property: JsonPropertyName("reason")] string? Reason);

// ---- Egress Telemetry DTOs ----

public sealed record BlockedEgressEntryDto(
    [property: JsonPropertyName("entryId")] string EntryId,
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("destinationHost")] string DestinationHost,
    [property: JsonPropertyName("port")] int? Port,
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("sidecarContainerName")] string? SidecarContainerName);

public sealed record BlockedEgressResponseDto(
    [property: JsonPropertyName("egressEnabled")] bool EgressEnabled,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("tail")] int Tail,
    [property: JsonPropertyName("entries")] IReadOnlyList<BlockedEgressEntryDto> Entries);

// ---- Workflow DTOs ----

public sealed record WorkflowStageDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("order")] int Order,
    [property: JsonPropertyName("queueTier")] string QueueTier,
    [property: JsonPropertyName("defaultAgentProfileId")] string? DefaultAgentProfileId);

public sealed record WorkflowDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("icon")] string Icon,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("stages")] IReadOnlyList<WorkflowStageDto> Stages);

public sealed record WorkflowsResponseDto(
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("workflows")] IReadOnlyList<WorkflowDto> Workflows);

// ---- Friction, Metrics, Logs & Event DTOs ----

public sealed record TranscriptFrictionEntryDto(
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("stageId")] string? StageId,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("totalTurns")] int TotalTurns,
    [property: JsonPropertyName("bashErrors")] int BashErrors,
    [property: JsonPropertyName("editFailures")] int EditFailures,
    [property: JsonPropertyName("toolErrors")] int ToolErrors,
    [property: JsonPropertyName("compilerErrors")] int CompilerErrors,
    [property: JsonPropertyName("testFailures")] int TestFailures,
    [property: JsonPropertyName("compactionEvents")] int CompactionEvents,
    [property: JsonPropertyName("historyRewrites")] int HistoryRewrites,
    [property: JsonPropertyName("repeatedLoopCount")] int RepeatedLoopCount,
    [property: JsonPropertyName("malformedOrTruncatedToolCount")] int MalformedOrTruncatedToolCount,
    [property: JsonPropertyName("frictionCategories")] IReadOnlyList<string> FrictionCategories,
    [property: JsonPropertyName("frictionPoints")] IReadOnlyList<string> FrictionPoints);

public sealed record TaskFrictionDigestDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("taskTitle")] string TaskTitle,
    [property: JsonPropertyName("transcriptCount")] int TranscriptCount,
    [property: JsonPropertyName("totalBashErrors")] int TotalBashErrors,
    [property: JsonPropertyName("totalEditFailures")] int TotalEditFailures,
    [property: JsonPropertyName("totalToolErrors")] int TotalToolErrors,
    [property: JsonPropertyName("totalCompilerErrors")] int TotalCompilerErrors,
    [property: JsonPropertyName("totalTestFailures")] int TotalTestFailures,
    [property: JsonPropertyName("totalRepeatedLoops")] int TotalRepeatedLoops,
    [property: JsonPropertyName("totalMalformedOrTruncatedToolCalls")] int TotalMalformedOrTruncatedToolCalls,
    [property: JsonPropertyName("totalCompactionEvents")] int TotalCompactionEvents,
    [property: JsonPropertyName("topFrictionCategories")] IReadOnlyList<string> TopFrictionCategories,
    [property: JsonPropertyName("affectedStages")] IReadOnlyList<string> AffectedStages,
    [property: JsonPropertyName("transcripts")] IReadOnlyList<TranscriptFrictionEntryDto> Transcripts);

public sealed record TaskShowWithFrictionDto(
    [property: JsonPropertyName("task")] TaskDetailDto Task,
    [property: JsonPropertyName("friction")] TaskFrictionDigestDto Friction);

public sealed record CurrencyCostSummaryDto(
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("totalCost")] double TotalCost,
    [property: JsonPropertyName("totalActualCloudCost")] double TotalActualCloudCost,
    [property: JsonPropertyName("totalElectricityCost")] double TotalElectricityCost,
    [property: JsonPropertyName("totalCloudSavings")] double TotalCloudSavings);

public sealed record StageFailureCountDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("failureCount")] int FailureCount);

public sealed record RetryHotspotDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("taskTitle")] string TaskTitle,
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("attemptCount")] int AttemptCount,
    [property: JsonPropertyName("failureCount")] int FailureCount);

public sealed record MetricsSummaryDto(
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("days")] int Days,
    [property: JsonPropertyName("windowStartUtc")] DateTimeOffset WindowStartUtc,
    [property: JsonPropertyName("windowEndUtc")] DateTimeOffset WindowEndUtc,
    [property: JsonPropertyName("totalTasksInWindow")] int TotalTasksInWindow,
    [property: JsonPropertyName("taskCountsByOutcome")] IReadOnlyDictionary<string, int> TaskCountsByOutcome,
    [property: JsonPropertyName("promptTokens")] long PromptTokens,
    [property: JsonPropertyName("cachedInputTokens")] long CachedInputTokens,
    [property: JsonPropertyName("completionTokens")] long CompletionTokens,
    [property: JsonPropertyName("costsByCurrency")] IReadOnlyList<CurrencyCostSummaryDto> CostsByCurrency,
    [property: JsonPropertyName("stageFailures")] IReadOnlyList<StageFailureCountDto> StageFailures,
    [property: JsonPropertyName("retryHotspots")] IReadOnlyList<RetryHotspotDto> RetryHotspots);

public sealed record OverwatchLogEntryDto(
    [property: JsonPropertyName("timestamp")] string? Timestamp,
    [property: JsonPropertyName("level")] string? Level,
    [property: JsonPropertyName("sourceContext")] string? SourceContext,
    [property: JsonPropertyName("message")] string Message);

public sealed record OverwatchLogsResponseDto(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("level")] string? Level,
    [property: JsonPropertyName("tail")] int Tail,
    [property: JsonPropertyName("logFileName")] string? LogFileName,
    [property: JsonPropertyName("totalMatchedCount")] int TotalMatchedCount,
    [property: JsonPropertyName("entries")] IReadOnlyList<OverwatchLogEntryDto> Entries);

public sealed record ControlPlaneWatchEventDto(
    [property: JsonPropertyName("eventType")] string EventType,
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("stageId")] string? StageId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("metadata")] IReadOnlyDictionary<string, string>? Metadata = null);

// ---- Granular Sandbox Helper DTOs ----

public sealed record SandboxEnvUpsertRequestDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("isSecret")] bool IsSecret,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("description")] string? Description = null);

public sealed record SandboxRefAddRequestDto(
    [property: JsonPropertyName("alias")] string Alias,
    [property: JsonPropertyName("hostPath")] string HostPath,
    [property: JsonPropertyName("description")] string? Description = null);

public sealed record SandboxActionResponseDto(
    [property: JsonPropertyName("succeeded")] bool Succeeded,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("message")] string Message);

public sealed record ConfigExportResultDto(
    [property: JsonPropertyName("exported")] bool Exported,
    [property: JsonPropertyName("path")] string Path);
