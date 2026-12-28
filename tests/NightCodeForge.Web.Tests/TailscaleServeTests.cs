using System.IO;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Tailscale;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Tests;

public class TailscaleServeTests
{
    private const string RunningStatus = """{"BackendState":"Running","Self":{"DNSName":"mybox.tail1234.ts.net.","TailscaleIPs":["100.101.102.103","fd7a:115c:a1e0::ab12"]},"CurrentTailnet":{"Name":"tail1234.ts.net"}}""";
    private const string TaggedRunningStatus = """{"BackendState":"Running","Self":{"DNSName":"mybox.tail1234.ts.net.","TailscaleIPs":["100.101.102.103","fd7a:115c:a1e0::ab12"],"Tags":["tag:ncf"]},"CurrentTailnet":{"Name":"tail1234.ts.net"}}""";
    private const string LoginStatus = """{"BackendState":"NeedsLogin"}""";

    private sealed class FakeCli : ITailscaleCliRunner
    {
        public List<string> Calls { get; } = new();
        public string Status { get; set; } = RunningStatus;
        public int VersionExitCode { get; set; }

        public Task<TailscaleCliResult> RunAsync(IReadOnlyList<string> arguments, int timeoutSeconds, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', arguments);
            Calls.Add(line);
            return Task.FromResult(line switch
            {
                "version" => new TailscaleCliResult(VersionExitCode, VersionExitCode == 0 ? "tailscale 1.76.0\n" : string.Empty, VersionExitCode == 0 ? string.Empty : "not found"),
                "status --json" => new TailscaleCliResult(0, Status, string.Empty),
                _ => new TailscaleCliResult(0, string.Empty, string.Empty)
            });
        }
    }

    private static TailscaleServeHostedService Create(
        TailscaleOptions options,
        FakeCli cli,
        string[] addresses,
        string? urlsConfig = null,
        Action<Action<TailscaleOptions, string?>>? registerOnChange = null,
        Func<TailscaleOptions>? currentValueProvider = null,
        IInstanceOwnershipStore? ownershipStore = null,
        IOptionsMonitor<SecurityOptions>? securityMonitor = null)
    {
        var features = new FeatureCollection();
        var feature = new Mock<IServerAddressesFeature>();
        var list = new List<string>(addresses);
        feature.SetupGet(f => f.Addresses).Returns(list);
        features.Set(feature.Object);
        var server = new Mock<IServer>();
        server.SetupGet(s => s.Features).Returns(features);

        var monitor = new Mock<IOptionsMonitor<TailscaleOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => currentValueProvider != null ? currentValueProvider() : options);
        monitor.Setup(m => m.OnChange(It.IsAny<Action<TailscaleOptions, string?>>()))
            .Callback<Action<TailscaleOptions, string?>>(listener => registerOnChange?.Invoke(listener))
            .Returns(Mock.Of<IDisposable>());

        if (securityMonitor == null)
        {
            var secMock = new Mock<IOptionsMonitor<SecurityOptions>>();
            secMock.SetupGet(m => m.CurrentValue).Returns(new SecurityOptions());
            secMock.Setup(m => m.OnChange(It.IsAny<Action<SecurityOptions, string?>>()))
                .Returns(Mock.Of<IDisposable>());
            securityMonitor = secMock.Object;
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(urlsConfig is null ? [] : new Dictionary<string, string?> { ["Urls"] = urlsConfig })
            .Build();

        var lifetime = new Mock<IHostApplicationLifetime>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        lifetime.SetupGet(l => l.ApplicationStarted).Returns(cts.Token);

        return new TailscaleServeHostedService(
            monitor.Object, server.Object, config, lifetime.Object, cli,
            ownershipStore ?? StaticActiveInstanceOwnershipStore.Instance,
            securityMonitor,
            NullLogger<TailscaleServeHostedService>.Instance);
    }

    [Fact]
    public async Task ServiceMode_GeneratesResetServeAndAdvertiseCommands()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = TailscaleOptions.DefaultServiceName }, cli, ["http://127.0.0.1:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(
            ["version", "status --json", "serve reset", "serve --service=svc:ncf --https=443 127.0.0.1:5270", "serve advertise svc:ncf"],
            cli.Calls);
    }

    [Fact]
    public async Task DeviceMode_WhenServiceNameEmpty_ServesInBackgroundWithoutService()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = null, ListenPort = 8443 }, cli, ["http://localhost:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(["version", "status --json", "serve reset", "serve --bg --https=8443 127.0.0.1:5270"], cli.Calls);
    }

    [Fact]
    public async Task DefaultOptions_UsesDeviceModeInBackground()
    {
        var options = new TailscaleOptions { AutoServe = true };
        Assert.Null(options.ServiceName);

        var cli = new FakeCli();
        var svc = Create(options, cli, ["http://127.0.0.1:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(["version", "status --json", "serve reset", "serve --bg --https=443 127.0.0.1:5270"], cli.Calls);
    }

    [Fact]
    public async Task ServiceMode_OnUntaggedNode_ThrowsTailscaleServeException_WithoutInvokingServe()
    {
        var cli = new FakeCli { Status = RunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = TailscaleOptions.DefaultServiceName }, cli, ["http://127.0.0.1:5270"]);

        var ex = await Assert.ThrowsAsync<TailscaleServeException>(() => svc.ApplyConfigurationAsync(CancellationToken.None));

        Assert.Equal(TailscaleServeHostedService.UntaggedNodeServiceModeErrorMessage, ex.Message);
        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("serve"));

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);
        Assert.Equal(TailscaleDaemonState.Inactive, snapshot.State);
        Assert.False(snapshot.IsTaggedNode);
        Assert.Equal(TailscaleServeHostedService.UntaggedNodeServiceModeErrorMessage, snapshot.LastErrorMessage);
    }

    [Fact]
    public async Task AdvertiseDisabled_SkipsAdvertise()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = TailscaleOptions.DefaultServiceName, Advertise = false }, cli, ["http://localhost:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("serve advertise"));
    }

    [Fact]
    public async Task AutoServeDisabled_DoesNothing()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = false }, cli, ["http://localhost:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task MissingCli_SkipsActivationWithoutThrowing()
    {
        var cli = new FakeCli { VersionExitCode = -1 };
        var svc = Create(new TailscaleOptions { AutoServe = true }, cli, ["http://localhost:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(["version"], cli.Calls);
    }

    [Fact]
    public async Task NotAuthenticated_SkipsActivation()
    {
        var cli = new FakeCli { Status = LoginStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true }, cli, ["http://localhost:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("serve"));
    }

    [Fact]
    public async Task NoResolvablePort_ThrowsDomainException()
    {
        var svc = Create(new TailscaleOptions { AutoServe = true }, new FakeCli(), []);

        await Assert.ThrowsAsync<TailscaleServeException>(() => svc.ApplyConfigurationAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PortFallsBackToUrlsConfiguration()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = null }, cli, [], "http://+:6001;https://+:6002");

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Contains("serve --bg --https=443 127.0.0.1:6001", cli.Calls);
    }

    [Fact]
    public async Task StopAsync_ServiceMode_DrainsClearsAndResets()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = TailscaleOptions.DefaultServiceName }, cli, ["http://localhost:5270"]);
        await svc.ApplyConfigurationAsync(CancellationToken.None);
        cli.Calls.Clear();

        await svc.StopAsync(CancellationToken.None);

        Assert.Equal(["serve drain svc:ncf", "serve clear svc:ncf", "serve reset"], cli.Calls);
    }

    [Fact]
    public async Task StopAsync_DeviceMode_ResetsWithoutDrainOrClear()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = null }, cli, ["http://localhost:5270"]);
        await svc.ApplyConfigurationAsync(CancellationToken.None);
        cli.Calls.Clear();

        await svc.StopAsync(CancellationToken.None);

        Assert.Equal(["serve reset"], cli.Calls);
    }

    [Fact]
    public async Task StopAsync_WithoutActiveRoute_DoesNothing()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = false }, cli, ["http://localhost:5270"]);

        await svc.StopAsync(CancellationToken.None);

        Assert.Empty(cli.Calls);
    }

    [Fact]
    public void Resolver_PrefersHttpOverHttps()
    {
        var target = TailscaleTargetResolver.Resolve(["https://localhost:7203", "http://localhost:5273"]);

        Assert.Equal(new TailscaleTarget("http", 5273), target);
    }

    [Fact]
    public void Resolver_HttpsOnly_UsesInsecureHttpsTarget()
    {
        var target = TailscaleTargetResolver.Resolve(["https://localhost:7203"]);

        Assert.Equal("https+insecure://127.0.0.1:7203", target.ToServeTarget());
    }

    [Fact]
    public void StatusParser_BuildsHostNames()
    {
        Assert.Equal("mybox.tail1234.ts.net", TailscaleStatusParser.GetServeHostName(RunningStatus, null));
        Assert.Equal("ncf.tail1234.ts.net", TailscaleStatusParser.GetServeHostName(RunningStatus, "svc:ncf"));
        Assert.True(TailscaleStatusParser.IsAuthenticated(RunningStatus));
        Assert.False(TailscaleStatusParser.IsAuthenticated(LoginStatus));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"BackendState\":123,\"Self\":\"invalid\"}")]
    public void StatusParser_MalformedOrEmptyJson_ReturnsFalseAndNullWithoutThrowing(string malformedJson)
    {
        Assert.False(TailscaleStatusParser.IsAuthenticated(malformedJson));
        Assert.Null(TailscaleStatusParser.GetNodeDnsName(malformedJson));
        Assert.Null(TailscaleStatusParser.GetServeHostName(malformedJson, "svc:ncf"));
    }

    [Fact]
    public async Task ProtocolAndServiceName_AreNormalizedToLowercaseAndTrimmed()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        var svc = Create(
            new TailscaleOptions { AutoServe = true, Protocol = " HTTPS ", ServiceName = " svc:ncf ", ListenPort = 443 },
            cli,
            ["http://127.0.0.1:5270"]);

        await svc.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Contains("serve --service=svc:ncf --https=443 127.0.0.1:5270", cli.Calls);
        Assert.Contains("serve advertise svc:ncf", cli.Calls);
    }

    [Fact]
    public void CommandLine_MapsFlagsToConfiguration()
    {
        var values = TailscaleCommandLine.ToConfiguration(["--tailscale", "--tailscale-service", "svc:foo", "--tailscale-port", "8443"]);

        Assert.Equal("True", values["Tailscale:AutoServe"]);
        Assert.Equal("svc:foo", values["Tailscale:ServiceName"]);
        Assert.Equal("8443", values["Tailscale:ListenPort"]);
    }

    [Fact]
    public void CommandLine_StripArguments_RemovesTailscaleFlagsAndPreservesHostUrls()
    {
        var stripped = TailscaleCommandLine.StripArguments(
        [
            "--tailscale",
            "--tailscale-service", "svc:foo",
            "--tailscale-port=8443",
            "--urls", "http://127.0.0.1:5005"
        ]);

        Assert.Equal(["--urls", "http://127.0.0.1:5005"], stripped);

        var config = new ConfigurationBuilder()
            .AddCommandLine(stripped)
            .Build();
        Assert.Equal("http://127.0.0.1:5005", config["urls"]);
    }

    [Fact]
    public void CommandLine_MapsEqualsAndCaseInsensitiveFlags_AndUsesCaseInsensitiveLookup()
    {
        var equalsValues = TailscaleCommandLine.ToConfiguration(
        [
            "--tailscale-service=svc:bar",
            "--tailscale-port=9443"
        ]);

        Assert.Equal("True", equalsValues["tailscale:autoserve"]);
        Assert.Equal("svc:bar", equalsValues["tailscale:servicename"]);
        Assert.Equal("9443", equalsValues["tailscale:listenport"]);

        var caseInsensitiveValues = TailscaleCommandLine.ToConfiguration(
        [
            "--TAILSCALE",
            "--Tailscale-Service", "svc:mixed",
            "--Tailscale-Port", "7443"
        ]);

        Assert.Equal("True", caseInsensitiveValues[TailscaleCommandLine.AutoServeConfigKey]);
        Assert.Equal("svc:mixed", caseInsensitiveValues[TailscaleCommandLine.ServiceNameConfigKey]);
        Assert.Equal("7443", caseInsensitiveValues[TailscaleCommandLine.ListenPortConfigKey]);
    }

    [Theory]
    [InlineData("--tailscale-service")]
    [InlineData("--tailscale-port")]
    public void CommandLine_WithMissingOrFlagLikeValue_ThrowsArgumentException(string flag)
    {
        Assert.Throws<ArgumentException>(() => TailscaleCommandLine.ToConfiguration([flag]));
        Assert.Throws<ArgumentException>(() => TailscaleCommandLine.ToConfiguration([flag, "   "]));
        Assert.Throws<ArgumentException>(() => TailscaleCommandLine.ToConfiguration([flag, "--urls", "http://127.0.0.1:5005"]));
        Assert.Throws<ArgumentException>(() => TailscaleCommandLine.ToConfiguration([$"{flag}="]));
        Assert.Throws<ArgumentException>(() => TailscaleCommandLine.ToConfiguration([$"{flag}=   "]));
    }

    [Fact]
    public void CommandLine_NullArgs_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => TailscaleCommandLine.ToConfiguration(null!));
        Assert.Throws<ArgumentNullException>(() => TailscaleCommandLine.StripArguments(null!));
    }

    [Fact]
    public void CommandLine_StripArguments_HandlesCaseInsensitiveEqualsAndMissingValues()
    {
        var stripped = TailscaleCommandLine.StripArguments(
        [
            "--TAILSCALE",
            "--Tailscale-Service=svc:foo",
            "--tailscale-port",
            "--urls", "http://127.0.0.1:5005",
            "--Tailscale-Port=8443"
        ]);

        Assert.Equal(["--urls", "http://127.0.0.1:5005"], stripped);
    }

    [Fact]
    public void StatusParser_ExtractsTailscaleIpv4_AndTailnetDomain()
    {
        Assert.Equal("100.101.102.103", TailscaleStatusParser.GetTailscaleIpv4(RunningStatus));
        Assert.Equal("tail1234.ts.net", TailscaleStatusParser.GetTailnetDomain(RunningStatus));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"BackendState\":\"Running\",\"Self\":{\"TailscaleIPs\":[\"fd7a:115c:a1e0::ab12\"]}}")]
    public void StatusParser_MalformedOrMissingIpv4_ReturnsNull(string json)
    {
        Assert.Null(TailscaleStatusParser.GetTailscaleIpv4(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-json")]
    [InlineData("{\"Self\":{\"DNSName\":\"nodot\"}}")]
    public void StatusParser_MalformedOrMissingDomain_ReturnsNull(string json)
    {
        Assert.Null(TailscaleStatusParser.GetTailnetDomain(json));
    }

    [Fact]
    public void StatusParser_ExtractsNodeTags_AndDetectsTaggedNodes()
    {
        Assert.Empty(TailscaleStatusParser.GetNodeTags(RunningStatus));
        Assert.False(TailscaleStatusParser.IsNodeTagged(RunningStatus));

        Assert.Equal(["tag:ncf"], TailscaleStatusParser.GetNodeTags(TaggedRunningStatus));
        Assert.True(TailscaleStatusParser.IsNodeTagged(TaggedRunningStatus));

        const string multiTagJson = """{"BackendState":"Running","Self":{"Tags":[" tag:web ","","   ","tag:ncf"]}}""";
        Assert.Equal(["tag:web", "tag:ncf"], TailscaleStatusParser.GetNodeTags(multiTagJson));
        Assert.True(TailscaleStatusParser.IsNodeTagged(multiTagJson));

        const string nullOrEmptyTags = """{"BackendState":"Running","Self":{"Tags":null}}""";
        Assert.Empty(TailscaleStatusParser.GetNodeTags(nullOrEmptyTags));
        Assert.False(TailscaleStatusParser.IsNodeTagged(nullOrEmptyTags));

        const string whitespaceTags = """{"BackendState":"Running","Self":{"Tags":["   ",""]}}""";
        Assert.Empty(TailscaleStatusParser.GetNodeTags(whitespaceTags));
        Assert.False(TailscaleStatusParser.IsNodeTagged(whitespaceTags));

        Assert.Empty(TailscaleStatusParser.GetNodeTags("not-json"));
        Assert.False(TailscaleStatusParser.IsNodeTagged("not-json"));
        Assert.Empty(TailscaleStatusParser.GetNodeTags(""));
        Assert.False(TailscaleStatusParser.IsNodeTagged(""));

        const string selfNullJson = """{"BackendState":"Running","Self":null}""";
        Assert.Empty(TailscaleStatusParser.GetNodeTags(selfNullJson));
        Assert.False(TailscaleStatusParser.IsNodeTagged(selfNullJson));

        const string mixedTypesJson = """{"BackendState":"Running","Self":{"Tags":[123,null,"tag:ok",true]}}""";
        Assert.Equal(["tag:ok"], TailscaleStatusParser.GetNodeTags(mixedTypesJson));
        Assert.True(TailscaleStatusParser.IsNodeTagged(mixedTypesJson));
    }

    [Fact]
    public async Task ApplyConfigurationAsync_OverrideServiceModeOnUntaggedNode_DoesNotPoisonOverrideOrTearDownActiveRoute()
    {
        var cli = new FakeCli { Status = RunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = null, ListenPort = 443 }, cli, ["http://127.0.0.1:5270"]);
        await svc.ApplyConfigurationAsync(CancellationToken.None);
        cli.Calls.Clear();

        var ex = await Assert.ThrowsAsync<TailscaleServeException>(() =>
            svc.ApplyConfigurationAsync(
                new TailscaleOptions { AutoServe = true, ServiceName = TailscaleOptions.DefaultServiceName, ListenPort = 443 },
                CancellationToken.None));

        Assert.Equal(TailscaleServeHostedService.UntaggedNodeServiceModeErrorMessage, ex.Message);
        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("serve"));
        Assert.Null(svc.GetCurrentOptions().ServiceName);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);
        Assert.Equal(TailscaleDaemonState.Active, snapshot.State);
        Assert.False(snapshot.IsTaggedNode);
    }

    [Fact]
    public async Task GetStatusSnapshotAsync_WhenUnauthenticatedWithTags_ReturnsIsTaggedNodeFalse()
    {
        var cli = new FakeCli
        {
            Status = """{"BackendState":"NeedsLogin","Self":{"Tags":["tag:ncf"]}}"""
        };
        var svc = Create(new TailscaleOptions { AutoServe = false }, cli, ["http://127.0.0.1:5270"]);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);

        Assert.Equal(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, snapshot.State);
        Assert.False(snapshot.IsTaggedNode);
    }

    [Fact]
    public async Task GetStatusSnapshotAsync_WhenActive_ReturnsFullTelemetryAndMagicDnsUrl()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf" }, cli, ["http://127.0.0.1:5270"]);
        await svc.ApplyConfigurationAsync(CancellationToken.None);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);

        Assert.Equal(TailscaleDaemonState.Active, snapshot.State);
        Assert.Equal("tailscale 1.76.0", snapshot.CliVersion);
        Assert.Equal("mybox.tail1234.ts.net", snapshot.NodeDnsName);
        Assert.Equal("tail1234.ts.net", snapshot.TailnetDomain);
        Assert.Equal("100.101.102.103", snapshot.TailscaleIpv4);
        Assert.Equal("127.0.0.1:5270", snapshot.LoopbackTarget);
        Assert.Equal("https://ncf.tail1234.ts.net", snapshot.MagicDnsUrl);
        Assert.True(snapshot.IsTaggedNode);
    }

    [Fact]
    public async Task GetStatusSnapshotAsync_DeviceMode_ReturnsNodeMagicDnsUrl_AndIsTaggedNodeFalse()
    {
        var cli = new FakeCli { Status = RunningStatus };
        var svc = Create(new TailscaleOptions { AutoServe = true, ServiceName = null }, cli, ["http://127.0.0.1:5270"]);
        await svc.ApplyConfigurationAsync(CancellationToken.None);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);

        Assert.Equal(TailscaleDaemonState.Active, snapshot.State);
        Assert.Equal("https://mybox.tail1234.ts.net", snapshot.MagicDnsUrl);
        Assert.False(snapshot.IsTaggedNode);
    }

    [Fact]
    public async Task GetStatusSnapshotAsync_WhenCliMissingOrUnauthenticated_ReturnsDaemonOfflineState()
    {
        var cli = new FakeCli { VersionExitCode = -1 };
        var svc = Create(new TailscaleOptions { AutoServe = true }, cli, ["http://127.0.0.1:5270"]);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);

        Assert.Equal(TailscaleDaemonState.DaemonOfflineOrUnauthenticated, snapshot.State);
        Assert.Null(snapshot.CliVersion);
    }

    [Fact]
    public async Task GetStatusSnapshotAsync_WhenRouteInactive_ReturnsInactiveState_AndNullMagicDnsUrl()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = false }, cli, ["http://127.0.0.1:5270"]);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);

        Assert.Equal(TailscaleDaemonState.Inactive, snapshot.State);
        Assert.Equal("100.101.102.103", snapshot.TailscaleIpv4);
        Assert.Null(snapshot.MagicDnsUrl);
    }

    [Fact]
    public async Task ApplyConfigurationAsync_WithOverrideOptions_AppliesImmediatelyWithoutWaitingForFileWatcher()
    {
        var cli = new FakeCli();
        var svc = Create(new TailscaleOptions { AutoServe = false }, cli, ["http://127.0.0.1:5270"]);

        // Calling with in-memory override turns it on immediately
        await svc.ApplyConfigurationAsync(new TailscaleOptions { AutoServe = true, ServiceName = null, ListenPort = 8443 }, CancellationToken.None);

        Assert.Contains("serve --bg --https=8443 127.0.0.1:5270", cli.Calls);
        Assert.True(svc.GetCurrentOptions().AutoServe);
        Assert.Equal(8443, svc.GetCurrentOptions().ListenPort);

        var snapshot = await svc.GetStatusSnapshotAsync(CancellationToken.None);
        Assert.Equal(TailscaleDaemonState.Active, snapshot.State);
        Assert.Equal("https://mybox.tail1234.ts.net:8443", snapshot.MagicDnsUrl);
    }

    [Fact]
    public async Task OnOptionsChanged_WhenMatchingAlreadyAppliedOptions_SkipsRedundantTeardownAndReapply()
    {
        var cli = new FakeCli { Status = TaggedRunningStatus };
        Action<TailscaleOptions, string?>? changeCallback = null;
        var currentOptions = new TailscaleOptions { AutoServe = false };

        var svc = Create(
            currentOptions,
            cli,
            ["http://127.0.0.1:5270"],
            registerOnChange: cb => changeCallback = cb,
            currentValueProvider: () => currentOptions);

        await svc.StartAsync(CancellationToken.None);
        cli.Calls.Clear();

        var appliedOptions = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443, Advertise = true };
        await svc.ApplyConfigurationAsync(appliedOptions, CancellationToken.None);
        cli.Calls.Clear();

        // Simulate IOptionsMonitor firing with the exact same options just written to config/config.json
        currentOptions = appliedOptions.Clone();
        Assert.NotNull(changeCallback);
        changeCallback!(currentOptions, Options.DefaultName);

        // No redundant teardown or re-serve should happen
        Assert.Empty(cli.Calls);

        // Now simulate an external manual edit to config/config.json with a different port
        currentOptions = new TailscaleOptions { AutoServe = true, ServiceName = null, ListenPort = 9443 };
        changeCallback(currentOptions, Options.DefaultName);

        Assert.Contains("serve --bg --https=9443 127.0.0.1:5270", cli.Calls);
    }

    [Fact]
    public async Task ConfigurationWriter_SavesTailscaleSection_PreservingExistingSections()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var configDir = Path.Combine(tempDir, "config");
            Directory.CreateDirectory(configDir);
            var configFile = Path.Combine(configDir, "config.json");

            // Seed initial config with another section
            var initialJson = """
            {
                "LlmProvider": {
                    "ProviderType": "Ollama",
                    "Endpoint": "http://localhost:11434"
                }
            }
            """;
            await File.WriteAllTextAsync(configFile, initialJson);

            var hostEnv = new Mock<IHostEnvironment>();
            hostEnv.SetupGet(e => e.ContentRootPath).Returns(tempDir);

            var writer = new TailscaleConfigurationWriter(hostEnv.Object, NullLogger<TailscaleConfigurationWriter>.Instance);

            var options = new TailscaleOptions
            {
                AutoServe = true,
                ServiceName = "svc:ncf",
                ListenPort = 443,
                Advertise = true
            };

            await writer.SaveTailscaleOptionsAsync(options);

            var savedText = await File.ReadAllTextAsync(configFile);
            var jsonNode = JsonNode.Parse(savedText)?.AsObject();
            Assert.NotNull(jsonNode);

            // Existing section preserved
            Assert.True(jsonNode.ContainsKey("LlmProvider"));
            Assert.Equal("Ollama", jsonNode["LlmProvider"]?["ProviderType"]?.GetValue<string>());

            // Tailscale section added/updated
            Assert.True(jsonNode.ContainsKey("Tailscale"));
            var tailscaleSection = jsonNode["Tailscale"]?.AsObject();
            Assert.NotNull(tailscaleSection);
            Assert.True(tailscaleSection["AutoServe"]?.GetValue<bool>());
            Assert.Equal("svc:ncf", tailscaleSection["ServiceName"]?.GetValue<string>());
            Assert.Equal(443, tailscaleSection["ListenPort"]?.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConfigurationWriter_DeviceMode_OverridesLowerPriorityServiceName()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var baseSettingsPath = Path.Combine(tempDir, "base.json");
            await File.WriteAllTextAsync(baseSettingsPath, """
            {
                "Tailscale": {
                    "AutoServe": true,
                    "ServiceName": "svc:ncf",
                    "ListenPort": 443
                }
            }
            """);

            var hostEnv = new Mock<IHostEnvironment>();
            hostEnv.SetupGet(e => e.ContentRootPath).Returns(tempDir);
            var writer = new TailscaleConfigurationWriter(hostEnv.Object, NullLogger<TailscaleConfigurationWriter>.Instance);

            await writer.SaveTailscaleOptionsAsync(new TailscaleOptions
            {
                AutoServe = true,
                ServiceName = null,
                ListenPort = 443
            });

            var userConfigPath = Path.Combine(tempDir, "config", "config.json");
            var config = new ConfigurationBuilder()
                .AddJsonFile(baseSettingsPath, optional: false)
                .AddJsonFile(userConfigPath, optional: false)
                .Build();

            var bound = config.GetSection(TailscaleOptions.SectionName).Get<TailscaleOptions>();
            Assert.NotNull(bound);
            Assert.Null(bound.GetNormalizedServiceName());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void QrCodeSvgGenerator_ProducesValidSvg_AndHandlesEmpty()
    {
        Assert.Empty(QrCodeSvgGenerator.GenerateSvg(""));
        Assert.Empty(QrCodeSvgGenerator.GenerateSvg("   "));

        var svg = QrCodeSvgGenerator.GenerateSvg("https://ncf.tail1234.ts.net");
        Assert.NotEmpty(svg);
        Assert.Contains("<svg", svg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("</svg>", svg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("viewBox", svg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StandbyOwnership_TearsDownActiveRoute_SuppressesStartupAndReload_AndReappliesOnReturnToActive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_ts_standby_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ownershipStore = new NightCodeForge.Infrastructure.Handoff.FileInstanceOwnershipStore(tempDir);
            var cli = new FakeCli { Status = TaggedRunningStatus };
            Action<TailscaleOptions, string?>? changeCallback = null;
            var options = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443, Advertise = true };

            var features = new FeatureCollection();
            var feature = new Mock<IServerAddressesFeature>();
            feature.SetupGet(f => f.Addresses).Returns(["http://127.0.0.1:5270"]);
            features.Set(feature.Object);
            var server = new Mock<IServer>();
            server.SetupGet(s => s.Features).Returns(features);

            var monitor = new Mock<IOptionsMonitor<TailscaleOptions>>();
            monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
            monitor.Setup(m => m.OnChange(It.IsAny<Action<TailscaleOptions, string?>>()))
                .Callback<Action<TailscaleOptions, string?>>(cb => changeCallback = cb)
                .Returns(Mock.Of<IDisposable>());

            var config = new ConfigurationBuilder().Build();
            using var startedCts = new CancellationTokenSource();
            using var stoppingCts = new CancellationTokenSource();
            var lifetime = new Mock<IHostApplicationLifetime>();
            lifetime.SetupGet(l => l.ApplicationStarted).Returns(startedCts.Token);
            lifetime.SetupGet(l => l.ApplicationStopping).Returns(stoppingCts.Token);

            var secMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
            secMonitor.SetupGet(m => m.CurrentValue).Returns(new SecurityOptions());
            secMonitor.Setup(m => m.OnChange(It.IsAny<Action<SecurityOptions, string?>>()))
                .Returns(Mock.Of<IDisposable>());

            using var svc = new TailscaleServeHostedService(
                monitor.Object,
                server.Object,
                config,
                lifetime.Object,
                cli,
                ownershipStore,
                secMonitor.Object,
                NullLogger<TailscaleServeHostedService>.Instance);

            await svc.StartAsync(CancellationToken.None);
            startedCts.Cancel();
            await WaitUntilAsync(() => cli.Calls.Contains("serve advertise svc:ncf"), TimeSpan.FromSeconds(5));
            Assert.True(options.AutoServe);

            // Transition to Standby -> must drain/clear/reset without mutating TailscaleOptions.AutoServe
            cli.Calls.Clear();
            var standbyRecord = ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");
            await svc.HandleOwnershipChangedAsync(standbyRecord);
            Assert.Contains("serve drain svc:ncf", cli.Calls);
            Assert.Contains("serve clear svc:ncf", cli.Calls);
            Assert.Contains("serve reset", cli.Calls);
            Assert.True(options.AutoServe);

            // Reload while in Standby -> suppressed
            cli.Calls.Clear();
            changeCallback?.Invoke(options, Options.DefaultName);
            await svc.ApplyConfigurationAsync(CancellationToken.None);
            Assert.Empty(cli.Calls);

            // Return to Active -> re-applies configured route
            var activeRecord = ownershipStore.ReclaimOwnership();
            await svc.HandleOwnershipChangedAsync(activeRecord);
            Assert.Contains("serve --service=svc:ncf --https=443 127.0.0.1:5270", cli.Calls);
            Assert.Contains("serve advertise svc:ncf", cli.Calls);

            // Subsequent Active notification while route is already active -> must NOT tear down and re-apply
            cli.Calls.Clear();
            await svc.HandleOwnershipChangedAsync(activeRecord);
            Assert.Empty(cli.Calls);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StopAsync_WhenShutdownTokenIsAlreadyCanceled_CompletesWithoutThrowing()
    {
        var cli = new FakeCli();
        var options = new TailscaleOptions { AutoServe = false };
        var monitor = new Mock<IOptionsMonitor<TailscaleOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(options);
        monitor.Setup(m => m.OnChange(It.IsAny<Action<TailscaleOptions, string?>>()))
            .Returns(Mock.Of<IDisposable>());

        var server = new Mock<IServer>();
        server.SetupGet(s => s.Features).Returns(new FeatureCollection());
        using var startedCts = new CancellationTokenSource();
        using var stoppingCts = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStarted).Returns(startedCts.Token);
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(stoppingCts.Token);

        var secMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
        secMonitor.SetupGet(m => m.CurrentValue).Returns(new SecurityOptions());
        secMonitor.Setup(m => m.OnChange(It.IsAny<Action<SecurityOptions, string?>>()))
            .Returns(Mock.Of<IDisposable>());

        using var svc = new TailscaleServeHostedService(
            monitor.Object,
            server.Object,
            new ConfigurationBuilder().Build(),
            lifetime.Object,
            cli,
            NightCodeForge.Core.Handoff.StaticActiveInstanceOwnershipStore.Instance,
            secMonitor.Object,
            NullLogger<TailscaleServeHostedService>.Instance);

        await svc.StartAsync(CancellationToken.None);

        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();

        await svc.StopAsync(alreadyCanceled.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task AirGappedMode_BlocksStart_TearsDownActiveRouteOnRuntimeEnable_BlocksStandbyReturn_AndDisposesSubscription()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ncf-ts-airgap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var ownershipStore = new NightCodeForge.Infrastructure.Handoff.FileInstanceOwnershipStore(tempDir);
            var cli = new FakeCli { Status = TaggedRunningStatus };
            var options = new TailscaleOptions { AutoServe = true, ServiceName = "svc:ncf", ListenPort = 443, Advertise = true };
            var secOptions = new SecurityOptions { AirGappedMode = true };
            Action<SecurityOptions, string?>? secChangeCallback = null;
            Action<TailscaleOptions, string?>? optChangeCallback = null;
            var secSubDisposeCount = 0;

            var features = new FeatureCollection();
            var feature = new Mock<IServerAddressesFeature>();
            feature.SetupGet(f => f.Addresses).Returns(["http://127.0.0.1:5270"]);
            features.Set(feature.Object);
            var server = new Mock<IServer>();
            server.SetupGet(s => s.Features).Returns(features);

            var monitor = new Mock<IOptionsMonitor<TailscaleOptions>>();
            monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
            monitor.Setup(m => m.OnChange(It.IsAny<Action<TailscaleOptions, string?>>()))
                .Callback<Action<TailscaleOptions, string?>>(cb => optChangeCallback = cb)
                .Returns(Mock.Of<IDisposable>());

            var secSubMock = new Mock<IDisposable>();
            secSubMock.Setup(d => d.Dispose()).Callback(() => secSubDisposeCount++);
            var secMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
            secMonitor.SetupGet(m => m.CurrentValue).Returns(() => secOptions);
            secMonitor.Setup(m => m.OnChange(It.IsAny<Action<SecurityOptions, string?>>()))
                .Callback<Action<SecurityOptions, string?>>(cb => secChangeCallback = cb)
                .Returns(secSubMock.Object);

            using var startedCts = new CancellationTokenSource();
            using var stoppingCts = new CancellationTokenSource();
            var lifetime = new Mock<IHostApplicationLifetime>();
            lifetime.SetupGet(l => l.ApplicationStarted).Returns(startedCts.Token);
            lifetime.SetupGet(l => l.ApplicationStopping).Returns(stoppingCts.Token);

            using var svc = new TailscaleServeHostedService(
                monitor.Object,
                server.Object,
                new ConfigurationBuilder().Build(),
                lifetime.Object,
                cli,
                ownershipStore,
                secMonitor.Object,
                NullLogger<TailscaleServeHostedService>.Instance);

            await svc.StartAsync(CancellationToken.None);

            // 1. AirGappedMode == true blocks initial startup, manual ApplyConfigurationAsync, and post-start option changes
            startedCts.Cancel();
            await svc.ApplyConfigurationAsync(CancellationToken.None);
            await svc.OnOptionsChangedAsync();
            Assert.Empty(cli.Calls);

            var snapshotWhileAirGapped = await svc.GetStatusSnapshotAsync();
            Assert.Equal(TailscaleDaemonState.Inactive, snapshotWhileAirGapped.State);
            Assert.Equal(TailscaleServeHostedService.AirGappedBlockedMessage, snapshotWhileAirGapped.LastErrorMessage);

            // 2. Disable AirGappedMode at runtime -> clears blocked message and activates route when Active
            cli.Calls.Clear();
            secOptions = new SecurityOptions { AirGappedMode = false };
            await svc.OnSecurityOptionsChangedAsync();
            Assert.Contains("serve --service=svc:ncf --https=443 127.0.0.1:5270", cli.Calls);
            var snapshotWhenRestored = await svc.GetStatusSnapshotAsync();
            Assert.Equal(TailscaleDaemonState.Active, snapshotWhenRestored.State);
            Assert.Null(snapshotWhenRestored.LastErrorMessage);

            // 3. Enable AirGappedMode at runtime -> immediately tears down active route
            cli.Calls.Clear();
            secOptions = new SecurityOptions { AirGappedMode = true };
            await svc.OnSecurityOptionsChangedAsync();
            Assert.Contains("serve drain svc:ncf", cli.Calls);
            Assert.Contains("serve clear svc:ncf", cli.Calls);
            Assert.Contains("serve reset", cli.Calls);

            // 4. Transition to Standby and back to Active while AirGappedMode == true -> must NOT reactivate
            cli.Calls.Clear();
            var standby = ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "peer", "host");
            await svc.HandleOwnershipChangedAsync(standby);
            var active = ownershipStore.ReclaimOwnership();
            await svc.HandleOwnershipChangedAsync(active);
            Assert.Empty(cli.Calls);

            // 5. Transition to Standby, disable AirGappedMode at runtime -> clears blocked message without activating route
            cli.Calls.Clear();
            standby = ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "peer", "host");
            await svc.HandleOwnershipChangedAsync(standby);
            secOptions = new SecurityOptions { AirGappedMode = false };
            await svc.OnSecurityOptionsChangedAsync();
            Assert.Empty(cli.Calls);
            var snapshotStandbyUnblocked = await svc.GetStatusSnapshotAsync();
            Assert.Equal(TailscaleDaemonState.Inactive, snapshotStandbyUnblocked.State);
            Assert.Null(snapshotStandbyUnblocked.LastErrorMessage);

            // 6. StopAsync disposes SecurityOptions OnChange subscription, and Dispose is idempotent
            await svc.StopAsync(CancellationToken.None);
            Assert.Equal(1, secSubDisposeCount);
            svc.Dispose();
            Assert.Equal(1, secSubDisposeCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

