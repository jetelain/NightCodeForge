using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class EnvoyEgressProxyManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Mock<IProcessRunner> _processRunnerMock = new();
    private readonly Mock<IContainerRuntimeDetector> _runtimeDetectorMock = new();
    private readonly Mock<IEnvoyEgressAuditService> _auditServiceMock = new();
    private readonly EnvoyConfigGenerator _configGenerator = new();

    public EnvoyEgressProxyManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-envoy-mgr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, EgressProfile.PackageRegistriesOnly, SandboxSecurityTier.Standard, false, false)]
    [InlineData(true, EgressProfile.Unrestricted, SandboxSecurityTier.Standard, false, false)]
    [InlineData(true, EgressProfile.StrictAirGapped, SandboxSecurityTier.Standard, false, false)]
    [InlineData(true, EgressProfile.PackageRegistriesOnly, SandboxSecurityTier.RestrictedReadOnly, false, false)]
    [InlineData(true, EgressProfile.PackageRegistriesOnly, SandboxSecurityTier.Standard, true, false)]
    [InlineData(true, EgressProfile.PackageRegistriesOnly, SandboxSecurityTier.Standard, false, true)]
    public async Task EnsureSidecarRunningAsync_ReturnsNullAndMakesZeroDockerCallsWhenInactiveOrOffline(
        bool enabled,
        EgressProfile profile,
        SandboxSecurityTier securityTier,
        bool disableNetwork,
        bool airGappedMode)
    {
        var sut = CreateSut();
        var scope = CreateScope(securityTier, taskId: 5, disableNetwork: disableNetwork);
        var target = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-wks-1-task-5",
            IsRestrictedReadOnly = securityTier == SandboxSecurityTier.RestrictedReadOnly,
            DisableNetwork = disableNetwork,
            AirGappedMode = airGappedMode
        };
        var egress = new ContainerEgressOptions { Enabled = enabled, Profile = profile };
        var runtime = CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, isRootless: false);

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, runtime);

        Assert.Null(session);
        _processRunnerMock.Verify(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    [Fact]
    public void ResolveSidecarContainerName_IncludesWorkspaceIdentityToAvoidCollisions()
    {
        var sut = CreateSut();

        var ws1 = sut.ResolveSidecarContainerName("ncf-sandbox-1-task-42", 42);
        var ws2 = sut.ResolveSidecarContainerName("ncf-sandbox-2-task-42", 42);

        Assert.Equal("ncf-envoy-ncf-sandbox-1-task-42", ws1);
        Assert.Equal("ncf-envoy-ncf-sandbox-2-task-42", ws2);
        Assert.NotEqual(ws1, ws2);
        Assert.Equal("ncf-envoy-task9", sut.ResolveSidecarContainerName(string.Empty, 9));
    }

    [Fact]
    public void ResolveSidecarContainerName_ProducesRfc1123SafeNameForUnderscoresAndLongNames()
    {
        var sut = CreateSut();

        var sanitized = sut.ResolveSidecarContainerName("_My_Worker.Container_1_", null);
        Assert.Equal("ncf-envoy-my-worker-container-1", sanitized);
        Assert.Matches(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", sanitized);

        var longName1 = "ncf-sandbox-" + new string('a', 80) + "-task-1";
        var longName2 = "ncf-sandbox-" + new string('a', 80) + "-task-2";
        var resolved1 = sut.ResolveSidecarContainerName(longName1, 1);
        var resolved2 = sut.ResolveSidecarContainerName(longName2, 2);

        Assert.True(resolved1.Length <= 63);
        Assert.True(resolved2.Length <= 63);
        Assert.NotEqual(resolved1, resolved2);
        Assert.Matches(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", resolved1);
        Assert.Matches(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", resolved2);
    }

    [Fact]
    public void ResolveSidecarContainerName_StripsPrefixAndSanitizesPathTraversalSegments()
    {
        var sut = CreateSut();

        var traversed = sut.ResolveSidecarContainerName("ncf-envoy-../../evil", null);
        Assert.Equal("ncf-envoy-evil", traversed);
        Assert.DoesNotContain("..", traversed, StringComparison.Ordinal);
        Assert.DoesNotContain('/', traversed);
        Assert.DoesNotContain('\\', traversed);
        Assert.Matches(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", traversed);

        var sessionDir = Path.GetFullPath(_tempDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var resolvedPrefixTraversal = sut.ResolveSidecarContainerName("ncf-envoy-..\\..\\escape", null);
        Assert.Equal("ncf-envoy-escape", resolvedPrefixTraversal);
        Assert.StartsWith(sessionDir, Path.GetFullPath(Path.Combine(_tempDir, $"{traversed}.yaml")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildIptablesRedirectScript_EnforcesStrictIpv4AndIpv6WithoutSwallowingErrors()
    {
        var script = EnvoyEgressProxyManager.BuildIptablesRedirectScript();

        Assert.DoesNotContain("|| true", script, StringComparison.Ordinal);

        // NAT redirect rules precede filter OUTPUT rules
        var natRedirect80Idx = script.IndexOf("iptables -t nat -A OUTPUT -p tcp --dport 80 -j REDIRECT --to-ports 15001", StringComparison.Ordinal);
        var natRedirect443Idx = script.IndexOf("iptables -t nat -A OUTPUT -p tcp --dport 443 -j REDIRECT --to-ports 15002", StringComparison.Ordinal);
        var acceptLoIdx = script.IndexOf("iptables -A OUTPUT -o lo -j ACCEPT", StringComparison.Ordinal);
        var acceptEstIdx = script.IndexOf("iptables -A OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT", StringComparison.Ordinal);
        var acceptEnvoyIdx = script.IndexOf($"iptables -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT", StringComparison.Ordinal);
        var acceptDnsUdpIdx = script.IndexOf("iptables -A OUTPUT -p udp --dport 53 -j ACCEPT", StringComparison.Ordinal);
        var acceptDnsTcpIdx = script.IndexOf("iptables -A OUTPUT -p tcp --dport 53 -j ACCEPT", StringComparison.Ordinal);
        var rejectIpv4Idx = script.IndexOf("iptables -A OUTPUT -j REJECT", StringComparison.Ordinal);

        Assert.True(natRedirect80Idx >= 0 && natRedirect443Idx > natRedirect80Idx);
        Assert.True(acceptLoIdx > natRedirect443Idx);
        Assert.True(acceptEstIdx > acceptLoIdx);
        Assert.True(acceptEnvoyIdx > acceptEstIdx);
        Assert.True(acceptDnsUdpIdx > acceptEnvoyIdx);
        Assert.True(acceptDnsTcpIdx > acceptDnsUdpIdx);
        Assert.True(rejectIpv4Idx > acceptDnsTcpIdx);

        // IPv6 check detects active IPv6 and fails closed if ip6tables is unavailable or errors
        Assert.Contains("if [ -s /proc/net/if_inet6 ]; then", script, StringComparison.Ordinal);
        Assert.Contains("if ! command -v ip6tables >/dev/null 2>&1; then", script, StringComparison.Ordinal);
        var ip6AcceptEnvoyIdx = script.IndexOf($"ip6tables -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT", StringComparison.Ordinal);
        var ip6RejectIdx = script.IndexOf("ip6tables -A OUTPUT -j REJECT", StringComparison.Ordinal);
        Assert.True(ip6AcceptEnvoyIdx > rejectIpv4Idx);
        Assert.True(ip6RejectIdx > ip6AcceptEnvoyIdx);
    }

    [Fact]
    public async Task ProbeNetAdminSupportAsync_IdentifiesRootfulAndRootlessRuntimes()
    {
        var sut = CreateSut();

        _runtimeDetectorMock.Setup(r => r.DetectAsync(false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, isRootless: false));
        var rootful = await sut.ProbeNetAdminSupportAsync(false, null, null);
        Assert.True(rootful.SupportsNetAdmin);
        Assert.False(rootful.IsRootless);

        _runtimeDetectorMock.Setup(r => r.DetectAsync(false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRuntime(ContainerRuntimeFlavor.PodmanRootless, isRootless: true));
        var podman = await sut.ProbeNetAdminSupportAsync(false, null, null);
        Assert.False(podman.SupportsNetAdmin);
        Assert.True(podman.IsRootless);

        _runtimeDetectorMock.Setup(r => r.DetectAsync(false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, isRootless: true));
        var dockerRootless = await sut.ProbeNetAdminSupportAsync(false, null, null);
        Assert.False(dockerRootless.SupportsNetAdmin);
        Assert.True(dockerRootless.IsRootless);
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_TransparentMode_SetsEnvoyUidGidConfigHashLabelAndIptables()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                return joined.StartsWith("inspect ", StringComparison.Ordinal)
                    ? new ProcessExecutionResult(1, string.Empty, "No such object")
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 42);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-42" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal("ncf-envoy-ncf-wks-1-task-42", session!.SidecarContainerName);
        Assert.Equal(EgressRedirectionMode.Transparent, session.EffectiveMode);
        Assert.True(File.Exists(session.ConfigFilePath));
        Assert.True(sut.HasActiveSidecar(target.ContainerNameOrId, 42));
        Assert.True(sut.HasPersistedSidecarConfig(target.ContainerNameOrId, 42));

        Assert.Contains(calls, c => c.StartsWith("rm -f ncf-envoy-ncf-wks-1-task-42", StringComparison.Ordinal));
        Assert.Contains(calls, c =>
            c.Contains("--cap-add=NET_ADMIN", StringComparison.Ordinal) &&
            c.Contains($"-e {ContainerEgressConstants.EnvoyUidEnvVar}={ContainerEgressConstants.EnvoyUid}", StringComparison.Ordinal) &&
            c.Contains($"-e {ContainerEgressConstants.EnvoyGidEnvVar}={ContainerEgressConstants.EnvoyGid}", StringComparison.Ordinal) &&
            c.Contains($"{ContainerEgressConstants.EgressConfigHashLabelKey}=", StringComparison.Ordinal) &&
            c.Contains(ContainerEgressConstants.EnvoyConfigContainerPath, StringComparison.Ordinal));
        Assert.Contains(calls, c =>
            c.Contains("command -v iptables", StringComparison.Ordinal) &&
            c.Contains($"--uid-owner {ContainerEgressConstants.EnvoyUid}", StringComparison.Ordinal) &&
            c.Contains($"--to-ports {ContainerEgressConstants.TransparentHttpPort}", StringComparison.Ordinal) &&
            c.Contains($"--to-ports {ContainerEgressConstants.TransparentHttpsPort}", StringComparison.Ordinal) &&
            c.Contains("iptables -A OUTPUT -p udp --dport 53 -j ACCEPT", StringComparison.Ordinal) &&
            c.Contains("iptables -A OUTPUT -p tcp --dport 53 -j ACCEPT", StringComparison.Ordinal) &&
            c.Contains("iptables -A OUTPUT -j REJECT", StringComparison.Ordinal) &&
            c.Contains("ip6tables", StringComparison.Ordinal) &&
            !c.Contains("|| true", StringComparison.Ordinal));

        await sut.TeardownSidecarAsync(target, target.ContainerNameOrId, 42);
        Assert.False(File.Exists(session.ConfigFilePath));
        Assert.False(sut.HasActiveSidecar(target.ContainerNameOrId, 42));
        Assert.False(sut.HasPersistedSidecarConfig(target.ContainerNameOrId, 42));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_WithIptablesInitImage_RunsInitContainerAgainstSidecarNamespace()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                return joined.StartsWith("inspect ", StringComparison.Ordinal)
                    ? new ProcessExecutionResult(1, string.Empty, "No such object")
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 15);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-3-task-15" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent,
            IptablesInitImage = "alpine/iptables:3.20"
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.Transparent, session!.EffectiveMode);
        Assert.Contains(calls, c =>
            c.StartsWith("run --rm --cap-add=NET_ADMIN --net=container:ncf-envoy-ncf-wks-3-task-15 alpine/iptables:3.20 sh -c ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_ReusesRunningSidecarWhenConfigHashModeAndIptablesMatch()
    {
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_configGenerator.GenerateEnvoyYaml(egress))));
        var calls = new List<string>();

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                return joined.StartsWith("inspect ", StringComparison.Ordinal)
                    ? new ProcessExecutionResult(0, $"true|{expectedHash}|bridge|bridge,", string.Empty)
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 21);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-21" };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal("ncf-envoy-ncf-wks-1-task-21", session!.SidecarContainerName);
        Assert.Equal(EgressRedirectionMode.Transparent, session.EffectiveMode);
        Assert.Equal(2, calls.Count);
        Assert.StartsWith("inspect ", calls[0], StringComparison.Ordinal);
        Assert.Contains("iptables -t nat -C OUTPUT", calls[1], StringComparison.Ordinal);
        Assert.Contains("iptables -C OUTPUT -j REJECT", calls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.StartsWith("rm ", StringComparison.Ordinal) || c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_UnconfiguredTransparentSidecar_IsNotReusedAndIsRecreated()
    {
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_configGenerator.GenerateEnvoyYaml(egress))));
        var calls = new List<string>();

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, $"true|{expectedHash}|bridge|bridge,", string.Empty);
                if (joined.Contains("iptables -t nat -C OUTPUT", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "iptables: Bad rule (does a matching rule exist in that chain?)");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 22);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-22" };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.Transparent, session!.EffectiveMode);
        Assert.Contains(calls, c => c.Contains("iptables -t nat -C OUTPUT", StringComparison.Ordinal));
        Assert.Contains(calls, c => c == "rm -f ncf-envoy-ncf-wks-1-task-22");
        Assert.Contains(calls, c => c.StartsWith("run -d --name ncf-envoy-ncf-wks-1-task-22", StringComparison.Ordinal));
        Assert.Contains(calls, c => c.Contains("iptables -t nat -A OUTPUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_WhenCancelledDuringStartup_CleanupStillRunsWithNonCancelledToken()
    {
        using var callerCts = new CancellationTokenSource();
        var rmTokens = new List<bool>();
        var calls = new List<string>();

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken ct) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                calls.Add(joined);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.StartsWith("rm -f ", StringComparison.Ordinal))
                {
                    rmTokens.Add(ct.IsCancellationRequested);
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }
                if (joined.Contains("iptables -t nat -A OUTPUT", StringComparison.Ordinal))
                {
                    callerCts.Cancel();
                    throw new OperationCanceledException(callerCts.Token);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 23);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-23" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false), callerCts.Token));

        Assert.Equal(2, rmTokens.Count);
        Assert.False(rmTokens[1]);
        Assert.Empty(Directory.GetFiles(_tempDir));
        Assert.False(sut.HasActiveSidecar(target.ContainerNameOrId, 23));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_RootlessRuntime_UsesPerSidecarAliasInternalNetworkAndDualHomesSidecar()
    {
        var calls = new List<string>();
        var networkInspectCalls = 0;
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                {
                    networkInspectCalls++;
                    return networkInspectCalls == 1
                        ? new ProcessExecutionResult(1, string.Empty, "not found")
                        : new ProcessExecutionResult(0, "true\n", string.Empty);
                }
                if (joined.StartsWith("network create", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, $"network with name {ContainerEgressConstants.ExplicitProxyNetworkName} already exists");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 7);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-7" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, true));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, session!.EffectiveMode);
        Assert.Equal("ncf-envoy-ncf-wks-1-task-7", session.SidecarContainerName);
        Assert.Equal("http://ncf-envoy-ncf-wks-1-task-7:10001", session.ExplicitProxyUrl);
        Assert.Equal(ContainerEgressConstants.ExplicitProxyNetworkName, session.ExplicitProxyNetwork);
        Assert.Contains(calls, c => c == $"network create --internal {ContainerEgressConstants.ExplicitProxyNetworkName}");
        Assert.Contains(calls, c => c.Contains("--network-alias ncf-envoy-ncf-wks-1-task-7", StringComparison.Ordinal));
        Assert.Contains(calls, c => c == "network connect bridge ncf-envoy-ncf-wks-1-task-7");
        Assert.DoesNotContain(calls, c => c.Contains("--cap-add=NET_ADMIN", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("iptables", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_ExplicitProxy_RecreatesExistingNonInternalNetwork()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, "false\n", string.Empty);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 70);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-70" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        var rmIdx = calls.FindIndex(c => c == $"network rm {ContainerEgressConstants.ExplicitProxyNetworkName}");
        var createIdx = calls.FindIndex(c => c == $"network create --internal {ContainerEgressConstants.ExplicitProxyNetworkName}");
        var runIdx = calls.FindIndex(c => c.StartsWith("run -d --name ncf-envoy-ncf-wks-1-task-70", StringComparison.Ordinal));
        var connectIdx = calls.FindIndex(c => c == "network connect bridge ncf-envoy-ncf-wks-1-task-70");
        Assert.True(rmIdx >= 0 && createIdx > rmIdx && runIdx > createIdx && connectIdx > runIdx);
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_ExplicitProxy_WhenNonInternalNetworkRemovalFails_ThrowsFailClosed()
    {
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, "false\n", string.Empty);
                if (joined.StartsWith("network rm", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "network has active endpoints");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 71);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-71" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };

        var ex = await Assert.ThrowsAsync<EnvoySidecarException>(() =>
            sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false)));
        Assert.Contains("--internal", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_ConcurrentCallsForSameSidecar_SerializeCleanly()
    {
        var activeCount = 0;
        var maxConcurrent = 0;
        var sidecarCreated = false;
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_configGenerator.GenerateEnvoyYaml(egress))));
        var runCount = 0;

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessStartSpec spec, CancellationToken _) =>
            {
                var current = Interlocked.Increment(ref activeCount);
                int prev;
                while (current > (prev = Volatile.Read(ref maxConcurrent)))
                {
                    Interlocked.CompareExchange(ref maxConcurrent, current, prev);
                }

                try
                {
                    await Task.Delay(25);
                    var joined = string.Join(' ', spec.ArgumentList ?? []);
                    if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    {
                        return sidecarCreated
                            ? new ProcessExecutionResult(0, $"true|{expectedHash}|{ContainerEgressConstants.ExplicitProxyNetworkName}|{ContainerEgressConstants.ExplicitProxyNetworkName},bridge,", string.Empty)
                            : new ProcessExecutionResult(1, string.Empty, "not found");
                    }
                    if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                        return new ProcessExecutionResult(0, "true\n", string.Empty);
                    if (joined.StartsWith("run -d ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref runCount);
                        sidecarCreated = true;
                    }
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCount);
                }
            });

        using var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 72);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-72" };
        var runtime = CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false);

        var results = await Task.WhenAll(
            sut.EnsureSidecarRunningAsync(target, scope, egress, runtime),
            sut.EnsureSidecarRunningAsync(target, scope, egress, runtime));

        Assert.All(results, Assert.NotNull);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal(1, runCount);
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_CapabilityErrorOnDockerRun_FallsBackToExplicitProxy()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.Contains("--cap-add=NET_ADMIN", StringComparison.Ordinal))
                    return new ProcessExecutionResult(125, string.Empty, "Error: CAP_NET_ADMIN operation not permitted");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 9);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-9" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["github.com"],
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, session!.EffectiveMode);
        Assert.Contains(calls, c => c.Contains($"--network {ContainerEgressConstants.ExplicitProxyNetworkName}", StringComparison.Ordinal));
        Assert.Contains(calls, c => c.Contains("--network-alias ncf-envoy-ncf-wks-1-task-9", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(127, "")]
    [InlineData(1, "iptables: not found")]
    [InlineData(1, "iptables: can't initialize iptables table `nat': Permission denied")]
    public async Task EnsureSidecarRunningAsync_MissingOrUnpermittedIptables_FallsBackToExplicitProxy(
        int exitCode,
        string errorOutput)
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.Contains("iptables", StringComparison.Ordinal))
                    return new ProcessExecutionResult(exitCode, string.Empty, errorOutput);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 13);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-13" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, session!.EffectiveMode);
        Assert.Equal("http://ncf-envoy-ncf-wks-1-task-13:10001", session.ExplicitProxyUrl);
        Assert.Contains(calls, c => c.Contains($"--network {ContainerEgressConstants.ExplicitProxyNetworkName}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_WithIptablesInitImageAndMissingIp6tables_FallsBackToExplicitProxy()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.Contains("alpine/iptables:3.20", StringComparison.Ordinal))
                    return new ProcessExecutionResult(127, string.Empty, "IPv6 is active but ip6tables is not available");
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, "true\n", string.Empty);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 14);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-14" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent,
            IptablesInitImage = "alpine/iptables:3.20"
        };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, session!.EffectiveMode);
        Assert.Contains(calls, c => c.Contains($"--network {ContainerEgressConstants.ExplicitProxyNetworkName}", StringComparison.Ordinal));
        Assert.Contains(calls, c => c == "network connect bridge ncf-envoy-ncf-wks-1-task-14");
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_PodmanRootless_ConnectsAndReusesPodmanOutboundNetwork()
    {
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_configGenerator.GenerateEnvoyYaml(egress))));
        var calls = new List<string>();
        var created = false;

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                {
                    return created
                        ? new ProcessExecutionResult(0, $"true|{expectedHash}|{ContainerEgressConstants.ExplicitProxyNetworkName}|{ContainerEgressConstants.ExplicitProxyNetworkName},podman,", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "not found");
                }
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, "true\n", string.Empty);
                if (joined.StartsWith("run -d ", StringComparison.Ordinal))
                    created = true;
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        using var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 73);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-73" };
        var runtime = CreateRuntime(ContainerRuntimeFlavor.PodmanRootless, isRootless: true);

        var first = await sut.EnsureSidecarRunningAsync(target, scope, egress, runtime);
        Assert.NotNull(first);
        Assert.Contains(calls, c => c == "network connect podman ncf-envoy-ncf-wks-1-task-73");
        Assert.DoesNotContain(calls, c => c.Contains("network connect bridge", StringComparison.Ordinal));

        calls.Clear();
        var reused = await sut.EnsureSidecarRunningAsync(target, scope, egress, runtime);
        Assert.NotNull(reused);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, reused!.EffectiveMode);
        Assert.DoesNotContain(calls, c => c.StartsWith("rm ", StringComparison.Ordinal) || c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_UnexpectedIptablesError_CleansUpSidecarAndThrows()
    {
        var calls = new List<string>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => calls.Add(string.Join(' ', spec.ArgumentList ?? [])))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                if (joined.Contains("iptables", StringComparison.Ordinal))
                    return new ProcessExecutionResult(2, string.Empty, "bad argument '--unknown-flag'");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 11);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-11" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };

        await Assert.ThrowsAsync<EnvoySidecarException>(() =>
            sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false)));

        Assert.Equal(2, calls.Count(c => c == "rm -f ncf-envoy-ncf-wks-1-task-11"));
        Assert.Empty(Directory.GetFiles(_tempDir));
        Assert.False(sut.HasActiveSidecar(target.ContainerNameOrId, 11));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_TailsSidecarLogsWithPartialLineBuffering_AndCancelsOnTeardown()
    {
        var ingestedLines = new List<(string Line, int? WorkspaceId, int? TaskId, string? Sidecar)>();
        var allIngestedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailCancelledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _auditServiceMock
            .Setup(a => a.IngestLogLine(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>()))
            .Callback<string, int?, int?, string?>((line, ws, task, sidecar) =>
            {
                lock (ingestedLines)
                {
                    ingestedLines.Add((line, ws, task, sidecar));
                    if (ingestedLines.Count >= 2)
                    {
                        allIngestedTcs.TrySetResult();
                    }
                }
            });

        _processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        _processRunnerMock
            .Setup(p => p.RunStreamingAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("logs") && s.ArgumentList.Contains("-f")),
                It.IsAny<CancellationToken>()))
            .Returns((ProcessStartSpec _, CancellationToken ct) =>
                StreamChunkedEnvoyLogsAsync(ct, tailCancelledTcs));

        using var sut = CreateSut();
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            SandboxMountTable.ForWorkspace("/tmp/wks", isReadOnly: false),
            workspaceId: 7,
            taskId: 21);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-7-task-21" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };

        var session = await sut.EnsureSidecarRunningAsync(
            target,
            scope,
            egress,
            CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, isRootless: true));
        Assert.NotNull(session);

        await allIngestedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lock (ingestedLines)
        {
            Assert.Equal(2, ingestedLines.Count);
            Assert.Equal("{\"action\":\"BLOCKED\",\"sni\":\"evil.com\",\"destination\":\"1.2.3.4:443\"}", ingestedLines[0].Line);
            Assert.Equal(7, ingestedLines[0].WorkspaceId);
            Assert.Equal(21, ingestedLines[0].TaskId);
            Assert.Equal("ncf-envoy-ncf-wks-7-task-21", ingestedLines[0].Sidecar);
            Assert.Equal("{\"action\":\"ALLOWED\",\"sni\":\"api.nuget.org\",\"destination\":\"104.18.0.1:443\"}", ingestedLines[1].Line);
        }

        await sut.TeardownSidecarAsync(target, target.ContainerNameOrId, 21);
        await tailCancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Dispose_CancelsActiveSidecarLogTail()
    {
        var tailStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailCancelledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        _processRunnerMock
            .Setup(p => p.RunStreamingAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessStartSpec _, CancellationToken ct) =>
                WaitUntilCancelledAsync(ct, tailStartedTcs, tailCancelledTcs));

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 33);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-33" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };

        await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, true));
        await tailStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        sut.Dispose();
        await tailCancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_WhenReusingWithActiveTail_DoesNotRestartTail_AndFreshReattachUsesTailZero()
    {
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };
        var expectedHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(_configGenerator.GenerateEnvoyYaml(egress))));
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-44" };
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 44);
        var runtime = CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, isRootless: true);
        var streamCalls = new List<string>();
        var firstTailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTailCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, $"true|{expectedHash}|{ContainerEgressConstants.ExplicitProxyNetworkName}|{ContainerEgressConstants.ExplicitProxyNetworkName},bridge,", string.Empty);
                if (joined.StartsWith("network inspect", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, "true\n", string.Empty);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        _processRunnerMock
            .Setup(p => p.RunStreamingAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessStartSpec spec, CancellationToken ct) =>
            {
                streamCalls.Add(string.Join(' ', spec.ArgumentList ?? []));
                return WaitUntilCancelledAsync(ct, firstTailStarted, firstTailCancelled);
            });

        using (var sut = CreateSut())
        {
            var first = await sut.EnsureSidecarRunningAsync(target, scope, egress, runtime);
            Assert.NotNull(first);
            await firstTailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(streamCalls);
            Assert.Equal("logs -f --tail 0 ncf-envoy-ncf-wks-1-task-44", streamCalls[0]);

            // Second reuse while tail is still active must NOT restart or spawn a second tail
            var second = await sut.EnsureSidecarRunningAsync(target, scope, egress, runtime);
            Assert.NotNull(second);
            Assert.Single(streamCalls);
        }

        await firstTailCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_DiscardsOversizedLineFragmentUntilNewline_AndIngestsFollowingValidLine()
    {
        var ingestedLines = new List<string>();
        var validLineTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _auditServiceMock
            .Setup(a => a.IngestLogLine(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>()))
            .Callback<string, int?, int?, string?>((line, _, _, _) =>
            {
                lock (ingestedLines)
                {
                    ingestedLines.Add(line);
                    validLineTcs.TrySetResult();
                }
            });

        _processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var joined = string.Join(' ', spec.ArgumentList ?? []);
                if (joined.StartsWith("inspect ", StringComparison.Ordinal))
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        _processRunnerMock
            .Setup(p => p.RunStreamingAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessStartSpec _, CancellationToken _) => StreamOversizedThenValidAsync());

        using var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 45);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-45" };
        var egress = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy
        };

        await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootlessLinux, true));
        await validLineTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lock (ingestedLines)
        {
            Assert.Single(ingestedLines);
            Assert.Equal("{\"action\":\"ALLOWED\",\"sni\":\"api.nuget.org\",\"destination\":\"104.18.0.1:443\"}", ingestedLines[0]);
        }
    }

    private static async IAsyncEnumerable<ProcessStreamChunk> StreamOversizedThenValidAsync()
    {
        yield return new ProcessStreamChunk(ProcessStreamKind.StandardOutput, new string('x', 70_000));
        yield return new ProcessStreamChunk(ProcessStreamKind.StandardOutput, "trailing-fragment-must-be-discarded\n{\"action\":\"ALLOWED\",\"sni\":\"api.nuget.org\",\"destination\":\"104.18.0.1:443\"}\n");
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ProcessStreamChunk> StreamChunkedEnvoyLogsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        TaskCompletionSource cancelledTcs)
    {
        yield return new ProcessStreamChunk(ProcessStreamKind.StandardOutput, "{\"action\":\"BLOCKED\",\"sni\":\"evil.com\",");
        yield return new ProcessStreamChunk(ProcessStreamKind.StandardOutput, "\"destination\":\"1.2.3.4:443\"}\r\n{\"action\":\"ALLOWED\",\"sni\":\"api.nuget.org\",\"destination\":\"104.18.0.1:443\"}\n");
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            cancelledTcs.TrySetResult();
            throw;
        }
    }

    private static async IAsyncEnumerable<ProcessStreamChunk> WaitUntilCancelledAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        TaskCompletionSource startedTcs,
        TaskCompletionSource cancelledTcs)
    {
        startedTcs.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            cancelledTcs.TrySetResult();
            throw;
        }
        yield break;
    }

    private EnvoyEgressProxyManager CreateSut() => new(
        _processRunnerMock.Object,
        _configGenerator,
        _runtimeDetectorMock.Object,
        _auditServiceMock.Object,
        NullLogger<EnvoyEgressProxyManager>.Instance)
    {
        TempDirectoryOverride = _tempDir
    };

    private static ContainerRuntimeCapabilities CreateRuntime(ContainerRuntimeFlavor flavor, bool isRootless) =>
        new(flavor, "docker", "amd64", isRootless, IsSelinuxEnforcing: false);

    private static SandboxScopeDescriptor CreateScope(SandboxSecurityTier tier, int? taskId, bool disableNetwork = false) =>
        new(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            tier,
            SandboxMountTable.ForWorkspace("/tmp/wks", isReadOnly: tier == SandboxSecurityTier.RestrictedReadOnly),
            taskId: taskId,
            disableNetwork: disableNetwork);
}
