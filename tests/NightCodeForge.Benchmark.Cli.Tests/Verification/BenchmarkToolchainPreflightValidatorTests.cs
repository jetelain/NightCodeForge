using Moq;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Verification;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Benchmark.Cli.Tests.Verification;

public sealed class BenchmarkToolchainPreflightValidatorTests
{
    private static BenchmarkInstance CreateRustInstance(string? customImage = null) => new()
    {
        InstanceId = "burntsushi__ripgrep-2576",
        Category = BenchmarkProblemCategory.Implementation,
        Language = BenchmarkLanguages.Rust,
        Repo = "burntsushi/ripgrep",
        BaseCommit = "abc123",
        ProblemStatement = "Fix ripgrep bug",
        CustomContainerImage = customImage
    };

    private static (
        BenchmarkToolchainPreflightValidator Validator,
        Mock<IContainerRuntimeDetector> RuntimeDetector,
        Mock<IContainerStackImageBuilder> StackBuilder,
        Mock<IBenchmarkCustomImageBuilder> CustomImageBuilder) CreateSut()
    {
        var runtimeDetector = new Mock<IContainerRuntimeDetector>();
        runtimeDetector.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));

        var stackBuilder = new Mock<IContainerStackImageBuilder>();
        stackBuilder.Setup(b => b.IsManagedStackImage(It.IsAny<string?>()))
            .Returns<string?>(img => string.IsNullOrWhiteSpace(img) || img.StartsWith("ncf-agent", StringComparison.OrdinalIgnoreCase) || img.StartsWith("ncf-stack-", StringComparison.OrdinalIgnoreCase));
        stackBuilder.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec(ContainerStackImageBuilder.BaseImageTag, [], new Dictionary<string, string>(), [], false, false, null, "amd64", null, true, [], new Dictionary<string, string>()));
        stackBuilder.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var customImageBuilder = new Mock<IBenchmarkCustomImageBuilder>();
        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.SetupGet(f => f.DefaultWslDistribution).Returns("Ubuntu-24.04");

        var validator = new BenchmarkToolchainPreflightValidator(
            runtimeDetector.Object,
            stackBuilder.Object,
            containerFactory.Object,
            customImageBuilder.Object);

        return (validator, runtimeDetector, stackBuilder, customImageBuilder);
    }

    [Fact]
    public async Task ValidateAsync_WhenManagedRustStackImageReady_ReturnsNullAndMapsLanguageToStack()
    {
        var (validator, _, stackBuilder, _) = CreateSut();

        var error = await validator.ValidateAsync(
            CreateRustInstance(),
            BenchmarkProblemCategory.Implementation,
            ExecutionMode.ContainerSandbox);

        Assert.Null(error);
        stackBuilder.Verify(b => b.EnsureImageReadyAsync(
            It.Is<ContainerStackImageSpec>(s => s.ImageTag == "ncf-agent-rust:v7" && s.Stacks.Contains("rust")),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            "docker",
            false,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_WhenStackImageBuildFails_ReturnsFailFastError()
    {
        var (validator, _, stackBuilder, _) = CreateSut();
        stackBuilder.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ContainerImageBuildException("ncf-agent-rust:v7", 1, "network error", "Failed to build ncf-agent-rust:v7"));

        var error = await validator.ValidateAsync(
            CreateRustInstance(),
            BenchmarkProblemCategory.Implementation,
            ExecutionMode.ContainerSandbox);

        Assert.NotNull(error);
        Assert.Contains("burntsushi__ripgrep-2576", error);
        Assert.Contains("ncf-agent-rust:v7", error);
    }

    [Fact]
    public async Task ValidateAsync_WhenBareHostOrExternalCustomImage_SkipsManagedStackBuild()
    {
        var (validator, _, stackBuilder, _) = CreateSut();

        Assert.Null(await validator.ValidateAsync(CreateRustInstance(), BenchmarkProblemCategory.Implementation, ExecutionMode.BareHost));
        Assert.Null(await validator.ValidateAsync(CreateRustInstance("rust:1.80"), BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox));

        stackBuilder.Verify(b => b.EnsureImageReadyAsync(
            It.IsAny<ContainerStackImageSpec>(),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(BenchmarkProblemCategory.Implementation)]
    [InlineData(BenchmarkProblemCategory.CodeReview)]
    [InlineData(BenchmarkProblemCategory.TaskReview)]
    public async Task ValidateAsync_WhenCustomImageIsManagedPythonChildImageInContainerSandbox_EnsuresImageAcrossAllCategories(
        BenchmarkProblemCategory category)
    {
        var (validator, _, _, imageBuilder) = CreateSut();
        imageBuilder.Setup(b => b.IsManagedBenchmarkImage(BenchmarkContainerImages.Python311ChildImage)).Returns(true);
        imageBuilder.Setup(b => b.EnsureImageAsync(BenchmarkContainerImages.Python311ChildImage, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var instance = new BenchmarkInstance
        {
            InstanceId = $"py-{category}",
            Category = category,
            Language = BenchmarkLanguages.Python,
            Repo = "psf/requests",
            BaseCommit = "abc123",
            ProblemStatement = "Fix python",
            CustomContainerImage = BenchmarkContainerImages.Python311ChildImage
        };

        Assert.Null(await validator.ValidateAsync(instance, category, ExecutionMode.ContainerSandbox));
        imageBuilder.Verify(b => b.EnsureImageAsync(BenchmarkContainerImages.Python311ChildImage, It.IsAny<CancellationToken>()), Times.Once);

        Assert.Null(await validator.ValidateAsync(instance, category, ExecutionMode.BareHost));
        imageBuilder.Verify(b => b.EnsureImageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_WhenCustomImageBuildFails_ReturnsFailFastErrorMessage()
    {
        var (validator, _, _, imageBuilder) = CreateSut();
        imageBuilder.Setup(b => b.IsManagedBenchmarkImage(BenchmarkContainerImages.Python311ChildImage)).Returns(true);
        imageBuilder.Setup(b => b.EnsureImageAsync(BenchmarkContainerImages.Python311ChildImage, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BenchmarkException("Failed to build benchmark custom image 'ncf-bench-python-3.11:v1' (exit code 1): apt-get failed"));

        var instance = new BenchmarkInstance
        {
            InstanceId = "py-build-fail",
            Category = BenchmarkProblemCategory.Implementation,
            Language = BenchmarkLanguages.Python,
            Repo = "psf/requests",
            BaseCommit = "abc123",
            ProblemStatement = "Fix python",
            CustomContainerImage = BenchmarkContainerImages.Python311ChildImage
        };

        var error = await validator.ValidateAsync(instance, BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox);
        Assert.NotNull(error);
        Assert.Contains("ncf-bench-python-3.11:v1", error);
        Assert.Contains("apt-get failed", error);
    }
}
