using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Endpoints;

// ---- Workspace Provisioning & Lifecycle DTOs ----

public sealed record ControlPlaneWorkspaceProbeRequest(
    [property: JsonPropertyName("path")] string? Path = null);

public sealed record ControlPlaneWorkspaceProbeResponse(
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

public sealed record ControlPlaneCreateWorkspaceRequest(
    [property: JsonPropertyName("path")] string? Path = null,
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
    [property: JsonPropertyName("useDedicatedAgentProfiles")] bool UseDedicatedAgentProfiles = false,
    [property: JsonPropertyName("dedicatedModelName")] string? DedicatedModelName = null,
    [property: JsonPropertyName("configureCrossPlatformHygiene")] bool ConfigureCrossPlatformHygiene = false,
    [property: JsonPropertyName("includePlaywrightDeps")] bool? IncludePlaywrightDeps = null,
    [property: JsonPropertyName("includeAndroidSdk")] bool? IncludeAndroidSdk = null,
    [property: JsonPropertyName("dotnetWorkloads")] IReadOnlyList<string>? DotnetWorkloads = null,
    [property: JsonPropertyName("gitHub")] System.Text.Json.JsonElement? GitHub = null);

public sealed record ControlPlaneUpdateWorkspaceRequest(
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

public sealed record ControlPlaneRemoveWorkspaceResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("message")] string Message);

// ---- Workspace Sandbox Verification DTOs (Step 12.75) ----

public sealed record ControlPlaneVerifyWorkspaceRequest(
    [property: JsonPropertyName("skipTests")] bool SkipTests = false,
    [property: JsonPropertyName("timeoutSeconds")] int? TimeoutSeconds = null);

public sealed record ControlPlaneVerificationTestSummaryDto(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("allowNoTests")] bool AllowNoTests,
    [property: JsonPropertyName("usedFastCategoryFilter")] bool UsedFastCategoryFilter);

public sealed record ControlPlaneVerificationPhaseDto(
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("exitCode")] int? ExitCode,
    [property: JsonPropertyName("durationMs")] long DurationMs,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("stdoutTail")] string? StdoutTail,
    [property: JsonPropertyName("stderrTail")] string? StderrTail);

public sealed record ControlPlaneVerifyWorkspaceResponse(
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
    [property: JsonPropertyName("phases")] IReadOnlyList<ControlPlaneVerificationPhaseDto> Phases,
    [property: JsonPropertyName("testSummary")] ControlPlaneVerificationTestSummaryDto? TestSummary,
    [property: JsonPropertyName("remediationHints")] IReadOnlyList<string> RemediationHints);

// ---- Secret-Safe Settings DTOs ----

public static class ControlPlaneSettingsSections
{
    public const string Llm = "llm";
    public const string Profiles = "profiles";
    public const string Security = "security";
    public const string WebSearch = "web-search";
    public const string Optimization = "optimization";
    public const string Sandbox = "sandbox";
    public const string Egress = "egress";
    public const string MarkdownFetchSafety = "mdfetch-safety";
    public const string GitHub = "github";

    public static readonly IReadOnlyList<string> GlobalSections =
    [
        Llm, Profiles, Security, WebSearch, Optimization, Sandbox, Egress, MarkdownFetchSafety
    ];

    public static readonly IReadOnlyList<string> WorkspaceSections =
    [
        Profiles, Security, Sandbox, GitHub
    ];
}

public sealed record ControlPlaneSettingsResponse(
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("workspaceId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WorkspaceId,
    [property: JsonPropertyName("settings")] object Settings,
    [property: JsonPropertyName("restartRequired")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RestartRequired = null,
    [property: JsonPropertyName("message")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);

public sealed record ControlPlaneLlmSettingsDto(
    [property: JsonPropertyName("providerType")] string ProviderType,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("requestTimeoutMinutes")] double RequestTimeoutMinutes,
    [property: JsonPropertyName("maxConcurrentInferenceTasks")] int MaxConcurrentInferenceTasks,
    [property: JsonPropertyName("contextWindowTokens")] int ContextWindowTokens,
    [property: JsonPropertyName("streamIdleTimeoutMinutes")] double StreamIdleTimeoutMinutes,
    [property: JsonPropertyName("defaultModelId")] string? DefaultModelId,
    [property: JsonPropertyName("defaultThinkingEffort")] string DefaultThinkingEffort,
    [property: JsonPropertyName("reasoningEffort")] string? ReasoningEffort,
    [property: JsonPropertyName("coderModelId")] string? CoderModelId,
    [property: JsonPropertyName("coderThinkingEffort")] string? CoderThinkingEffort,
    [property: JsonPropertyName("architectModelId")] string? ArchitectModelId,
    [property: JsonPropertyName("architectThinkingEffort")] string? ArchitectThinkingEffort,
    [property: JsonPropertyName("expertHarnessId")] string? ExpertHarnessId,
    [property: JsonPropertyName("expertModelId")] string? ExpertModelId,
    [property: JsonPropertyName("expertThinkingEffort")] string? ExpertThinkingEffort,
    [property: JsonPropertyName("openAiCompatible")] ControlPlaneOpenAiCompatibleSettingsDto OpenAiCompatible,
    [property: JsonPropertyName("hasApiKey")] bool HasApiKey,
    [property: JsonPropertyName("apiKey")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApiKey = null);

public sealed record ControlPlaneOpenAiCompatibleSettingsDto(
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("organizationId")] string? OrganizationId,
    [property: JsonPropertyName("hasApiKey")] bool HasApiKey);

public sealed record ControlPlaneAgentProfilesSettingsDto(
    [property: JsonPropertyName("hasWorkspaceOverrides")] bool HasWorkspaceOverrides,
    [property: JsonPropertyName("profiles")] IReadOnlyList<ControlPlaneAgentProfileDto> Profiles);

public sealed record ControlPlaneDifficultyOverrideDto(
    [property: JsonPropertyName("harnessId")] string HarnessId,
    [property: JsonPropertyName("modelName")] string ModelName,
    [property: JsonPropertyName("thinkingEffort")] string ThinkingEffort,
    [property: JsonPropertyName("routingTarget")] string RoutingTarget,
    [property: JsonPropertyName("contextWindowTokens")] int? ContextWindowTokens = null,
    [property: JsonPropertyName("harnessConfigurationJson")] string? HarnessConfigurationJson = null);

public sealed record ControlPlaneAgentProfileDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("workspaceId")] int? WorkspaceId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("harnessId")] string HarnessId,
    [property: JsonPropertyName("modelName")] string ModelName,
    [property: JsonPropertyName("thinkingEffort")] string ThinkingEffort,
    [property: JsonPropertyName("temperature")] double? Temperature,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("securityTier")] string SecurityTier,
    [property: JsonPropertyName("systemPrompt")] string? SystemPrompt,
    [property: JsonPropertyName("maxTurns")] int? MaxTurns,
    [property: JsonPropertyName("allowNoTests")] bool AllowNoTests,
    [property: JsonPropertyName("contextWindowTokens")] int? ContextWindowTokens,
    [property: JsonPropertyName("routingTarget")] string RoutingTarget,
    [property: JsonPropertyName("permittedTools")] IReadOnlyList<string>? PermittedTools,
    [property: JsonPropertyName("stageDirectives")] Dictionary<string, string>? StageDirectives,
    [property: JsonPropertyName("difficultyOverrides")] Dictionary<string, ControlPlaneDifficultyOverrideDto>? DifficultyOverrides = null);

public sealed record ControlPlaneGlobalSecuritySettingsDto(
    [property: JsonPropertyName("sast")] SecuritySastOptions Sast,
    [property: JsonPropertyName("guardrail")] SecurityGuardrailOptions Guardrail,
    [property: JsonPropertyName("options")] ControlPlaneSecurityOptionsDto Options);

public sealed record ControlPlaneSecurityOptionsDto(
    [property: JsonPropertyName("airGappedMode")] bool AirGappedMode,
    [property: JsonPropertyName("enableContentSecurityPolicy")] bool EnableContentSecurityPolicy,
    [property: JsonPropertyName("allowUnauthenticatedLoopback")] bool AllowUnauthenticatedLoopback);

public sealed record ControlPlaneWorkspaceSecuritySettingsDto(
    [property: JsonPropertyName("hasOverride")] bool HasOverride,
    [property: JsonPropertyName("sast")] SecuritySastOptions Sast,
    [property: JsonPropertyName("guardrail")] SecurityGuardrailOptions Guardrail);

public sealed record ControlPlaneWebSearchSettingsDto(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("defaultMaxResults")] int DefaultMaxResults,
    [property: JsonPropertyName("hasApiKey")] bool HasApiKey);

public sealed record ControlPlaneOptimizationSettingsDto(
    [property: JsonPropertyName("guidedGrammarDecoding")] bool GuidedGrammarDecoding,
    [property: JsonPropertyName("deterministicSymbolMap")] bool DeterministicSymbolMap,
    [property: JsonPropertyName("smartCliOutputFiltering")] bool SmartCliOutputFiltering,
    [property: JsonPropertyName("jitModelPreload")] bool JitModelPreload,
    [property: JsonPropertyName("syntheticConversationPriming")] bool SyntheticConversationPriming);

public sealed record ControlPlaneSandboxEnvVarDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("isSecret")] bool IsSecret,
    [property: JsonPropertyName("value")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value,
    [property: JsonPropertyName("isSecretSet")] bool IsSecretSet,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("exposurePolicy")] string? ExposurePolicy,
    [property: JsonPropertyName("isEnabled")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsEnabled = null,
    [property: JsonPropertyName("bindingStatus")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BindingStatus = null);

public sealed record ControlPlaneSandboxRefMountDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("uid")] Guid Uid,
    [property: JsonPropertyName("alias")] string Alias,
    [property: JsonPropertyName("sourceKind")] string SourceKind,
    [property: JsonPropertyName("containerPath")] string ContainerPath,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("isBound")] bool IsBound);

public sealed record ControlPlaneGlobalSandboxSettingsDto(
    [property: JsonPropertyName("isKeyringAvailable")] bool IsKeyringAvailable,
    [property: JsonPropertyName("envVars")] IReadOnlyList<ControlPlaneSandboxEnvVarDto> EnvVars,
    [property: JsonPropertyName("referenceMounts")] IReadOnlyList<ControlPlaneSandboxRefMountDto> ReferenceMounts);

public sealed record ControlPlaneWorkspaceSandboxSettingsDto(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("isKeyringAvailable")] bool IsKeyringAvailable,
    [property: JsonPropertyName("globalEnvVars")] IReadOnlyList<ControlPlaneSandboxEnvVarDto> GlobalEnvVars,
    [property: JsonPropertyName("workspaceEnvVars")] IReadOnlyList<ControlPlaneSandboxEnvVarDto> WorkspaceEnvVars,
    [property: JsonPropertyName("referenceMounts")] IReadOnlyList<ControlPlaneSandboxRefMountDto> ReferenceMounts);

public sealed record ControlPlaneGitHubSettingsDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("clientId")] string ClientId,
    [property: JsonPropertyName("repositoryOwner")] string? RepositoryOwner,
    [property: JsonPropertyName("repositoryName")] string? RepositoryName,
    [property: JsonPropertyName("issueTriageEnabled")] bool IssueTriageEnabled,
    [property: JsonPropertyName("issueTriageScope")] string IssueTriageScope,
    [property: JsonPropertyName("issueFilterLabel")] string? IssueFilterLabel,
    [property: JsonPropertyName("pollingIntervalMinutes")] int PollingIntervalMinutes,
    [property: JsonPropertyName("triagedIssueNumbers")] IReadOnlyList<int> TriagedIssueNumbers,
    [property: JsonPropertyName("pullRequestDeliveryEnabled")] bool PullRequestDeliveryEnabled,
    [property: JsonPropertyName("createAsDraft")] bool CreateAsDraft,
    [property: JsonPropertyName("closeTaskOnPrMerge")] bool CloseTaskOnPrMerge,
    [property: JsonPropertyName("taskMirroringEnabled")] bool TaskMirroringEnabled,
    [property: JsonPropertyName("createGitHubIssuesForLocalTasks")] bool CreateGitHubIssuesForLocalTasks,
    [property: JsonPropertyName("autoAssignIssueOnStart")] bool AutoAssignIssueOnStart,
    [property: JsonPropertyName("syncStatusLabels")] bool SyncStatusLabels,
    [property: JsonPropertyName("postMilestoneComments")] bool PostMilestoneComments);

public sealed record ControlPlaneGitHubStatusResponse(
    [property: JsonPropertyName("isConnected")] bool IsConnected,
    [property: JsonPropertyName("authenticatedUserLogin")] string? AuthenticatedUserLogin,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage);

public sealed record ControlPlaneGitHubTestResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("repositoryFullName")] string? RepositoryFullName,
    [property: JsonPropertyName("hasPushAccess")] bool HasPushAccess,
    [property: JsonPropertyName("hasAdminAccess")] bool HasAdminAccess,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage);

// ---- Memory Management DTOs ----

public sealed record ControlPlaneMemoryEntryDto(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("lineCount")] int LineCount,
    [property: JsonPropertyName("modifiedAtUtc")] DateTime ModifiedAtUtc,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("isPinned")] bool IsPinned);

public sealed record ControlPlaneMemoryBudgetDto(
    [property: JsonPropertyName("lines")] int Lines,
    [property: JsonPropertyName("bytes")] int Bytes,
    [property: JsonPropertyName("maxLines")] int MaxLines,
    [property: JsonPropertyName("maxBytes")] int MaxBytes,
    [property: JsonPropertyName("linesPercent")] double LinesPercent,
    [property: JsonPropertyName("bytesPercent")] double BytesPercent,
    [property: JsonPropertyName("isNearBudget")] bool IsNearBudget,
    [property: JsonPropertyName("isOverBudget")] bool IsOverBudget);

public sealed record ControlPlaneMemoryListResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("shared")] IReadOnlyList<ControlPlaneMemoryEntryDto> Shared,
    [property: JsonPropertyName("local")] IReadOnlyList<ControlPlaneMemoryEntryDto> Local,
    [property: JsonPropertyName("pinnedBudget")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ControlPlaneMemoryBudgetDto? PinnedBudget);

public sealed record ControlPlaneMemoryFileResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("entry")] ControlPlaneMemoryEntryDto Entry,
    [property: JsonPropertyName("content")] string Content);

public sealed record ControlPlaneSetMemoryRequest(
    [property: JsonPropertyName("content")] string? Content = null);

public sealed record ControlPlaneSetMemoryResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("changeKind")] string ChangeKind,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

public sealed record ControlPlaneDeleteMemoryResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("deleted")] bool Deleted);
