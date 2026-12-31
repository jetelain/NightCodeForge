namespace NightCodeForge.Core.Security;

/// <summary>
/// Shared least-privilege scope identifiers for NightCodeForge local control-plane API keys.
/// Reused by Web UI key management (Step 12.43) and future <c>/api/v1/*</c> endpoints (Step 12.68A).
/// </summary>
public static class ControlPlaneScopes
{
    public const string Api = "api";
    public const string WebUi = "webui";
    public const string ApiRead = "api:read";
    public const string ApiTasks = "api:tasks";
    public const string ApiAdmin = "api:admin";

    /// <summary>
    /// Scopes offered when minting API keys in Settings for automation and CLI tools.
    /// </summary>
    public static readonly IReadOnlyList<string> AssignableApiScopes =
    [
        Api,
        ApiRead,
        ApiTasks,
        ApiAdmin
    ];
}

/// <summary>
/// Shared ASP.NET Core authorization policy names for NightCodeForge endpoints and hubs.
/// </summary>
public static class AuthPolicyNames
{
    public const string Companion = "NightCodeForge.Companion";
    public const string OrchestratorHub = "NightCodeForge.OrchestratorHub";
    public const string WebUiCookie = "NightCodeForge.WebUiCookie";
    public const string ControlPlaneRead = "NightCodeForge.ControlPlane.Read";
    public const string ControlPlaneTasks = "NightCodeForge.ControlPlane.Tasks";
    public const string ControlPlaneAdmin = "NightCodeForge.ControlPlane.Admin";
}

/// <summary>
/// Standard <c>pmad:auth_method</c> claim values emitted by authentication handlers.
/// </summary>
public static class AuthMethodNames
{
    public const string Cookie = "cookie";
    public const string ApiKey = "apikey";
}

/// <summary>
/// Standard machine-readable error codes returned by <c>/api/*</c> JSON authentication/authorization envelopes.
/// </summary>
public static class ApiAuthErrorCodes
{
    public const string Unauthorized = "UNAUTHORIZED";
    public const string Forbidden = "FORBIDDEN";
    public const string InternalError = "INTERNAL_ERROR";
}

/// <summary>
/// Standard HTTP header names used by <c>/api/v1/*</c> control-plane endpoints.
/// </summary>
public static class ControlPlaneHeaders
{
    public const string Actor = "X-Ncf-Actor";
}

/// <summary>
/// Strict allowlist of advisory operator actor header values for mutating <c>/api/v1/*</c> endpoints.
/// </summary>
public static class ControlPlaneActorValues
{
    public const string CliUser = "cli:user";
    public const string CliAgent = "cli:agent";

    public static readonly IReadOnlyList<string> AllowedValues =
    [
        CliUser,
        CliAgent
    ];

    public static bool TryValidate(string? headerValue, out string resolvedActor)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            resolvedActor = Domain.AuditActors.Cli;
            return true;
        }

        var trimmed = headerValue.Trim();
        if (string.Equals(trimmed, CliUser, StringComparison.Ordinal))
        {
            resolvedActor = CliUser;
            return true;
        }

        if (string.Equals(trimmed, CliAgent, StringComparison.Ordinal))
        {
            resolvedActor = CliAgent;
            return true;
        }

        resolvedActor = string.Empty;
        return false;
    }
}

/// <summary>
/// Standard machine-readable error codes returned by <c>/api/v1/*</c> control-plane endpoints and CLI validation.
/// </summary>
public static class ControlPlaneErrorCodes
{
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string BadRequest = "BAD_REQUEST";
    public const string Conflict = "CONFLICT";
    public const string ValidationError = "VALIDATION_ERROR";
    public const string WorkspaceNotFound = "WORKSPACE_NOT_FOUND";
    public const string TaskNotFound = "TASK_NOT_FOUND";
    public const string QuestionNotFound = "QUESTION_NOT_FOUND";
    public const string DiffUnavailable = "DIFF_UNAVAILABLE";
    public const string AmbiguousWorkspaceName = "AMBIGUOUS_WORKSPACE_NAME";
    public const string InstanceStandby = "INSTANCE_STANDBY";
    public const string InvalidActorHeader = "INVALID_ACTOR_HEADER";
    public const string InvalidTransition = "INVALID_TRANSITION";
    public const string ConfirmationRequired = "CONFIRMATION_REQUIRED";
    public const string SyncValidationFailed = "SYNC_VALIDATION_FAILED";
    public const string MergeConflict = "MERGE_CONFLICT";
    public const string OperationFailed = "OPERATION_FAILED";
    public const string WorkspaceConflict = "WORKSPACE_CONFLICT";
    public const string WorkspaceInUse = "WORKSPACE_IN_USE";
    public const string UnknownSettingsSection = "UNKNOWN_SETTINGS_SECTION";
    public const string MemoryNotFound = "MEMORY_NOT_FOUND";
    public const string MemoryValidationError = "MEMORY_VALIDATION_ERROR";
    public const string KeyringUnavailable = "KEYRING_UNAVAILABLE";
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string SessionTurnInProgress = "SESSION_TURN_IN_PROGRESS";
    public const string TriageRunNotFound = "TRIAGE_RUN_NOT_FOUND";
    public const string ProposalNotFound = "PROPOSAL_NOT_FOUND";
    public const string ProposalConflict = "PROPOSAL_CONFLICT";
    public const string InferenceActive = "INFERENCE_ACTIVE";
    public const string InvalidWorkerCount = "INVALID_WORKER_COUNT";
    public const string NoPendingChange = "NO_PENDING_CHANGE";
    public const string QueueJobNotFound = "QUEUE_JOB_NOT_FOUND";
    public const string ModelNotFound = "MODEL_NOT_FOUND";
    public const string InvalidLogSource = "INVALID_LOG_SOURCE";
    public const string MetadataDenyImmutable = "METADATA_DENY_IMMUTABLE";
    public const string WorkflowNotFound = "WORKFLOW_NOT_FOUND";
}
