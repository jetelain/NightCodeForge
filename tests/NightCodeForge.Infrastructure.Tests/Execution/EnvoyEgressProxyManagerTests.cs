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
            c.Contains("ip6tables", StringComparison.Ordinal));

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
    public async Task EnsureSidecarRunningAsync_ReusesRunningSidecarWhenConfigHashAndModeMatch()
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
                    ? new ProcessExecutionResult(0, $"true|{expectedHash}|bridge", string.Empty)
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var scope = CreateScope(SandboxSecurityTier.Standard, taskId: 21);
        var target = new ContainerExecutorOptions { ContainerNameOrId = "ncf-wks-1-task-21" };

        var session = await sut.EnsureSidecarRunningAsync(target, scope, egress, CreateRuntime(ContainerRuntimeFlavor.DockerRootfulLinux, false));

        Assert.NotNull(session);
        Assert.Equal("ncf-envoy-ncf-wks-1-task-21", session!.SidecarContainerName);
        Assert.Equal(EgressRedirectionMode.Transparent, session.EffectiveMode);
        Assert.Single(calls);
        Assert.StartsWith("inspect ", calls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.StartsWith("rm ", StringComparison.Ordinal) || c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureSidecarRunningAsync_RootlessRuntime_UsesPerSidecarAliasAndToleratesNetworkAlreadyExistsRace()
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
                    return new ProcessExecutionResult(1, string.Empty, "not found");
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
        Assert.Contains(calls, c => c == $"network create {ContainerEgressConstants.ExplicitProxyNetworkName}");
        Assert.Contains(calls, c => c.Contains("--network-alias ncf-envoy-ncf-wks-1-task-7", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("--cap-add=NET_ADMIN", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("iptables", StringComparison.Ordinal));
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
                    return new ProcessExecutionResult(0, $"true|{expectedHash}|{ContainerEgressConstants.ExplicitProxyNetworkName}", string.Empty);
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
