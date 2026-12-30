using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerRuntimeDetectorTests
{
    private static ContainerRuntimeDetector CreateDetector(
        Mock<IProcessRunner> runner,
        ExecutionEnvironmentProviderOptions? options = null,
        bool isWindows = false,
        bool isMacOs = false) =>
        new(
            runner.Object,
            Options.Create(options ?? new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerRuntimeDetector>.Instance)
        {
            IsWindowsOverride = isWindows,
            IsMacOsOverride = isMacOs
        };

    [Fact]
    public async Task DetectAsync_RootfulLinuxDocker_NormalizesArchitectureAndCaches()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Docker version 27.1.0", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("info")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "x86_64|[name=seccomp]|Ubuntu 24.04|host", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "getenforce"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "not found"));

        var detector = CreateDetector(runner);
        var first = await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);
        var second = await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);

        Assert.Equal(ContainerRuntimeFlavor.DockerRootfulLinux, first.RuntimeFlavor);
        Assert.Equal("docker", first.ContainerCliExecutable);
        Assert.Equal("amd64", first.ContainerArchitecture);
        Assert.False(first.IsRootless);
        Assert.False(first.IsSelinuxEnforcing);
        Assert.Same(first, second);

        detector.ClearCache();
        await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DetectAsync_RootlessLinuxDockerWithSelinuxEnforcing_DetectsFlags()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Docker version 27.1.0", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("info")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "aarch64|[name=rootless]|Fedora 41|fedora", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "getenforce"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Enforcing\n", string.Empty));

        var detector = CreateDetector(runner);
        var caps = await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);

        Assert.Equal(ContainerRuntimeFlavor.DockerRootlessLinux, caps.RuntimeFlavor);
        Assert.Equal("arm64", caps.ContainerArchitecture);
        Assert.True(caps.IsRootless);
        Assert.True(caps.IsSelinuxEnforcing);
    }

    [Fact]
    public async Task DetectAsync_FallsBackToPodmanWhenDockerAbsent()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(127, string.Empty, "docker: not found"));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "podman" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "podman version 5.2.0", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "podman" && s.ArgumentList!.Contains("info")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "amd64|true|true|linux", string.Empty));

        var detector = CreateDetector(runner);
        var caps = await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);

        Assert.Equal(ContainerRuntimeFlavor.PodmanRootless, caps.RuntimeFlavor);
        Assert.Equal("podman", caps.ContainerCliExecutable);
        Assert.True(caps.IsRootless);
        Assert.True(caps.IsSelinuxEnforcing);
        Assert.True(caps.IsPodman);
    }

    [Theory]
    [InlineData("OrbStack", "orbstack", ContainerRuntimeFlavor.MacOsOrbStack)]
    [InlineData("Linux", "colima", ContainerRuntimeFlavor.MacOsColima)]
    [InlineData("Docker Desktop", "docker-desktop", ContainerRuntimeFlavor.MacOsDockerDesktop)]
    public async Task DetectAsync_MacOsFlavors_DetectedCorrectly(string osName, string runtimeName, ContainerRuntimeFlavor expected)
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("--version")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Docker version 27.1.0", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList!.Contains("info")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, $"aarch64|[]|{osName}|{runtimeName}", string.Empty));

        var detector = CreateDetector(runner, isMacOs: true);
        var caps = await detector.DetectAsync(useWsl: false, wslDistribution: null, wslExecutable: null);

        Assert.Equal(expected, caps.RuntimeFlavor);
        Assert.True(caps.IsMacOs);
        Assert.Equal("arm64", caps.ContainerArchitecture);
        Assert.False(caps.IsSelinuxEnforcing);
    }

    [Fact]
    public async Task DetectAsync_Wsl2_ReturnsDockerWsl2()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "x86_64|[]|Ubuntu 24.04|wsl2", string.Empty));

        var detector = CreateDetector(runner, isWindows: true);
        var caps = await detector.DetectAsync(useWsl: true, wslDistribution: "Ubuntu-24.04", wslExecutable: "wsl.exe");

        Assert.Equal(ContainerRuntimeFlavor.DockerWsl2, caps.RuntimeFlavor);
        Assert.Equal("docker", caps.ContainerCliExecutable);
        Assert.Equal("amd64", caps.ContainerArchitecture);
    }
}
