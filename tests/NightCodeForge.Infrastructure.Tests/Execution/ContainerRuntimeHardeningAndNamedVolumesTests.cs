using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerRuntimeHardeningAndNamedVolumesTests
{
    private const string MountInspectFormat = "{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}";

    [Theory]
    [InlineData(ContainerRuntimeFlavor.DockerRootlessLinux, false, null)]
    [InlineData(ContainerRuntimeFlavor.DockerRootlessLinux, true, "1000:1000")]
    [InlineData(ContainerRuntimeFlavor.MacOsDockerDesktop, false, "1000:1000")]
    [InlineData(ContainerRuntimeFlavor.MacOsOrbStack, false, "1000:1000")]
    [InlineData(ContainerRuntimeFlavor.MacOsColima, false, "1000:1000")]
    [InlineData(ContainerRuntimeFlavor.PodmanRootless, false, "1001:1001")]
    [InlineData(ContainerRuntimeFlavor.PodmanRootless, true, "1000:1000")]
    [InlineData(ContainerRuntimeFlavor.DockerRootfulLinux, false, "1001:1001")]
    [InlineData(ContainerRuntimeFlavor.DockerWsl2, false, "1001:1001")]
    public void HostUserIdentityResolver_ResolvesExpectedUidGidPerRuntime(
        ContainerRuntimeFlavor flavor,
        bool isRestrictedReadOnly,
        string? expected)
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, "1001:1001\n", string.Empty));

        var resolver = new HostUserIdentityResolver(runner.Object, NullLogger<HostUserIdentityResolver>.Instance);
        var caps = new ContainerRuntimeCapabilities(flavor, "docker", "amd64", flavor is ContainerRuntimeFlavor.DockerRootlessLinux or ContainerRuntimeFlavor.PodmanRootless, false);

        var actual = resolver.ResolveUserIdentity(
            caps,
            isRestrictedReadOnly,
            useWsl: flavor == ContainerRuntimeFlavor.DockerWsl2 || OperatingSystem.IsWindows(),
            wslDistribution: null,
            wslExecutable: "wsl.exe");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildDockerRunArgs_AppliesPodmanUsernsRootlessOmitUserSelinuxAndPlatform()
    {
        var podmanArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/repo",
            RuntimeFlavor = ContainerRuntimeFlavor.PodmanRootless,
            IsSelinuxEnforcing = true,
            UserUidGid = "1001:1001",
            ContainerPlatform = "linux/amd64",
            MountPackageCaches = false
        });

        Assert.Contains("--userns=keep-id", podmanArgs);
        Assert.Contains("--user", podmanArgs);
        Assert.Contains("1001:1001", podmanArgs);
        Assert.Contains("--security-opt", podmanArgs);
        Assert.Contains("label=disable", podmanArgs);
        Assert.Contains("--platform", podmanArgs);
        Assert.Contains("linux/amd64", podmanArgs);
        Assert.DoesNotContain(podmanArgs, a => a.EndsWith(":Z", StringComparison.Ordinal));

        var rootlessDockerArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/repo",
            RuntimeFlavor = ContainerRuntimeFlavor.DockerRootlessLinux,
            UserUidGid = "1001:1001",
            MountPackageCaches = false
        });

        Assert.DoesNotContain("--user", rootlessDockerArgs);
        Assert.DoesNotContain("--userns=keep-id", rootlessDockerArgs);
    }

    [Fact]
    public void BuildVolumeMounts_MacOsDefaultsToNamedCacheVolumes_AndHonorsOsIndependentOptIn()
    {
        var macOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/Users/dev/repo",
            RuntimeFlavor = ContainerRuntimeFlavor.MacOsOrbStack,
            ContainerArchitecture = "arm64",
            MountPackageCaches = true,
            BindMountOsIndependentCachesOnMacOs = false
        };

        var macMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(macOptions);
        Assert.Contains(macMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.HostPath == "ncf-cache-nuget-arm64" && m.ContainerPath == "/cache/nuget");
        Assert.Contains(macMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.HostPath == "ncf-cache-m2-arm64" && m.ContainerPath == "/cache/m2");
        Assert.Contains(macMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.HostPath == "ncf-cache-cargo-arm64" && m.ContainerPath == "/cache/cargo");
        Assert.Contains(macMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.HostPath == "ncf-ms-playwright-arm64" && m.ContainerPath == "/cache/ms-playwright");

        macOptions.BindMountOsIndependentCachesOnMacOs = true;
        var optInMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(macOptions);
        Assert.Contains(optInMounts, m => m.Kind == ContainerMountKind.Bind && m.ContainerPath == "/cache/nuget");
        Assert.Contains(optInMounts, m => m.Kind == ContainerMountKind.Bind && m.ContainerPath == "/cache/m2");
        Assert.Contains(optInMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.ContainerPath == "/cache/cargo");
    }

    [Fact]
    public void ResolveHostPath_NeverRewritesNamedVolumeNames()
    {
        var options = new ContainerExecutorOptions
        {
            UseWsl = true,
            ExpandTildeInMounts = true
        };

        Assert.Equal("ncf-acp-tools-amd64", ContainerMountAndDriftBuilder.ResolveHostPath("ncf-acp-tools-amd64", options, ContainerMountKind.NamedVolume));
    }

    [Fact]
    public async Task DetectContainerDrift_CanonicalizesMacOsPrivateAndHostMntPaths_AndPreservesWslHostMnt()
    {
        var macOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-mac-drift",
            ContainerImage = "alpine",
            HostWorkspacePath = "/var/folders/repo",
            MountPackageCaches = false,
            UseWsl = false,
            RuntimeFlavor = ContainerRuntimeFlavor.MacOsDockerDesktop,
            UserUidGid = "1000:1000"
        };

        var runner = CreateDriftRunner("bind=/workspace=/private/var/folders/repo=true;");
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runner.Object, macOptions));

        var macUsersOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-mac-users",
            ContainerImage = "alpine",
            HostWorkspacePath = "/Users/dev/repo",
            MountPackageCaches = false,
            UseWsl = false,
            RuntimeFlavor = ContainerRuntimeFlavor.MacOsDockerDesktop,
            UserUidGid = "1000:1000"
        };
        var macUsersRunner = CreateDriftRunner("bind=/workspace=/host_mnt/Users/dev/repo=true;");
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(macUsersRunner.Object, macUsersOptions));

        var wslOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-wsl-drift",
            ContainerImage = "alpine",
            HostWorkspacePath = "/mnt/c/repos/app",
            MountPackageCaches = false,
            UseWsl = true,
            RuntimeFlavor = ContainerRuntimeFlavor.DockerWsl2,
            UserUidGid = "1000:1000"
        };
        var wslRunner = CreateDriftRunner("bind=/workspace=/host_mnt/c/repos/app=true;");
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(wslRunner.Object, wslOptions));
    }

    [Fact]
    public async Task DetectContainerDrift_WhenBindExpectedButVolumeMounted_ReportsDrift()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-bind-vs-vol",
            ContainerImage = "alpine",
            HostWorkspacePath = "/home/user/repo",
            MountPackageCaches = false,
            UseWsl = false,
            RuntimeFlavor = ContainerRuntimeFlavor.DockerRootfulLinux,
            UserUidGid = "1000:1000"
        };

        var runner = CreateDriftRunner("volume=/workspace=unexpected-vol=true;");
        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runner.Object, options);

        Assert.NotNull(drift);
        Assert.Contains("expected bind", drift);
    }

    private static Mock<IProcessRunner> CreateDriftRunner(string mountsOut)
    {
        var runner = new Mock<IProcessRunner>();
        void Setup(string token, string output)
        {
            runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
        }

        Setup(MountInspectFormat, mountsOut);
        Setup("{{.Config.Image}}", "alpine\n");
        Setup("{{.Image}}", "sha256:testimageid\n");
        Setup("{{.Id}}", "sha256:testimageid\n");
        Setup("{{.Config.User}}", "1000:1000\n");
        Setup("{{.HostConfig.ReadonlyRootfs}}", "false\n");
        Setup("{{.HostConfig.NetworkMode}}", "bridge\n");
        Setup("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
        Setup("{{range .Config.Env}}{{.}}\n{{end}}", $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n");
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}", string.Empty);
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}", string.Empty);
        return runner;
    }
}
