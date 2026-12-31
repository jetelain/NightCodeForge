using System.Text.Json.Serialization;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Canonical JSON error envelope returned across all <c>/api/v1/*</c> error responses.
/// </summary>
public sealed record ControlPlaneErrorResponse(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("code")] string Code);

public sealed record ControlPlaneStatusResponse(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("listeningUrl")] string ListeningUrl,
    [property: JsonPropertyName("ownershipState")] string OwnershipState,
    [property: JsonPropertyName("operationsPaused")] bool OperationsPaused,
    [property: JsonPropertyName("airGappedMode")] bool AirGappedMode,
    [property: JsonPropertyName("activeWorkerCount")] int ActiveWorkerCount,
    [property: JsonPropertyName("hangfireAvailable")] bool HangfireAvailable,
    [property: JsonPropertyName("queues")] IReadOnlyList<ControlPlaneQueueTierDto> Queues,
    [property: JsonPropertyName("statusCounts")] IReadOnlyDictionary<string, int> StatusCounts,
    [property: JsonPropertyName("internalCounts")] IReadOnlyDictionary<string, int> InternalCounts,
    [property: JsonPropertyName("inFlightCount")] int InFlightCount,
    [property: JsonPropertyName("waitingForHumanCount")] int WaitingForHumanCount,
    [property: JsonPropertyName("inFlightTasks")] IReadOnlyList<ControlPlaneCompactTaskDto> InFlightTasks,
    [property: JsonPropertyName("failedTasks")] IReadOnlyList<ControlPlaneCompactTaskDto> FailedTasks,
    [property: JsonPropertyName("waitingForHumanTasks")] IReadOnlyList<ControlPlaneCompactTaskDto> WaitingForHumanTasks);

public sealed record ControlPlaneQueueTierDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("enqueued")] long Enqueued,
    [property: JsonPropertyName("processing")] long Processing,
    [property: JsonPropertyName("scheduled")] long Scheduled);

public sealed record ControlPlaneCompactTaskDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("workspaceName")] string WorkspaceName,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("currentStageId")] string CurrentStageId,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt);

public sealed record ControlPlaneWorkspacesResponse(
    [property: JsonPropertyName("workspaces")] IReadOnlyList<ControlPlaneWorkspaceSummaryDto> Workspaces);

public sealed record ControlPlaneWorkspaceSummaryDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("emoji")] string? Emoji,
    [property: JsonPropertyName("colorCode")] string? ColorCode,
    [property: JsonPropertyName("repositoryPath")] string RepositoryPath,
    [property: JsonPropertyName("defaultBaseBranch")] string DefaultBaseBranch,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("defaultWorkflowId")] int? DefaultWorkflowId,
    [property: JsonPropertyName("statusCounts")] IReadOnlyDictionary<string, int> StatusCounts,
    [property: JsonPropertyName("inFlightCount")] int InFlightCount,
    [property: JsonPropertyName("pendingReviewTaskCount")] int PendingReviewTaskCount,
    [property: JsonPropertyName("waitingForHumanTaskCount")] int WaitingForHumanTaskCount);

public sealed record ControlPlaneWorkspaceDetailDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("uid")] Guid Uid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("emoji")] string? Emoji,
    [property: JsonPropertyName("colorCode")] string? ColorCode,
    [property: JsonPropertyName("repositoryPath")] string RepositoryPath,
    [property: JsonPropertyName("defaultBaseBranch")] string DefaultBaseBranch,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("containerImage")] string? ContainerImage,
    [property: JsonPropertyName("containerName")] string? ContainerName,
    [property: JsonPropertyName("ext4MirrorPath")] string? Ext4MirrorPath,
    [property: JsonPropertyName("wslDistribution")] string? WslDistribution,
    [property: JsonPropertyName("buildTimeoutSeconds")] int? BuildTimeoutSeconds,
    [property: JsonPropertyName("testTimeoutSeconds")] int? TestTimeoutSeconds,
    [property: JsonPropertyName("defaultWorkflowId")] int? DefaultWorkflowId,
    [property: JsonPropertyName("globalSkillsInjectionMode")] string GlobalSkillsInjectionMode,
    [property: JsonPropertyName("gitHub")] ControlPlaneWorkspaceGitHubSummaryDto GitHub,
    [property: JsonPropertyName("statusCounts")] IReadOnlyDictionary<string, int> StatusCounts,
    [property: JsonPropertyName("internalCounts")] IReadOnlyDictionary<string, int> InternalCounts,
    [property: JsonPropertyName("inFlightCount")] int InFlightCount,
    [property: JsonPropertyName("pendingReviewTaskCount")] int PendingReviewTaskCount,
    [property: JsonPropertyName("waitingForHumanTaskCount")] int WaitingForHumanTaskCount,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt);

public sealed record ControlPlaneWorkspaceGitHubSummaryDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("repositoryOwner")] string? RepositoryOwner,
    [property: JsonPropertyName("repositoryName")] string? RepositoryName,
    [property: JsonPropertyName("issueTriageEnabled")] bool IssueTriageEnabled,
    [property: JsonPropertyName("pullRequestDeliveryEnabled")] bool PullRequestDeliveryEnabled,
    [property: JsonPropertyName("taskMirroringEnabled")] bool TaskMirroringEnabled,
    [property: JsonPropertyName("pollingIntervalMinutes")] int PollingIntervalMinutes);

public sealed record ControlPlaneTasksResponse(
    [property: JsonPropertyName("tasks")] IReadOnlyList<ControlPlaneTaskSummaryDto> Tasks,
    [property: JsonPropertyName("totalCount")] int TotalCount,
    [property: JsonPropertyName("limit")] int Limit);

public sealed record ControlPlaneTaskSummaryDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("parentTaskId")] int? ParentTaskId,
    [property: JsonPropertyName("workflowCode")] string? WorkflowCode,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("hasExecutionRun")] bool HasExecutionRun,
    [property: JsonPropertyName("currentStageId")] string CurrentStageId,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("mergeMode")] string MergeMode,
    [property: JsonPropertyName("difficulty")] string Difficulty,
    [property: JsonPropertyName("workflowId")] int? WorkflowId,
    [property: JsonPropertyName("baseBranch")] string BaseBranch,
    [property: JsonPropertyName("featureBranch")] string FeatureBranch,
    [property: JsonPropertyName("isWaitingForHuman")] bool IsWaitingForHuman,
    [property: JsonPropertyName("retryCount")] int RetryCount,
    [property: JsonPropertyName("dependsOn")] IReadOnlyList<int> DependsOn,
    [property: JsonPropertyName("blockedByTaskIds")] IReadOnlyList<int> BlockedByTaskIds,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt);

public sealed record ControlPlaneTaskDetailDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("workspaceName")] string? WorkspaceName,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("taskMarkdownPath")] string? TaskMarkdownPath,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("parentTaskId")] int? ParentTaskId,
    [property: JsonPropertyName("childTaskIds")] IReadOnlyList<int> ChildTaskIds,
    [property: JsonPropertyName("childStatusCounts")] IReadOnlyDictionary<string, int> ChildStatusCounts,
    [property: JsonPropertyName("blockingChildCount")] int BlockingChildCount,
    [property: JsonPropertyName("workflowId")] int? WorkflowId,
    [property: JsonPropertyName("workflowCode")] string? WorkflowCode,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("hasExecutionRun")] bool HasExecutionRun,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("mergeMode")] string MergeMode,
    [property: JsonPropertyName("difficulty")] string Difficulty,
    [property: JsonPropertyName("currentStageId")] string CurrentStageId,
    [property: JsonPropertyName("baseBranch")] string BaseBranch,
    [property: JsonPropertyName("featureBranch")] string FeatureBranch,
    [property: JsonPropertyName("squashCommitSha")] string? SquashCommitSha,
    [property: JsonPropertyName("isWaitingForHuman")] bool IsWaitingForHuman,
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("dependsOn")] IReadOnlyList<int> DependsOn,
    [property: JsonPropertyName("dependentTaskIds")] IReadOnlyList<int> DependentTaskIds,
    [property: JsonPropertyName("blockedByTaskIds")] IReadOnlyList<int> BlockedByTaskIds,
    [property: JsonPropertyName("stageExecutions")] IReadOnlyList<ControlPlaneStageExecutionDto> StageExecutions,
    [property: JsonPropertyName("qualityGateMetrics")] ControlPlaneQualityGateMetricsDto QualityGateMetrics,
    [property: JsonPropertyName("retries")] ControlPlaneRetryCountersDto Retries,
    [property: JsonPropertyName("recentCompilerErrors")] IReadOnlyList<string> RecentCompilerErrors,
    [property: JsonPropertyName("recentDiagnosticErrors")] IReadOnlyList<string> RecentDiagnosticErrors,
    [property: JsonPropertyName("questions")] IReadOnlyList<ControlPlaneQuestionDto> Questions,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt);

public sealed record ControlPlaneStageExecutionDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("stageKind")] string StageKind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("harnessId")] string HarnessId,
    [property: JsonPropertyName("modelName")] string ModelName,
    [property: JsonPropertyName("startedAt")] DateTime StartedAt,
    [property: JsonPropertyName("completedAt")] DateTime? CompletedAt,
    [property: JsonPropertyName("durationMs")] int DurationMs,
    [property: JsonPropertyName("promptTokens")] int PromptTokens,
    [property: JsonPropertyName("cachedInputTokens")] int? CachedInputTokens,
    [property: JsonPropertyName("completionTokens")] int CompletionTokens,
    [property: JsonPropertyName("totalTokens")] int TotalTokens,
    [property: JsonPropertyName("cost")] double? Cost,
    [property: JsonPropertyName("cloudSavings")] double? CloudSavings,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("targetRouting")] string? TargetRouting);

public sealed record ControlPlaneQualityGateMetricsDto(
    [property: JsonPropertyName("coverage")] ControlPlaneCoverageMetricsDto Coverage,
    [property: JsonPropertyName("tests")] ControlPlaneTestMetricsDto Tests,
    [property: JsonPropertyName("warnings")] ControlPlaneWarningMetricsDto Warnings,
    [property: JsonPropertyName("sast")] ControlPlaneSastMetricsDto Sast,
    [property: JsonPropertyName("failureReasons")] ControlPlaneFailureReasonsDto FailureReasons);

public sealed record ControlPlaneCoverageMetricsDto(
    [property: JsonPropertyName("baselineLineRate")] double? BaselineLineRate,
    [property: JsonPropertyName("currentLineRate")] double? CurrentLineRate,
    [property: JsonPropertyName("delta")] double? Delta,
    [property: JsonPropertyName("baselinePercent")] double BaselinePercent,
    [property: JsonPropertyName("currentPercent")] double CurrentPercent,
    [property: JsonPropertyName("deltaPercent")] double DeltaPercent);

public sealed record ControlPlaneTestMetricsDto(
    [property: JsonPropertyName("baselineTotal")] int? BaselineTotal,
    [property: JsonPropertyName("currentTotal")] int CurrentTotal,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("durationMs")] int DurationMs);

public sealed record ControlPlaneWarningMetricsDto(
    [property: JsonPropertyName("baseline")] int Baseline,
    [property: JsonPropertyName("current")] int Current,
    [property: JsonPropertyName("delta")] int Delta);

public sealed record ControlPlaneSastMetricsDto(
    [property: JsonPropertyName("gateStatus")] string? GateStatus,
    [property: JsonPropertyName("findingsSummary")] string? FindingsSummary,
    [property: JsonPropertyName("overallStatus")] string OverallStatus,
    [property: JsonPropertyName("blockingCount")] int BlockingCount,
    [property: JsonPropertyName("advisoryCount")] int AdvisoryCount);

public sealed record ControlPlaneFailureReasonsDto(
    [property: JsonPropertyName("coverage")] string? Coverage,
    [property: JsonPropertyName("test")] string? Test,
    [property: JsonPropertyName("build")] string? Build,
    [property: JsonPropertyName("format")] string? Format,
    [property: JsonPropertyName("sast")] string? Sast,
    [property: JsonPropertyName("ratchet")] string? Ratchet);

public sealed record ControlPlaneRetryCountersDto(
    [property: JsonPropertyName("workflowRetryCount")] int WorkflowRetryCount,
    [property: JsonPropertyName("maxRetries")] int? MaxRetries,
    [property: JsonPropertyName("stageRetries")] IReadOnlyDictionary<string, int> StageRetries);

public sealed record ControlPlaneQuestionDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("options")] IReadOnlyList<string> Options,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("answer")] string? Answer,
    [property: JsonPropertyName("askedAt")] DateTime AskedAt,
    [property: JsonPropertyName("answeredAt")] DateTime? AnsweredAt);

public sealed record ControlPlaneTaskLogsResponse(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("logs")] IReadOnlyList<ControlPlaneExecutionLogDto> Logs,
    [property: JsonPropertyName("totalMatching")] int TotalMatching,
    [property: JsonPropertyName("stageOutputs")] IReadOnlyList<ControlPlaneStageOutputDto> StageOutputs);

public sealed record ControlPlaneExecutionLogDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("stageId")] string? StageId,
    [property: JsonPropertyName("timestamp")] DateTime Timestamp,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("payloadJson")] string? PayloadJson);

public sealed record ControlPlaneStageOutputDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("commands")] IReadOnlyList<string> Commands,
    [property: JsonPropertyName("output")] string? Output,
    [property: JsonPropertyName("truncated")] bool Truncated);

public sealed record ControlPlaneTaskDiffResponse(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("provenance")] string Provenance,
    [property: JsonPropertyName("baseBranch")] string BaseBranch,
    [property: JsonPropertyName("squashCommitSha")] string? SquashCommitSha,
    [property: JsonPropertyName("totalAdditions")] int TotalAdditions,
    [property: JsonPropertyName("totalDeletions")] int TotalDeletions,
    [property: JsonPropertyName("files")] IReadOnlyList<ControlPlaneDiffFileDto> Files);

public sealed record ControlPlaneDiffFileDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("changeType")] string ChangeType,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions,
    [property: JsonPropertyName("oldContent")] string OldContent,
    [property: JsonPropertyName("newContent")] string NewContent);

public sealed record ControlPlaneTaskConversationsResponse(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("conversations")] IReadOnlyList<ControlPlaneConversationDto> Conversations);

public sealed record ControlPlaneConversationDto(
    [property: JsonPropertyName("conversationId")] int ConversationId,
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("stageKind")] string StageKind,
    [property: JsonPropertyName("attemptIndex")] int AttemptIndex,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("modelName")] string? ModelName,
    [property: JsonPropertyName("harnessId")] string? HarnessId,
    [property: JsonPropertyName("startedAt")] DateTime StartedAt,
    [property: JsonPropertyName("completedAt")] DateTime? CompletedAt,
    [property: JsonPropertyName("inputTokens")] int? InputTokens,
    [property: JsonPropertyName("outputTokens")] int? OutputTokens,
    [property: JsonPropertyName("cachedInputTokens")] int? CachedInputTokens,
    [property: JsonPropertyName("turns")] IReadOnlyList<ControlPlaneConversationTurnDto> Turns,
    [property: JsonPropertyName("totalTurns")] int TotalTurns);

public sealed record ControlPlaneConversationTurnDto(
    [property: JsonPropertyName("turnIndex")] int TurnIndex,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("timestamp")] DateTime Timestamp,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("toolName")] string? ToolName,
    [property: JsonPropertyName("toolArguments")] string? ToolArguments,
    [property: JsonPropertyName("toolResult")] string? ToolResult,
    [property: JsonPropertyName("durationMs")] long? DurationMs,
    [property: JsonPropertyName("isError")] bool IsError,
    [property: JsonPropertyName("truncated")] bool Truncated);

public sealed record ControlPlaneDoctorResponse(
    [property: JsonPropertyName("scopeKind")] string ScopeKind,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("isHealthy")] bool IsHealthy,
    [property: JsonPropertyName("checks")] IReadOnlyList<ControlPlaneDoctorCheckDto> Checks);

public sealed record ControlPlaneDoctorCheckDto(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("diagnosticOutput")] string? DiagnosticOutput,
    [property: JsonPropertyName("remediationHint")] string? RemediationHint);
