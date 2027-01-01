using System.Text.Json.Serialization;

namespace NightCodeForge.Cli.ControlPlane;

public sealed record ControlPlaneErrorDto(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("file")] string? File = null,
    [property: JsonPropertyName("details")] string? Details = null,
    [property: JsonPropertyName("hasExecutionRun")] bool? HasExecutionRun = null,
    [property: JsonPropertyName("hasOpenPullRequest")] bool? HasOpenPullRequest = null,
    [property: JsonPropertyName("dependentTaskIds")] IReadOnlyList<int>? DependentTaskIds = null);

public sealed record StatusResponseDto(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("listeningUrl")] string ListeningUrl,
    [property: JsonPropertyName("ownershipState")] string OwnershipState,
    [property: JsonPropertyName("operationsPaused")] bool OperationsPaused,
    [property: JsonPropertyName("airGappedMode")] bool AirGappedMode,
    [property: JsonPropertyName("activeWorkerCount")] int ActiveWorkerCount,
    [property: JsonPropertyName("hangfireAvailable")] bool HangfireAvailable,
    [property: JsonPropertyName("queues")] IReadOnlyList<QueueTierDto> Queues,
    [property: JsonPropertyName("statusCounts")] IReadOnlyDictionary<string, int> StatusCounts,
    [property: JsonPropertyName("internalCounts")] IReadOnlyDictionary<string, int> InternalCounts,
    [property: JsonPropertyName("inFlightCount")] int InFlightCount,
    [property: JsonPropertyName("waitingForHumanCount")] int WaitingForHumanCount,
    [property: JsonPropertyName("inFlightTasks")] IReadOnlyList<CompactTaskDto> InFlightTasks,
    [property: JsonPropertyName("failedTasks")] IReadOnlyList<CompactTaskDto> FailedTasks,
    [property: JsonPropertyName("waitingForHumanTasks")] IReadOnlyList<CompactTaskDto> WaitingForHumanTasks);

public sealed record QueueTierDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("enqueued")] long Enqueued,
    [property: JsonPropertyName("processing")] long Processing,
    [property: JsonPropertyName("scheduled")] long Scheduled);

public sealed record CompactTaskDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("workspaceName")] string WorkspaceName,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("currentStageId")] string CurrentStageId,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt);

public sealed record WorkspacesResponseDto(
    [property: JsonPropertyName("workspaces")] IReadOnlyList<WorkspaceSummaryDto> Workspaces);

public sealed record WorkspaceVerificationSummaryDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("verifiedAtUtc")] DateTime? VerifiedAtUtc,
    [property: JsonPropertyName("verifiedCommitSha")] string? VerifiedCommitSha,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("isVerificationStale")] bool? IsVerificationStale = null);

public sealed record VerifyWorkspaceRequestDto(
    [property: JsonPropertyName("skipTests")] bool SkipTests = false,
    [property: JsonPropertyName("timeoutSeconds")] int? TimeoutSeconds = null);

public sealed record VerificationTestSummaryDto(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("allowNoTests")] bool AllowNoTests,
    [property: JsonPropertyName("usedFastCategoryFilter")] bool UsedFastCategoryFilter);

public sealed record VerificationPhaseDto(
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("exitCode")] int? ExitCode,
    [property: JsonPropertyName("durationMs")] long DurationMs,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("stdoutTail")] string? StdoutTail,
    [property: JsonPropertyName("stderrTail")] string? StderrTail);

public sealed record VerifyWorkspaceResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("workspaceName")] string WorkspaceName,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("verifiedAtUtc")] DateTime VerifiedAtUtc,
    [property: JsonPropertyName("baseBranch")] string? BaseBranch,
    [property: JsonPropertyName("verifiedCommitSha")] string? VerifiedCommitSha,
    [property: JsonPropertyName("containerImage")] string? ContainerImage,
    [property: JsonPropertyName("containerName")] string? ContainerName,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("skipTests")] bool SkipTests,
    [property: JsonPropertyName("totalDurationMs")] long TotalDurationMs,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("phases")] IReadOnlyList<VerificationPhaseDto> Phases,
    [property: JsonPropertyName("testSummary")] VerificationTestSummaryDto? TestSummary,
    [property: JsonPropertyName("remediationHints")] IReadOnlyList<string> RemediationHints);

public sealed record WorkspaceSummaryDto(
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
    [property: JsonPropertyName("waitingForHumanTaskCount")] int WaitingForHumanTaskCount,
    [property: JsonPropertyName("verification")] WorkspaceVerificationSummaryDto? Verification = null);

public sealed record WorkspaceDetailDto(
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
    [property: JsonPropertyName("gitHub")] WorkspaceGitHubSummaryDto GitHub,
    [property: JsonPropertyName("statusCounts")] IReadOnlyDictionary<string, int> StatusCounts,
    [property: JsonPropertyName("internalCounts")] IReadOnlyDictionary<string, int> InternalCounts,
    [property: JsonPropertyName("inFlightCount")] int InFlightCount,
    [property: JsonPropertyName("pendingReviewTaskCount")] int PendingReviewTaskCount,
    [property: JsonPropertyName("waitingForHumanTaskCount")] int WaitingForHumanTaskCount,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("verification")] WorkspaceVerificationSummaryDto? Verification = null);

public sealed record WorkspaceGitHubSummaryDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("repositoryOwner")] string? RepositoryOwner,
    [property: JsonPropertyName("repositoryName")] string? RepositoryName,
    [property: JsonPropertyName("issueTriageEnabled")] bool IssueTriageEnabled,
    [property: JsonPropertyName("pullRequestDeliveryEnabled")] bool PullRequestDeliveryEnabled,
    [property: JsonPropertyName("taskMirroringEnabled")] bool TaskMirroringEnabled,
    [property: JsonPropertyName("pollingIntervalMinutes")] int PollingIntervalMinutes);

public sealed record TasksResponseDto(
    [property: JsonPropertyName("tasks")] IReadOnlyList<TaskSummaryDto> Tasks,
    [property: JsonPropertyName("totalCount")] int TotalCount,
    [property: JsonPropertyName("limit")] int Limit);

public sealed record TaskSummaryDto(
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

public sealed record TaskDetailDto(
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
    [property: JsonPropertyName("stageExecutions")] IReadOnlyList<StageExecutionDto> StageExecutions,
    [property: JsonPropertyName("qualityGateMetrics")] QualityGateMetricsDto QualityGateMetrics,
    [property: JsonPropertyName("retries")] RetryCountersDto Retries,
    [property: JsonPropertyName("recentCompilerErrors")] IReadOnlyList<string> RecentCompilerErrors,
    [property: JsonPropertyName("recentDiagnosticErrors")] IReadOnlyList<string> RecentDiagnosticErrors,
    [property: JsonPropertyName("questions")] IReadOnlyList<QuestionDto> Questions,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt);

public sealed record StageExecutionDto(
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

public sealed record QualityGateMetricsDto(
    [property: JsonPropertyName("coverage")] CoverageMetricsDto Coverage,
    [property: JsonPropertyName("tests")] TestMetricsDto Tests,
    [property: JsonPropertyName("warnings")] WarningMetricsDto Warnings,
    [property: JsonPropertyName("sast")] SastMetricsDto Sast,
    [property: JsonPropertyName("failureReasons")] FailureReasonsDto FailureReasons);

public sealed record CoverageMetricsDto(
    [property: JsonPropertyName("baselineLineRate")] double? BaselineLineRate,
    [property: JsonPropertyName("currentLineRate")] double? CurrentLineRate,
    [property: JsonPropertyName("delta")] double? Delta,
    [property: JsonPropertyName("baselinePercent")] double BaselinePercent,
    [property: JsonPropertyName("currentPercent")] double CurrentPercent,
    [property: JsonPropertyName("deltaPercent")] double DeltaPercent);

public sealed record TestMetricsDto(
    [property: JsonPropertyName("baselineTotal")] int? BaselineTotal,
    [property: JsonPropertyName("currentTotal")] int CurrentTotal,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("durationMs")] int DurationMs);

public sealed record WarningMetricsDto(
    [property: JsonPropertyName("baseline")] int Baseline,
    [property: JsonPropertyName("current")] int Current,
    [property: JsonPropertyName("delta")] int Delta);

public sealed record SastMetricsDto(
    [property: JsonPropertyName("gateStatus")] string? GateStatus,
    [property: JsonPropertyName("findingsSummary")] string? FindingsSummary,
    [property: JsonPropertyName("overallStatus")] string OverallStatus,
    [property: JsonPropertyName("blockingCount")] int BlockingCount,
    [property: JsonPropertyName("advisoryCount")] int AdvisoryCount);

public sealed record FailureReasonsDto(
    [property: JsonPropertyName("coverage")] string? Coverage,
    [property: JsonPropertyName("test")] string? Test,
    [property: JsonPropertyName("build")] string? Build,
    [property: JsonPropertyName("format")] string? Format,
    [property: JsonPropertyName("sast")] string? Sast,
    [property: JsonPropertyName("ratchet")] string? Ratchet);

public sealed record RetryCountersDto(
    [property: JsonPropertyName("workflowRetryCount")] int WorkflowRetryCount,
    [property: JsonPropertyName("maxRetries")] int? MaxRetries,
    [property: JsonPropertyName("stageRetries")] IReadOnlyDictionary<string, int> StageRetries);

public sealed record QuestionDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("options")] IReadOnlyList<string> Options,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("answer")] string? Answer,
    [property: JsonPropertyName("askedAt")] DateTime AskedAt,
    [property: JsonPropertyName("answeredAt")] DateTime? AnsweredAt);

public sealed record TaskLogsResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("logs")] IReadOnlyList<ExecutionLogDto> Logs,
    [property: JsonPropertyName("totalMatching")] int TotalMatching,
    [property: JsonPropertyName("stageOutputs")] IReadOnlyList<StageOutputDto> StageOutputs);

public sealed record ExecutionLogDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("stageId")] string? StageId,
    [property: JsonPropertyName("timestamp")] DateTime Timestamp,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("payloadJson")] string? PayloadJson);

public sealed record StageOutputDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("commands")] IReadOnlyList<string> Commands,
    [property: JsonPropertyName("output")] string? Output,
    [property: JsonPropertyName("truncated")] bool Truncated);

public sealed record TaskDiffResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("provenance")] string Provenance,
    [property: JsonPropertyName("baseBranch")] string BaseBranch,
    [property: JsonPropertyName("squashCommitSha")] string? SquashCommitSha,
    [property: JsonPropertyName("totalAdditions")] int TotalAdditions,
    [property: JsonPropertyName("totalDeletions")] int TotalDeletions,
    [property: JsonPropertyName("files")] IReadOnlyList<DiffFileDto> Files);

public sealed record DiffFileDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("changeType")] string ChangeType,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions,
    [property: JsonPropertyName("oldContent")] string OldContent,
    [property: JsonPropertyName("newContent")] string NewContent);

public sealed record TaskConversationsResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("conversations")] IReadOnlyList<ConversationDto> Conversations);

public sealed record ConversationDto(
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
    [property: JsonPropertyName("turns")] IReadOnlyList<ConversationTurnDto> Turns,
    [property: JsonPropertyName("totalTurns")] int TotalTurns);

public sealed record ConversationTurnDto(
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

public sealed record DoctorResponseDto(
    [property: JsonPropertyName("scopeKind")] string ScopeKind,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("isHealthy")] bool IsHealthy,
    [property: JsonPropertyName("checks")] IReadOnlyList<DoctorCheckDto> Checks);

public sealed record DoctorCheckDto(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("diagnosticOutput")] string? DiagnosticOutput,
    [property: JsonPropertyName("remediationHint")] string? RemediationHint);

// ---- Step 12.68B Mutation Request / Response DTOs ----

public sealed record SyncTaskItemDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("markdownPath")] string MarkdownPath);

public sealed record SyncTasksResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("created")] IReadOnlyList<SyncTaskItemDto> Created,
    [property: JsonPropertyName("updated")] IReadOnlyList<SyncTaskItemDto> Updated,
    [property: JsonPropertyName("unchangedCount")] int UnchangedCount,
    [property: JsonPropertyName("writtenCount")] int WrittenCount);

public sealed record PromoteTaskRequestDto(
    [property: JsonPropertyName("priority")] int? Priority = null,
    [property: JsonPropertyName("mergeMode")] string? MergeMode = null,
    [property: JsonPropertyName("baseBranch")] string? BaseBranch = null,
    [property: JsonPropertyName("difficulty")] string? Difficulty = null);

public sealed record PromoteBatchRequestDto(
    [property: JsonPropertyName("taskIds")] IReadOnlyList<int>? TaskIds = null,
    [property: JsonPropertyName("allSuggested")] bool AllSuggested = false,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId = null,
    [property: JsonPropertyName("priority")] int? Priority = null,
    [property: JsonPropertyName("mergeMode")] string? MergeMode = null,
    [property: JsonPropertyName("baseBranch")] string? BaseBranch = null,
    [property: JsonPropertyName("difficulty")] string? Difficulty = null,
    [property: JsonPropertyName("dryRun")] bool DryRun = false);

public sealed record PromoteBatchItemDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record PromoteResponseDto(
    [property: JsonPropertyName("dryRun")] bool DryRun,
    [property: JsonPropertyName("promotedTaskIds")] IReadOnlyList<int> PromotedTaskIds,
    [property: JsonPropertyName("items")] IReadOnlyList<PromoteBatchItemDto> Items);

public sealed record ReasonRequestDto(
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record DemoteTaskRequestDto(
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("confirmDiscardWork")] bool ConfirmDiscardWork = false);

public sealed record DemoteTaskResponseDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("hadExecutionRun")] bool HadExecutionRun,
    [property: JsonPropertyName("discardedWork")] bool DiscardedWork,
    [property: JsonPropertyName("clearedPullRequestNumber")] int? ClearedPullRequestNumber,
    [property: JsonPropertyName("skippedQuestionCount")] int SkippedQuestionCount,
    [property: JsonPropertyName("dependentTaskIds")] IReadOnlyList<int> DependentTaskIds);

public sealed record AnswerEntryDto(
    [property: JsonPropertyName("questionId")] int QuestionId,
    [property: JsonPropertyName("answer")] string Answer);

public sealed record AnswerTaskRequestDto(
    [property: JsonPropertyName("answers")] IReadOnlyList<AnswerEntryDto> Answers);

public sealed record RequestChangesRequestDto(
    [property: JsonPropertyName("notes")] string Notes);

public sealed record ApproveTaskRequestDto(
    [property: JsonPropertyName("commitMessage")] string? CommitMessage = null);

public sealed record ApproveTaskResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("taskStatus")] string TaskStatus,
    [property: JsonPropertyName("commitSha")] string? CommitSha = null,
    [property: JsonPropertyName("pullRequestNumber")] int? PullRequestNumber = null,
    [property: JsonPropertyName("pullRequestUrl")] string? PullRequestUrl = null,
    [property: JsonPropertyName("conflictFiles")] IReadOnlyList<string>? ConflictFiles = null,
    [property: JsonPropertyName("message")] string? Message = null);

public sealed record RetryStageRequestDto(
    [property: JsonPropertyName("hint")] string? Hint = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("purgeGitLocks")] bool PurgeGitLocks = false,
    [property: JsonPropertyName("recreateContainer")] bool RecreateContainer = false,
    [property: JsonPropertyName("releaseSessionAffinity")] bool ReleaseSessionAffinity = true,
    [property: JsonPropertyName("resetRetryCounters")] bool ResetRetryCounters = true);

public sealed record RestartTaskRequestDto(
    [property: JsonPropertyName("hint")] string? Hint = null);

public sealed record TaskMutationResponseDto(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("message")] string Message);

public sealed record PurgeGitLocksRequestDto(
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId = null,
    [property: JsonPropertyName("taskId")] int? TaskId = null);

public sealed record PurgeGitLocksResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("removedLockPaths")] IReadOnlyList<string> RemovedLockPaths,
    [property: JsonPropertyName("inspectedPaths")] IReadOnlyList<string> InspectedPaths);

public sealed record RecreateContainerRequestDto(
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId = null,
    [property: JsonPropertyName("taskId")] int? TaskId = null,
    [property: JsonPropertyName("readOnly")] bool ReadOnly = false);

public sealed record RecreateContainerResponseDto(
    [property: JsonPropertyName("scopeKind")] string ScopeKind,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("taskId")] int? TaskId,
    [property: JsonPropertyName("containerName")] string? ContainerName,
    [property: JsonPropertyName("containerImage")] string? ContainerImage,
    [property: JsonPropertyName("isContainerRunning")] bool? IsContainerRunning,
    [property: JsonPropertyName("driftDescription")] string? DriftDescription);

public sealed record PruneStackImagesRequestDto(
    [property: JsonPropertyName("dryRun")] bool DryRun);

public sealed record StackImageEntryDto(
    [property: JsonPropertyName("imageTag")] string ImageTag,
    [property: JsonPropertyName("imageId")] string ImageId,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("createdAt")] string? CreatedAt,
    [property: JsonPropertyName("isReferencedByContainer")] bool IsReferencedByContainer,
    [property: JsonPropertyName("isProtectedTarget")] bool IsProtectedTarget,
    [property: JsonPropertyName("protectionReason")] string? ProtectionReason);

public sealed record PruneStackImagesResponseDto(
    [property: JsonPropertyName("dryRun")] bool DryRun,
    [property: JsonPropertyName("totalStackImages")] int TotalStackImages,
    [property: JsonPropertyName("keptCount")] int KeptCount,
    [property: JsonPropertyName("candidateCount")] int CandidateCount,
    [property: JsonPropertyName("removedCount")] int RemovedCount,
    [property: JsonPropertyName("reclaimableBytes")] long ReclaimableBytes,
    [property: JsonPropertyName("reclaimedBytes")] long ReclaimedBytes,
    [property: JsonPropertyName("candidates")] IReadOnlyList<StackImageEntryDto> Candidates,
    [property: JsonPropertyName("kept")] IReadOnlyList<StackImageEntryDto> Kept,
    [property: JsonPropertyName("removedImageTags")] IReadOnlyList<string> RemovedImageTags);

public sealed record ResetRouterAffinityRequestDto(
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("taskId")] int? TaskId = null,
    [property: JsonPropertyName("stageId")] string? StageId = null);

public sealed record ResetRouterAffinityResponseDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("released")] bool Released);

public sealed record OperationsRequestDto(
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record OperationsResponseDto(
    [property: JsonPropertyName("isPaused")] bool IsPaused,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("reclaimStatus")] string ReclaimStatus,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("message")] string Message);

public sealed record EmptyRequestDto();

// ---- Step 12.68C Workspace Provisioning, Settings & Memory DTOs ----

public sealed record WorkspaceProbeRequestDto(
    [property: JsonPropertyName("path")] string Path);

public sealed record WorkspaceProbeResponseDto(
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("isGitRepository")] bool IsGitRepository,
    [property: JsonPropertyName("canonicalPath")] string? CanonicalPath,
    [property: JsonPropertyName("suggestedName")] string? SuggestedName,
    [property: JsonPropertyName("availableBranches")] IReadOnlyList<string> AvailableBranches,
    [property: JsonPropertyName("detectedBaseBranch")] string DetectedBaseBranch,
    [property: JsonPropertyName("detectedTechStack")] string DetectedTechStack,
    [property: JsonPropertyName("remoteUrls")] IReadOnlyList<string> RemoteUrls,
    [property: JsonPropertyName("hasAgentsMarkdown")] bool HasAgentsMarkdown,
    [property: JsonPropertyName("hasUnbornHead")] bool HasUnbornHead,
    [property: JsonPropertyName("warningMessage")] string? WarningMessage,
    [property: JsonPropertyName("lineEndingRecommendation")] string? LineEndingRecommendation,
    [property: JsonPropertyName("hasSubmodules")] bool HasSubmodules = false,
    [property: JsonPropertyName("submoduleCount")] int SubmoduleCount = 0,
    [property: JsonPropertyName("uninitializedSubmoduleCount")] int UninitializedSubmoduleCount = 0,
    [property: JsonPropertyName("dirtySubmoduleCount")] int DirtySubmoduleCount = 0,
    [property: JsonPropertyName("submoduleWarning")] string? SubmoduleWarning = null,
    [property: JsonPropertyName("originRemoteUrl")] string? OriginRemoteUrl = null);

public sealed record CreateWorkspaceGitHubSettingsDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("repositoryOwner")] string RepositoryOwner,
    [property: JsonPropertyName("repositoryName")] string RepositoryName,
    [property: JsonPropertyName("pullRequestDeliveryEnabled")] bool PullRequestDeliveryEnabled,
    [property: JsonPropertyName("createAsDraft")] bool CreateAsDraft,
    [property: JsonPropertyName("issueTriageEnabled")] bool IssueTriageEnabled,
    [property: JsonPropertyName("issueTriageScope")] string IssueTriageScope,
    [property: JsonPropertyName("issueFilterLabel")] string? IssueFilterLabel,
    [property: JsonPropertyName("taskMirroringEnabled")] bool TaskMirroringEnabled);

public sealed record GitHubStatusResponseDto(
    [property: JsonPropertyName("isConnected")] bool IsConnected,
    [property: JsonPropertyName("authenticatedUserLogin")] string? AuthenticatedUserLogin,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage);

public sealed record GitHubTestResponseDto(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("repositoryFullName")] string? RepositoryFullName,
    [property: JsonPropertyName("hasPushAccess")] bool HasPushAccess,
    [property: JsonPropertyName("hasAdminAccess")] bool HasAdminAccess,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage);

public sealed record CreateWorkspaceRequestDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("defaultBaseBranch")] string? DefaultBaseBranch = null,
    [property: JsonPropertyName("executionMode")] string? ExecutionMode = null,
    [property: JsonPropertyName("emoji")] string? Emoji = null,
    [property: JsonPropertyName("colorCode")] string? ColorCode = null,
    [property: JsonPropertyName("containerImage")] string? ContainerImage = null,
    [property: JsonPropertyName("wslDistribution")] string? WslDistribution = null,
    [property: JsonPropertyName("buildTimeoutSeconds")] int? BuildTimeoutSeconds = null,
    [property: JsonPropertyName("testTimeoutSeconds")] int? TestTimeoutSeconds = null,
    [property: JsonPropertyName("initGit")] bool InitGit = false,
    [property: JsonPropertyName("configureCrossPlatformHygiene")] bool ConfigureCrossPlatformHygiene = false,
    [property: JsonPropertyName("includePlaywrightDeps")] bool? IncludePlaywrightDeps = null,
    [property: JsonPropertyName("includeAndroidSdk")] bool? IncludeAndroidSdk = null,
    [property: JsonPropertyName("dotnetWorkloads")] IReadOnlyList<string>? DotnetWorkloads = null,
    [property: JsonPropertyName("gitHub")] CreateWorkspaceGitHubSettingsDto? GitHub = null);

public sealed record UpdateWorkspaceRequestDto(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("defaultBaseBranch")] string? DefaultBaseBranch = null,
    [property: JsonPropertyName("executionMode")] string? ExecutionMode = null,
    [property: JsonPropertyName("emoji")] string? Emoji = null,
    [property: JsonPropertyName("colorCode")] string? ColorCode = null,
    [property: JsonPropertyName("containerImage")] string? ContainerImage = null,
    [property: JsonPropertyName("wslDistribution")] string? WslDistribution = null,
    [property: JsonPropertyName("buildTimeoutSeconds")] int? BuildTimeoutSeconds = null,
    [property: JsonPropertyName("testTimeoutSeconds")] int? TestTimeoutSeconds = null);

public sealed record RemoveWorkspaceResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("message")] string Message);

public sealed record SettingsResponseDto(
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("settings")] System.Text.Json.JsonElement Settings,
    [property: JsonPropertyName("restartRequired")] bool? RestartRequired,
    [property: JsonPropertyName("message")] string? Message);

public sealed record MemoryEntryDto(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("lineCount")] int LineCount,
    [property: JsonPropertyName("modifiedAtUtc")] DateTime ModifiedAtUtc,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("isPinned")] bool IsPinned);

public sealed record MemoryBudgetDto(
    [property: JsonPropertyName("lines")] int Lines,
    [property: JsonPropertyName("bytes")] int Bytes,
    [property: JsonPropertyName("maxLines")] int MaxLines,
    [property: JsonPropertyName("maxBytes")] int MaxBytes,
    [property: JsonPropertyName("linesPercent")] double LinesPercent,
    [property: JsonPropertyName("bytesPercent")] double BytesPercent,
    [property: JsonPropertyName("isNearBudget")] bool IsNearBudget,
    [property: JsonPropertyName("isOverBudget")] bool IsOverBudget);

public sealed record MemoryListResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("shared")] IReadOnlyList<MemoryEntryDto> Shared,
    [property: JsonPropertyName("local")] IReadOnlyList<MemoryEntryDto> Local,
    [property: JsonPropertyName("pinnedBudget")] MemoryBudgetDto? PinnedBudget);

public sealed record MemoryFileResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("entry")] MemoryEntryDto Entry,
    [property: JsonPropertyName("content")] string Content);

public sealed record SetMemoryRequestDto(
    [property: JsonPropertyName("content")] string Content);

public sealed record SetMemoryResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("changeKind")] string ChangeKind,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

public sealed record DeleteMemoryResponseDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("deleted")] bool Deleted);

// ---- Step 12.73 Live Inference Concurrency DTOs ----

public sealed record ConcurrencySnapshotDto(
    [property: JsonPropertyName("activeWorkerCount")] int ActiveWorkerCount,
    [property: JsonPropertyName("configuredWorkerCount")] int ConfiguredWorkerCount,
    [property: JsonPropertyName("pendingTargetWorkerCount")] int? PendingTargetWorkerCount,
    [property: JsonPropertyName("processingJobCount")] int ProcessingJobCount,
    [property: JsonPropertyName("enqueuedJobCount")] int EnqueuedJobCount,
    [property: JsonPropertyName("canApplyImmediately")] bool CanApplyImmediately,
    [property: JsonPropertyName("isStandby")] bool IsStandby,
    [property: JsonPropertyName("minWorkerCount")] int MinWorkerCount,
    [property: JsonPropertyName("maxWorkerCount")] int MaxWorkerCount,
    [property: JsonPropertyName("pendingRequestedBy")] string? PendingRequestedBy = null,
    [property: JsonPropertyName("pendingRequestedAtUtc")] DateTimeOffset? PendingRequestedAtUtc = null);

public sealed record SetConcurrencyRequestDto(
    [property: JsonPropertyName("workerCount")] int WorkerCount,
    [property: JsonPropertyName("applyWhenIdle")] bool ApplyWhenIdle);

public sealed record SetConcurrencyResponseDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("previousWorkerCount")] int PreviousWorkerCount,
    [property: JsonPropertyName("targetWorkerCount")] int TargetWorkerCount,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("snapshot")] ConcurrencySnapshotDto Snapshot);

public sealed record CancelConcurrencyResponseDto(
    [property: JsonPropertyName("cancelled")] bool Cancelled,
    [property: JsonPropertyName("cancelledTargetWorkerCount")] int? CancelledTargetWorkerCount,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("snapshot")] ConcurrencySnapshotDto Snapshot);
