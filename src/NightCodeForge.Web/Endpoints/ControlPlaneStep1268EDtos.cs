using System.Text.Json.Serialization;

namespace NightCodeForge.Web.Endpoints;

// ---- Wave 4 Settings DTOs ----

public sealed record ControlPlaneEgressSettingsDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("redirectionMode")] string RedirectionMode,
    [property: JsonPropertyName("allowedDomains")] IReadOnlyList<string> AllowedDomains,
    [property: JsonPropertyName("enterpriseIntranetDomains")] IReadOnlyList<string> EnterpriseIntranetDomains,
    [property: JsonPropertyName("envoyImage")] string EnvoyImage,
    [property: JsonPropertyName("iptablesInitImage")] string? IptablesInitImage,
    [property: JsonPropertyName("isFilteringActive")] bool IsFilteringActive);

public sealed record ControlPlaneMarkdownFetchSafetySettingsDto(
    [property: JsonPropertyName("enforceWhitelist")] bool EnforceWhitelist,
    [property: JsonPropertyName("allowedUrlPatterns")] IReadOnlyList<string> AllowedUrlPatterns,
    [property: JsonPropertyName("blockedCidrRanges")] IReadOnlyList<string> BlockedCidrRanges,
    [property: JsonPropertyName("allowPrivateIpAccess")] bool AllowPrivateIpAccess,
    [property: JsonPropertyName("sanitizeMarkdown")] bool SanitizeMarkdown,
    [property: JsonPropertyName("maxContentLengthBytes")] long MaxContentLengthBytes,
    [property: JsonPropertyName("hardcodedMetadataDeny")] IReadOnlyList<string> HardcodedMetadataDeny);

// ---- Queue Control DTOs ----

public sealed record ControlPlaneQueueJobDto(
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

public sealed record ControlPlaneQueueSnapshotResponse(
    [property: JsonPropertyName("capturedAtUtc")] DateTimeOffset CapturedAtUtc,
    [property: JsonPropertyName("urgent")] IReadOnlyList<ControlPlaneQueueJobDto> Urgent,
    [property: JsonPropertyName("codeReview")] IReadOnlyList<ControlPlaneQueueJobDto> CodeReview,
    [property: JsonPropertyName("implementation")] IReadOnlyList<ControlPlaneQueueJobDto> Implementation,
    [property: JsonPropertyName("taskReview")] IReadOnlyList<ControlPlaneQueueJobDto> TaskReview,
    [property: JsonPropertyName("legacy")] IReadOnlyList<ControlPlaneQueueJobDto> Legacy,
    [property: JsonPropertyName("utility")] IReadOnlyList<ControlPlaneQueueJobDto> Utility,
    [property: JsonPropertyName("processing")] IReadOnlyList<ControlPlaneQueueJobDto> Processing,
    [property: JsonPropertyName("failed")] IReadOnlyList<ControlPlaneQueueJobDto> Failed);

public sealed record ControlPlanePromoteUrgentResponse(
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("jobId")] string? JobId,
    [property: JsonPropertyName("targetQueue")] string TargetQueue,
    [property: JsonPropertyName("alreadyUrgent")] bool AlreadyUrgent,
    [property: JsonPropertyName("message")] string Message);

public sealed record ControlPlaneQueueReorderResponse(
    [property: JsonPropertyName("reorderedCount")] int ReorderedCount,
    [property: JsonPropertyName("skippedCount")] int SkippedCount,
    [property: JsonPropertyName("message")] string Message);

// ---- LLM Runtime DTOs ----

public sealed record ControlPlaneLlmPreloadRequest(
    [property: JsonPropertyName("modelId")] string? ModelId = null,
    [property: JsonPropertyName("contextTokens")] int? ContextTokens = null);

// ---- Workflow Introspection DTOs ----

public sealed record ControlPlaneWorkflowStageDto(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("order")] int Order,
    [property: JsonPropertyName("queueTier")] string QueueTier,
    [property: JsonPropertyName("defaultAgentProfileId")] string? DefaultAgentProfileId);

public sealed record ControlPlaneWorkflowDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("icon")] string Icon,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("stages")] IReadOnlyList<ControlPlaneWorkflowStageDto> Stages);

public sealed record ControlPlaneWorkflowsResponse(
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("workflows")] IReadOnlyList<ControlPlaneWorkflowDto> Workflows);

// ---- Granular Sandbox Helper DTOs ----

public sealed record ControlPlaneSandboxEnvUpsertRequest(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("value")] string? Value = null,
    [property: JsonPropertyName("isSecret")] bool IsSecret = false,
    [property: JsonPropertyName("scope")] string? Scope = null,
    [property: JsonPropertyName("description")] string? Description = null);

public sealed record ControlPlaneSandboxRefAddRequest(
    [property: JsonPropertyName("alias")] string? Alias = null,
    [property: JsonPropertyName("hostPath")] string? HostPath = null,
    [property: JsonPropertyName("description")] string? Description = null);

public sealed record ControlPlaneSandboxActionResponse(
    [property: JsonPropertyName("succeeded")] bool Succeeded,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("workspaceId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WorkspaceId,
    [property: JsonPropertyName("message")] string Message);
