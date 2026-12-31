using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Mvc;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Maps Step 12.68D headless and interactive SSE streaming routes for triage and ideation sessions
/// under <c>/api/v1/*</c>.
/// </summary>
public static class ControlPlaneInteractiveEndpoints
{
    private const string EventStreamMediaType = "text/event-stream";

    public static void MapControlPlaneInteractiveEndpoints(
        this IEndpointRouteBuilder endpoints,
        RouteGroupBuilder readGroup,
        RouteGroupBuilder tasksGroup)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(readGroup);
        ArgumentNullException.ThrowIfNull(tasksGroup);

        // ---- Triage routes ----
        tasksGroup.MapPost("/workspaces/{id:int}/triage", StartTriageAsync);
        readGroup.MapGet("/triage/{runId:int}", GetTriageRunAsync);
        readGroup.MapGet("/triage/{runId:int}/stream", StreamTriageRunAsync);
        tasksGroup.MapPost("/triage/{runId:int}/cancel", CancelTriageRunAsync);

        // ---- Ideation session & turn routes ----
        readGroup.MapGet("/workspaces/{id:int}/ideation/sessions", ListIdeationSessionsAsync);
        tasksGroup.MapPost("/workspaces/{id:int}/ideation/sessions", CreateIdeationSessionAsync);
        readGroup.MapGet("/ideation/sessions/{sessionId:int}", GetIdeationSessionAsync);
        tasksGroup.MapDelete("/ideation/sessions/{sessionId:int}", DeleteIdeationSessionAsync);
        tasksGroup.MapPost("/ideation/sessions/{sessionId:int}/messages", SendIdeationMessageAsync);
        tasksGroup.MapPost("/ideation/sessions/{sessionId:int}/questions/{questionGroupId:guid}/answer", AnswerIdeationQuestionAsync);
        tasksGroup.MapPost("/ideation/sessions/{sessionId:int}/cancel", CancelIdeationTurnAsync);
        tasksGroup.MapPost("/ideation/sessions/{sessionId:int}/proposals/{proposalId:int}/accept", AcceptIdeationProposalAsync);
        tasksGroup.MapPost("/ideation/sessions/{sessionId:int}/proposals/{proposalId:int}/reject", RejectIdeationProposalAsync);
    }

    // ---- Triage Handlers ----

    private static Task<IResult> StartTriageAsync(
        int id,
        ControlPlaneStartTriageRequest? request,
        [FromServices] IControlPlaneTriageService triageService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var created = await triageService.StartTriageAsync(
                id,
                request ?? new ControlPlaneStartTriageRequest(),
                cancellationToken);
            return Results.Accepted(created.StatusUrl, created);
        });

    private static Task<IResult> GetTriageRunAsync(
        int runId,
        [FromServices] IControlPlaneTriageService triageService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var status = await triageService.GetRunStatusAsync(runId, cancellationToken);
            if (status == null)
            {
                return RedactedError(
                    secretRedactor,
                    $"Triage run #{runId} was not found.",
                    ControlPlaneErrorCodes.TriageRunNotFound,
                    StatusCodes.Status404NotFound);
            }

            return Results.Ok(status);
        });

    private static async Task<IResult> StreamTriageRunAsync(
        int runId,
        HttpContext httpContext,
        [FromServices] IControlPlaneTriageService triageService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        try
        {
            // Passive observer disconnect: StreamRunAsync stops writing on cancellationToken without cancelling the triage run.
            var found = await triageService.StreamRunAsync(runId, httpContext.Response, cancellationToken);
            if (!found && !httpContext.Response.HasStarted)
            {
                return RedactedError(
                    secretRedactor,
                    $"Triage run #{runId} was not found.",
                    ControlPlaneErrorCodes.TriageRunNotFound,
                    StatusCodes.Status404NotFound);
            }

            return Results.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && httpContext.Response.HasStarted)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (!httpContext.Response.HasStarted)
        {
            return MapException(ex, secretRedactor);
        }
    }

    private static Task<IResult> CancelTriageRunAsync(
        int runId,
        [FromServices] IControlPlaneTriageService triageService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var status = await triageService.CancelRunAsync(runId, cancellationToken);
            if (status == null)
            {
                return RedactedError(
                    secretRedactor,
                    $"Triage run #{runId} was not found.",
                    ControlPlaneErrorCodes.TriageRunNotFound,
                    StatusCodes.Status404NotFound);
            }

            return Results.Ok(status);
        });

    // ---- Ideation Handlers ----

    private static Task<IResult> ListIdeationSessionsAsync(
        int id,
        int? taskId,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            if (taskId.HasValue && taskId.Value <= 0)
            {
                return RedactedError(
                    secretRedactor,
                    $"Invalid taskId '{taskId.Value}'. Expected a positive integer.",
                    ControlPlaneErrorCodes.BadRequest,
                    StatusCodes.Status400BadRequest);
            }

            return Results.Ok(await ideationService.ListSessionsAsync(id, taskId, cancellationToken));
        });

    private static Task<IResult> CreateIdeationSessionAsync(
        int id,
        ControlPlaneCreateIdeationSessionRequest? request,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
        {
            var created = await ideationService.CreateSessionAsync(
                id,
                request ?? new ControlPlaneCreateIdeationSessionRequest(),
                cancellationToken);
            return Results.Created($"{ControlPlaneEndpoints.RoutePrefix}/ideation/sessions/{created.SessionId}", created);
        });

    private static Task<IResult> GetIdeationSessionAsync(
        int sessionId,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.GetSessionAsync(sessionId, cancellationToken)));

    private static Task<IResult> DeleteIdeationSessionAsync(
        int sessionId,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.DeleteSessionAsync(sessionId, cancellationToken)));

    private static async Task<IResult> SendIdeationMessageAsync(
        int sessionId,
        ControlPlaneSendIdeationMessageRequest? request,
        HttpContext httpContext,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken)
    {
        var effectiveRequest = request ?? new ControlPlaneSendIdeationMessageRequest();
        if (AcceptsEventStream(httpContext.Request))
        {
            try
            {
                await ideationService.StreamMessageAsync(
                    sessionId,
                    effectiveRequest,
                    httpContext.Response,
                    cancellationToken);
                return Results.Empty;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && httpContext.Response.HasStarted)
            {
                return Results.Empty;
            }
            catch (Exception ex) when (!httpContext.Response.HasStarted)
            {
                return MapException(ex, secretRedactor);
            }
        }

        return await ExecuteAsync(secretRedactor, async () =>
        {
            var outcome = await ideationService.SendMessageJsonAsync(sessionId, effectiveRequest, cancellationToken);
            if (outcome.ErrorPayload != null)
            {
                return Results.Json(outcome.ErrorPayload, statusCode: outcome.StatusCode);
            }

            return Results.Json(outcome.Payload, statusCode: outcome.StatusCode);
        });
    }

    private static Task<IResult> AnswerIdeationQuestionAsync(
        int sessionId,
        Guid questionGroupId,
        ControlPlaneAnswerQuestionRequest? request,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.AnswerQuestionsAsync(
                sessionId,
                questionGroupId,
                request ?? new ControlPlaneAnswerQuestionRequest(),
                cancellationToken)));

    private static Task<IResult> CancelIdeationTurnAsync(
        int sessionId,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.CancelTurnAsync(sessionId, cancellationToken)));

    private static Task<IResult> AcceptIdeationProposalAsync(
        int sessionId,
        int proposalId,
        ControlPlaneAcceptProposalRequest? request,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.AcceptProposalAsync(
                sessionId,
                proposalId,
                request ?? new ControlPlaneAcceptProposalRequest(),
                cancellationToken)));

    private static Task<IResult> RejectIdeationProposalAsync(
        int sessionId,
        int proposalId,
        [FromServices] IControlPlaneIdeationService ideationService,
        [FromServices] ISecretRedactor secretRedactor,
        CancellationToken cancellationToken) =>
        ExecuteAsync(secretRedactor, async () =>
            Results.Ok(await ideationService.RejectProposalAsync(sessionId, proposalId, cancellationToken)));

    // ---- Shared Helpers ----

    private static bool AcceptsEventStream(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Accept", out var values))
        {
            return false;
        }

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (raw.Contains(EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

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
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.WorkspaceNotFound, StatusCodes.Status404NotFound);
            case TaskNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.TaskNotFound, StatusCodes.Status404NotFound);
            case ConversationNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.SessionNotFound, StatusCodes.Status404NotFound);
            case IdeationProposalNotFoundException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.ProposalNotFound, StatusCodes.Status404NotFound);
            case IdeationTurnInProgressException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.SessionTurnInProgress, StatusCodes.Status409Conflict);
            case IdeationProposalConflictException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.ProposalConflict, StatusCodes.Status409Conflict);
            case TaskCannotBeModifiedException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.InvalidTransition, StatusCodes.Status409Conflict);
            case OperationsPausedException:
                return RedactedError(secretRedactor, ex.Message, ControlPlaneErrorCodes.Conflict, StatusCodes.Status409Conflict);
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
