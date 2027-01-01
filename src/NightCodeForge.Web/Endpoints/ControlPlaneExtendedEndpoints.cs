using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Maps Step 12.68C workspace provisioning/lifecycle, secret-safe settings, and disambiguated
/// two-tier memory routes under <c>/api/v1/*</c>.
/// </summary>
public static class ControlPlaneExtendedEndpoints
{
    public static void MapControlPlaneExtendedEndpoints(
        this IEndpointRouteBuilder endpoints,
        RouteGroupBuilder readGroup,
        RouteGroupBuilder tasksGroup,
        RouteGroupBuilder adminMutatingGroup)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(readGroup);
        ArgumentNullException.ThrowIfNull(tasksGroup);
        ArgumentNullException.ThrowIfNull(adminMutatingGroup);

        // Read-only probe: requires Admin scope, intentionally NO Standby write block.
        var adminReadOnlyGroup = endpoints.MapGroup(ControlPlaneEndpoints.RoutePrefix)
            .RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)
            .DisableAntiforgery();

        adminReadOnlyGroup.MapPost("/workspaces/probe", ProbeWorkspaceAsync);
        adminReadOnlyGroup.MapPost("/workspaces/{id:int}/github/test", TestWorkspaceGitHubAsync);
        readGroup.MapGet("/github/status", GetGitHubStatusAsync);

        // Mutating workspace lifecycle routes (Admin + Standby 409).
        adminMutatingGroup.MapPost("/workspaces", CreateWorkspaceAsync);
        adminMutatingGroup.MapPatch("/workspaces/{id:int}", UpdateWorkspaceAsync);
        adminMutatingGroup.MapDelete("/workspaces/{id:int}", RemoveWorkspaceAsync);
        adminMutatingGroup.MapPost("/workspaces/{id:int}/verify", VerifyWorkspaceAsync);

        // Settings routes (GET: Read; PATCH: Admin + Standby 409).
        readGroup.MapGet("/settings/{section}", GetGlobalSettingsAsync);
        adminMutatingGroup.MapPatch("/settings/{section}", PatchGlobalSettingsAsync);
        readGroup.MapGet("/workspaces/{id:int}/settings/{section}", GetWorkspaceSettingsAsync);
        adminMutatingGroup.MapPatch("/workspaces/{id:int}/settings/{section}", PatchWorkspaceSettingsAsync);

        // Disambiguated memory routes (GET: Read; PUT/DELETE local: Tasks + Standby 409).
        readGroup.MapGet("/workspaces/{id:int}/memory", ListMemoryAsync);
        readGroup.MapGet("/workspaces/{id:int}/memory/shared/{*relativePath}", ReadSharedMemoryAsync);
        readGroup.MapGet("/workspaces/{id:int}/memory/local/{fileName}", ReadLocalMemoryAsync);
        tasksGroup.MapPut("/workspaces/{id:int}/memory/local/{fileName}", SetLocalMemoryAsync);
        tasksGroup.MapDelete("/workspaces/{id:int}/memory/local/{fileName}", DeleteLocalMemoryAsync);

        // Live flat LLM inference concurrency scaling routes (Step 12.73).
        readGroup.MapGet("/ops/concurrency", GetConcurrencyAsync);
        adminMutatingGroup.MapPut("/ops/concurrency", SetConcurrencyAsync);
        adminMutatingGroup.MapDelete("/ops/concurrency/pending", CancelPendingConcurrencyAsync);
    }

    // ---- Workspace Provisioning & Lifecycle ----

    private static Task<IResult> ProbeWorkspaceAsync(
        ControlPlaneWorkspaceProbeRequest? request,
        [FromServices] IControlPlaneWorkspaceService workspaceService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await workspaceService.ProbeAsync(request ?? new ControlPlaneWorkspaceProbeRequest(), cancellationToken)));

    private static Task<IResult> CreateWorkspaceAsync(
        ControlPlaneCreateWorkspaceRequest? request,
        [FromServices] IControlPlaneWorkspaceService workspaceService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var created = await workspaceService.CreateAsync(request ?? new ControlPlaneCreateWorkspaceRequest(), cancellationToken);
            return Results.Created($"{ControlPlaneEndpoints.RoutePrefix}/workspaces/{created.Id}", created);
        });

    private static Task<IResult> UpdateWorkspaceAsync(
        int id,
        ControlPlaneUpdateWorkspaceRequest? request,
        [FromServices] IControlPlaneWorkspaceService workspaceService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await workspaceService.UpdateAsync(id, request ?? new ControlPlaneUpdateWorkspaceRequest(), cancellationToken)));

    private static Task<IResult> RemoveWorkspaceAsync(
        int id,
        [FromServices] IControlPlaneWorkspaceService workspaceService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await workspaceService.RemoveAsync(id, cancellationToken)));

    private static Task<IResult> VerifyWorkspaceAsync(
        int id,
        ControlPlaneVerifyWorkspaceRequest? request,
        [FromServices] IWorkspaceVerificationService verificationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var effective = request ?? new ControlPlaneVerifyWorkspaceRequest();
            var result = await verificationService.VerifyWorkspaceAsync(
                id,
                new WorkspaceVerificationRequest(effective.SkipTests, effective.TimeoutSeconds),
                cancellationToken);

            var response = new ControlPlaneVerifyWorkspaceResponse(
                WorkspaceId: result.WorkspaceId,
                WorkspaceName: secretRedactor.Redact(result.WorkspaceName) ?? string.Empty,
                Status: result.Status.ToString(),
                VerifiedAtUtc: result.VerifiedAtUtc,
                BaseBranch: result.BaseBranch,
                VerifiedCommitSha: result.VerifiedCommitSha,
                ContainerImage: secretRedactor.Redact(result.ContainerImage),
                ContainerName: secretRedactor.Redact(result.ContainerName),
                ExecutionMode: result.ExecutionMode,
                SkipTests: result.SkipTests,
                TotalDurationMs: result.TotalDurationMs,
                Summary: secretRedactor.Redact(result.Summary) ?? string.Empty,
                Phases: result.Phases.Select(p => new ControlPlaneVerificationPhaseDto(
                    Phase: p.Phase.ToString(),
                    Name: p.Name,
                    Status: p.Status.ToString(),
                    ExitCode: p.ExitCode,
                    DurationMs: p.DurationMs,
                    Command: secretRedactor.Redact(p.Command),
                    Summary: secretRedactor.Redact(p.Summary) ?? string.Empty,
                    StdoutTail: secretRedactor.Redact(p.StdoutTail),
                    StderrTail: secretRedactor.Redact(p.StderrTail))).ToList(),
                TestSummary: result.TestSummary == null
                    ? null
                    : new ControlPlaneVerificationTestSummaryDto(
                        Total: result.TestSummary.Total,
                        Passed: result.TestSummary.Passed,
                        Failed: result.TestSummary.Failed,
                        AllowNoTests: result.TestSummary.AllowNoTests,
                        UsedFastCategoryFilter: result.TestSummary.UsedFastCategoryFilter),
                RemediationHints: result.RemediationHints
                    .Select(h => secretRedactor.Redact(h) ?? string.Empty)
                    .ToList());

            return Results.Ok(response);
        });

    private static Task<IResult> GetGitHubStatusAsync(
        [FromServices] ControlPlaneGitHubSettingsFacade gitHubFacade,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await gitHubFacade.GetConnectionStatusAsync(cancellationToken)));

    private static Task<IResult> TestWorkspaceGitHubAsync(
        int id,
        [FromServices] ControlPlaneGitHubSettingsFacade gitHubFacade,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await gitHubFacade.TestWorkspaceAccessAsync(id, cancellationToken)));

    // ---- Settings ----

    private static Task<IResult> GetGlobalSettingsAsync(
        string section,
        [FromServices] IControlPlaneSettingsService settingsService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await settingsService.GetGlobalAsync(section, cancellationToken)));

    private static Task<IResult> PatchGlobalSettingsAsync(
        string section,
        [FromBody] JsonElement patch,
        HttpContext httpContext,
        [FromServices] IControlPlaneSettingsService settingsService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await settingsService.PatchGlobalAsync(section, patch, ControlPlaneEndpoints.GetValidatedActor(httpContext), cancellationToken)));

    private static Task<IResult> GetWorkspaceSettingsAsync(
        int id,
        string section,
        [FromServices] IControlPlaneSettingsService settingsService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await settingsService.GetWorkspaceAsync(id, section, cancellationToken)));

    private static Task<IResult> PatchWorkspaceSettingsAsync(
        int id,
        string section,
        [FromBody] JsonElement patch,
        [FromServices] IControlPlaneSettingsService settingsService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await settingsService.PatchWorkspaceAsync(id, section, patch, cancellationToken)));

    // ---- Memory ----

    private static Task<IResult> ListMemoryAsync(
        int id,
        [FromServices] IControlPlaneMemoryService memoryService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await memoryService.ListAsync(id, cancellationToken)));

    private static Task<IResult> ReadSharedMemoryAsync(
        int id,
        string relativePath,
        [FromServices] IControlPlaneMemoryService memoryService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await memoryService.ReadSharedAsync(id, relativePath, cancellationToken)));

    private static Task<IResult> ReadLocalMemoryAsync(
        int id,
        string fileName,
        [FromServices] IControlPlaneMemoryService memoryService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await memoryService.ReadLocalAsync(id, fileName, cancellationToken)));

    private static Task<IResult> SetLocalMemoryAsync(
        int id,
        string fileName,
        ControlPlaneSetMemoryRequest? request,
        [FromServices] IControlPlaneMemoryService memoryService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await memoryService.SetLocalAsync(id, fileName, request ?? new ControlPlaneSetMemoryRequest(), cancellationToken)));

    private static Task<IResult> DeleteLocalMemoryAsync(
        int id,
        string fileName,
        [FromServices] IControlPlaneMemoryService memoryService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await memoryService.DeleteLocalAsync(id, fileName, cancellationToken)));

    // ---- Live Inference Concurrency (Step 12.73) ----

    private static Task<IResult> GetConcurrencyAsync(
        [FromServices] ILlmWorkerConcurrencyManager concurrencyManager,
        [FromServices] ISecretRedactor secretRedactor) =>
        ExecuteAsync(secretRedactor, () =>
            Task.FromResult(Results.Ok(ControlPlaneConcurrencySnapshotResponse.FromSnapshot(concurrencyManager.GetSnapshot()))));

    private static Task<IResult> SetConcurrencyAsync(
        [FromBody] ControlPlaneSetConcurrencyRequest request,
        HttpContext httpContext,
        [FromServices] ILlmWorkerConcurrencyManager concurrencyManager,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var actor = ControlPlaneEndpoints.GetValidatedActor(httpContext);
            var result = await concurrencyManager.RequestConcurrencyChangeAsync(
                request.WorkerCount,
                request.ApplyWhenIdle,
                actor,
                cancellationToken);

            var statusLabel = result.Status == LlmConcurrencyChangeStatus.Applied ? "applied" : "pending";
            var modeLabel = result.Mode == LlmConcurrencyChangeMode.ApplyWhenIdle ? "applyWhenIdle" : "immediate";
            var response = new ControlPlaneSetConcurrencyResponse(
                Status: statusLabel,
                PreviousWorkerCount: result.PreviousWorkerCount,
                TargetWorkerCount: result.TargetWorkerCount,
                Mode: modeLabel,
                Message: result.Message,
                Snapshot: ControlPlaneConcurrencySnapshotResponse.FromSnapshot(result.Snapshot));

            var httpStatus = result.Status == LlmConcurrencyChangeStatus.Applied
                ? StatusCodes.Status200OK
                : StatusCodes.Status202Accepted;

            return Results.Json(response, statusCode: httpStatus);
        });

    private static Task<IResult> CancelPendingConcurrencyAsync(
        HttpContext httpContext,
        [FromServices] ILlmWorkerConcurrencyManager concurrencyManager,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var actor = ControlPlaneEndpoints.GetValidatedActor(httpContext);
            var result = await concurrencyManager.CancelPendingChangeAsync(actor, cancellationToken);
            var response = new ControlPlaneCancelConcurrencyResponse(
                Cancelled: result.Cancelled,
                CancelledTargetWorkerCount: result.CancelledTargetWorkerCount,
                Message: result.Message,
                Snapshot: ControlPlaneConcurrencySnapshotResponse.FromSnapshot(result.Snapshot));
            return Results.Ok(response);
        });

    // ---- Shared Error Mapping ----

    private static async Task<IResult> ExecuteAsync(ISecretRedactor secretRedactor, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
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
            case WorkspaceNotFoundException:
            case MemoryWorkspaceNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.WorkspaceNotFound, StatusCodes.Status404NotFound);
            case UnknownSettingsSectionException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.UnknownSettingsSection, StatusCodes.Status404NotFound);
            case MemoryFileNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.MemoryNotFound, StatusCodes.Status404NotFound);
            case WorkspaceConflictException conflictEx:
                return RedactedError(secretRedactor, conflictEx.Message, conflictEx.ErrorCode, StatusCodes.Status409Conflict);
            case MemoryValidationException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.MemoryValidationError, StatusCodes.Status400BadRequest);
            case MetadataDenyImmutableException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.MetadataDenyImmutable, StatusCodes.Status400BadRequest);
            case InvalidLlmWorkerCountException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.InvalidWorkerCount, StatusCodes.Status400BadRequest);
            case LlmConcurrencyUpdateBlockedException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.InferenceActive, StatusCodes.Status409Conflict);
            case NoPendingConcurrencyChangeException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.NoPendingChange, StatusCodes.Status404NotFound);
            case InstanceStandbyException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.InstanceStandby, StatusCodes.Status409Conflict);
            case SecurityConfigurationException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.ValidationError, StatusCodes.Status400BadRequest);
            case SecretStoreException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.KeyringUnavailable, StatusCodes.Status503ServiceUnavailable);
            case JsonException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.BadRequest, StatusCodes.Status400BadRequest);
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
