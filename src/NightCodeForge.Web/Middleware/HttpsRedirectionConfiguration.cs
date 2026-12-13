using Microsoft.Extensions.Configuration;

namespace NightCodeForge.Web.Middleware;

/// <summary>
/// Determines whether ASP.NET Core HTTPS redirection should be enabled based on explicit
/// HTTPS ports or <c>https://</c> bindings, avoiding startup/request warnings on HTTP-only
/// launches and redirect loops behind Tailscale TLS termination.
/// </summary>
public static class HttpsRedirectionConfiguration
{
    private const string HttpsPortKey = "https_port";
    private const string AspNetCoreHttpsPortKey = "ASPNETCORE_HTTPS_PORT";
    private const string UrlsKey = "Urls";
    private const string AspNetCoreUrlsKey = "ASPNETCORE_URLS";
    private const string KestrelEndpointsSectionKey = "Kestrel:Endpoints";
    private const string EndpointUrlKey = "Url";
    private const string HttpsSchemePrefix = "https://";
    private const int MaxPort = 65535;

    public static bool ShouldEnableHttpsRedirection(IConfiguration configuration) =>
        ShouldEnableHttpsRedirection(configuration, Environment.GetEnvironmentVariable);

    internal static bool ShouldEnableHttpsRedirection(
        IConfiguration configuration,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var effectiveHttpsPort = FirstNonWhiteSpace(
            configuration[HttpsPortKey],
            configuration[AspNetCoreHttpsPortKey],
            getEnvironmentVariable(AspNetCoreHttpsPortKey),
            getEnvironmentVariable(HttpsPortKey));

        if (IsValidPort(effectiveHttpsPort))
        {
            return true;
        }

        var effectiveUrls = FirstNonWhiteSpace(
            configuration[UrlsKey],
            configuration[AspNetCoreUrlsKey],
            getEnvironmentVariable(AspNetCoreUrlsKey));

        if (ContainsHttpsUrl(effectiveUrls))
        {
            return true;
        }

        var kestrelEndpoints = configuration.GetSection(KestrelEndpointsSectionKey);
        foreach (var child in kestrelEndpoints.GetChildren())
        {
            if (ContainsHttpsUrl(child[EndpointUrlKey]))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FirstNonWhiteSpace(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsValidPort(string? rawPort) =>
        int.TryParse(rawPort?.Trim(), out var port) && port is > 0 and <= MaxPort;

    private static bool ContainsHttpsUrl(string? rawUrls)
    {
        if (string.IsNullOrWhiteSpace(rawUrls))
        {
            return false;
        }

        var parts = rawUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.StartsWith(HttpsSchemePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
