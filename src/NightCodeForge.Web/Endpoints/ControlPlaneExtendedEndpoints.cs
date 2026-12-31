using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using NightCodeForge.Core.Exceptions;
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

        // Mutating workspace lifecycle routes (Admin + Standby 409).
        adminMutatingGroup.MapPost("/workspaces", CreateWorkspaceAsync);
        adminMutatingGroup.MapPatch("/workspaces/{id:int}", UpdateWorkspaceAsync);
        adminMutatingGroup.MapDelete("/workspaces/{id:int}", RemoveWorkspaceAsync);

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
        [FromServices] IControlPlaneSettingsService settingsService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await settingsService.PatchGlobalAsync(section, patch, cancellationToken)));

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
