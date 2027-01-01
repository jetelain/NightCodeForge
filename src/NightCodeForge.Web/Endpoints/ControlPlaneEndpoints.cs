using System.Runtime.ExceptionServices;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Maps read-only <c>/api/v1/*</c> local control-plane Minimal API endpoints secured by
/// <see cref="AuthPolicyNames.ControlPlaneRead"/>.
/// </summary>
public static class ControlPlaneEndpoints
{
    public const string RoutePrefix = "/api/v1";

    /// <summary>
    /// Ensures unmatched <c>404</c> and unsupported-method <c>405</c> responses under <c>/api/v1</c>
    /// always return the canonical JSON error envelope instead of empty bodies or HTML.
    /// </summary>
    public static IApplicationBuilder UseControlPlaneJsonStatusCodes(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(static async (context, next) =>
        {
            await next(context);

            if (!IsControlPlaneRequest(context.Request.Path) || context.Response.HasStarted)
            {
                return;
            }

            if (context.Response.StatusCode == StatusCodes.Status404NotFound &&
                context.Response.ContentLength is null or 0 &&
                string.IsNullOrEmpty(context.Response.ContentType))
            {
                await context.Response.WriteAsJsonAsync(
                    new ControlPlaneErrorResponse(
                        $"Endpoint '{context.Request.Path}' was not found.",
                        ControlPlaneErrorCodes.NotFound),
                    context.RequestAborted);
            }
            else if (context.Response.StatusCode == StatusCodes.Status405MethodNotAllowed &&
                     context.Response.ContentLength is null or 0 &&
                     string.IsNullOrEmpty(context.Response.ContentType))
            {
                await context.Response.WriteAsJsonAsync(
                    new ControlPlaneErrorResponse(
                        $"HTTP method '{context.Request.Method}' is not allowed for '{context.Request.Path}'.",
                        ControlPlaneErrorCodes.MethodNotAllowed),
                    context.RequestAborted);
            }
        });
    }

    public static bool IsControlPlaneRequest(PathString path) =>
        path.StartsWithSegments(RoutePrefix, StringComparison.OrdinalIgnoreCase);

    private const string ActorItemKey = "NightCodeForge.ControlPlane.Actor";

    /// <summary>
    /// Registers all read-only Step 12.68A and mutating Step 12.68B control-plane routes under <c>/api/v1</c>.
    /// </summary>
    public static RouteGroupBuilder MapControlPlaneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup(RoutePrefix)
            .RequireAuthorization(AuthPolicyNames.ControlPlaneRead)
            .DisableAntiforgery();

        group.MapGet("/status", GetStatusAsync);
        group.MapGet("/workspaces", GetWorkspacesAsync);
        group.MapGet("/workspaces/{id:int}", GetWorkspaceByIdAsync);
        group.MapGet("/tasks", GetTasksAsync);
        group.MapGet("/tasks/{id:int}", GetTaskByIdAsync);
        group.MapGet("/tasks/{id:int}/logs", GetTaskLogsAsync);
        group.MapGet("/tasks/{id:int}/diff", GetTaskDiffAsync);
        group.MapGet("/tasks/{id:int}/conversations", GetTaskConversationsAsync);
        group.MapGet("/diagnostics/doctor", GetDoctorAsync);

        // Mutating routes: enforce Standby write guard and strict X-Ncf-Actor allowlist via endpoint filter.
        var tasksGroup = endpoints.MapGroup(RoutePrefix)
            .RequireAuthorization(AuthPolicyNames.ControlPlaneTasks)
            .DisableAntiforgery()
            .AddEndpointFilter(ValidateMutatingRequestAsync);

        tasksGroup.MapPost("/workspaces/{id:int}/sync-tasks", SyncTasksAsync);
        tasksGroup.MapPost("/tasks/{id:int}/promote", PromoteTaskAsync);
        tasksGroup.MapPost("/tasks/promote-batch", PromoteBatchAsync);
        tasksGroup.MapPost("/tasks/{id:int}/reject", RejectTaskAsync);
        tasksGroup.MapPost("/tasks/{id:int}/cancel", CancelTaskAsync);
        tasksGroup.MapPost("/tasks/{id:int}/demote", DemoteTaskAsync);
        tasksGroup.MapPost("/tasks/{id:int}/answer", AnswerTaskAsync);
        tasksGroup.MapPost("/tasks/{id:int}/request-changes", RequestChangesAsync);
        tasksGroup.MapPost("/tasks/{id:int}/retry-stage", RetryStageAsync);
        tasksGroup.MapPost("/tasks/{id:int}/restart", RestartPreserveWorkAsync);

        var adminGroup = endpoints.MapGroup(RoutePrefix)
            .RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)
            .DisableAntiforgery()
            .AddEndpointFilter(ValidateMutatingRequestAsync);

        adminGroup.MapPost("/tasks/{id:int}/approve", ApproveTaskAsync);
        adminGroup.MapPost("/tasks/{id:int}/hard-reset", RestartHardResetAsync);
        adminGroup.MapPost("/remediation/purge-git-locks", PurgeGitLocksAsync);
        adminGroup.MapPost("/remediation/recreate-container", RecreateContainerAsync);
        adminGroup.MapPost("/remediation/reset-router-affinity", ResetRouterAffinityAsync);
        adminGroup.MapPost("/operations/pause", PauseOperationsAsync);
        adminGroup.MapPost("/operations/resume", ResumeOperationsAsync);

        // Dry-run stack image pruning is read-only and allowed on Standby; actual deletion (dryRun: false) returns 409 INSTANCE_STANDBY.
        endpoints.MapPost($"{RoutePrefix}/remediation/prune-stack-images", PruneStackImagesAsync)
            .RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)
            .DisableAntiforgery();

        endpoints.MapControlPlaneExtendedEndpoints(group, tasksGroup, adminGroup);
        endpoints.MapControlPlaneInteractiveEndpoints(group, tasksGroup);
        endpoints.MapControlPlaneOverwatchEndpoints(group, tasksGroup, adminGroup);

        return group;
    }

    private static async ValueTask<object?> ValidateMutatingRequestAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var ownershipStore = httpContext.RequestServices.GetRequiredService<IInstanceOwnershipStore>();
        if (ownershipStore.IsStandby)
        {
            return ErrorResult(
                "This NightCodeForge instance is in Standby mode and rejects mutating control-plane requests.",
                ControlPlaneErrorCodes.InstanceStandby,
                StatusCodes.Status409Conflict);
        }

        if (!TryValidateActorHeader(httpContext, out var resolvedActor, out var actorError))
        {
            return actorError!;
        }

        httpContext.Items[ActorItemKey] = resolvedActor;
        return await next(context);
    }

    private static bool TryValidateActorHeader(
        HttpContext httpContext,
        out string resolvedActor,
        out IResult? errorResult)
    {
        resolvedActor = AuditActors.Cli;
        errorResult = null;

        string? rawActor = null;
        if (httpContext.Request.Headers.TryGetValue(ControlPlaneHeaders.Actor, out var headerValues))
        {
            if (headerValues.Count > 1)
            {
                errorResult = ErrorResult(
                    $"Multiple '{ControlPlaneHeaders.Actor}' headers are not allowed.",
                    ControlPlaneErrorCodes.InvalidActorHeader,
                    StatusCodes.Status400BadRequest);
                return false;
            }

            rawActor = headerValues.ToString();
        }

        if (!ControlPlaneActorValues.TryValidate(rawActor, out resolvedActor))
        {
            errorResult = ErrorResult(
                $"Invalid '{ControlPlaneHeaders.Actor}' header value '{rawActor}'. Allowed values: {string.Join(", ", ControlPlaneActorValues.AllowedValues)}, or omitted.",
                ControlPlaneErrorCodes.InvalidActorHeader,
                StatusCodes.Status400BadRequest);
            return false;
        }

        return true;
    }

    internal static string GetValidatedActor(HttpContext httpContext) =>
        httpContext.Items.TryGetValue(ActorItemKey, out var value) && value is string actor && !string.IsNullOrWhiteSpace(actor)
            ? actor
            : AuditActors.Cli;

    private static async Task<IResult> GetStatusAsync(
        HttpContext httpContext,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        var listeningUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        var status = await queryService.GetStatusAsync(listeningUrl, cancellationToken);
        return Results.Ok(status);
    }

    private static async Task<IResult> GetWorkspacesAsync(
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        var response = await queryService.GetWorkspacesAsync(cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> GetWorkspaceByIdAsync(
        int id,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        var workspace = await queryService.GetWorkspaceByIdAsync(id, cancellationToken);
        if (workspace == null)
        {
            return ErrorResult(
                $"Workspace #{id} was not found.",
                ControlPlaneErrorCodes.WorkspaceNotFound,
                StatusCodes.Status404NotFound);
        }

        return Results.Ok(workspace);
    }

    private static async Task<IResult> GetTasksAsync(
        HttpRequest request,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        int? workspaceId = null;
        if (request.Query.TryGetValue("workspaceId", out var wsRaw) && !string.IsNullOrWhiteSpace(wsRaw.ToString()))
        {
            if (!int.TryParse(wsRaw.ToString(), out var parsedWsId) || parsedWsId <= 0)
            {
                return ErrorResult(
                    $"Invalid workspaceId '{wsRaw}'. Expected a positive integer.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            workspaceId = parsedWsId;
        }

        var statuses = new List<TaskOverallStatus>();
        if (request.Query.TryGetValue("status", out var statusValues))
        {
            foreach (var rawEntry in statusValues)
            {
                if (string.IsNullOrWhiteSpace(rawEntry))
                {
                    continue;
                }

                foreach (var token in rawEntry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!Enum.TryParse<TaskOverallStatus>(token, ignoreCase: true, out var parsedStatus) ||
                        !Enum.IsDefined(parsedStatus))
                    {
                        return ErrorResult(
                            $"Invalid status filter '{token}'.",
                            ControlPlaneErrorCodes.BadRequest,
                            StatusCodes.Status400BadRequest);
                    }

                    statuses.Add(parsedStatus);
                }
            }
        }

        bool? waitingForHuman = null;
        if (request.Query.TryGetValue("waitingForHuman", out var waitingRaw) && !string.IsNullOrWhiteSpace(waitingRaw.ToString()))
        {
            if (!bool.TryParse(waitingRaw.ToString(), out var parsedWaiting))
            {
                return ErrorResult(
                    $"Invalid waitingForHuman filter '{waitingRaw}'. Expected 'true' or 'false'.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            waitingForHuman = parsedWaiting;
        }

        TaskKind? kind = null;
        if (request.Query.TryGetValue("kind", out var kindRaw) && !string.IsNullOrWhiteSpace(kindRaw.ToString()))
        {
            if (!Enum.TryParse<TaskKind>(kindRaw.ToString(), ignoreCase: true, out var parsedKind) ||
                !Enum.IsDefined(parsedKind))
            {
                return ErrorResult(
                    $"Invalid kind filter '{kindRaw}'. Expected 'Task' or 'Epic'.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            kind = parsedKind;
        }

        int limit = ControlPlaneQueryService.DefaultTaskLimit;
        if (request.Query.TryGetValue("limit", out var limitRaw) && !string.IsNullOrWhiteSpace(limitRaw.ToString()))
        {
            if (!int.TryParse(limitRaw.ToString(), out var parsedLimit) || parsedLimit <= 0)
            {
                return ErrorResult(
                    $"Invalid limit '{limitRaw}'. Expected a positive integer.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            limit = parsedLimit;
        }

        var stageId = request.Query.TryGetValue("stageId", out var stageRaw) ? stageRaw.ToString() : null;
        var search = request.Query.TryGetValue("search", out var searchRaw) ? searchRaw.ToString() : null;

        var query = new ControlPlaneTaskQuery(
            WorkspaceId: workspaceId,
            Statuses: statuses,
            StageId: stageId,
            WaitingForHuman: waitingForHuman,
            Search: search,
            Kind: kind,
            Limit: limit);

        var response = await queryService.GetTasksAsync(query, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> GetTaskByIdAsync(
        int id,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        var task = await queryService.GetTaskByIdAsync(id, cancellationToken);
        if (task == null)
        {
            return ErrorResult(
                $"Task #{id} was not found.",
                ControlPlaneErrorCodes.TaskNotFound,
                StatusCodes.Status404NotFound);
        }

        return Results.Ok(task);
    }

    private static async Task<IResult> GetTaskLogsAsync(
        int id,
        string? stageId,
        string? level,
        int? tail,
        bool? includeStageOutput,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        LogLevel? minLevel = null;
        if (!string.IsNullOrWhiteSpace(level))
        {
            if (!Enum.TryParse<LogLevel>(level.Trim(), ignoreCase: true, out var parsedLevel) ||
                !Enum.IsDefined(parsedLevel))
            {
                return ErrorResult(
                    $"Invalid log level '{level}'.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            minLevel = parsedLevel;
        }

        var effectiveTail = tail ?? ControlPlaneQueryService.DefaultLogTail;
        if (effectiveTail <= 0)
        {
            return ErrorResult(
                $"Invalid tail '{effectiveTail}'. Expected a positive integer.",
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest);
        }

        var logs = await queryService.GetTaskLogsAsync(
            id,
            stageId,
            minLevel,
            effectiveTail,
            includeStageOutput ?? false,
            cancellationToken);

        if (logs == null)
        {
            return ErrorResult(
                $"Task #{id} was not found.",
                ControlPlaneErrorCodes.TaskNotFound,
                StatusCodes.Status404NotFound);
        }

        return Results.Ok(logs);
    }

    private static async Task<IResult> GetTaskDiffAsync(
        int id,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        try
        {
            var diff = await queryService.GetTaskDiffAsync(id, cancellationToken);
            if (diff == null)
            {
                return ErrorResult(
                    $"Task #{id} was not found.",
                    ControlPlaneErrorCodes.TaskNotFound,
                    StatusCodes.Status404NotFound);
            }

            return Results.Ok(diff);
        }
        catch (TaskDiffUnavailableException ex)
        {
            return ErrorResult(
                ex.Message,
                ControlPlaneErrorCodes.DiffUnavailable,
                StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> GetTaskConversationsAsync(
        int id,
        string? stageId,
        int? tail,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        if (tail.HasValue && tail.Value <= 0)
        {
            return ErrorResult(
                $"Invalid tail '{tail.Value}'. Expected a positive integer.",
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest);
        }

        var conversations = await queryService.GetTaskConversationsAsync(id, stageId, tail, cancellationToken);
        if (conversations == null)
        {
            return ErrorResult(
                $"Task #{id} was not found.",
                ControlPlaneErrorCodes.TaskNotFound,
                StatusCodes.Status404NotFound);
        }

        return Results.Ok(conversations);
    }

    private static async Task<IResult> GetDoctorAsync(
        int? workspaceId,
        int? taskId,
        IControlPlaneQueryService queryService,
        CancellationToken cancellationToken)
    {
        if (workspaceId.HasValue && workspaceId.Value <= 0)
        {
            return ErrorResult(
                $"Invalid workspaceId '{workspaceId.Value}'. Expected a positive integer.",
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest);
        }

        if (taskId.HasValue && taskId.Value <= 0)
        {
            return ErrorResult(
                $"Invalid taskId '{taskId.Value}'. Expected a positive integer.",
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest);
        }

        try
        {
            var doctor = await queryService.RunDoctorAsync(workspaceId, taskId, cancellationToken);
            return Results.Ok(doctor);
        }
        catch (TaskNotFoundException ex)
        {
            return ErrorResult(
                ex.Message,
                ControlPlaneErrorCodes.TaskNotFound,
                StatusCodes.Status404NotFound);
        }
        catch (WorkspaceNotFoundException ex)
        {
            return ErrorResult(
                ex.Message,
                ControlPlaneErrorCodes.WorkspaceNotFound,
                StatusCodes.Status404NotFound);
        }
        catch (ArgumentException ex)
        {
            return ErrorResult(
                ex.Message,
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest);
        }
    }

    // ---- Step 12.68B Mutating Handlers ----

    private static async Task<IResult> SyncTasksAsync(
        int id,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        var actor = GetValidatedActor(httpContext);
        try
        {
            var result = await mutationService.SyncTasksAsync(id, actor, cancellationToken);
            return Results.Ok(result);
        }
        catch (TaskMarkdownSyncException ex)
        {
            return RedactedErrorResult(
                secretRedactor,
                ex.Message,
                ControlPlaneErrorCodes.SyncValidationFailed,
                StatusCodes.Status422UnprocessableEntity,
                file: ex.FilePath,
                details: ex.InnerException?.Message);
        }
        catch (Exception ex)
        {
            return MapMutationException(ex, secretRedactor);
        }
    }

    private static Task<IResult> PromoteTaskAsync(
        int id,
        ControlPlanePromoteTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.PromoteTaskAsync(id, request ?? new ControlPlanePromoteTaskRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> PromoteBatchAsync(
        ControlPlanePromoteBatchRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.PromoteBatchAsync(request ?? new ControlPlanePromoteBatchRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RejectTaskAsync(
        int id,
        ControlPlaneReasonRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RejectTaskAsync(id, request ?? new ControlPlaneReasonRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> CancelTaskAsync(
        int id,
        ControlPlaneReasonRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.CancelTaskAsync(id, request ?? new ControlPlaneReasonRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> DemoteTaskAsync(
        int id,
        ControlPlaneDemoteTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.DemoteTaskAsync(id, request ?? new ControlPlaneDemoteTaskRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> AnswerTaskAsync(
        int id,
        ControlPlaneAnswerTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.AnswerTaskAsync(id, request ?? new ControlPlaneAnswerTaskRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RequestChangesAsync(
        int id,
        ControlPlaneRequestChangesRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RequestChangesAsync(id, request ?? new ControlPlaneRequestChangesRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RetryStageAsync(
        int id,
        ControlPlaneRetryStageRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RetryStageAsync(id, request ?? new ControlPlaneRetryStageRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RestartPreserveWorkAsync(
        int id,
        ControlPlaneRestartTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RestartTaskAsync(id, TaskRestartGitMode.PreserveWork, request ?? new ControlPlaneRestartTaskRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RestartHardResetAsync(
        int id,
        ControlPlaneRestartTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RestartTaskAsync(id, TaskRestartGitMode.HardResetToBaseBranch, request ?? new ControlPlaneRestartTaskRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static async Task<IResult> ApproveTaskAsync(
        int id,
        ControlPlaneApproveTaskRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        try
        {
            var (statusCode, response) = await mutationService.ApproveTaskAsync(id, request ?? new ControlPlaneApproveTaskRequest(), GetValidatedActor(httpContext), cancellationToken);
            return Results.Json(response, statusCode: statusCode);
        }
        catch (ControlPlaneMergeConflictException ex)
        {
            return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.MergeConflict, StatusCodes.Status409Conflict);
        }
        catch (Exception ex)
        {
            return MapMutationException(ex, secretRedactor);
        }
    }

    private static Task<IResult> PurgeGitLocksAsync(
        ControlPlanePurgeGitLocksRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.PurgeGitLocksAsync(request ?? new ControlPlanePurgeGitLocksRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> RecreateContainerAsync(
        ControlPlaneRecreateContainerRequest? request,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.RecreateContainerAsync(request ?? new ControlPlaneRecreateContainerRequest(), cancellationToken)));

    private static Task<IResult> ResetRouterAffinityAsync(
        ControlPlaneResetRouterAffinityRequest? request,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.ResetRouterAffinityAsync(request ?? new ControlPlaneResetRouterAffinityRequest(), cancellationToken)));

    private static Task<IResult> PruneStackImagesAsync(
        ControlPlanePruneStackImagesRequest? request,
        HttpContext httpContext,
        IInstanceOwnershipStore ownershipStore,
        IContainerStackImageMaintenanceService stackImageMaintenanceService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        if (!TryValidateActorHeader(httpContext, out _, out var actorError))
        {
            return Task.FromResult(actorError!);
        }

        var effectiveRequest = request ?? new ControlPlanePruneStackImagesRequest();
        if (!effectiveRequest.DryRun && ownershipStore.IsStandby)
        {
            return Task.FromResult(ErrorResult(
                "This NightCodeForge instance is in Standby mode and rejects mutating control-plane requests.",
                ControlPlaneErrorCodes.InstanceStandby,
                StatusCodes.Status409Conflict));
        }

        return ExecuteMutationAsync(
            secretRedactor,
            async () =>
            {
                var result = await stackImageMaintenanceService.PruneStackImagesAsync(
                    effectiveRequest.DryRun,
                    cancellationToken);

                static ControlPlaneStackImageEntryDto MapEntry(StackImageEntry e) => new(
                    ImageTag: e.ImageTag,
                    ImageId: e.ImageId,
                    SizeBytes: e.SizeBytes,
                    CreatedAt: e.CreatedAt,
                    IsReferencedByContainer: e.IsReferencedByContainer,
                    IsProtectedTarget: e.IsProtectedTarget,
                    ProtectionReason: e.ProtectionReason);

                return Results.Ok(new ControlPlanePruneStackImagesResponse(
                    DryRun: result.DryRun,
                    TotalStackImages: result.TotalStackImages,
                    KeptCount: result.KeptCount,
                    CandidateCount: result.CandidateCount,
                    RemovedCount: result.RemovedCount,
                    ReclaimableBytes: result.ReclaimableBytes,
                    ReclaimedBytes: result.ReclaimedBytes,
                    Candidates: result.Candidates.Select(MapEntry).ToList(),
                    Kept: result.Kept.Select(MapEntry).ToList(),
                    RemovedImageTags: result.RemovedImageTags));
            });
    }

    private static Task<IResult> PauseOperationsAsync(
        ControlPlaneOperationsRequest? request,
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.PauseOperationsAsync(request ?? new ControlPlaneOperationsRequest(), GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> ResumeOperationsAsync(
        HttpContext httpContext,
        IControlPlaneMutationService mutationService,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            secretRedactor,
            async () => Results.Ok(await mutationService.ResumeOperationsAsync(GetValidatedActor(httpContext), cancellationToken)));

    private static async Task<IResult> ExecuteMutationAsync(ISecretRedactor secretRedactor, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex)
        {
            return MapMutationException(ex, secretRedactor);
        }
    }

    private static IResult MapMutationException(Exception ex, ISecretRedactor secretRedactor)
    {
        switch (ex)
        {
            case TaskNotFoundException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.TaskNotFound, StatusCodes.Status404NotFound);
            case WorkspaceNotFoundException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.WorkspaceNotFound, StatusCodes.Status404NotFound);
            case DirectoryNotFoundException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.NotFound, StatusCodes.Status404NotFound);
            case KeyNotFoundException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.NotFound, StatusCodes.Status404NotFound);
            case TaskMarkdownSyncException syncEx:
                return RedactedErrorResult(
                    secretRedactor,
                    syncEx.Message,
                    ControlPlaneErrorCodes.SyncValidationFailed,
                    StatusCodes.Status422UnprocessableEntity,
                    file: syncEx.FilePath,
                    details: syncEx.InnerException?.Message);
            case ReturnToSuggestedConfirmationRequiredException confirmEx:
                return Results.Json(
                    new ControlPlaneErrorResponse(
                        secretRedactor.Redact(confirmEx.Message) ?? string.Empty,
                        ControlPlaneErrorCodes.ConfirmationRequired,
                        HasExecutionRun: confirmEx.HasExecutionRun,
                        HasOpenPullRequest: confirmEx.HasOpenPullRequest,
                        DependentTaskIds: confirmEx.DependentTaskIds),
                    statusCode: StatusCodes.Status409Conflict);
            case TaskCannotBeModifiedException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.InvalidTransition, StatusCodes.Status409Conflict);
            case WorkflowValidationException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.ValidationError, StatusCodes.Status422UnprocessableEntity);
            case InvalidOperationException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.InvalidTransition, StatusCodes.Status409Conflict);
            case ArgumentException:
                return RedactedErrorResult(secretRedactor, ex.Message, ControlPlaneErrorCodes.BadRequest, StatusCodes.Status400BadRequest);
            default:
                ExceptionDispatchInfo.Capture(ex).Throw();
                return null!;
        }
    }

    private static IResult RedactedErrorResult(
        ISecretRedactor secretRedactor,
        string message,
        string code,
        int statusCode,
        string? file = null,
        string? details = null)
    {
        var safeMessage = secretRedactor.Redact(message) ?? string.Empty;
        var safeFile = file == null ? null : secretRedactor.Redact(file);
        var safeDetails = details == null ? null : secretRedactor.Redact(details);
        return ErrorResult(safeMessage, code, statusCode, safeFile, safeDetails);
    }

    private static IResult ErrorResult(string message, string code, int statusCode, string? file = null, string? details = null) =>
        Results.Json(new ControlPlaneErrorResponse(message, code, file, details), statusCode: statusCode);
}
