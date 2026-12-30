using System.Globalization;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation helper mapping container egress domain models to labels, badge classes,
/// and formatted display strings so Razor components stay strictly presentational.
/// </summary>
public static class EgressPresentationHelper
{
    public const string DefaultUnrestrictedBadgeLabel = "Unrestricted (Default — Broad Network Access)";
    public const string NetAdminSupportedLabel = "NET_ADMIN Supported";
    public const string NetAdminRootlessFallbackLabel = "Rootless Runtime — Explicit Proxy Fallback";
    public const string NetAdminUnknownLabel = "NET_ADMIN Capability Unknown";

    public static IReadOnlyList<EgressProfile> AllProfiles { get; } =
    [
        EgressProfile.Unrestricted,
        EgressProfile.StrictAirGapped,
        EgressProfile.PackageRegistriesOnly,
        EgressProfile.EnterpriseIntranetOnly,
        EgressProfile.Custom
    ];

    public static string GetModeBadgeLabel(bool enabled, EgressProfile profile)
    {
        if (!enabled || profile == EgressProfile.Unrestricted)
        {
            return DefaultUnrestrictedBadgeLabel;
        }

        return $"Restricted — {GetProfileLabel(profile)}";
    }

    public static string GetModeBadgeClass(bool enabled, EgressProfile profile) =>
        enabled && profile != EgressProfile.Unrestricted ? "badge-amber" : "badge-teal";

    public static string GetProfileLabel(EgressProfile profile) => profile switch
    {
        EgressProfile.Unrestricted => "Unrestricted (Default — Broad Network Access)",
        EgressProfile.StrictAirGapped => "Strict Air-Gapped",
        EgressProfile.PackageRegistriesOnly => "Package Registries Only",
        EgressProfile.EnterpriseIntranetOnly => "Enterprise Intranet Only",
        EgressProfile.Custom => "Custom",
        _ => profile.ToString()
    };

    public static string GetProfileDescription(EgressProfile profile) => profile switch
    {
        EgressProfile.Unrestricted =>
            "Opt-in filtering is inactive. Containers keep broad outbound network access with zero Envoy sidecar overhead.",
        EgressProfile.StrictAirGapped =>
            "Blocks all outbound container network access via --network none isolation. Zero Envoy sidecar is launched.",
        EgressProfile.PackageRegistriesOnly =>
            "Allows only built-in package registries (NuGet, npm, PyPI, Maven Central, crates.io).",
        EgressProfile.EnterpriseIntranetOnly =>
            "Allows only your configured enterprise intranet domains (*.internal, *.corp, *.local by default).",
        EgressProfile.Custom =>
            "Allows only the explicit domain patterns listed below.",
        _ => string.Empty
    };

    public static string GetRedirectionModeLabel(EgressRedirectionMode mode) => mode switch
    {
        EgressRedirectionMode.Transparent => "Transparent (Istio-style iptables, Recommended)",
        EgressRedirectionMode.ExplicitProxy => "Explicit HTTP_PROXY (Fallback)",
        _ => mode.ToString()
    };

    public static string GetNetAdminBadgeLabel(bool? supportsNetAdmin, bool isRootless)
    {
        if (!supportsNetAdmin.HasValue)
        {
            return NetAdminUnknownLabel;
        }

        if (supportsNetAdmin.Value)
        {
            return NetAdminSupportedLabel;
        }

        return isRootless ? NetAdminRootlessFallbackLabel : "NET_ADMIN Unavailable — Explicit Proxy Fallback";
    }

    public static string GetNetAdminBadgeClass(bool? supportsNetAdmin) => supportsNetAdmin switch
    {
        true => "badge-emerald",
        false => "badge-amber",
        null => "badge-gray"
    };

    public static string GetActionBadgeClass(string? action)
    {
        if (string.Equals(action, ContainerEgressConstants.ActionBlocked, StringComparison.OrdinalIgnoreCase))
        {
            return "badge-crimson";
        }

        if (string.Equals(action, ContainerEgressConstants.ActionAllowed, StringComparison.OrdinalIgnoreCase))
        {
            return "badge-emerald";
        }

        return "badge-gray";
    }

    public static bool IsBlockedAction(string? action) =>
        string.Equals(action, ContainerEgressConstants.ActionBlocked, StringComparison.OrdinalIgnoreCase);

    public static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public static string FormatFullTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string FormatTarget(string? sni, string destination) =>
        EnvoyEgressAuditService.FormatDisplayTarget(sni, destination);

    public static bool CanEditDomains(EgressProfile profile) =>
        profile is EgressProfile.EnterpriseIntranetOnly or EgressProfile.Custom;
}
