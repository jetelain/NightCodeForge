using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Diagnostics;
using NightCodeForge.Core.Security;
using Pmad.LocalApi.AspNetCore;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// JSON error payload returned by <c>/api/*</c> authentication and authorization failures.
/// Includes both <c>error</c> (companion convention) and <c>code</c> (control-plane convention).
/// </summary>
public sealed record ApiAuthErrorResponse(string Error, string Code);

/// <summary>
/// Native ASP.NET Core <see cref="IAuthorizationMiddlewareResultHandler"/> scoped strictly to <c>/api/*</c> requests.
/// Ensures API challenges return JSON <c>401 Unauthorized</c> with <c>WWW-Authenticate: Bearer</c> and forbidden
/// requests return JSON <c>403 Forbidden</c>, while Web UI routes retain standard <c>/login</c> redirects.
/// </summary>
public sealed class ApiAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    public const string ApiRoutePrefix = "/api";
    public const string UnauthorizedMessage = "Unauthorized: valid NightCodeForge API key or session required.";
    public const string ForbiddenMessage = "Forbidden: insufficient scope or permission for this endpoint.";
    public const string WwwAuthenticateHeaderValue = "Bearer";

    private readonly AuthorizationMiddlewareResultHandler _defaultHandler = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        if (IsApiRequest(context.Request.Path) && !authorizeResult.Succeeded)
        {
            if (authorizeResult.Forbidden)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(
                    new ApiAuthErrorResponse(ForbiddenMessage, ApiAuthErrorCodes.Forbidden),
                    context.RequestAborted);
                return;
            }

            if (authorizeResult.Challenged)
            {
                if (!policy.AuthenticationSchemes.Contains(LocalApiAuthenticationDefaults.CookieScheme, StringComparer.OrdinalIgnoreCase) ||
                    policy.AuthenticationSchemes.Contains(LocalApiAuthenticationDefaults.ApiKeyScheme, StringComparer.OrdinalIgnoreCase) ||
                    policy.AuthenticationSchemes.Count == 0)
                {
                    context.Response.Headers.WWWAuthenticate = WwwAuthenticateHeaderValue;
                }

                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(
                    new ApiAuthErrorResponse(UnauthorizedMessage, ApiAuthErrorCodes.Unauthorized),
                    context.RequestAborted);
                return;
            }
        }

        await _defaultHandler.HandleAsync(next, context, policy, authorizeResult);
    }

    public static bool IsApiRequest(PathString path) =>
        path.StartsWithSegments(ApiRoutePrefix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// <see cref="IExceptionHandler"/> scoped strictly to <c>/api/*</c> requests so unhandled exceptions
/// return the canonical JSON <c>500</c> envelope instead of re-executing the HTML <c>/Error</c> page.
/// Non-API requests return <c>false</c> to fall through to <c>UseExceptionHandler("/Error", createScopeForErrors: true)</c>.
/// </summary>
public sealed class ApiJsonExceptionHandler : IExceptionHandler
{
    public const string InternalErrorMessage = "An unexpected server error occurred.";

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);

        // ExceptionHandlerMiddlewareImpl rewrites Request.Path to ExceptionHandlingPath ("/Error")
        // before invoking IExceptionHandler; read the original failing path from IExceptionHandlerFeature.
        var originalPath = httpContext.Features.Get<IExceptionHandlerFeature>()?.Path;
        var effectivePath = !string.IsNullOrEmpty(originalPath) ? new PathString(originalPath) : httpContext.Request.Path;

        if (!ApiAuthorizationMiddlewareResultHandler.IsApiRequest(effectivePath))
        {
            return false;
        }

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await httpContext.Response.WriteAsJsonAsync(
            new ApiAuthErrorResponse(InternalErrorMessage, ApiAuthErrorCodes.InternalError),
            cancellationToken);
        return true;
    }
}
