using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Configuration options for system security, Content Security Policy (CSP), and air-gapped offline operation.
/// </summary>
public class SecurityOptions
{
    public const string SectionName = "Security";
    public const string AirGappedEnvironmentVariable = "NCF_AIR_GAPPED";
    public const string LoopbackHostName = "localhost";
    public const string LoopbackIpv4Address = "127.0.0.1";
    public const string LoopbackIpv6Address = "::1";

    private bool _airGappedMode;

    /// <summary>
    /// Establishes the centralized platform configuration option for air-gapped operations.
    /// When true, external network egress (such as web search or external telemetry) is blocked or deactivated.
    /// Can be set via configuration ("Security:AirGappedMode") or the NCF_AIR_GAPPED environment variable.
    /// Default: false.
    /// </summary>
    public bool AirGappedMode
    {
        get => _airGappedMode || IsAirGappedEnvironmentVariableSet();
        set => _airGappedMode = value;
    }

    /// <summary>
    /// Controls whether the web application emits strict Content Security Policy (CSP) headers on HTTP responses.
    /// Enabled by default for defense-in-depth web hardening.
    /// Default: true.
    /// </summary>
    public bool EnableContentSecurityPolicy { get; set; } = true;

    /// <summary>
    /// Explicitly opts in to bypassing interactive Web UI authentication for direct loopback requests
    /// (<c>127.0.0.1</c> / <c>::1</c>). Automatically refused whenever Tailscale Serve is enabled or active,
    /// or when Kestrel is bound to any non-loopback address.
    /// Default: false (authentication required everywhere, including localhost).
    /// </summary>
    public bool AllowUnauthenticatedLoopback { get; set; } = false;

    public static bool IsExplicitLoopbackHttpUri(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true })
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.DnsSafeHost.Trim('[', ']');
        return string.Equals(host, LoopbackHostName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, LoopbackIpv4Address, StringComparison.Ordinal) ||
               string.Equals(host, LoopbackIpv6Address, StringComparison.Ordinal);
    }

    public static bool IsExplicitLoopbackHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && IsExplicitLoopbackHttpUri(uri);
    }

    public static void ThrowIfNonLoopbackBlockedByAirGap(
        bool airGappedMode,
        Uri? endpoint,
        string operationDescription)
    {
        if (!airGappedMode || IsExplicitLoopbackHttpUri(endpoint))
        {
            return;
        }

        throw CreateAirGappedEndpointException(endpoint?.ToString(), operationDescription);
    }

    public static void ThrowIfNonLoopbackBlockedByAirGap(
        bool airGappedMode,
        string? endpoint,
        string operationDescription)
    {
        if (!airGappedMode || IsExplicitLoopbackHttpUrl(endpoint))
        {
            return;
        }

        throw CreateAirGappedEndpointException(endpoint, operationDescription);
    }

    private static AirGappedOperationException CreateAirGappedEndpointException(
        string? endpoint,
        string operationDescription)
    {
        var displayEndpoint = SanitizeEndpointForDisplay(endpoint);
        return new AirGappedOperationException(
            $"Air-Gapped mode (Security:AirGappedMode) prohibits {operationDescription} to non-loopback endpoint '{displayEndpoint}'. " +
            $"Only explicit loopback endpoints ({LoopbackHostName}, {LoopbackIpv4Address}, {LoopbackIpv6Address}) are permitted.");
    }

    private static string SanitizeEndpointForDisplay(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return "<empty>";
        }

        var trimmed = endpoint.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped);
        }

        return trimmed;
    }

    private static bool IsAirGappedEnvironmentVariableSet()
    {
        var env = Environment.GetEnvironmentVariable(AirGappedEnvironmentVariable);
        return string.Equals(env, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "yes", StringComparison.OrdinalIgnoreCase);
    }
}

