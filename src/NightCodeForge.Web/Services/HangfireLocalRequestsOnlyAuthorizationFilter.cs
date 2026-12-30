using System.Net;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Http;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Auth;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Hangfire dashboard authorization filter restricting access strictly to local loopback requests
/// carrying an authenticated <c>LocalApiCookie</c> principal with <see cref="ApiKeyScopes.WebUi"/> scope
/// (or loopback Showcase mode).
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
        if (remoteIp is null)
        {
            return false;
        }

        if (remoteIp.IsIPv4MappedToIPv6)
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        if (!IPAddress.IsLoopback(remoteIp))
        {
            return false;
        }

        var user = httpContext!.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (!user.HasClaim(LocalApiClaimTypes.Scope, ApiKeyScopes.WebUi))
        {
            return false;
        }

        var authMethod = user.FindFirst(LocalApiClaimTypes.AuthMethod)?.Value;
        return string.Equals(authMethod, AuthMethodNames.Cookie, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(authMethod, ShowcaseLoopbackAuthHandler.AuthMethodValue, StringComparison.OrdinalIgnoreCase);
    }
}
