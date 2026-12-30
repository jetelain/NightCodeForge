using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public sealed class EnvoyConfigGeneratorTests
{
    private readonly EnvoyConfigGenerator _sut = new();

    [Fact]
    public void ContainerEgressOptions_DefaultsToDisabledUnrestrictedBroadAccess()
    {
        var options = new ContainerEgressOptions();

        Assert.False(options.Enabled);
        Assert.Equal(EgressProfile.Unrestricted, options.Profile);
        Assert.Equal(EgressRedirectionMode.Transparent, options.RedirectionMode);
        Assert.False(options.IsFilteringActive);
        Assert.Empty(options.AllowedDomains);
        Assert.Equal(ContainerEgressConstants.EnvoyImage, options.EnvoyImage);
        Assert.Null(options.IptablesInitImage);
        Assert.Equal(ContainerEgressConstants.DefaultEnterpriseIntranetDomains, options.EnterpriseIntranetDomains);
    }

    [Fact]
    public void GenerateEnvoyYaml_ThrowsWhenDisabledOrUnrestricted()
    {
        var disabled = new ContainerEgressOptions { Enabled = false, Profile = EgressProfile.PackageRegistriesOnly };
        Assert.Throws<ContainerEgressConfigurationException>(() => _sut.GenerateEnvoyYaml(disabled));

        var unrestricted = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.Unrestricted };
        Assert.Throws<ContainerEgressConfigurationException>(() => _sut.GenerateEnvoyYaml(unrestricted));
    }

    [Fact]
    public void ResolveAllowedDomains_HandlesAllFiveProfiles()
    {
        var unrestricted = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.Unrestricted, AllowedDomains = ["example.com"] };
        Assert.Empty(_sut.ResolveAllowedDomains(unrestricted));

        var airGapped = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.StrictAirGapped, AllowedDomains = ["example.com"] };
        Assert.Empty(_sut.ResolveAllowedDomains(airGapped));

        var packages = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.PackageRegistriesOnly, AllowedDomains = ["evil.example"] };
        var resolvedPackages = _sut.ResolveAllowedDomains(packages);
        Assert.Contains("api.nuget.org", resolvedPackages);
        Assert.Contains("*.nuget.org", resolvedPackages);
        Assert.Contains("registry.npmjs.org", resolvedPackages);
        Assert.Contains("pypi.org", resolvedPackages);
        Assert.Contains("repo.maven.apache.org", resolvedPackages);
        Assert.Contains("crates.io", resolvedPackages);
        Assert.DoesNotContain("evil.example", resolvedPackages);

        var intranet = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.EnterpriseIntranetOnly };
        var resolvedIntranet = _sut.ResolveAllowedDomains(intranet);
        Assert.Contains("*.internal", resolvedIntranet);
        Assert.Contains("*.corp", resolvedIntranet);
        Assert.Contains("*.local", resolvedIntranet);

        var custom = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["  GitHub.com. ", "*.nuget.org", "github.com"]
        };
        var resolvedCustom = _sut.ResolveAllowedDomains(custom);
        Assert.Equal(["github.com", "*.nuget.org"], resolvedCustom);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://api.nuget.org")]
    [InlineData("http://example.com")]
    [InlineData("example.com/path")]
    [InlineData("example.com:443")]
    [InlineData("*")]
    [InlineData("*.example.*")]
    [InlineData("*evil.com")]
    [InlineData("a.*.b.com")]
    [InlineData("example.com\nadmin: {}")]
    [InlineData("bad domain.com")]
    [InlineData(".example.com")]
    [InlineData("example..com")]
    [InlineData("user@example.com")]
    public void ValidateDomainPattern_RejectsInvalidAndInjectionPatterns(string pattern)
    {
        Assert.Throws<ContainerEgressConfigurationException>(() => _sut.ValidateDomainPattern(pattern));
    }

    [Theory]
    [InlineData("api.nuget.org")]
    [InlineData("*.nuget.org")]
    [InlineData("*.internal")]
    [InlineData("sub-1.example.co.uk")]
    public void ValidateDomainPattern_AcceptsValidExactAndLeadingWildcardPatterns(string pattern)
    {
        _sut.ValidateDomainPattern(pattern);
    }

    [Fact]
    public void ValidateOptions_RejectsWhitespaceOrControlCharsInIptablesInitImage()
    {
        var blank = new ContainerEgressOptions { IptablesInitImage = "   " };
        Assert.Throws<ContainerEgressConfigurationException>(() => _sut.ValidateOptions(blank));

        var withNewline = new ContainerEgressOptions { IptablesInitImage = "alpine:3\nrm -rf /" };
        Assert.Throws<ContainerEgressConfigurationException>(() => _sut.ValidateOptions(withNewline));

        var valid = new ContainerEgressOptions { IptablesInitImage = "alpine/iptables:3.20" };
        _sut.ValidateOptions(valid);
    }

    [Fact]
    public void EvaluateDomain_EnforcesExactWildcardAndRejectsSpoofing()
    {
        var options = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["github.com", "*.nuget.org"]
        };

        var exact = _sut.EvaluateDomain("github.com", options);
        Assert.True(exact.IsAllowed);
        Assert.Equal("github.com", exact.MatchedPattern);

        var upperExact = _sut.EvaluateDomain("GITHUB.COM.", options);
        Assert.True(upperExact.IsAllowed);

        var sub = _sut.EvaluateDomain("api.nuget.org", options);
        Assert.True(sub.IsAllowed);
        Assert.Equal("*.nuget.org", sub.MatchedPattern);

        var deepSub = _sut.EvaluateDomain("v3.api.nuget.org", options);
        Assert.True(deepSub.IsAllowed);

        Assert.False(_sut.IsDomainAllowed("nuget.org", options));
        Assert.False(_sut.IsDomainAllowed("evilnuget.org", options));
        Assert.False(_sut.IsDomainAllowed("evil-nuget.org", options));
        Assert.False(_sut.IsDomainAllowed("github.com.evil.com", options));

        var unrestricted = new ContainerEgressOptions { Enabled = false, Profile = EgressProfile.Custom, AllowedDomains = [] };
        Assert.True(_sut.IsDomainAllowed("anything.example.com", unrestricted));

        var strict = new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.StrictAirGapped, AllowedDomains = ["github.com"] };
        Assert.False(_sut.IsDomainAllowed("github.com", strict));
    }

    [Fact]
    public void GenerateEnvoyYaml_EmitsAllListenersInspectorsDynamicForwardProxyAccessLogsAnd403Fallback()
    {
        var options = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["github.com", "*.nuget.org"]
        };

        var yaml = _sut.GenerateEnvoyYaml(options);

        Assert.Contains("transparent_http_egress", yaml);
        Assert.Contains("port_value: 15001", yaml);
        Assert.Contains("envoy.filters.listener.http_inspector", yaml);
        Assert.Contains("transparent_https_egress", yaml);
        Assert.Contains("port_value: 15002", yaml);
        Assert.Contains("envoy.filters.listener.tls_inspector", yaml);
        Assert.Contains("envoy.filters.listener.original_dst", yaml);
        Assert.Contains("explicit_proxy_egress", yaml);
        Assert.Contains("port_value: 10001", yaml);
        Assert.Contains("upgrade_type: CONNECT", yaml);
        Assert.Contains("allow_connect: true", yaml);
        Assert.Contains("original_dst_cluster", yaml);
        Assert.Contains("type: ORIGINAL_DST", yaml);
        Assert.Contains("dynamic_forward_proxy_cluster", yaml);
        Assert.Contains("envoy.clusters.dynamic_forward_proxy", yaml);
        Assert.Contains("envoy.filters.http.dynamic_forward_proxy", yaml);
        Assert.Contains("name: egress_dns_cache", yaml);
        Assert.Contains("dns_lookup_family: V4_ONLY", yaml);
        Assert.Contains("route_not_found", yaml);
        Assert.Contains("blackhole_cluster", yaml);
        Assert.Contains("status: 403", yaml);
        Assert.Contains(ContainerEgressConstants.BlockedResponseBody, yaml);
        Assert.Contains("'github.com'", yaml);
        Assert.Contains("'*.nuget.org'", yaml);
        Assert.Contains("envoy.access_loggers.stdout", yaml);
        Assert.Contains($"action: \"{ContainerEgressConstants.ActionAllowed}\"", yaml);
        Assert.Contains($"action: \"{ContainerEgressConstants.ActionBlocked}\"", yaml);
        Assert.Contains($"protocol: \"{ContainerEgressConstants.ProtocolTls}\"", yaml);
        Assert.Contains($"protocol: \"{ContainerEgressConstants.ProtocolHttp}\"", yaml);
        Assert.Contains("%REQUESTED_SERVER_NAME%", yaml);
        Assert.Contains("%REQ(:AUTHORITY)%", yaml);
        Assert.Contains("%START_TIME%", yaml);
        Assert.Contains("%DOWNSTREAM_LOCAL_ADDRESS%", yaml);
        Assert.Contains("%UPSTREAM_HOST%", yaml);
    }

    [Fact]
    public void GenerateEnvoyYaml_StrictAirGapped_EmitsOnlyBlackholeAnd403Routes()
    {
        var options = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.StrictAirGapped,
            AllowedDomains = ["github.com"]
        };

        var yaml = _sut.GenerateEnvoyYaml(options);

        Assert.DoesNotContain("allowed_http_domains", yaml);
        Assert.DoesNotContain("allowed_explicit_domains", yaml);
        Assert.DoesNotContain("server_names:", yaml);
        Assert.DoesNotContain("'github.com'", yaml);
        Assert.Contains("blocked_http_domains", yaml);
        Assert.Contains("blocked_explicit_domains", yaml);
        Assert.Contains("cluster: blackhole_cluster", yaml);
        Assert.Contains($"action: \"{ContainerEgressConstants.ActionBlocked}\"", yaml);
    }

    [Fact]
    public void GenerateEnvoyYaml_ExplicitProxy_AllowsPlainHttpForAllowedDomainsAndReturns403ForBlockedConnect()
    {
        var options = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["api.nuget.org"]
        };

        var yaml = _sut.GenerateEnvoyYaml(options);

        var allowedStart = yaml.IndexOf("- name: allowed_explicit_domains", StringComparison.Ordinal);
        var blockedStart = yaml.IndexOf("- name: blocked_explicit_domains", StringComparison.Ordinal);
        var httpFiltersStart = yaml.IndexOf("http_filters:", blockedStart, StringComparison.Ordinal);

        Assert.True(allowedStart >= 0 && blockedStart > allowedStart && httpFiltersStart > blockedStart);

        var allowedBlock = yaml[allowedStart..blockedStart];
        Assert.Contains("connect_matcher: {}", allowedBlock);
        Assert.Contains("prefix: \"/\"", allowedBlock);
        Assert.Equal(2, allowedBlock.Split("cluster: dynamic_forward_proxy_cluster", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("status: 403", allowedBlock);

        var blockedBlock = yaml[blockedStart..httpFiltersStart];
        var connectIdx = blockedBlock.IndexOf("connect_matcher: {}", StringComparison.Ordinal);
        var prefixIdx = blockedBlock.IndexOf("prefix: \"/\"", StringComparison.Ordinal);
        Assert.True(connectIdx >= 0 && prefixIdx > connectIdx);
        Assert.Equal(2, blockedBlock.Split("status: 403", StringSplitOptions.None).Length - 1);
    }
}
