using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class ContainerEgressSettingsTabTests : BunitContext, IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly EnvoyConfigGenerator _configGenerator = new();
    private readonly ContainerEgressSettingsService _settingsService;
    private readonly EnvoyEgressAuditService _auditService;
    private readonly Mock<IEnvoyEgressProxyManager> _proxyManagerMock = new();
    private readonly Mock<IWslMetadataService> _wslMetadataMock = new();

    public ContainerEgressSettingsTabTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-egress-web-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, ContainerEgressConstants.ConfigFileName);

        _settingsService = new ContainerEgressSettingsService(
            _configPath,
            Options.Create(new ContainerEgressOptions()),
            _configGenerator,
            NullLogger<ContainerEgressSettingsService>.Instance);

        _auditService = new EnvoyEgressAuditService(
            Mock.Of<IOperationsTelemetryService>(),
            NullLogger<EnvoyEgressAuditService>.Instance);

        _proxyManagerMock
            .Setup(p => p.ProbeNetAdminSupportAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NetAdminCapabilityResult(
                SupportsNetAdmin: true,
                IsRootless: false,
                Reason: "Rootful Docker supports --cap-add=NET_ADMIN."));

        _wslMetadataMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");

        Services.AddSingleton<IContainerEgressSettingsService>(_settingsService);
        Services.AddSingleton<IEnvoyConfigGenerator>(_configGenerator);
        Services.AddSingleton<IEnvoyEgressProxyManager>(_proxyManagerMock.Object);
        Services.AddSingleton<IEnvoyEgressAuditService>(_auditService);
        Services.AddSingleton(Options.Create(new ExecutionEnvironmentProviderOptions
        {
            WslExecutable = "custom-wsl.exe",
            DefaultWslDistribution = "Ubuntu-Dev"
        }));
        Services.AddSingleton(_wslMetadataMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);
    }

    public new void Dispose()
    {
        base.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void InitialRender_DefaultsToDisabledUnrestricted_WithInactiveAuditStateAndNetAdminBadge()
    {
        var cut = Render<ContainerEgressSettingsTab>();

        cut.WaitForState(() => !cut.Find("#btn-save-egress-settings").HasAttribute("disabled"));

        Assert.False(cut.Find("#egress-enabled-toggle").HasAttribute("checked"));
        Assert.Contains("Unrestricted (Default — Broad Network Access)", cut.Find("#egress-mode-badge").TextContent);
        Assert.Contains("NET_ADMIN Supported", cut.Find("#egress-netadmin-badge").TextContent);
        Assert.Contains("currently disabled", cut.Find("#egress-audit-empty").TextContent);
        Assert.Equal(_configPath, cut.Find("#egress-config-filepath").TextContent);
        _proxyManagerMock.Verify(p => p.ProbeNetAdminSupportAsync(
            OperatingSystem.IsWindows(),
            OperatingSystem.IsWindows() ? "Ubuntu-Dev" : null,
            "custom-wsl.exe",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ProbeNetAdmin_RootlessRuntime_ShowsFallbackBadge()
    {
        _proxyManagerMock
            .Setup(p => p.ProbeNetAdminSupportAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NetAdminCapabilityResult(
                SupportsNetAdmin: false,
                IsRootless: true,
                Reason: "Rootless runtime restricts NET_ADMIN."));

        var cut = Render<ContainerEgressSettingsTab>();

        cut.WaitForState(() => cut.Find("#egress-netadmin-badge").TextContent.Contains("Rootless Runtime"));
        Assert.Contains("Explicit Proxy Fallback", cut.Find("#egress-netadmin-badge").TextContent);
    }

    [Fact]
    public async Task CorruptJsonOnDisk_DisablesSaveUntilExplicitReset()
    {
        await File.WriteAllTextAsync(_configPath, "{ invalid json");

        var cut = Render<ContainerEgressSettingsTab>();

        cut.WaitForState(() => cut.FindAll("#egress-corrupt-config-banner").Count == 1);
        Assert.True(cut.Find("#btn-save-egress-settings").HasAttribute("disabled"));

        cut.Find("#btn-reset-corrupt-egress-config").Click();
        cut.WaitForState(() => cut.FindAll("#egress-corrupt-config-banner").Count == 0);
        Assert.False(cut.Find("#btn-save-egress-settings").HasAttribute("disabled"));

        cut.Find("#btn-save-egress-settings").Click();
        var reloaded = await _settingsService.GetConfigAsync();
        Assert.False(reloaded.Enabled);
        Assert.Equal(EgressProfile.Unrestricted, reloaded.Profile);
    }

    [Fact]
    public async Task EnableProfileSwitching_DomainCrud_TestDomain_AndSaveRoundTrip()
    {
        var cut = Render<ContainerEgressSettingsTab>();
        cut.WaitForState(() => !cut.Find("#btn-save-egress-settings").HasAttribute("disabled"));

        // Enabling toggle from Unrestricted switches to PackageRegistriesOnly
        cut.Find("#egress-enabled-toggle").Change(true);
        Assert.Contains("Package Registries Only", cut.Find("#egress-mode-badge").TextContent);
        Assert.Contains("api.nuget.org", cut.Find("#egress-patterns-table").TextContent);

        // Switch redirection mode to ExplicitProxy
        cut.Find("#egress-mode-explicit").Change(true);

        // Switch to Custom profile and validate invalid pattern
        cut.Find("#egress-profile-select").Change(nameof(EgressProfile.Custom));
        cut.Find("#egress-new-pattern-input").Input("https://bad-pattern.com");
        cut.Find("#egress-add-pattern-btn").Click();
        Assert.NotNull(cut.Find("#egress-settings-error"));

        // Add valid patterns
        cut.Find("#egress-new-pattern-input").Input("*.nuget.org");
        cut.Find("#egress-add-pattern-btn").Click();
        cut.Find("#egress-new-pattern-input").Input("github.com");
        cut.Find("#egress-add-pattern-btn").Click();
        Assert.Contains("*.nuget.org", cut.Find("#egress-patterns-table").TextContent);
        Assert.Contains("github.com", cut.Find("#egress-patterns-table").TextContent);

        // Test Domain: allowed + blocked + stale clear
        cut.Find("#egress-test-domain-input").Input("api.nuget.org");
        cut.Find("#egress-test-domain-btn").Click();
        var result = cut.Find("#egress-test-result");
        Assert.Equal("status", result.GetAttribute("role"));
        Assert.Equal("polite", result.GetAttribute("aria-live"));
        Assert.Equal("Allowed", cut.Find("#egress-test-result-badge").TextContent.Trim());

        cut.Find("#egress-test-domain-input").Input("malicious-domain.com");
        Assert.Empty(cut.FindAll("#egress-test-result"));
        cut.Find("#egress-test-domain-btn").Click();
        Assert.Equal("Blocked", cut.Find("#egress-test-result-badge").TextContent.Trim());

        // Save round-trip
        cut.Find("#btn-save-egress-settings").Click();
        cut.WaitForState(() => cut.FindAll("#egress-settings-success").Count == 1);

        var saved = await _settingsService.GetConfigAsync();
        Assert.True(saved.Enabled);
        Assert.Equal(EgressProfile.Custom, saved.Profile);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, saved.RedirectionMode);
        Assert.Equal(["*.nuget.org", "github.com"], saved.AllowedDomains);

        // Remove pattern
        cut.Find("button[data-remove-domain='github.com']").Click();
        Assert.DoesNotContain("github.com", cut.Find("#egress-patterns-table").TextContent);

        // Selecting Unrestricted syncs enabled toggle off
        cut.Find("#egress-profile-select").Change(nameof(EgressProfile.Unrestricted));
        Assert.False(cut.Find("#egress-enabled-toggle").HasAttribute("checked"));
        Assert.Contains("Unrestricted (Default — Broad Network Access)", cut.Find("#egress-mode-badge").TextContent);
    }

    [Fact]
    public void LiveAuditStream_HighlightsBlockedRowsInRed()
    {
        var cut = Render<ContainerEgressSettingsTab>();
        cut.WaitForState(() => !cut.Find("#btn-save-egress-settings").HasAttribute("disabled"));

        _auditService.IngestLogLine(
            """{"timestamp":"2026-10-31T15:00:00Z","protocol":"TLS","sni":"api.nuget.org","destination":"104.18.0.1:443","action":"ALLOWED"}""",
            workspaceId: 1,
            taskId: 5,
            sidecarContainerName: "ncf-envoy-t5");

        _auditService.IngestLogLine(
            """{"timestamp":"2026-10-31T15:00:01Z","protocol":"TLS","sni":"malicious-domain.com","destination":"198.51.100.42:443","action":"BLOCKED"}""",
            workspaceId: 1,
            taskId: 5,
            sidecarContainerName: "ncf-envoy-t5");

        cut.WaitForState(() => cut.FindAll("#egress-audit-table tbody tr").Count == 2);

        var blockedRows = cut.FindAll("#egress-audit-table tbody tr.egress-row-blocked");
        Assert.Single(blockedRows);
        Assert.Contains("malicious-domain.com:443", blockedRows[0].TextContent);
        Assert.Contains("BLOCKED", blockedRows[0].TextContent);
    }
}
