using System.Net;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Http;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Hangfire dashboard authorization filter restricting access strictly to local loopback requests.
/// </summary>
public class HangfireLocalRequestsOnlyAuthorizationFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        if (context is not AspNetCoreDashboardContext aspNetContext)
        {
            return false;
        }

        return Authorize(aspNetContext.HttpContext);
    }

    internal static bool Authorize(HttpContext? httpContext)
    {
        var remoteIp = httpContext?.Connection.RemoteIpAddress;
        if (remoteIp == null)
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
