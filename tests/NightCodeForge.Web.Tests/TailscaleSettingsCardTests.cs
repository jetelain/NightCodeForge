using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class TailscaleSettingsCardTests : BunitContext
{
    private readonly Mock<ITailscaleServeService> _serveServiceMock = new();
    private readonly Mock<ITailscaleConfigurationWriter> _configWriterMock = new();
    private readonly Mock<IOptionsMonitor<TailscaleOptions>> _optionsMonitorMock = new();
    private readonly Mock<IOptionsMonitor<SecurityOptions>> _securityOptionsMonitorMock = new();
    private readonly Mock<IAccessManagementUiService> _accessManagementMock = new();
    private readonly ToastService _toastService;
    private TailscaleOptions _options = new();
    private SecurityOptions _securityOptions = new();

    public TailscaleSettingsCardTests()
    {
        _toastService = TestServices.CreateToastService();

        _optionsMonitorMock.SetupGet(m => m.CurrentValue).Returns(() => _options);
        _securityOptionsMonitorMock.SetupGet(m => m.CurrentValue).Returns(() => _securityOptions);

        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Inactive,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                null));

        Services.AddSingleton<ITailscaleServeService>(_serveServiceMock.Object);
        Services.AddSingleton<ITailscaleConfigurationWriter>(_configWriterMock.Object);
        Services.AddSingleton<IOptionsMonitor<TailscaleOptions>>(_optionsMonitorMock.Object);
        Services.AddSingleton<IOptionsMonitor<SecurityOptions>>(_securityOptionsMonitorMock.Object);
        Services.AddSingleton<IAccessManagementUiService>(_accessManagementMock.Object);
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton(_toastService);
    }

    [Fact]
    public void RendersInactiveStatus_WhenDaemonInactive()
    {
        var cut = Render<TailscaleSettingsCard>();

        var statusPill = cut.Find("[data-testid='tailscale-status-inactive']");
        Assert.Contains("Inactive", statusPill.TextContent);

        Assert.Equal("tailscale 1.76.0", cut.Find("[data-testid='telemetry-cli-version']").TextContent.Trim());
        Assert.Equal("tail1234.ts.net", cut.Find("[data-testid='telemetry-tailnet-domain']").TextContent.Trim());
        Assert.Equal("100.101.102.103", cut.Find("[data-testid='telemetry-wireguard-ip']").TextContent.Trim());
        Assert.Equal("127.0.0.1:5270", cut.Find("[data-testid='telemetry-loopback-target']").TextContent.Trim());

        Assert.Contains("Remote URL and onboarding QR code will appear here", cut.Markup);
    }

    [Fact]
    public void RendersActiveStatusAndQrCode_WhenActiveSnapshotProvided()
    {
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Active,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                "https://ncf.tail1234.ts.net"));

        var cut = Render<TailscaleSettingsCard>();

        var activePill = cut.Find("[data-testid='tailscale-status-active']");
        Assert.Contains("Active", activePill.TextContent);

        var urlLink = cut.Find("[data-testid='tailscale-magicdns-url']");
        Assert.Equal("https://ncf.tail1234.ts.net", urlLink.TextContent.Trim());

        var qrContainer = cut.Find("[data-testid='tailscale-qr-code']");
        Assert.Contains("<svg", qrContainer.InnerHtml);
    }

    [Fact]
    public void RendersApplyingStatus_WhenDaemonApplying()
    {
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Applying,
                null,
                null,
                null,
                null,
                "127.0.0.1:5270",
                null));

        var cut = Render<TailscaleSettingsCard>();

        var applyingPill = cut.Find("[data-testid='tailscale-status-applying']");
        Assert.Contains("Draining / Applying", applyingPill.TextContent);
    }

    [Fact]
    public void RendersOfflineStatus_WhenDaemonOfflineOrUnauthenticated()
    {
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.DaemonOfflineOrUnauthenticated,
                null,
                null,
                null,
                null,
                "127.0.0.1:5270",
                null,
                "Tailscale CLI not found"));

        var cut = Render<TailscaleSettingsCard>();

        var offlinePill = cut.Find("[data-testid='tailscale-status-offline']");
        Assert.Contains("Daemon Offline", offlinePill.TextContent);

        var errorAlert = cut.Find("[data-testid='tailscale-daemon-error-alert']");
        Assert.Contains("Tailscale CLI not found", errorAlert.TextContent);
    }

    [Fact]
    public async Task ClearingServiceNameInput_InServiceMode_KeepsInputMounted_AndShowsValidationErrorOnSave()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions { ServiceName = "svc:ncf", ListenPort = 443 };
        var cut = Render<TailscaleSettingsCard>();

        var serviceNameInput = cut.Find("[data-testid='tailscale-service-name-input']");
        serviceNameInput.Input("");

        // Input must stay mounted in Service Mode even when cleared
        Assert.NotNull(cut.Find("[data-testid='tailscale-service-name-input']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-advertise-toggle']"));

        // Clicking Save & Apply with an empty service name in Service Mode shows a validation error
        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        var errorAlert = cut.Find("[data-testid='tailscale-error-alert']");
        Assert.Contains("Service name is required", errorAlert.TextContent);
        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(It.IsAny<TailscaleOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task InvalidListenPort_ShowsValidationError_WithoutSaving()
    {
        _options = new TailscaleOptions { ServiceName = null, ListenPort = 443 };
        var cut = Render<TailscaleSettingsCard>();

        var portInput = cut.Find("[data-testid='tailscale-listen-port-input']");
        portInput.Change(0);

        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        var errorAlert = cut.Find("[data-testid='tailscale-error-alert']");
        Assert.Contains("Listen port must be between 1 and 65535", errorAlert.TextContent);
        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(It.IsAny<TailscaleOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SaveAndApply_WhenDaemonOfflineAfterApply_ShowsWarningToast()
    {
        _options = new TailscaleOptions { AutoServe = false, ServiceName = null, ListenPort = 443 };
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.DaemonOfflineOrUnauthenticated,
                null,
                null,
                null,
                null,
                "127.0.0.1:5270",
                null,
                "Tailscale is not connected to a tailnet (run 'tailscale up')."));

        var cut = Render<TailscaleSettingsCard>();

        cut.Find("[data-testid='tailscale-autoserve-toggle']").Change(true);
        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title.Contains("Daemon Offline"));
    }

    [Fact]
    public void OnInitialized_PrefersServeServiceEffectiveOptions_OverStaleOptionsMonitor()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions { AutoServe = false, ServiceName = "svc:ncf", ListenPort = 443 };
        _serveServiceMock.Setup(s => s.GetCurrentOptions())
            .Returns(new TailscaleOptions { AutoServe = true, ServiceName = "svc:custom", ListenPort = 8443 });

        var cut = Render<TailscaleSettingsCard>();

        Assert.Equal("svc:custom", cut.Find("[data-testid='tailscale-service-name-input']").GetAttribute("value"));
        Assert.Equal("8443", cut.Find("[data-testid='tailscale-listen-port-input']").GetAttribute("value"));
    }

    [Fact]
    public void RendersFirstTimeSetupNotice_WithIncomingTrafficAndAdminConsoleServiceLinks()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions { ServiceName = TailscaleOptions.DefaultServiceName };
        var cut = Render<TailscaleSettingsCard>();

        var notice = cut.Find("[data-testid='tailscale-setup-notice']");
        Assert.Contains("Allow incoming connections", notice.TextContent);
        Assert.Contains("Tailscale Tray Icon", notice.TextContent);

        var adminLink = cut.Find("[data-testid='tailscale-admin-services-link']");
        Assert.Equal(TailscaleOptions.AdminConsoleServicesUrl, adminLink.GetAttribute("href"));

        var docsLink = cut.Find("[data-testid='tailscale-services-docs-link']");
        Assert.Equal(TailscaleOptions.TailscaleServicesDocsUrl, docsLink.GetAttribute("href"));
    }

    [Fact]
    public void ModeSwitching_TogglesBetweenServiceAndDeviceMode()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions { ServiceName = "svc:ncf" };
        var cut = Render<TailscaleSettingsCard>();

        // Initially in Service Mode
        Assert.NotNull(cut.Find("[data-testid='tailscale-service-name-input']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-advertise-toggle']"));

        // Switch to Device Node Mode
        var deviceCard = cut.Find("[data-testid='tailscale-mode-device']");
        deviceCard.Click();

        // Service name input and advertise toggle should be hidden
        Assert.Empty(cut.FindAll("[data-testid='tailscale-service-name-input']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-advertise-toggle']"));

        // Switch back to Service Mode
        var serviceCard = cut.Find("[data-testid='tailscale-mode-service']");
        serviceCard.Click();

        Assert.NotNull(cut.Find("[data-testid='tailscale-service-name-input']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-advertise-toggle']"));
    }

    [Fact]
    public async Task SaveAndApply_CallsConfigurationWriterAndServeService()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions
        {
            AutoServe = false,
            ServiceName = "svc:ncf",
            ListenPort = 443,
            Advertise = true
        };

        var cut = Render<TailscaleSettingsCard>();

        // Toggle AutoServe on
        var autoServeToggle = cut.Find("[data-testid='tailscale-autoserve-toggle']");
        autoServeToggle.Change(true);

        // Click Save & Apply
        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == "svc:ncf" && o.ListenPort == 443),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _serveServiceMock.Verify(
            s => s.ApplyConfigurationAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == "svc:ncf" && o.ListenPort == 443),
                It.IsAny<CancellationToken>()),
            Times.Once);

        Assert.Contains(_toastService.Toasts, t => t.Title.Contains("Tailscale Configuration Applied"));
    }

    [Fact]
    public void UntaggedNode_HidesDedicatedServiceOption_AndDefaultsToDeviceMode()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: false);
        _options = new TailscaleOptions();

        var cut = Render<TailscaleSettingsCard>();

        var deviceCard = cut.Find("[data-testid='tailscale-mode-device']");
        Assert.Contains("active", deviceCard.ClassList);
        Assert.Empty(cut.FindAll("[data-testid='tailscale-mode-service']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-service-name-input']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-advertise-toggle']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-admin-services-link']"));
    }

    [Fact]
    public async Task UntaggedNode_WithLegacyServiceName_FallsBackToDeviceMode_AndSavesNullServiceName()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: false);
        _options = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443 };

        var cut = Render<TailscaleSettingsCard>();

        var deviceCard = cut.Find("[data-testid='tailscale-mode-device']");
        Assert.Contains("active", deviceCard.ClassList);
        Assert.Empty(cut.FindAll("[data-testid='tailscale-mode-service']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-service-name-input']"));

        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == null && o.ListenPort == 443),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _serveServiceMock.Verify(
            s => s.ApplyConfigurationAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == null && o.ListenPort == 443),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void TaggedNode_DefaultsToDeviceMode_AndRevealsServiceControlsWhenSelected()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions();

        var cut = Render<TailscaleSettingsCard>();

        var deviceCard = cut.Find("[data-testid='tailscale-mode-device']");
        var serviceCard = cut.Find("[data-testid='tailscale-mode-service']");
        Assert.Contains("active", deviceCard.ClassList);
        Assert.DoesNotContain("active", serviceCard.ClassList);
        Assert.Empty(cut.FindAll("[data-testid='tailscale-service-name-input']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-advertise-toggle']"));

        serviceCard.Click();

        Assert.Contains("active", cut.Find("[data-testid='tailscale-mode-service']").ClassList);
        Assert.NotNull(cut.Find("[data-testid='tailscale-service-name-input']"));
        Assert.Equal(TailscaleOptions.DefaultServiceName, cut.Find("[data-testid='tailscale-service-name-input']").GetAttribute("value"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-advertise-toggle']"));
    }

    [Fact]
    public async Task DeviceMode_SaveAndApply_PersistsNullServiceName()
    {
        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: true);
        _options = new TailscaleOptions { AutoServe = false, ServiceName = null, ListenPort = 8443 };

        var cut = Render<TailscaleSettingsCard>();
        cut.Find("[data-testid='tailscale-autoserve-toggle']").Change(true);
        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-save-btn']").Click());

        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == null && o.ListenPort == 8443),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _serveServiceMock.Verify(
            s => s.ApplyConfigurationAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == null && o.ListenPort == 8443),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task OnInitialized_WhenDaemonOfflineWithConfiguredServiceName_PreservesServiceNameOnSave()
    {
        SetupSnapshot(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, isTaggedNode: false);
        _options = new TailscaleOptions { AutoServe = false, ServiceName = "svc:ncf", ListenPort = 443 };

        var cut = Render<TailscaleSettingsCard>();

        // Service Mode card is hidden while daemon is offline (tag state unknown)
        Assert.Empty(cut.FindAll("[data-testid='tailscale-mode-service']"));

        cut.Find("[data-testid='tailscale-autoserve-toggle']").Change(true);
        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-save-btn']").Click());

        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(
                It.Is<TailscaleOptions>(o => o.AutoServe && o.ServiceName == "svc:ncf" && o.ListenPort == 443),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshStatus_WhenTaggedNodeTransitionsThroughOfflineAndBack_RestoresServiceMode()
    {
        SetupSnapshot(TailscaleDaemonState.Active, isTaggedNode: true);
        _options = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443 };

        var cut = Render<TailscaleSettingsCard>();
        Assert.Contains("active", cut.Find("[data-testid='tailscale-mode-service']").ClassList);

        // Temporarily offline -> hides Service Mode without wiping ServiceName
        SetupSnapshot(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, isTaggedNode: false);
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Refresh Status")).Click());
        Assert.Empty(cut.FindAll("[data-testid='tailscale-mode-service']"));

        // Back online and tagged -> restores Service Mode automatically
        SetupSnapshot(TailscaleDaemonState.Active, isTaggedNode: true);
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Refresh Status")).Click());
        Assert.Contains("active", cut.Find("[data-testid='tailscale-mode-service']").ClassList);
        Assert.Equal("svc:ncf", cut.Find("[data-testid='tailscale-service-name-input']").GetAttribute("value"));
    }

    [Fact]
    public async Task RefreshStatus_WhenNodeBecomesUntagged_ClearsServiceModeAndServiceName()
    {
        SetupSnapshot(TailscaleDaemonState.Active, isTaggedNode: true);
        _options = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443 };

        var cut = Render<TailscaleSettingsCard>();
        Assert.Contains("active", cut.Find("[data-testid='tailscale-mode-service']").ClassList);

        SetupSnapshot(TailscaleDaemonState.Inactive, isTaggedNode: false);
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Refresh Status")).Click());

        Assert.Contains("active", cut.Find("[data-testid='tailscale-mode-device']").ClassList);
        Assert.Empty(cut.FindAll("[data-testid='tailscale-mode-service']"));

        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-save-btn']").Click());
        _configWriterMock.Verify(
            w => w.SaveTailscaleOptionsAsync(
                It.Is<TailscaleOptions>(o => o.ServiceName == null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void SetupSnapshot(TailscaleDaemonState state, bool isTaggedNode) =>
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                state,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                null,
                null,
                IsTaggedNode: isTaggedNode));

    [Fact]
    public async Task CopyMagicDnsUrl_InvokesClipboard()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("navigator.clipboard.writeText", "https://ncf.tail1234.ts.net").SetVoidResult();

        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Active,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                "https://ncf.tail1234.ts.net"));

        var cut = Render<TailscaleSettingsCard>();

        var copyBtn = cut.Find("[data-testid='tailscale-copy-url-btn']");
        await cut.InvokeAsync(() => copyBtn.Click());

        JSInterop.VerifyInvoke("navigator.clipboard.writeText", 1);
        Assert.Contains(_toastService.Toasts, t => t.Title.Contains("Copied to Clipboard"));
    }

    [Fact]
    public void RendersV02SecurityBoundaryNotice_DocumentingAuthenticatedSessionsAndHangfireLoopback()
    {
        var cut = Render<TailscaleSettingsCard>();

        var boundaryNotice = cut.Find("[data-testid='tailscale-security-boundary-notice']");
        Assert.Contains("v0.2", boundaryNotice.TextContent);
        Assert.Contains("cookie authentication", boundaryNotice.TextContent);
        Assert.Contains("12.43", boundaryNotice.TextContent);
        Assert.Contains("/hangfire", boundaryNotice.TextContent);
    }

    [Fact]
    public void GenerateAndRevokeMobilePairingQr_CallsAccessManagementServiceAndTogglesCountdown()
    {
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Active,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                "https://ncf.tail1234.ts.net"));

        _accessManagementMock.Setup(a => a.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net"))
            .Returns(new MobilePairingQrResult(
                true,
                "otp-123",
                "abc",
                "https://ncf.tail1234.ts.net/auth/otp?otp=abc",
                "<svg></svg>",
                DateTimeOffset.UtcNow.AddMinutes(5),
                null));

        var cut = Render<TailscaleSettingsCard>();
        cut.Find("[data-testid='tailscale-generate-pairing-btn']").Click();

        Assert.NotNull(cut.Find("[data-testid='tailscale-pairing-panel']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-pairing-qr-code']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-copy-pairing-url-btn']"));
        Assert.NotNull(cut.Find("[data-testid='tailscale-copy-pairing-otp-btn']"));
        _accessManagementMock.Verify(a => a.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net"), Times.Once);

        cut.Find("[data-testid='tailscale-revoke-pairing-btn']").Click();
        Assert.Empty(cut.FindAll("[data-testid='tailscale-pairing-panel']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-copy-pairing-url-btn']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-copy-pairing-otp-btn']"));
        _accessManagementMock.Verify(a => a.RevokePairingToken("otp-123"), Times.Once);
    }

    [Fact]
    public async Task CopyPairingLinkAndOtp_InvokeClipboardWithIssuedValues()
    {
        const string expectedToken = "tok-xyz-123";
        const string expectedUrl = "https://ncf.tail1234.ts.net/auth/otp?otp=tok-xyz-123";

        JSInterop.SetupVoid("navigator.clipboard.writeText", expectedUrl).SetVoidResult();
        JSInterop.SetupVoid("navigator.clipboard.writeText", expectedToken).SetVoidResult();

        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Active,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                "https://ncf.tail1234.ts.net"));

        _accessManagementMock.Setup(a => a.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net"))
            .Returns(new MobilePairingQrResult(
                true,
                "otp-456",
                expectedToken,
                expectedUrl,
                "<svg></svg>",
                DateTimeOffset.UtcNow.AddMinutes(5),
                null));

        var cut = Render<TailscaleSettingsCard>();
        cut.Find("[data-testid='tailscale-generate-pairing-btn']").Click();

        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-copy-pairing-url-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-copy-pairing-otp-btn']").Click());

        var invocations = JSInterop.Invocations.Where(i => i.Identifier == "navigator.clipboard.writeText").ToList();
        Assert.Equal(2, invocations.Count);
        Assert.Equal(expectedUrl, invocations[0].Arguments[0]);
        Assert.Equal(expectedToken, invocations[1].Arguments[0]);
        Assert.Contains(_toastService.Toasts, t => t.Message.Contains("pairing link"));
        Assert.Contains(_toastService.Toasts, t => t.Message.Contains("OTP token"));
    }

    [Fact]
    public async Task CopyPairingActions_HideWhenValuesMissing_AndShowWarningToastOnClipboardError()
    {
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Active,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                "https://ncf.tail1234.ts.net"));

        _accessManagementMock.Setup(a => a.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net"))
            .Returns(new MobilePairingQrResult(
                true,
                "otp-empty",
                null,
                null,
                "<svg></svg>",
                DateTimeOffset.UtcNow.AddMinutes(5),
                null));

        var cut = Render<TailscaleSettingsCard>();
        cut.Find("[data-testid='tailscale-generate-pairing-btn']").Click();

        Assert.Empty(cut.FindAll("[data-testid='tailscale-copy-pairing-url-btn']"));
        Assert.Empty(cut.FindAll("[data-testid='tailscale-copy-pairing-otp-btn']"));

        JSInterop.SetupVoid("navigator.clipboard.writeText", "https://ncf.tail1234.ts.net/auth/otp?otp=fail")
            .SetException(new Microsoft.JSInterop.JSException("Clipboard denied"));

        _accessManagementMock.Setup(a => a.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net"))
            .Returns(new MobilePairingQrResult(
                true,
                "otp-fail",
                "fail",
                "https://ncf.tail1234.ts.net/auth/otp?otp=fail",
                "<svg></svg>",
                DateTimeOffset.UtcNow.AddMinutes(5),
                null));

        cut.Find("[data-testid='tailscale-generate-pairing-btn']").Click();
        await cut.InvokeAsync(() => cut.Find("[data-testid='tailscale-copy-pairing-url-btn']").Click());

        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Message.Contains("Clipboard denied"));
    }

    [Fact]
    public async Task SaveAndApply_WhenAirGappedModeEnabled_ShowsWarningToastInsteadOfGreenSuccessToast()
    {
        _options = new TailscaleOptions { AutoServe = false, ServiceName = null, ListenPort = 443 };
        _securityOptions = new SecurityOptions { AirGappedMode = true };
        _serveServiceMock.Setup(s => s.GetStatusSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleStatusSnapshot(
                TailscaleDaemonState.Inactive,
                "tailscale 1.76.0",
                "mybox.tail1234.ts.net",
                "tail1234.ts.net",
                "100.101.102.103",
                "127.0.0.1:5270",
                null,
                TailscaleServeHostedService.AirGappedBlockedMessage));

        var cut = Render<TailscaleSettingsCard>();
        cut.Find("[data-testid='tailscale-autoserve-toggle']").Change(true);

        var saveBtn = cut.Find("[data-testid='tailscale-save-btn']");
        await cut.InvokeAsync(() => saveBtn.Click());

        Assert.DoesNotContain(_toastService.Toasts, t => t.Level == ToastLevel.Success);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title.Contains("Air-Gapped Mode"));
    }
}
