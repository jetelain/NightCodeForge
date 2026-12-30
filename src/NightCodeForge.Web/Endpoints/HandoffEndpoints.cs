using System.Net;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Lifecycle;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

public sealed record HandoffHealthResponse(bool Ready, string OwnershipState, string BootId);

public sealed record HandoffShutdownResponse(bool Accepted, string BootId);

/// <summary>
/// Minimal API endpoints supporting bundle downloads, post-restart reconnect health polling,
/// and loopback graceful shutdown requests from the installer.
/// </summary>
public static class HandoffEndpoints
{
    public const string RoutePrefix = "/api/handoff";
    public const string ShutdownPath = "/shutdown";
    private const string OriginHeaderName = "Origin";
    private const string SecFetchSiteHeaderName = "Sec-Fetch-Site";
    private const string SecFetchSiteNone = "none";
    private static readonly TimeSpan ShutdownFlushDelay = TimeSpan.FromMilliseconds(100);
    public static readonly string CurrentBootId = Guid.NewGuid().ToString("N");

    public static IEndpointRouteBuilder MapHandoffEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup(RoutePrefix);
        group.MapGet("/bundles/{bundleId:guid}", DownloadBundle)
            .RequireAuthorization(AuthPolicyNames.WebUiCookie);
        group.MapGet("/health", GetHealth)
            .AllowAnonymous();
        group.MapPost(ShutdownPath, RequestShutdown)
            .AllowAnonymous();
        return endpoints;
    }

    private static IResult DownloadBundle(Guid bundleId, HandoffDownloadRegistry registry)
    {
        if (!registry.TryGet(bundleId, out var filePath, out var fileName))
        {
            return Results.NotFound();
        }

        return Results.File(filePath, "application/octet-stream", fileDownloadName: fileName);
    }

    private static IResult GetHealth(IInstanceOwnershipStore ownershipStore)
    {
        var state = ownershipStore.GetCurrent().State.ToString();
        return Results.Ok(new HandoffHealthResponse(true, state, CurrentBootId));
    }

    internal static IResult RequestShutdown(
        HttpContext httpContext,
        HostLifecycleMonitor lifecycleMonitor,
        IHostApplicationLifetime lifetime,
        ILoggerFactory loggerFactory)
    {
        if (!IsAllowedShutdownRequest(httpContext))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var logger = loggerFactory.CreateLogger("NightCodeForge.Web.Endpoints.HandoffEndpoints");
        logger.LogInformation(
            "Loopback graceful shutdown requested via {Path} from {RemoteIp}.",
            $"{RoutePrefix}{ShutdownPath}",
            httpContext.Connection.RemoteIpAddress);

        lifecycleMonitor.RequestPlannedExit(
            HostExitCodes.ExitCodeSuccess,
            HostLifecycleMonitor.TriggerGracefulShutdownApi);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ShutdownFlushDelay, lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Justification: Host is already shutting down.
            }

            lifetime.StopApplication();
        });

        return Results.Accepted(value: new HandoffShutdownResponse(true, CurrentBootId));
    }

    internal static bool IsAllowedShutdownRequest(HttpContext? httpContext)
    {
        if (!IsLoopbackRequest(httpContext))
        {
            return false;
        }

        var headers = httpContext!.Request.Headers;
        if (headers.TryGetValue(OriginHeaderName, out var originValues) &&
            originValues.Any(static v => !string.IsNullOrWhiteSpace(v)))
        {
            return false;
        }

        if (headers.TryGetValue(SecFetchSiteHeaderName, out var fetchSiteValues) &&
            fetchSiteValues.Any(static v =>
                !string.IsNullOrWhiteSpace(v) &&
                !string.Equals(v.Trim(), SecFetchSiteNone, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    internal static bool IsLoopbackRequest(HttpContext? httpContext)
    {
        var remoteIp = httpContext?.Connection.RemoteIpAddress;
        if (remoteIp is null)
        {
            return false;
        }

        if (remoteIp.IsIPv4MappedToIPv6)
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        return IPAddress.IsLoopback(remoteIp);
    }
}
