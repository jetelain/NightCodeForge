using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerJavaAndroidSdkWiringTests
{
    private const string MountInspectFormat = "{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}";

    [Fact]
    public void BuildVolumeMounts_WhenIncludeAndroidSdk_MountsNamedVolumeHonoringPlatformOverride()
    {
        var options = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/wks/2",
            MountPackageCaches = false,
            IncludeAndroidSdk = true,
            ContainerArchitecture = "arm64",
            ContainerPlatform = "linux/amd64"
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var androidMount = Assert.Single(mounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerAndroidSdkPath);
        Assert.Equal(ContainerMountKind.NamedVolume, androidMount.Kind);
        Assert.Equal("ncf-android-sdk-amd64", androidMount.HostPath);
        Assert.False(androidMount.IsReadOnly);

        options.IsRestrictedReadOnly = true;
        var roMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var roAndroidMount = Assert.Single(roMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerAndroidSdkPath);
        Assert.True(roAndroidMount.IsReadOnly);
    }

    [Fact]
    public void ComputePathAndBuildDockerRunArgs_WhenIncludeAndroidSdk_ExportsEnvAndPathEntries()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/user/wks/2",
            MountPackageCaches = false,
            IncludeAndroidSdk = true,
            ContainerArchitecture = "arm64"
        };

        var pathEntries = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(options).Split(':');
        Assert.Contains("/opt/android-sdk/platform-tools", pathEntries);
        Assert.Contains("/opt/android-sdk/cmdline-tools/latest/bin", pathEntries);

        var runArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains("ANDROID_HOME=/opt/android-sdk", runArgs);
        Assert.Contains("ANDROID_SDK_ROOT=/opt/android-sdk", runArgs);
        Assert.Contains("ncf-android-sdk-arm64:/opt/android-sdk", runArgs);
    }

    [Fact]
    public async Task DetectContainerDrift_ValidatesAndroidSdkVolumeAndEnvVars()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-android-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/wks-android",
            MountPackageCaches = false,
            IncludeAndroidSdk = true,
            ContainerArchitecture = "amd64"
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var mountsOut = string.Concat(mounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var matchingEnv = "ANDROID_HOME=/opt/android-sdk\nANDROID_SDK_ROOT=/opt/android-sdk\n";

        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(options, mountsOut, matchingEnv).Object, options));

        var missingAndroidHome = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(options, mountsOut, "ANDROID_SDK_ROOT=/opt/android-sdk\n").Object, options);
        Assert.NotNull(missingAndroidHome);
        Assert.Contains("ANDROID_HOME", missingAndroidHome!);

        var wrongVolumeName = mountsOut.Replace("ncf-android-sdk-amd64", "ncf-android-sdk-arm64", StringComparison.Ordinal);
        var volumeDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(options, wrongVolumeName, matchingEnv).Object, options);
        Assert.NotNull(volumeDrift);
        Assert.Contains("ncf-android-sdk-amd64", volumeDrift!);
    }

    [Fact]
    public async Task WriteEnvironmentPreambleAsync_WhenIncludeAndroidSdk_ExportsAndroidEnv()
    {
        var options = new ContainerExecutorOptions
        {
            IncludeAndroidSdk = true,
            MountPackageCaches = false
        };

        var ms = new MemoryStream();
        var writer = new StreamWriter(ms, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var sessionMock = new Mock<IProcessStreamSession>();
        sessionMock.SetupGet(s => s.StandardInput).Returns(writer);
        sessionMock.SetupGet(s => s.StandardOutput).Returns(new StreamReader(new MemoryStream()));
        var shellRunnerMock = new Mock<IProcessRunner>();
        shellRunnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(sessionMock.Object);

        using var shell = new PersistentContainerShellSession(options, shellRunnerMock.Object, Mock.Of<IOperationsTelemetryService>(), NullLogger.Instance);
        shell.Start();
        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();

        var preamble = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("export ANDROID_HOME=\"/opt/android-sdk\"", preamble);
        Assert.Contains("export ANDROID_SDK_ROOT=\"/opt/android-sdk\"", preamble);
    }

    private static Mock<IProcessRunner> CreateDriftRunner(ContainerExecutorOptions options, string mountsOut, string envOut)
    {
        var runner = new Mock<IProcessRunner>();
        void Setup(string token, string output)
        {
            runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
            runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                .Returns(new ProcessExecutionResult(0, output, string.Empty));
        }

        Setup("{{.Config.Image}}", options.ContainerImage ?? ContainerExecutorOptions.DefaultAgentBaseImage);
        Setup("{{.Image}}", "sha256:testimageid");
        Setup("{{.Id}}", "sha256:testimageid");
        Setup("{{.Config.User}}", options.UserUidGid ?? string.Empty);
        Setup(MountInspectFormat, mountsOut);
        Setup("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}", string.Empty);
        Setup("{{.HostConfig.ReadonlyRootfs}}", "false");
        Setup("{{.HostConfig.NetworkMode}}", "bridge");
        Setup("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
        var effectiveEnvOut = envOut.Contains("DOTNET_CLI_HOME=", StringComparison.Ordinal)
            ? envOut
            : $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n{envOut}";
        Setup("{{range .Config.Env}}{{.}}\n{{end}}", effectiveEnvOut);
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}", string.Empty);
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}", string.Empty);
        return runner;
    }
}
