using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerAcpProvisionerTests
{
    private static ContainerRuntimeCapabilities Runtime(string arch = "arm64", bool selinux = false) =>
        new(ContainerRuntimeFlavor.DockerRootfulLinux, "docker", arch, false, selinux);

    [Fact]
    public void GetAcpToolsVolumeName_NormalizesArchitecture()
    {
        var provisioner = new ContainerAcpProvisioner(
            Mock.Of<IProcessRunner>(),
            Mock.Of<IContainerStackImageBuilder>(),
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAcpProvisioner>.Instance);

        Assert.Equal("ncf-acp-tools-amd64", provisioner.GetAcpToolsVolumeName("x86_64"));
        Assert.Equal("ncf-acp-tools-arm64", provisioner.GetAcpToolsVolumeName("aarch64"));
    }

    [Fact]
    public async Task EnsureAgyProvisionedAsync_AirGappedAndMissing_FailsFast()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "2026-12-30T00:00:00Z\n", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(127, string.Empty, "not found"));

        var provisioner = new ContainerAcpProvisioner(
            runner.Object,
            Mock.Of<IContainerStackImageBuilder>(),
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAcpProvisioner>.Instance);

        var result = await provisioner.EnsureAgyProvisionedAsync(
            Runtime("arm64", selinux: true),
            useWsl: false,
            wslDistribution: null,
            wslExecutable: "wsl.exe",
            airGappedMode: true);

        Assert.False(result.Succeeded);
        Assert.Equal("ncf-acp-tools-arm64", result.VolumeName);
        Assert.Contains("AirGappedMode", result.DiagnosticMessage);
        runner.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("label=disable") && s.ArgumentList.Contains("ncf-acp-tools-arm64:/opt/ncf-acp:ro")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureAgyProvisionedAsync_WhenAlreadyPopulated_ReturnsVersionWithoutInstalling()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "2026-12-30T00:00:00Z\n", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("run")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "1.9.0\n", string.Empty));

        var provisioner = new ContainerAcpProvisioner(
            runner.Object,
            Mock.Of<IContainerStackImageBuilder>(),
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAcpProvisioner>.Instance);

        var result = await provisioner.EnsureAgyProvisionedAsync(
            Runtime("amd64"),
            useWsl: false,
            wslDistribution: null,
            wslExecutable: "wsl.exe",
            airGappedMode: false);

        Assert.True(result.Succeeded);
        Assert.Equal("1.9.0", result.Version);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("run")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureAgyProvisionedAsync_InstallsIntoRwVolumeThenProbesVersion()
    {
        var runCall = 0;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "2026-12-30T00:00:00Z\n", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("run")), It.IsAny<CancellationToken>()))
            .Returns<ProcessStartSpec, CancellationToken>((spec, _) =>
            {
                runCall++;
                return Task.FromResult(runCall switch
                {
                    1 => new ProcessExecutionResult(127, string.Empty, "missing"),
                    2 => new ProcessExecutionResult(0, string.Empty, string.Empty),
                    _ => new ProcessExecutionResult(0, "2.1.0\n", string.Empty)
                });
            });

        var provisioner = new ContainerAcpProvisioner(
            runner.Object,
            Mock.Of<IContainerStackImageBuilder>(),
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAcpProvisioner>.Instance);

        var result = await provisioner.EnsureAgyProvisionedAsync(
            Runtime("arm64"),
            useWsl: false,
            wslDistribution: null,
            wslExecutable: "wsl.exe",
            airGappedMode: false);

        Assert.True(result.Succeeded);
        Assert.Equal("2.1.0", result.Version);
        runner.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s =>
                s.ArgumentList != null &&
                s.ArgumentList.Contains("ncf-acp-tools-arm64:/opt/ncf-acp:rw") &&
                s.ArgumentList.Contains("bash") &&
                !s.ArgumentList.Contains("sh") &&
                s.ArgumentList.Last().Contains("set -euo pipefail", StringComparison.Ordinal) &&
                s.ArgumentList.Last().Contains("rm -f /opt/ncf-acp/agy", StringComparison.Ordinal) &&
                s.ArgumentList.Last().Contains("HOME=/tmp bash -s -- --dir /opt/ncf-acp", StringComparison.Ordinal) &&
                !s.ArgumentList.Last().Contains("| HOME=/tmp sh", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureAgyProvisionedAsync_WhenBaseImageEnsureFails_ReturnsClearDiagnostic()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "No such image"));

        var stackBuilder = new Mock<IContainerStackImageBuilder>();
        stackBuilder.Setup(b => b.EnsureImageReadyAsync(
                It.Is<ContainerStackImageSpec>(s => s.ImageTag == ContainerStackImageBuilder.BaseImageTag),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("AirGappedMode is enabled and base image is missing."));

        var provisioner = new ContainerAcpProvisioner(
            runner.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerAcpProvisioner>.Instance);

        var result = await provisioner.EnsureAgyProvisionedAsync(
            Runtime("amd64"),
            useWsl: false,
            wslDistribution: null,
            wslExecutable: "wsl.exe",
            airGappedMode: false);

        Assert.False(result.Succeeded);
        Assert.Contains("base image is missing", result.DiagnosticMessage);
        runner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("run")), It.IsAny<CancellationToken>()), Times.Never);
    }
}
