using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Mvc;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Maps Step 12.68E overwatch control-plane routes (queues, LLM runtime, blocked egress,
/// workflow introspection, task friction, metrics, redacted logs, SSE event stream, and
/// granular sandbox helpers) under <c>/api/v1/*</c>.
/// </summary>
public static class ControlPlaneOverwatchEndpoints
{
    public static void MapControlPlaneOverwatchEndpoints(
        this IEndpointRouteBuilder endpoints,
        RouteGroupBuilder readGroup,
        RouteGroupBuilder tasksGroup,
        RouteGroupBuilder adminMutatingGroup)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(readGroup);
        ArgumentNullException.ThrowIfNull(tasksGroup);
        ArgumentNullException.ThrowIfNull(adminMutatingGroup);

        // Queue operations
        readGroup.MapGet("/queue", GetQueueSnapshotAsync);
        tasksGroup.MapPost("/queue/{taskId:int}/promote-urgent", PromoteUrgentAsync);
        adminMutatingGroup.MapPost("/queue/reorder", ReorderQueueAsync);

        // LLM runtime & catalog introspection
        readGroup.MapGet("/llm/status", GetLlmStatusAsync);
        readGroup.MapGet("/llm/models", GetLlmModelsAsync);
        tasksGroup.MapPost("/llm/preload", PreloadLlmModelAsync);

        // Blocked egress telemetry
        readGroup.MapGet("/egress/blocked", GetBlockedEgressAsync);

        // Workflow introspection
        readGroup.MapGet("/workflows", GetWorkflowsAsync);
        readGroup.MapGet("/workflows/{code}", GetWorkflowByCodeAsync);

        // Compact forensics, metrics, redacted logs & reactive SSE stream
        readGroup.MapGet("/tasks/{id:int}/friction", GetTaskFrictionAsync);
        readGroup.MapGet("/metrics/summary", GetMetricsSummaryAsync);
        readGroup.MapGet("/logs", GetLogsAsync);
        readGroup.MapGet("/events/stream", StreamEventsAsync);

        // Granular sandbox helpers (Admin + Standby 409)
        adminMutatingGroup.MapPost("/settings/sandbox/env", UpsertGlobalSandboxEnvAsync);
        adminMutatingGroup.MapDelete("/settings/sandbox/env/{name}", DeleteGlobalSandboxEnvAsync);
        adminMutatingGroup.MapPost("/settings/sandbox/refs", AddGlobalSandboxRefAsync);
        adminMutatingGroup.MapDelete("/settings/sandbox/refs/{alias}", RemoveGlobalSandboxRefAsync);

        adminMutatingGroup.MapPost("/workspaces/{id:int}/settings/sandbox/env", UpsertWorkspaceSandboxEnvAsync);
        adminMutatingGroup.MapDelete("/workspaces/{id:int}/settings/sandbox/env/{name}", DeleteWorkspaceSandboxEnvAsync);
        adminMutatingGroup.MapPost("/workspaces/{id:int}/settings/sandbox/refs", AddWorkspaceSandboxRefAsync);
        adminMutatingGroup.MapDelete("/workspaces/{id:int}/settings/sandbox/refs/{alias}", RemoveWorkspaceSandboxRefAsync);
    }

    // ---- Queue Handlers ----

    private static Task<IResult> GetQueueSnapshotAsync(
        [FromServices] IQueueControlService queueControl,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var s = await queueControl.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(new ControlPlaneQueueSnapshotResponse(
                s.CapturedAtUtc,
                s.Urgent.Select(MapQueueJob).ToList(),
                s.CodeReview.Select(MapQueueJob).ToList(),
                s.Implementation.Select(MapQueueJob).ToList(),
                s.TaskReview.Select(MapQueueJob).ToList(),
                s.Legacy.Select(MapQueueJob).ToList(),
                s.Utility.Select(MapQueueJob).ToList(),
                s.Processing.Select(MapQueueJob).ToList(),
                s.Failed.Select(MapQueueJob).ToList()));
        });

    private static Task<IResult> PromoteUrgentAsync(
        int taskId,
        HttpContext httpContext,
        [FromServices] IQueueControlService queueControl,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var result = await queueControl.PromoteUrgentAsync(
                taskId,
                ControlPlaneEndpoints.GetValidatedActor(httpContext),
                cancellationToken).ConfigureAwait(false);
            return Results.Ok(new ControlPlanePromoteUrgentResponse(
                result.TaskId,
                result.JobId,
                result.TargetQueue,
                result.AlreadyUrgent,
                result.Message));
        });

    private static Task<IResult> ReorderQueueAsync(
        HttpContext httpContext,
        [FromServices] IQueueControlService queueControl,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var result = await queueControl.ReorderAsync(
                ControlPlaneEndpoints.GetValidatedActor(httpContext),
                cancellationToken).ConfigureAwait(false);
            return Results.Ok(new ControlPlaneQueueReorderResponse(
                result.ReorderedCount,
                result.SkippedCount,
                result.Message));
        });

    // ---- LLM Runtime Handlers ----

    private static Task<IResult> GetLlmStatusAsync(
        [FromServices] ILlmRuntimeControlService llmRuntime,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await llmRuntime.GetStatusAsync(cancellationToken).ConfigureAwait(false)));

    private static Task<IResult> GetLlmModelsAsync(
        string? search,
        [FromServices] ILlmRuntimeControlService llmRuntime,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await llmRuntime.GetModelsAsync(search, cancellationToken).ConfigureAwait(false)));

    private static Task<IResult> PreloadLlmModelAsync(
        ControlPlaneLlmPreloadRequest? request,
        HttpContext httpContext,
        [FromServices] ILlmRuntimeControlService llmRuntime,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var modelId = request?.ModelId ?? string.Empty;
            var result = await llmRuntime.PreloadModelAsync(
                modelId,
                request?.ContextTokens,
                ControlPlaneEndpoints.GetValidatedActor(httpContext),
                cancellationToken).ConfigureAwait(false);
            return Results.Ok(result);
        });

    // ---- Egress Telemetry Handler ----

    private static Task<IResult> GetBlockedEgressAsync(
        int? workspaceId,
        int? taskId,
        int? tail,
        [FromServices] IOverwatchDiagnosticsService diagnostics,
        [FromServices] ISecretRedactor secretRedactor) =>
        ExecuteAsync(secretRedactor, () =>
        {
            var report = diagnostics.GetBlockedEgress(
                workspaceId,
                taskId,
                tail ?? OverwatchConstants.DefaultBlockedEgressTail);
            return Task.FromResult(Results.Ok(report));
        });

    // ---- Workflow Introspection Handlers ----

    private static Task<IResult> GetWorkflowsAsync(
        int? workspaceId,
        [FromServices] IWorkflowRepository workflowRepository,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            if (workspaceId.HasValue)
            {
                if (workspaceId.Value <= 0)
                {
                    throw new ArgumentException("Query parameter 'workspaceId' must be a positive integer.");
                }

                _ = await workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false)
                    ?? throw new WorkspaceNotFoundException(workspaceId.Value);
            }

            var workflows = await workflowRepository.GetWorkflowsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            var dtos = workflows.Select(MapWorkflow).ToList();
            return Results.Ok(new ControlPlaneWorkflowsResponse(workspaceId, dtos));
        });

    private static Task<IResult> GetWorkflowByCodeAsync(
        string code,
        int? workspaceId,
        [FromServices] IWorkflowRepository workflowRepository,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            if (workspaceId.HasValue)
            {
                if (workspaceId.Value <= 0)
                {
                    throw new ArgumentException("Query parameter 'workspaceId' must be a positive integer.");
                }

                _ = await workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false)
                    ?? throw new WorkspaceNotFoundException(workspaceId.Value);
            }

            var workflow = await workflowRepository.FindByCodeAsync(code, workspaceId, cancellationToken).ConfigureAwait(false)
                ?? throw WorkflowNotFoundException.ForCode(code);

            return Results.Ok(MapWorkflow(workflow));
        });

    // ---- Friction, Metrics, Logs & SSE Watch Stream Handlers ----

    private static Task<IResult> GetTaskFrictionAsync(
        int id,
        [FromServices] IOverwatchDiagnosticsService diagnostics,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await diagnostics.GetTaskFrictionAsync(id, cancellationToken).ConfigureAwait(false)));

    private static Task<IResult> GetMetricsSummaryAsync(
        int? workspaceId,
        int? days,
        [FromServices] IOverwatchDiagnosticsService diagnostics,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await diagnostics.GetMetricsSummaryAsync(
                workspaceId,
                days ?? OverwatchConstants.DefaultMetricsDays,
                cancellationToken).ConfigureAwait(false)));

    private static Task<IResult> GetLogsAsync(
        string? source,
        string? level,
        int? tail,
        [FromServices] IOverwatchDiagnosticsService diagnostics,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await diagnostics.GetLogsAsync(
                source ?? OverwatchConstants.LogSourceApp,
                level,
                tail ?? OverwatchConstants.DefaultLogTail,
                cancellationToken).ConfigureAwait(false)));

    private static async Task StreamEventsAsync(
        HttpContext httpContext,
        int? workspaceId,
        string? events,
        [FromServices] IControlPlaneEventStreamService eventStream,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        if (workspaceId.HasValue && workspaceId.Value <= 0)
        {
            await RedactedError(
                secretRedactor,
                "Query parameter 'workspaceId' must be a positive integer.",
                ControlPlaneErrorCodes.BadRequest,
                StatusCodes.Status400BadRequest).ExecuteAsync(httpContext).ConfigureAwait(false);
            return;
        }

        HashSet<string>? eventTypeFilter = null;
        if (!string.IsNullOrWhiteSpace(events))
        {
            eventTypeFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawToken in events.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!ControlPlaneEventTypes.All.Contains(rawToken, StringComparer.OrdinalIgnoreCase))
                {
                    await RedactedError(
                        secretRedactor,
                        $"Invalid event type '{rawToken}'. Allowed types: {string.Join(", ", ControlPlaneEventTypes.All)}.",
                        ControlPlaneErrorCodes.BadRequest,
                        StatusCodes.Status400BadRequest).ExecuteAsync(httpContext).ConfigureAwait(false);
                    return;
                }

                eventTypeFilter.Add(rawToken);
            }
        }

        SseStreamWriter.ConfigureHeaders(httpContext.Response);
        await SseStreamWriter.WriteKeepaliveAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);

        await using var enumerator = eventStream
            .SubscribeAsync(workspaceId, eventTypeFilter, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var heartbeatInterval = SseStreamWriter.DefaultHeartbeatInterval;
        ValueTask<bool>? moveNextTask = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                moveNextTask ??= enumerator.MoveNextAsync();
                if (moveNextTask.Value.IsCompleted)
                {
                    var hasNext = await moveNextTask.Value.ConfigureAwait(false);
                    moveNextTask = null;
                    if (!hasNext)
                    {
                        break;
                    }

                    var ev = enumerator.Current;
                    await SseStreamWriter.WriteEventAsync(httpContext.Response, ev.EventType, ev, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                var pending = moveNextTask.Value.AsTask();
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(heartbeatInterval, delayCts.Token);
                var completed = await Task.WhenAny(pending, delay).ConfigureAwait(false);
                if (completed == pending)
                {
                    await delayCts.CancelAsync().ConfigureAwait(false);
                    var hasNext = await pending.ConfigureAwait(false);
                    moveNextTask = null;
                    if (!hasNext)
                    {
                        break;
                    }

                    var ev = enumerator.Current;
                    await SseStreamWriter.WriteEventAsync(httpContext.Response, ev.EventType, ev, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await SseStreamWriter.WriteKeepaliveAsync(httpContext.Response, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Passive client disconnect; normal exit.
        }
    }

    // ---- Granular Sandbox Helpers ----

    private static Task<IResult> UpsertGlobalSandboxEnvAsync(
        ControlPlaneSandboxEnvUpsertRequest? request,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, () => UpsertSandboxEnvCoreAsync(null, request, sandboxUiService, cancellationToken));

    private static Task<IResult> UpsertWorkspaceSandboxEnvAsync(
        int id,
        ControlPlaneSandboxEnvUpsertRequest? request,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            _ = await workspaceRepository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(id);
            return await UpsertSandboxEnvCoreAsync(id, request, sandboxUiService, cancellationToken).ConfigureAwait(false);
        });

    private static async Task<IResult> UpsertSandboxEnvCoreAsync(
        int? workspaceId,
        ControlPlaneSandboxEnvUpsertRequest? request,
        ISandboxCustomizationUiService sandboxUiService,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Environment variable 'name' is required.");
        }

        var name = request.Name.Trim();
        var allowIdeation = ParseScopeAllowIdeation(request.Scope);

        if (workspaceId.HasValue)
        {
            var snapshot = await sandboxUiService.GetWorkspaceSnapshotAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false);
            var existing = snapshot.LocalEnvVars.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));

            if (existing is null)
            {
                var created = await sandboxUiService.CreateWorkspaceEnvVarAsync(
                    workspaceId.Value,
                    new CreateSandboxEnvVarRequest(name, request.IsSecret, request.Value, SandboxEnvExposurePolicy.OptIn, allowIdeation, request.Description),
                    cancellationToken).ConfigureAwait(false);
                EnsureSuccess(created);
                return Results.Ok(new ControlPlaneSandboxActionResponse(true, name, workspaceId, created.Message ?? $"Created workspace sandbox variable '{name}'."));
            }

            if (existing.IsSecret != request.IsSecret)
            {
                throw new ArgumentException($"Variable '{name}' already exists with isSecret={existing.IsSecret}. Delete it before changing its secret flag.");
            }

            var updated = await sandboxUiService.UpdateWorkspaceEnvVarAsync(
                workspaceId.Value,
                new UpdateSandboxEnvVarRequest(existing.Id, name, existing.IsSecret ? null : request.Value ?? existing.PlainValue, SandboxEnvExposurePolicy.OptIn, allowIdeation, request.Description ?? existing.Description),
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(updated);

            if (existing.IsSecret && request.Value is not null)
            {
                var sec = request.Value.Length == 0
                    ? await sandboxUiService.ClearWorkspaceSecretAsync(workspaceId.Value, existing.Id, cancellationToken).ConfigureAwait(false)
                    : await sandboxUiService.SetWorkspaceSecretAsync(workspaceId.Value, existing.Id, request.Value, cancellationToken).ConfigureAwait(false);
                EnsureSuccess(sec);
            }

            return Results.Ok(new ControlPlaneSandboxActionResponse(true, name, workspaceId, $"Updated workspace sandbox variable '{name}'."));
        }
        else
        {
            var snapshot = await sandboxUiService.GetGlobalSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var existing = snapshot.EnvVars.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
            var defaultPolicy = request.IsSecret ? SandboxEnvExposurePolicy.OptIn : SandboxEnvExposurePolicy.AllWorkspaces;

            if (existing is null)
            {
                var created = await sandboxUiService.CreateGlobalEnvVarAsync(
                    new CreateSandboxEnvVarRequest(name, request.IsSecret, request.Value, defaultPolicy, allowIdeation, request.Description),
                    cancellationToken).ConfigureAwait(false);
                EnsureSuccess(created);
                return Results.Ok(new ControlPlaneSandboxActionResponse(true, name, null, created.Message ?? $"Created global sandbox variable '{name}'."));
            }

            if (existing.IsSecret != request.IsSecret)
            {
                throw new ArgumentException($"Variable '{name}' already exists with isSecret={existing.IsSecret}. Delete it before changing its secret flag.");
            }

            var updated = await sandboxUiService.UpdateGlobalEnvVarAsync(
                new UpdateSandboxEnvVarRequest(existing.Id, name, existing.IsSecret ? null : request.Value ?? existing.PlainValue, existing.ExposurePolicy, allowIdeation, request.Description ?? existing.Description),
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(updated);

            if (existing.IsSecret && request.Value is not null)
            {
                var sec = request.Value.Length == 0
                    ? await sandboxUiService.ClearGlobalSecretAsync(existing.Id, cancellationToken).ConfigureAwait(false)
                    : await sandboxUiService.SetGlobalSecretAsync(existing.Id, request.Value, cancellationToken).ConfigureAwait(false);
                EnsureSuccess(sec);
            }

            return Results.Ok(new ControlPlaneSandboxActionResponse(true, name, null, $"Updated global sandbox variable '{name}'."));
        }
    }

    private static Task<IResult> DeleteGlobalSandboxEnvAsync(
        string name,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var snapshot = await sandboxUiService.GetGlobalSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var existing = snapshot.EnvVars.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Global sandbox environment variable '{name}' was not found.");
            var deleted = await sandboxUiService.DeleteGlobalEnvVarAsync(existing.Id, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(deleted);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, existing.Name, null, $"Removed global sandbox variable '{existing.Name}'."));
        });

    private static Task<IResult> DeleteWorkspaceSandboxEnvAsync(
        int id,
        string name,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            _ = await workspaceRepository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(id);
            var snapshot = await sandboxUiService.GetWorkspaceSnapshotAsync(id, cancellationToken).ConfigureAwait(false);
            var existing = snapshot.LocalEnvVars.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Workspace #{id} sandbox environment variable '{name}' was not found.");
            var deleted = await sandboxUiService.DeleteWorkspaceEnvVarAsync(id, existing.Id, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(deleted);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, existing.Name, id, $"Removed workspace sandbox variable '{existing.Name}'."));
        });

    private static Task<IResult> AddGlobalSandboxRefAsync(
        ControlPlaneSandboxRefAddRequest? request,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Alias) || string.IsNullOrWhiteSpace(request.HostPath))
            {
                throw new ArgumentException("Both 'alias' and 'hostPath' are required.");
            }

            var canonicalPath = Path.GetFullPath(request.HostPath.Trim());
            var alias = request.Alias.Trim();
            var created = await sandboxUiService.CreateGlobalReferenceMountAsync(
                new CreateSandboxRefMountRequest(alias, SandboxReferenceSourceKind.HostDirectory, null, canonicalPath, request.Description),
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(created);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, alias, null, created.Message ?? $"Added global reference mount '/workspace/refs/{alias}' (:ro)."));
        });

    private static Task<IResult> RemoveGlobalSandboxRefAsync(
        string alias,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var snapshot = await sandboxUiService.GetGlobalSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var existing = snapshot.ReferenceMounts.FirstOrDefault(m => string.Equals(m.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Global sandbox reference mount '{alias}' was not found.");
            var deleted = await sandboxUiService.DeleteGlobalReferenceMountAsync(existing.Id, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(deleted);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, existing.Alias, null, $"Removed global reference mount '{existing.Alias}'."));
        });

    private static Task<IResult> AddWorkspaceSandboxRefAsync(
        int id,
        ControlPlaneSandboxRefAddRequest? request,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            _ = await workspaceRepository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(id);
            if (request is null || string.IsNullOrWhiteSpace(request.Alias) || string.IsNullOrWhiteSpace(request.HostPath))
            {
                throw new ArgumentException("Both 'alias' and 'hostPath' are required.");
            }

            var canonicalPath = Path.GetFullPath(request.HostPath.Trim());
            var alias = request.Alias.Trim();
            var created = await sandboxUiService.CreateWorkspaceReferenceMountAsync(
                id,
                new CreateSandboxRefMountRequest(alias, SandboxReferenceSourceKind.HostDirectory, null, canonicalPath, request.Description),
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(created);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, alias, id, created.Message ?? $"Added workspace reference mount '/workspace/refs/{alias}' (:ro)."));
        });

    private static Task<IResult> RemoveWorkspaceSandboxRefAsync(
        int id,
        string alias,
        [FromServices] IWorkspaceRepository workspaceRepository,
        [FromServices] ISandboxCustomizationUiService sandboxUiService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            _ = await workspaceRepository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(id);
            var snapshot = await sandboxUiService.GetWorkspaceSnapshotAsync(id, cancellationToken).ConfigureAwait(false);
            var existing = snapshot.ReferenceMounts.FirstOrDefault(m => string.Equals(m.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Workspace #{id} sandbox reference mount '{alias}' was not found.");
            var deleted = await sandboxUiService.DeleteWorkspaceReferenceMountAsync(id, existing.MountId, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(deleted);
            return Results.Ok(new ControlPlaneSandboxActionResponse(true, existing.Alias, id, $"Removed workspace reference mount '{existing.Alias}'."));
        });

    // ---- Mapping & Error Helpers ----

    private static ControlPlaneQueueJobDto MapQueueJob(QueueJobEntry entry) => new(
        entry.JobId,
        entry.TaskId,
        entry.WorkspaceId,
        entry.TaskTitle,
        entry.StageId,
        entry.QueueName,
        entry.Priority,
        entry.Status,
        entry.EnqueuedAtUtc,
        entry.AgeSeconds);

    private static ControlPlaneWorkflowDto MapWorkflow(WorkflowDefinition wf) => new(
        wf.Id,
        wf.Code,
        wf.Name,
        wf.Description,
        wf.Icon,
        wf.ExecutionMode.ToString(),
        wf.IsDefault,
        wf.WorkspaceId,
        wf.Stages
            .OrderBy(s => s.SequenceOrder)
            .Select(s => new ControlPlaneWorkflowStageDto(
                s.StageId,
                s.DisplayName,
                s.Kind.ToString(),
                s.SequenceOrder,
                s.QueueTier.ToString(),
                null))
            .ToList());

    private static bool ParseScopeAllowIdeation(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return false;
        }

        return scope.Trim().ToLowerInvariant() switch
        {
            "standard" => false,
            "ideation" or "both" => true,
            _ => throw new ArgumentException($"Invalid sandbox env scope '{scope}'. Expected: standard, ideation, or both.")
        };
    }

    private static void EnsureSuccess(SandboxCustomizationActionResult result)
    {
        if (!result.Succeeded)
        {
            throw new ArgumentException(result.ErrorMessage ?? "Sandbox customization update failed.");
        }
    }

    private static async Task<IResult> ExecuteAsync(ISecretRedactor secretRedactor, Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return MapException(ex, secretRedactor);
        }
    }

    private static IResult MapException(Exception ex, ISecretRedactor secretRedactor)
    {
        switch (ex)
        {
            case QueueJobNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.QueueJobNotFound, StatusCodes.Status404NotFound);
            case ModelNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.ModelNotFound, StatusCodes.Status404NotFound);
            case WorkflowNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.WorkflowNotFound, StatusCodes.Status404NotFound);
            case TaskNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.TaskNotFound, StatusCodes.Status404NotFound);
            case WorkspaceNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.WorkspaceNotFound, StatusCodes.Status404NotFound);
            case KeyNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.NotFound, StatusCodes.Status404NotFound);
            case InvalidLogSourceException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.InvalidLogSource, StatusCodes.Status400BadRequest);
            case MetadataDenyImmutableException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.MetadataDenyImmutable, StatusCodes.Status400BadRequest);
            case SecretStoreException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.KeyringUnavailable, StatusCodes.Status503ServiceUnavailable);
            case ArgumentException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.BadRequest, StatusCodes.Status400BadRequest);
            case InvalidOperationException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.Conflict, StatusCodes.Status409Conflict);
            default:
                ExceptionDispatchInfo.Capture(ex).Throw();
                return null!;
        }
    }

    private static IResult RedactedError(ISecretRedactor secretRedactor, string message, string code, int statusCode)
    {
        var safeMessage = secretRedactor.Redact(message) ?? string.Empty;
        return Results.Json(new ControlPlaneErrorResponse(safeMessage, code), statusCode: statusCode);
    }
}
