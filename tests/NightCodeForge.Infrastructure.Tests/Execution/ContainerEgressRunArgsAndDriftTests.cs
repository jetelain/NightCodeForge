using Moq;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerEgressRunArgsAndDriftTests
{
    [Fact]
    public void BuildDockerRunArgs_DefaultUnrestricted_PreservesStandardBroadNetworking()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);

        Assert.Contains("--add-host", args);
        Assert.Contains(ContainerExecutorOptions.HostDockerInternalGatewayMapping, args);
        Assert.DoesNotContain(args, a => a.StartsWith("--net=container:", StringComparison.Ordinal));
        Assert.DoesNotContain("--network", args);
        foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
        {
            Assert.DoesNotContain(args, a => a.StartsWith($"{proxyVar}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void BuildDockerRunArgs_TransparentMode_AttachesSidecarNamespaceAndOmitsAllAddHostFlags()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.PackageRegistriesOnly,
            EgressRedirectionMode = EgressRedirectionMode.Transparent,
            EgressSidecarContainerName = "ncf-envoy-task42",
            BlockedHosts = ["example.com"]
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);

        Assert.Contains("--net=container:ncf-envoy-task42", args);
        Assert.DoesNotContain("--add-host", args);
        foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
        {
            Assert.DoesNotContain(args, a => a.StartsWith($"{proxyVar}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void BuildDockerRunArgs_TransparentModeWithoutSidecarName_FailsFast()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.PackageRegistriesOnly,
            EgressRedirectionMode = EgressRedirectionMode.Transparent,
            EgressSidecarContainerName = null
        };

        Assert.Throws<ContainerEgressConfigurationException>(() => ContainerMountAndDriftBuilder.BuildDockerRunArgs(options));
    }

    [Fact]
    public void BuildDockerRunArgs_ExplicitProxyModeWithoutProxyUrl_FailsFast()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.Custom,
            EgressRedirectionMode = EgressRedirectionMode.ExplicitProxy,
            EgressProxyNetworkName = ContainerEgressConstants.ExplicitProxyNetworkName,
            EgressProxyUrl = "   "
        };

        Assert.Throws<ContainerEgressConfigurationException>(() => ContainerMountAndDriftBuilder.BuildDockerRunArgs(options));
    }

    [Fact]
    public void BuildDockerRunArgs_ExplicitProxyMode_AttachesSandboxNetworkAndInjectsAllSixProxyVars()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.Custom,
            EgressRedirectionMode = EgressRedirectionMode.ExplicitProxy,
            EgressProxyNetworkName = ContainerEgressConstants.ExplicitProxyNetworkName,
            EgressProxyUrl = ContainerEgressConstants.ExplicitProxyUrl
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);

        var networkIndex = args.IndexOf("--network");
        Assert.True(networkIndex >= 0);
        Assert.Equal(ContainerEgressConstants.ExplicitProxyNetworkName, args[networkIndex + 1]);
        Assert.Contains("--add-host", args);
        foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
        {
            Assert.Contains($"{proxyVar}={ContainerEgressConstants.ExplicitProxyUrl}", args);
        }
    }

    [Theory]
    [InlineData(true, false, false, EgressProfile.PackageRegistriesOnly)]
    [InlineData(false, true, false, EgressProfile.PackageRegistriesOnly)]
    [InlineData(false, false, true, EgressProfile.PackageRegistriesOnly)]
    [InlineData(false, false, false, EgressProfile.StrictAirGapped)]
    public void BuildDockerRunArgs_OfflineOrStrictAirGapped_AlwaysForcesNetworkNone(
        bool isRestrictedReadOnly,
        bool disableNetwork,
        bool airGappedMode,
        EgressProfile profile)
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            IsRestrictedReadOnly = isRestrictedReadOnly,
            DisableNetwork = disableNetwork,
            AirGappedMode = airGappedMode,
            EgressFilteringEnabled = true,
            EgressProfile = profile,
            EgressRedirectionMode = EgressRedirectionMode.Transparent,
            EgressSidecarContainerName = "ncf-envoy-ncf-wks-1-task-99"
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);

        var networkIndex = args.IndexOf("--network");
        Assert.True(networkIndex >= 0);
        Assert.Equal("none", args[networkIndex + 1]);
        Assert.DoesNotContain(args, a => a.StartsWith("--net=container:", StringComparison.Ordinal));
        foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
        {
            Assert.DoesNotContain(args, a => a.StartsWith($"{proxyVar}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DetectContainerDriftAsync_ValidatesAllFourNetworkModes()
    {
        var baseEnv = $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n";
        var explicitProxyEnv = baseEnv + string.Join('\n',
            ContainerEgressConstants.ProxyEnvironmentVariableNames.Select(v => $"{v}={ContainerEgressConstants.ExplicitProxyUrl}"));

        // 1. Unrestricted default
        var defaultOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false
        };
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("bridge", baseEnv).Object, defaultOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("container:ncf-envoy-task1", baseEnv).Object, defaultOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(ContainerEgressConstants.ExplicitProxyNetworkName, baseEnv).Object, defaultOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("bridge", explicitProxyEnv).Object, defaultOptions));

        // 2. Transparent mode
        var transparentOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.PackageRegistriesOnly,
            EgressRedirectionMode = EgressRedirectionMode.Transparent,
            EgressSidecarContainerName = "ncf-envoy-task42"
        };
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("container:ncf-envoy-task42", baseEnv, extraHosts: string.Empty).Object, transparentOptions));
        const string sidecarHexId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner($"container:{sidecarHexId}", baseEnv, extraHosts: string.Empty, sidecarId: sidecarHexId).Object, transparentOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("container:ncf-envoy-other", baseEnv, extraHosts: string.Empty, sidecarId: sidecarHexId).Object, transparentOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("container:ncf-envoy-task42", explicitProxyEnv, extraHosts: string.Empty).Object, transparentOptions));

        // 3. ExplicitProxy mode
        var explicitOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.Custom,
            EgressRedirectionMode = EgressRedirectionMode.ExplicitProxy,
            EgressProxyNetworkName = ContainerEgressConstants.ExplicitProxyNetworkName,
            EgressProxyUrl = ContainerEgressConstants.ExplicitProxyUrl
        };
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(ContainerEgressConstants.ExplicitProxyNetworkName, explicitProxyEnv).Object, explicitOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("bridge", explicitProxyEnv).Object, explicitOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(ContainerEgressConstants.ExplicitProxyNetworkName, baseEnv).Object, explicitOptions));

        // 4. DisableNetwork offline mode rejects stale proxy env
        var offlineOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            DisableNetwork = true,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.PackageRegistriesOnly
        };
        var offlineEnv = baseEnv + "npm_config_offline=true\nNPM_CONFIG_OFFLINE=true\n";
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("none", offlineEnv).Object, offlineOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner("none", offlineEnv + "HTTP_PROXY=http://ncf-egress-proxy:10001\n").Object, offlineOptions));
    }

    private static Mock<IProcessRunner> CreateInspectRunner(
        string networkMode,
        string envOutput,
        string? extraHosts = null,
        string? sidecarId = null)
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.Contains(".Mounts"))
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                if (args.Contains(".Config.Image"))
                    return new ProcessExecutionResult(0, "custom-image:1", string.Empty);
                if (args.Contains("{{.Id}}") && !string.IsNullOrWhiteSpace(sidecarId) && args.Contains("ncf-envoy-", StringComparison.Ordinal))
                    return new ProcessExecutionResult(0, sidecarId, string.Empty);
                if (args.Contains("{{.Image}}") || args.Contains("{{.Id}}"))
                    return new ProcessExecutionResult(0, "sha256:deadbeef", string.Empty);
                if (args.Contains(".HostConfig.ReadonlyRootfs"))
                    return new ProcessExecutionResult(0, "false", string.Empty);
                if (args.Contains(".HostConfig.NetworkMode"))
                    return new ProcessExecutionResult(0, networkMode, string.Empty);
                if (args.Contains(".HostConfig.ExtraHosts"))
                    return new ProcessExecutionResult(0, extraHosts ?? (ContainerExecutorOptions.HostDockerInternalGatewayMapping + ";"), string.Empty);
                if (args.Contains(".Config.Env"))
                    return new ProcessExecutionResult(0, envOutput, string.Empty);
                if (args.Contains(ContainerExecutorOptions.CustomEnvHashLabelKey))
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                if (args.Contains(ContainerExecutorOptions.MdfetchSafetyHashLabelKey))
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });
        return runner;
    }
}
