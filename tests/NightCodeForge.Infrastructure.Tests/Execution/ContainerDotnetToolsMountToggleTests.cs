using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerDotnetToolsMountToggleTests
{
    private const string MountInspectFormat = "{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}";

    [Fact]
    public void BuildVolumeMounts_ComputePath_And_DockerArgs_MaskImageBakedToolsWhenDisabled()
    {
        var enabledOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            MountPackageCaches = false
        };

        var disabledOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = false,
            MountPackageCaches = false
        };

        var enabledPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(enabledOptions).Split(':');
        var disabledPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(disabledOptions).Split(':');

        Assert.Contains(ContainerExecutorOptions.HostDotnetToolsContainerPath, enabledPath);
        Assert.DoesNotContain(ContainerExecutorOptions.HostDotnetToolsContainerPath, disabledPath);

        var enabledArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(enabledOptions);
        Assert.DoesNotContain("--tmpfs", enabledArgs);

        var disabledArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(disabledOptions);
        var tmpfsIdx = disabledArgs.IndexOf("--tmpfs");
        Assert.True(tmpfsIdx >= 0);
        Assert.Equal($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}:ro,noexec,nosuid,size=1m", disabledArgs[tmpfsIdx + 1]);
    }

    [Fact]
    public void BuildVolumeMounts_StripsExplicitHostToolsMountWhenDisabled()
    {
        var disabledOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = false,
            MountPackageCaches = false,
            AdditionalVolumeMounts =
            [
                new("/home/user/.dotnet/tools", ContainerExecutorOptions.HostDotnetToolsContainerPath, isReadOnly: true)
            ]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(disabledOptions);
        Assert.DoesNotContain(mounts, m => m.ContainerPath == ContainerExecutorOptions.HostDotnetToolsContainerPath);
    }

    [Fact]
    public void BuildDockerRunArgs_SupportsDisableNetworkAndDeduplicatedBlockedHosts()
    {
        var blockedOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false,
            DisableNetwork = false,
            BlockedHosts = ["github.com", "api.github.com", "GITHUB.COM", "   "]
        };

        var blockedArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(blockedOptions);
        Assert.DoesNotContain("--network", blockedArgs);
        Assert.Equal(3, blockedArgs.Count(a => a == "--add-host"));
        Assert.Contains(ContainerExecutorOptions.HostDockerInternalGatewayMapping, blockedArgs);
        Assert.Contains("github.com:127.0.0.1", blockedArgs);
        Assert.Contains("api.github.com:127.0.0.1", blockedArgs);

        var offlineOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false,
            DisableNetwork = true,
            IsRestrictedReadOnly = false,
            BlockedHosts = ["github.com"]
        };

        var offlineArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(offlineOptions);
        var netIdx = offlineArgs.IndexOf("--network");
        Assert.True(netIdx >= 0);
        Assert.Equal("none", offlineArgs[netIdx + 1]);
        Assert.DoesNotContain("--read-only", offlineArgs);
        Assert.DoesNotContain("--add-host", offlineArgs);
    }

    [Theory]
    [InlineData("github.com:443")]
    [InlineData("bad host")]
    [InlineData("-flag")]
    [InlineData("example.com/path")]
    public void BuildDockerRunArgs_ThrowsArgumentExceptionForMalformedBlockedHosts(string invalidHost)
    {
        var options = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false,
            DisableNetwork = false,
            BlockedHosts = [invalidHost]
        };

        Assert.Throws<ArgumentException>(() => ContainerMountAndDriftBuilder.BuildDockerRunArgs(options));
    }

    [Fact]
    public async Task DetectContainerDrift_ValidatesTmpfsMaskOnOptNcfDotnetToolsSymmetrically()
    {
        var disabledOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-drift-tools",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = false,
            MountPackageCaches = false
        };

        var expectedMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(disabledOptions);
        var baseInspect = string.Concat(expectedMounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        static Mock<IProcessRunner> CreateRunner(string mountsOut, string tmpfsOut = "")
        {
            var runner = new Mock<IProcessRunner>();
            void Setup(string token, string output)
            {
                runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
                runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                    .Returns(new ProcessExecutionResult(0, output, string.Empty));
            }

            Setup(MountInspectFormat, mountsOut);
            Setup("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}", tmpfsOut);
            Setup("{{.Config.Image}}", $"{ContainerExecutorOptions.DefaultAgentBaseImage}\n");
            Setup("{{.Image}}", "sha256:testimageid\n");
            Setup("{{.Id}}", "sha256:testimageid\n");
            Setup("{{.HostConfig.ReadonlyRootfs}}", "false\n");
            Setup("{{.HostConfig.NetworkMode}}", "bridge\n");
            Setup("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
            Setup("{{range .Config.Env}}{{.}}\n{{end}}", $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n");
            Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}", string.Empty);
            Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}", string.Empty);
            return runner;
        }

        // 1. Missing mask triggers drift when MountHostDotnetTools == false
        var missingMaskDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(CreateRunner(baseInspect, "").Object, disabledOptions);
        Assert.NotNull(missingMaskDrift);
        Assert.Contains($"{ContainerExecutorOptions.HostDotnetToolsContainerPath} (missing ro tmpfs mask)", missingMaskDrift!);

        // 2. Writable tmpfs rejected
        var writableDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateRunner(baseInspect, $"{ContainerExecutorOptions.HostDotnetToolsContainerPath}=rw,noexec,nosuid,size=1m;").Object,
            disabledOptions);
        Assert.NotNull(writableDrift);
        Assert.Contains("missing ro tmpfs mask", writableDrift!);

        // 3. Read-only mask accepted
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateRunner(baseInspect, $"{ContainerExecutorOptions.HostDotnetToolsContainerPath}=ro,noexec,nosuid,size=1m;").Object,
            disabledOptions));

        // 4. Stale mask rejected when MountHostDotnetTools == true
        var enabledOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-drift-tools",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            MountPackageCaches = false
        };
        var staleMaskDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateRunner(baseInspect, $"{ContainerExecutorOptions.HostDotnetToolsContainerPath}=ro,noexec,nosuid,size=1m;").Object,
            enabledOptions);
        Assert.NotNull(staleMaskDrift);
        Assert.Contains("stale tmpfs mask", staleMaskDrift!);
    }

    [Fact]
    public async Task BuildVolumeMounts_And_BuildDockerRunArgs_IsolateNpmCacheWhenOfflineOrReadOnly()
    {
        var offlineOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = true,
            NpmCachePath = "/home/user/.npm",
            DisableNetwork = true,
            IsRestrictedReadOnly = false
        };

        var offlineMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(offlineOptions);
        Assert.DoesNotContain(offlineMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerNpmCachePath);

        var offlineArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(offlineOptions);
        Assert.Contains($"{ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}", offlineArgs);
        Assert.Contains($"{ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}", offlineArgs);
        Assert.Contains($"{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.FallbackNpmCachePath}", offlineArgs);

        var onlineOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = true,
            NpmCachePath = "/home/user/.npm",
            DisableNetwork = false,
            IsRestrictedReadOnly = false
        };

        var onlineMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(onlineOptions);
        Assert.Contains(onlineMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerNpmCachePath);

        var onlineArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(onlineOptions);
        Assert.Contains($"{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.ContainerNpmCachePath}", onlineArgs);
        Assert.DoesNotContain($"{ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}", onlineArgs);

        // Verify shell preamble exports fallback npm cache & offline flags
        var ms = new MemoryStream();
        var writer = new StreamWriter(ms, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var sessionMock = new Mock<IProcessStreamSession>();
        sessionMock.SetupGet(s => s.StandardInput).Returns(writer);
        sessionMock.SetupGet(s => s.StandardOutput).Returns(new StreamReader(new MemoryStream()));
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(sessionMock.Object);

        using var shell = new PersistentContainerShellSession(offlineOptions, runnerMock.Object, Mock.Of<IOperationsTelemetryService>(), NullLogger.Instance);
        shell.Start();
        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();

        var preamble = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains($"export {ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}", preamble);
        Assert.Contains($"export {ContainerExecutorOptions.NpmCacheEnvVarName}=\"{ContainerExecutorOptions.FallbackNpmCachePath}\"", preamble);
    }
}
