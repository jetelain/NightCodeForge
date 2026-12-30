using System.Net;
using System.Security.Claims;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.MemoryStorage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public class HangfireLocalRequestsOnlyAuthorizationFilterTests
{
    private sealed class StubDashboardContext(JobStorage storage, DashboardOptions options)
        : DashboardContext(storage, options);

    private static ClaimsPrincipal CreateWebUiCookiePrincipal(
        string authMethod = "cookie",
        string scope = ApiKeyScopes.WebUi,
        string authenticationType = LocalApiAuthenticationDefaults.CookieScheme)
    {
        Claim[] claims =
        [
            new(ClaimTypes.Name, "test-user"),
            new(LocalApiClaimTypes.AuthMethod, authMethod),
            new(LocalApiClaimTypes.Scope, scope)
        ];

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType));
    }

    private static AspNetCoreDashboardContext CreateContext(
        IPAddress? remoteIp,
        string? hostHeader = null,
        ClaimsPrincipal? user = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = remoteIp;
        if (user is not null)
        {
            httpContext.User = user;
        }
        if (!string.IsNullOrEmpty(hostHeader))
        {
            httpContext.Request.Host = HostString.FromUriComponent(hostHeader);
        }

        return new AspNetCoreDashboardContext(
            new MemoryStorage(),
            new DashboardOptions { IgnoreAntiforgeryToken = true },
            httpContext);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Authorize_LoopbackRemoteIpWithAuthenticatedWebUiCookie_ReturnsTrue(string ip)
    {
        var filter = new HangfireLocalRequestsOnlyAuthorizationFilter();
        var context = CreateContext(IPAddress.Parse(ip), "example.com", CreateWebUiCookiePrincipal());

        Assert.True(filter.Authorize(context));
    }

    [Fact]
    public void Authorize_LoopbackWithoutAuthenticationOrWrongMethodOrScope_ReturnsFalse()
    {
        var filter = new HangfireLocalRequestsOnlyAuthorizationFilter();

        // Unauthenticated loopback request -> rejected
        Assert.False(filter.Authorize(CreateContext(IPAddress.Loopback, "localhost")));

        // API key auth method (even on loopback) -> rejected
        Assert.False(filter.Authorize(CreateContext(
            IPAddress.Loopback,
            "localhost",
            CreateWebUiCookiePrincipal(authMethod: "apikey", scope: ApiKeyScopes.Api, authenticationType: LocalApiAuthenticationDefaults.ApiKeyScheme))));

        // Loopback bypass auth method -> rejected
        Assert.False(filter.Authorize(CreateContext(
            IPAddress.Loopback,
            "localhost",
            CreateWebUiCookiePrincipal(authMethod: LoopbackBypassAuthEvaluator.AuthMethodValue, scope: ApiKeyScopes.WebUi, authenticationType: LoopbackBypassAuthEvaluator.AuthenticationType))));

        // Cookie with non-webui scope -> rejected
        Assert.False(filter.Authorize(CreateContext(
            IPAddress.Loopback,
            "localhost",
            CreateWebUiCookiePrincipal(authMethod: "cookie", scope: ApiKeyScopes.Api))));

        // Showcase loopback mode -> allowed on loopback
        Assert.True(filter.Authorize(CreateContext(
            IPAddress.Loopback,
            "localhost",
            CreateWebUiCookiePrincipal(authMethod: ShowcaseLoopbackAuthHandler.AuthMethodValue, scope: ApiKeyScopes.WebUi))));
    }

    [Theory]
    [InlineData("100.64.0.10", "localhost")]
    [InlineData("100.64.0.10", "localhost:5270")]
    [InlineData("192.168.1.50", "127.0.0.1")]
    [InlineData("192.168.1.50", "127.0.0.1:5270")]
    [InlineData("203.0.113.9", "localhost")]
    [InlineData("::ffff:192.168.1.50", "localhost")]
    [InlineData("::ffff:100.64.0.10", "127.0.0.1")]
    public void Authorize_NonLoopbackRemoteIp_ReturnsFalseEvenWithLocalhostHostHeaderAndCookie(string ip, string hostHeader)
    {
        var filter = new HangfireLocalRequestsOnlyAuthorizationFilter();
        var context = CreateContext(IPAddress.Parse(ip), hostHeader, CreateWebUiCookiePrincipal());

        Assert.False(filter.Authorize(context));
    }

    [Fact]
    public async Task Authorize_WithForwardedHeadersLoopbackTrust_RejectsTailscaleProxiedAndSpoofedClients_AndAllowsDirectLoopback()
    {
        var options = new ForwardedHeadersOptions();
        ForwardedHeadersConfiguration.ApplyLoopbackTrust(options);

        var filter = new HangfireLocalRequestsOnlyAuthorizationFilter();
        var storage = new MemoryStorage();
        var dashboardOptions = new DashboardOptions { IgnoreAntiforgeryToken = true };

        async Task<bool> RunThroughMiddlewareAsync(IPAddress peerIp, string hostHeader, string? xForwardedFor)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Connection.RemoteIpAddress = peerIp;
            httpContext.Request.Host = HostString.FromUriComponent(hostHeader);
            httpContext.User = CreateWebUiCookiePrincipal();
            if (!string.IsNullOrEmpty(xForwardedFor))
            {
                httpContext.Request.Headers["X-Forwarded-For"] = xForwardedFor;
            }

            var authorized = false;
            var middleware = new ForwardedHeadersMiddleware(
                ctx =>
                {
                    var dashboardContext = new AspNetCoreDashboardContext(storage, dashboardOptions, ctx);
                    authorized = filter.Authorize(dashboardContext);
                    return Task.CompletedTask;
                },
                NullLoggerFactory.Instance,
                Options.Create(options));

            await middleware.Invoke(httpContext);
            return authorized;
        }

        // Tailscale Serve proxies on 127.0.0.1 with X-Forwarded-For set to the remote tailnet IP -> rejected
        Assert.False(await RunThroughMiddlewareAsync(IPAddress.Loopback, "localhost:5270", "100.64.0.10"));

        // Direct LAN client spoofing both X-Forwarded-For: 127.0.0.1 and Host: localhost -> rejected
        Assert.False(await RunThroughMiddlewareAsync(IPAddress.Parse("192.168.1.50"), "localhost", "127.0.0.1"));

        // Direct loopback client without proxy forwarding (with valid webui cookie) -> allowed
        Assert.True(await RunThroughMiddlewareAsync(IPAddress.Loopback, "localhost:5270", null));
    }

    [Fact]
    public void Authorize_NullOrNonAspNetContextOrMissingRemoteIp_ReturnsFalse()
    {
        var filter = new HangfireLocalRequestsOnlyAuthorizationFilter();

        Assert.False(filter.Authorize((DashboardContext)null!));
        Assert.False(filter.Authorize(new StubDashboardContext(new MemoryStorage(), new DashboardOptions())));
        Assert.False(filter.Authorize(CreateContext(remoteIp: null, hostHeader: "localhost", user: CreateWebUiCookiePrincipal())));
        Assert.False(HangfireLocalRequestsOnlyAuthorizationFilter.Authorize((HttpContext?)null));
    }
}
