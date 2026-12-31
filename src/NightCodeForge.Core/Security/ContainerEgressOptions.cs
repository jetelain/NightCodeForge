namespace NightCodeForge.Core.Security;

/// <summary>
/// Outbound network egress filtering profiles for Docker sandbox containers.
/// Defaults to <see cref="Unrestricted"/> (opt-in filtering disabled).
/// </summary>
public enum EgressProfile
{
    Unrestricted = 0,
    StrictAirGapped = 1,
    PackageRegistriesOnly = 2,
    EnterpriseIntranetOnly = 3,
    Custom = 4
}

/// <summary>
/// Traffic redirection mode used when container egress filtering is active.
/// </summary>
public enum EgressRedirectionMode
{
    Transparent = 0,
    ExplicitProxy = 1
}

/// <summary>
/// Constants governing Envoy egress proxy configuration, sidecar lifecycle, ports, and structured access logs.
/// </summary>
public static class ContainerEgressConstants
{
    public const string SectionName = "ContainerEgress";
    public const string ConfigDirectoryName = ".nightcodeforge";
    public const string ConfigFileName = "container-egress.json";
    public const string EnvoyImage = "envoyproxy/envoy:v1.31-latest";
    public const int EnvoyUid = 1337;
    public const int EnvoyGid = 1337;
    public const string EnvoyUidEnvVar = "ENVOY_UID";
    public const string EnvoyGidEnvVar = "ENVOY_GID";
    public const string EgressConfigHashLabelKey = "ncf.egress-config.sha256";
    public const int TransparentHttpPort = 15001;
    public const int TransparentHttpsPort = 15002;
    public const int ExplicitProxyPort = 10001;
    public const string SidecarContainerPrefix = "ncf-envoy-";
    public const string ExplicitProxyNetworkName = "ncf-sandbox-internal";
    public const string ExplicitProxyHostName = "ncf-egress-proxy";
    public const string ExplicitProxyUrl = "http://ncf-egress-proxy:10001";
    public const string EnvoyConfigContainerPath = "/etc/envoy/envoy.yaml";
    public const string EnvoyTempDirectoryName = "ncf-envoy";

    public const string ActionAllowed = "ALLOWED";
    public const string ActionBlocked = "BLOCKED";
    public const string ProtocolTls = "TLS";
    public const string ProtocolHttp = "HTTP";
    public const string BlockedResponseBody = "Blocked by NightCodeForge Egress Policy";
    public const int DefaultAuditRingBufferCapacity = 200;
    public const int DefaultBlockedEventCapacity = 50;
    public const string BlockedAlertPrefix = "⚠️ Blocked outbound connection from sandbox:";

    public const string HttpProxyEnvVar = "HTTP_PROXY";
    public const string HttpsProxyEnvVar = "HTTPS_PROXY";
    public const string AllProxyEnvVar = "ALL_PROXY";
    public const string HttpProxyLowerEnvVar = "http_proxy";
    public const string HttpsProxyLowerEnvVar = "https_proxy";
    public const string AllProxyLowerEnvVar = "all_proxy";

    public static readonly IReadOnlyList<string> ProxyEnvironmentVariableNames =
    [
        HttpProxyEnvVar,
        HttpsProxyEnvVar,
        AllProxyEnvVar,
        HttpProxyLowerEnvVar,
        HttpsProxyLowerEnvVar,
        AllProxyLowerEnvVar
    ];

    public static readonly IReadOnlyList<string> DefaultPackageRegistryDomains =
    [
        "api.nuget.org",
        "*.nuget.org",
        "registry.npmjs.org",
        "pypi.org",
        "files.pythonhosted.org",
        "repo.maven.apache.org",
        "repo1.maven.org",
        "crates.io",
        "index.crates.io",
        "static.crates.io"
    ];

    public static readonly IReadOnlyList<string> DefaultEnterpriseIntranetDomains =
    [
        "*.internal",
        "*.corp",
        "*.local"
    ];
}

/// <summary>
/// Configuration options for opt-in Envoy egress proxy sidecar filtering on container sandboxes.
/// Disabled by default (<see cref="Enabled"/> = <see langword="false"/>, <see cref="Profile"/> = <see cref="EgressProfile.Unrestricted"/>).
/// </summary>
public sealed class ContainerEgressOptions
{
    public bool Enabled { get; set; } = false;
    public EgressProfile Profile { get; set; } = EgressProfile.Unrestricted;
    public EgressRedirectionMode RedirectionMode { get; set; } = EgressRedirectionMode.Transparent;
    public List<string> AllowedDomains { get; set; } = [];
    public List<string> EnterpriseIntranetDomains { get; set; } = [.. ContainerEgressConstants.DefaultEnterpriseIntranetDomains];
    public string EnvoyImage { get; set; } = ContainerEgressConstants.EnvoyImage;
    public string? IptablesInitImage { get; set; }

    /// <summary>
    /// Returns <see langword="true"/> only when egress filtering is explicitly enabled and the active profile is restrictive.
    /// </summary>
    public bool IsFilteringActive => Enabled && Profile != EgressProfile.Unrestricted;

    public ContainerEgressOptions Clone() => new()
    {
        Enabled = Enabled,
        Profile = Profile,
        RedirectionMode = RedirectionMode,
        AllowedDomains = [.. AllowedDomains],
        EnterpriseIntranetDomains = [.. EnterpriseIntranetDomains],
        EnvoyImage = EnvoyImage,
        IptablesInitImage = IptablesInitImage
    };
}

/// <summary>
/// Detailed outcome of evaluating a hostname against <see cref="ContainerEgressOptions"/>.
/// </summary>
public sealed record EgressDomainEvaluationResult(
    bool IsAllowed,
    string Reason,
    string? MatchedPattern = null);
