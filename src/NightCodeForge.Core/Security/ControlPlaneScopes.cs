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
/// Standard machine-readable error codes returned by <c>/api/v1/*</c> control-plane endpoints and CLI validation.
/// </summary>
public static class ControlPlaneErrorCodes
{
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string BadRequest = "BAD_REQUEST";
    public const string Conflict = "CONFLICT";
    public const string WorkspaceNotFound = "WORKSPACE_NOT_FOUND";
    public const string TaskNotFound = "TASK_NOT_FOUND";
    public const string DiffUnavailable = "DIFF_UNAVAILABLE";
    public const string AmbiguousWorkspaceName = "AMBIGUOUS_WORKSPACE_NAME";
}
