using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerAndroidSdkProvisionerTests
{
    private static ContainerRuntimeCapabilities LinuxAmd64 =>
        new(ContainerRuntimeFlavor.DockerRootfulLinux, "docker", "amd64", IsRootless: false, IsSelinuxEnforcing: false);

    private static ContainerAndroidSdkProvisioner CreateSut(
        Mock<IProcessRunner> runner,
        Mock<IContainerStackImageBuilder>? imageBuilder = null) =>
        new(
            runner.Object,
            (imageBuilder ?? new Mock<IContainerStackImageBuilder>()).Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAndroidSdkProvisioner>.Instance);

    [Fact]
    public async Task ProbeAndroidSdkAsync_SkipsWhenBaseImageMissingLocally_NeverBuilds()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "No such image"));

        var imageBuilder = new Mock<IContainerStackImageBuilder>();
        var status = await CreateSut(runner, imageBuilder)
            .ProbeAndroidSdkAsync(LinuxAmd64, useWsl: false, wslDistribution: null, wslExecutable: "wsl.exe", platform: null);

        Assert.False(status.IsReady);
        Assert.Contains("not built locally", status.DiagnosticMessage);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()), Times.Never);
        imageBuilder.Verify(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_AirGappedMode_FailsFastWithRemediation()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty));

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64,
                useWsl: false,
                wslDistribution: null,
                wslExecutable: "wsl.exe",
                platform: null,
                apiLevels: ["36"],
                bootstrapImageTag: null,
                airGappedMode: true);

        Assert.False(result.Succeeded);
        Assert.Equal("ncf-android-sdk-amd64", result.VolumeName);
        Assert.Contains("AirGappedMode", result.DiagnosticMessage);
        Assert.Contains("android-36", result.DiagnosticMessage);
        Assert.Contains("ncf-android-sdk-amd64", result.DiagnosticMessage);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:rw", StringComparison.Ordinal))), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_OnlineBootstrapsVolume_HonorsPlatformAndApiLevels()
    {
        var arm64Runtime = new ContainerRuntimeCapabilities(ContainerRuntimeFlavor.MacOsOrbStack, "docker", "arm64", IsRootless: false, IsSelinuxEnforcing: false);
        var probeCount = 0;
        ProcessStartSpec? bootstrapSpec = null;

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal)))
                {
                    probeCount++;
                    return probeCount == 1
                        ? new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty)
                        : new ProcessExecutionResult(0, "HAS_CMDLINE=1\nHAS_PLATFORM_TOOLS=1\nHAS_LICENSES=1\nPLATFORM=android-35\nPLATFORM=android-36\n", string.Empty);
                }

                bootstrapSpec = spec;
                return new ProcessExecutionResult(0, "installed", string.Empty);
            });

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                arm64Runtime,
                useWsl: false,
                wslDistribution: null,
                wslExecutable: "wsl.exe",
                platform: "linux/amd64",
                apiLevels: ["35", "android-36"],
                bootstrapImageTag: "ncf-stack-abc123:v7",
                airGappedMode: false);

        Assert.True(result.Succeeded);
        Assert.Equal("ncf-android-sdk-amd64", result.VolumeName);
        Assert.Equal("amd64", result.Architecture);
        Assert.Equal(["android-35", "android-36"], result.Status.InstalledPlatforms);

        Assert.NotNull(bootstrapSpec);
        Assert.Contains("--platform", bootstrapSpec.ArgumentList!);
        Assert.Contains("linux/amd64", bootstrapSpec.ArgumentList!);
        Assert.Contains("ncf-android-sdk-amd64:/opt/android-sdk:rw", bootstrapSpec.ArgumentList!);
        Assert.Contains(bootstrapSpec.ArgumentList!, a => a.EndsWith(":/tmp/ncf-android-script:ro", StringComparison.Ordinal));
        Assert.Contains("/tmp/ncf-android-script/run.sh", bootstrapSpec.ArgumentList!);

        var script = ContainerAndroidSdkProvisioner.BuildBootstrapScript(["android-35", "android-36"]);
        Assert.DoesNotContain("pipefail", script);
        Assert.Contains("\"platforms;android-35\"", script);
        Assert.Contains("\"platforms;android-36\"", script);
        Assert.Contains("chmod -R 777", script);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_RejectsInvalidApiLevel()
    {
        var runner = new Mock<IProcessRunner>();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateSut(runner).EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", null, ["android-36;id"], null, false));
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_StandaloneWithoutBootstrapTag_EnsuresJvmImage()
    {
        var imageBuilder = new Mock<IContainerStackImageBuilder>();
        imageBuilder.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), false, null, "wsl.exe", "docker", false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var probeCount = 0;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal)))
                {
                    probeCount++;
                    return probeCount == 1
                        ? new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty)
                        : new ProcessExecutionResult(0, "HAS_CMDLINE=1\nHAS_PLATFORM_TOOLS=1\nHAS_LICENSES=1\nPLATFORM=android-36\n", string.Empty);
                }
                return new ProcessExecutionResult(0, "ok", string.Empty);
            });

        var result = await CreateSut(runner, imageBuilder)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", platform: null, apiLevels: null, bootstrapImageTag: null, airGappedMode: false);

        Assert.True(result.Succeeded);
        imageBuilder.Verify(b => b.EnsureImageReadyAsync(
            It.Is<ContainerStackImageSpec>(s => s.ImageTag == "ncf-agent-jvm:v7"),
            false, null, "wsl.exe", "docker", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_NonZeroBootstrapExit_ReturnsFailureWithDiagnostics()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
                spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal))
                    ? new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty)
                    : new ProcessExecutionResult(22, "stdout detail", "curl: 404 stderr"));

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", null, ["android-36"], "ncf-stack-abc:v7", airGappedMode: false);

        Assert.False(result.Succeeded);
        Assert.Contains("exit code 22", result.DiagnosticMessage);
        Assert.Contains("curl: 404 stderr", result.DiagnosticMessage);
        Assert.Contains("stdout detail", result.DiagnosticMessage);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_IncompletePostBootstrapProbe_ReturnsFailureWithMissingDetails()
    {
        var probeCount = 0;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal)))
                {
                    probeCount++;
                    return probeCount == 1
                        ? new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty)
                        : new ProcessExecutionResult(0, "HAS_CMDLINE=1\nHAS_PLATFORM_TOOLS=1\nHAS_LICENSES=0\nPLATFORM=android-35\n", string.Empty);
                }
                return new ProcessExecutionResult(0, "done", string.Empty);
            });

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", null, ["android-36"], "ncf-stack-abc:v7", airGappedMode: false);

        Assert.False(result.Succeeded);
        Assert.Contains("incomplete", result.DiagnosticMessage);
        Assert.Contains("licenses", result.DiagnosticMessage);
        Assert.Contains("platforms;android-36", result.DiagnosticMessage);
    }

    [Fact]
    public void ProbeScript_ChecksBothSdkmanagerAndAndroidBinaries()
    {
        var script = ContainerAndroidSdkProvisioner.ProbeScript;
        Assert.Contains(
            "if [ -x \"$SDK_ROOT/cmdline-tools/latest/bin/sdkmanager\" ] || [ -x \"$SDK_ROOT/cmdline-tools/latest/bin/android\" ]; then echo 'HAS_CMDLINE=1'; else echo 'HAS_CMDLINE=0'; fi",
            script);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_TransientPreBootstrapProbeFailure_RetriesOnceWithoutBootstrapping()
    {
        var probeCount = 0;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal)))
                {
                    probeCount++;
                    return probeCount == 1
                        ? new ProcessExecutionResult(124, string.Empty, "probe timed out")
                        : new ProcessExecutionResult(0, "HAS_CMDLINE=1\nHAS_PLATFORM_TOOLS=1\nHAS_LICENSES=1\nPLATFORM=android-36\n", string.Empty);
                }

                throw new InvalidOperationException("Bootstrap container must not run when retry probe succeeds.");
            });

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", null, ["android-36"], "ncf-stack-abc:v7", airGappedMode: false);

        Assert.True(result.Succeeded);
        Assert.Equal(2, probeCount);
        Assert.True(result.Status.IsReady);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:rw", StringComparison.Ordinal))), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureAndroidSdkProvisionedAsync_PostBootstrapProbeFailure_SurfacesProbeDiagnosticAndBootstrapOutput()
    {
        var probeCount = 0;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, DateTime.UtcNow.ToString("O"), string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (spec.ArgumentList!.Any(a => a.EndsWith(":/opt/android-sdk:ro", StringComparison.Ordinal)))
                {
                    probeCount++;
                    return probeCount == 1
                        ? new ProcessExecutionResult(0, "HAS_CMDLINE=0\nHAS_PLATFORM_TOOLS=0\nHAS_LICENSES=0\n", string.Empty)
                        : new ProcessExecutionResult(124, string.Empty, "post-bootstrap probe timed out");
                }

                return new ProcessExecutionResult(0, "bootstrap stdout ok", string.Empty);
            });

        var result = await CreateSut(runner)
            .EnsureAndroidSdkProvisionedAsync(
                LinuxAmd64, false, null, "wsl.exe", null, ["android-36"], "ncf-stack-abc:v7", airGappedMode: false);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Status.DiagnosticMessage);
        Assert.Contains(result.Status.DiagnosticMessage, result.DiagnosticMessage);
        Assert.Contains("post-bootstrap probe timed out", result.DiagnosticMessage);
        Assert.Contains("bootstrap stdout ok", result.DiagnosticMessage);
    }
}
