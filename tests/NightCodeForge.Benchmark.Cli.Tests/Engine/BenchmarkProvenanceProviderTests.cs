using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Benchmark.Cli.Tests.Engine;

public sealed class BenchmarkProvenanceProviderTests
{
    private static (Mock<IContainerRuntimeDetector> RuntimeDetector, Mock<IContainerStackImageBuilder> StackBuilder) CreateContainerMocks(
        ContainerRuntimeFlavor flavor = ContainerRuntimeFlavor.DockerRootfulLinux,
        string cli = "docker",
        string imageTag = "ncf-agent-base:v7",
        bool isSelinux = false)
    {
        var runtimeDetector = new Mock<IContainerRuntimeDetector>();
        runtimeDetector.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(flavor, cli, "amd64", flavor is ContainerRuntimeFlavor.DockerRootlessLinux or ContainerRuntimeFlavor.PodmanRootless, isSelinux));

        var stackBuilder = new Mock<IContainerStackImageBuilder>();
        stackBuilder.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec(imageTag, [], new Dictionary<string, string>(), [], false, false, null, "amd64", null, true, [], new Dictionary<string, string>()));

        return (runtimeDetector, stackBuilder);
    }

    [Fact]
    public async Task CaptureAsync_ContainerSandbox_RecordsStackImageTagAndInContainerDotNetVersion()
    {
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "git"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "deadbeef", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "11.0.100", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "10.0.115\n", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "csnav"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "1.0.0", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "codecondenser"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "2.0.0", string.Empty));

        var (runtimeDetector, stackBuilder) = CreateContainerMocks(imageTag: "ncf-agent-dotnet:v7");
        var provider = new BenchmarkProvenanceProvider(
            processRunner.Object,
            Mock.Of<IContainerEnvironmentFactory>(),
            runtimeDetector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: false,
            NullLogger<BenchmarkProvenanceProvider>.Instance);

        var provenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: true,
            optimizationFlags: null,
            ExecutionMode.ContainerSandbox);

        Assert.Equal("11.0.100", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyDotNetHost]);
        Assert.Equal("ncf-agent-dotnet:v7", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyContainerImage]);
        Assert.Equal("10.0.115", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyDotNetContainer]);
        Assert.Equal("1.0.0", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyCsNav]);
        Assert.Equal("2.0.0", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyCodeCondenser]);
    }

    [Fact]
    public async Task CaptureAsync_ContainerSandbox_UsesDotnetPresetWhenResolvedBase_AndDoesNotFallbackToHostOnProbeFailure()
    {
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "git"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "deadbeef", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "11.0.100", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "docker"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "container probe failed"));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "csnav" || s.FileName == "codecondenser"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "missing"));

        var (runtimeDetector, stackBuilder) = CreateContainerMocks(imageTag: ContainerStackImageBuilder.BaseImageTag);
        var provider = new BenchmarkProvenanceProvider(
            processRunner.Object,
            Mock.Of<IContainerEnvironmentFactory>(),
            runtimeDetector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: false,
            NullLogger<BenchmarkProvenanceProvider>.Instance);

        var provenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: true,
            optimizationFlags: null,
            ExecutionMode.ContainerSandbox);

        Assert.Equal("11.0.100", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyDotNetHost]);
        Assert.Equal(ContainerStackImageBuilder.DotnetImageTag, provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyContainerImage]);
        Assert.False(provenance.DetectedToolVersions.ContainsKey(BenchmarkProvenanceProvider.ToolKeyDotNetContainer));
        processRunner.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s => s.FileName == "docker" && s.ArgumentList != null && s.ArgumentList.Contains(ContainerStackImageBuilder.DotnetImageTag)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CaptureAsync_WslDirectOnWindows_ProbesWslDotNetAndIgnoresLoginBanner()
    {
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "git"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "deadbeef", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "11.0.100", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Welcome to Ubuntu 24.04 LTS\n10.0.115\n", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "csnav" || s.FileName == "codecondenser"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "missing"));

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.SetupGet(f => f.DefaultWslDistribution).Returns("Ubuntu-24.04");
        var (runtimeDetector, stackBuilder) = CreateContainerMocks(ContainerRuntimeFlavor.DockerWsl2);

        var provider = new BenchmarkProvenanceProvider(
            processRunner.Object,
            containerFactory.Object,
            runtimeDetector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true,
            NullLogger<BenchmarkProvenanceProvider>.Instance);

        var provenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: false,
            optimizationFlags: null,
            ExecutionMode.WslDirect);

        Assert.Equal("11.0.100", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyDotNetHost]);
        Assert.Equal("10.0.115", provenance.DetectedToolVersions[BenchmarkProvenanceProvider.ToolKeyDotNetContainer]);
        Assert.False(provenance.DetectedToolVersions.ContainsKey(BenchmarkProvenanceProvider.ToolKeyContainerImage));
    }

    [Fact]
    public async Task CaptureAsync_BareHost_DoesNotProbeContainerOrWsl()
    {
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "git"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "abc", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "11.0.100", string.Empty));
        processRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "csnav" || s.FileName == "codecondenser"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "missing"));

        var (runtimeDetector, stackBuilder) = CreateContainerMocks();
        var provider = new BenchmarkProvenanceProvider(
            processRunner.Object,
            Mock.Of<IContainerEnvironmentFactory>(),
            runtimeDetector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true,
            NullLogger<BenchmarkProvenanceProvider>.Instance);

        var provenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: true,
            optimizationFlags: null,
            ExecutionMode.BareHost);

        Assert.False(provenance.DetectedToolVersions.ContainsKey(BenchmarkProvenanceProvider.ToolKeyDotNetContainer));
        Assert.False(provenance.DetectedToolVersions.ContainsKey(BenchmarkProvenanceProvider.ToolKeyContainerImage));
        processRunner.Verify(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" || s.FileName == "docker"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CaptureAsync_ResolvesNonNullDefaultOptimizationFlags_WhenNullProvided_AndClonesExplicitFlags()
    {
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "missing"));

        var (runtimeDetector, stackBuilder) = CreateContainerMocks();
        var provider = new BenchmarkProvenanceProvider(
            processRunner.Object,
            Mock.Of<IContainerEnvironmentFactory>(),
            runtimeDetector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: false,
            NullLogger<BenchmarkProvenanceProvider>.Instance);

        var defaultProvenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: true,
            optimizationFlags: null,
            ExecutionMode.BareHost);

        Assert.NotNull(defaultProvenance.OptimizationFlags);
        Assert.True(defaultProvenance.OptimizationFlags!.GuidedGrammarDecoding);

        var customFlags = new LocalOptimizationFlags { GuidedGrammarDecoding = false, JitModelPreload = false };
        var customProvenance = await provider.CaptureAsync(
            LlmProviderType.Ollama,
            "http://localhost:11434",
            enableStackSkills: false,
            optimizationFlags: customFlags,
            ExecutionMode.BareHost);

        Assert.NotNull(customProvenance.OptimizationFlags);
        Assert.NotSame(customFlags, customProvenance.OptimizationFlags);
        Assert.False(customProvenance.OptimizationFlags!.GuidedGrammarDecoding);
        Assert.False(customProvenance.OptimizationFlags.JitModelPreload);
    }
}
