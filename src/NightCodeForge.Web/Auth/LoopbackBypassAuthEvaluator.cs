using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Tailscale;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Result of evaluating whether <c>Security:AllowUnauthenticatedLoopback</c> may authenticate a request.
/// </summary>
public sealed record LoopbackBypassDecision(bool Allowed, string? DenialReason);

/// <summary>
/// Pure safety evaluator enforcing all guardrails for <see cref="SecurityOptions.AllowUnauthenticatedLoopback"/>.
/// Fails closed whenever Tailscale Serve is configured/active, Kestrel binds to any non-loopback address,
/// or the incoming request is not strictly local loopback.
/// </summary>
public static class LoopbackBypassAuthEvaluator
{
    public const string PrincipalName = "local-loopback";
    public const string AuthMethodValue = "loopback-bypass";
    public const string AuthenticationType = "NightCodeForge.LoopbackBypass";

    public static LoopbackBypassDecision Evaluate(
        HttpContext httpContext,
        SecurityOptions securityOptions,
        TailscaleOptions tailscaleOptions,
        bool isTailscaleServeActive,
        IServer server,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(securityOptions);
        ArgumentNullException.ThrowIfNull(tailscaleOptions);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!securityOptions.AllowUnauthenticatedLoopback)
        {
            return new LoopbackBypassDecision(false, "Security:AllowUnauthenticatedLoopback is disabled.");
        }

        if (ApiAuthorizationMiddlewareResultHandler.IsApiRequest(httpContext.Request.Path))
        {
            return new LoopbackBypassDecision(false, "Loopback bypass never applies to /api/* endpoints.");
        }

        var globalDenial = EvaluateGlobalEligibility(tailscaleOptions, isTailscaleServeActive, server, configuration);
        if (globalDenial is not null)
        {
            return new LoopbackBypassDecision(false, globalDenial);
        }

        var remoteIp = httpContext.Connection.RemoteIpAddress;
        if (remoteIp is null || NetworkTypeClassifier.Classify(remoteIp) != ApiKeyNetworkType.Local)
        {
            return new LoopbackBypassDecision(false, "Request remote IP is not loopback.");
        }

        if (HasHeaderValue(httpContext.Request.Headers, "X-Forwarded-For") ||
            HasHeaderValue(httpContext.Request.Headers, "X-Original-For"))
        {
            return new LoopbackBypassDecision(false, "Forwarded request headers disqualify unauthenticated loopback bypass.");
        }

        return new LoopbackBypassDecision(true, null);
    }

    private static bool HasHeaderValue(IHeaderDictionary headers, string headerName) =>
        headers.TryGetValue(headerName, out var values) &&
        values.Any(static v => !string.IsNullOrWhiteSpace(v));

    public static string? EvaluateGlobalEligibility(
        TailscaleOptions tailscaleOptions,
        bool isTailscaleServeActive,
        IServer server,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(tailscaleOptions);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configuration);

        if (tailscaleOptions.AutoServe)
        {
            return "Tailscale:AutoServe is enabled; refusing Security:AllowUnauthenticatedLoopback.";
        }

        if (isTailscaleServeActive)
        {
            return "Tailscale Serve is currently active; refusing Security:AllowUnauthenticatedLoopback.";
        }

        var addresses = ResolveBoundAddresses(server, configuration);
        if (addresses.Count == 0)
        {
            return "No bound Kestrel addresses could be verified as loopback-only; failing closed.";
        }

        foreach (var address in addresses)
        {
            if (!IsExclusiveLoopbackBinding(address))
            {
                return $"Kestrel binding '{address}' is not loopback-only; refusing Security:AllowUnauthenticatedLoopback.";
            }
        }

        return null;
    }

    public static bool IsExclusiveLoopbackBinding(string? rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return false;
        }

        var trimmed = rawAddress.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host.Trim('[', ']');
        if (string.Equals(host, "*", StringComparison.Ordinal) ||
            string.Equals(host, "+", StringComparison.Ordinal) ||
            string.Equals(host, "0.0.0.0", StringComparison.Ordinal) ||
            string.Equals(host, "::", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(host, SecurityOptions.LoopbackHostName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    private static IReadOnlyList<string> ResolveBoundAddresses(IServer server, IConfiguration configuration)
    {
        var serverAddresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (serverAddresses is { Count: > 0 })
        {
            return serverAddresses.Where(static a => !string.IsNullOrWhiteSpace(a)).ToList();
        }

        var configuredUrls = configuration["Urls"];
        if (string.IsNullOrWhiteSpace(configuredUrls))
        {
            return [];
        }

        return configuredUrls
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }
}
