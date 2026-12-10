using NightCodeForge.Core.Handoff;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Endpoints;

public sealed record HandoffHealthResponse(bool Ready, string OwnershipState, string BootId);

/// <summary>
/// Minimal API endpoints supporting bundle downloads and post-restart reconnect health polling.
/// </summary>
public static class HandoffEndpoints
{
    public const string RoutePrefix = "/api/handoff";
    public static readonly string CurrentBootId = Guid.NewGuid().ToString("N");

    public static IEndpointRouteBuilder MapHandoffEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup(RoutePrefix);
        group.MapGet("/bundles/{bundleId:guid}", DownloadBundle);
        group.MapGet("/health", GetHealth);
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
}
