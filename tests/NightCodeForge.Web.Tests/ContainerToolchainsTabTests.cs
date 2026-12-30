using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class ContainerToolchainsTabTests : BunitContext
{
    private readonly Mock<ISandboxToolchainManagementService> _serviceMock = new();
    private readonly ToastService _toastService;

    public ContainerToolchainsTabTests()
    {
        _toastService = TestServices.CreateToastService();
        Services.AddSingleton(_serviceMock.Object);
        Services.AddSingleton(_toastService);
    }

    private static SandboxToolchainSnapshot BuildSampleSnapshot(
        bool airGapped = false,
        bool imageMissing = false,
        bool selinux = true,
        string? agyVersion = "1.4.0")
    {
        var images = new List<ManagedImageInfo>
        {
            new("ncf-agent-base:v7", "Base", imageMissing ? ManagedImageStatus.NotBuilt : ManagedImageStatus.Ready, [], imageMissing ? null : DateTimeOffset.UtcNow.AddDays(-2), imageMissing ? null : "420MB", imageMissing ? null : "abc123", CanBuild: true, CanRemove: !imageMissing),
            new("ncf-agent-dotnet:v7", "Stack (dotnet)", ManagedImageStatus.Stale, ["maui-android"], DateTimeOffset.UtcNow.AddDays(-45), "1.2GB", "def456", CanBuild: true, CanRemove: true),
            new("ncf-stack-abc123def456:v7", "Workspace Composed", ManagedImageStatus.Ready, ["android"], DateTimeOffset.UtcNow.AddDays(-1), "1.8GB", "ghi789", CanBuild: false, CanRemove: true)
        };

        var volumes = new List<NamedVolumeInfo>
        {
            new("ncf-ms-playwright-amd64", "/cache/ms-playwright", "Toolchain", VolumeStatus.Present, CanReprovision: false, Detail: "Browser binaries cache"),
            new("ncf-android-sdk-amd64", "/opt/android-sdk", "Toolchain", VolumeStatus.Missing, CanReprovision: true, Detail: "cmdline-tools ✗ · platform-tools ✗ · platforms: none · licenses ✗"),
            new("ncf-acp-tools-amd64", "/opt/ncf-acp", "Toolchain", VolumeStatus.Present, CanReprovision: true, Detail: agyVersion is null ? "agy not provisioned" : $"agy {agyVersion}"),
            new("ncf-cache-cargo-amd64", "/cache/cargo", "Package Cache", VolumeStatus.Present, CanReprovision: false, Detail: "Cargo registry & git cache")
        };

        var tools = new List<ContainerCompanionToolStatus>
        {
            new("csnav", "Pmad.CSharpNav", imageMissing ? "Image Not Built" : "Installed", !imageMissing, imageMissing, imageMissing ? "Build base image" : "/opt/ncf-dotnet-tools/csnav"),
            new("mdfetch", "Pmad.MarkdownFetch", imageMissing ? "Image Not Built" : "Tool Missing", false, imageMissing, imageMissing ? "Build base image" : "Not found on PATH"),
            new("codecondenser", "Pmad.CodeCondenser", imageMissing ? "Image Not Built" : "Installed", !imageMissing, imageMissing, imageMissing ? "Build base image" : "/opt/ncf-dotnet-tools/codecondenser"),
            new("ncf", "NightCodeForge.Cli", imageMissing ? "Image Not Built" : "Installed", !imageMissing, imageMissing, imageMissing ? "Build base image" : "/opt/ncf-dotnet-tools/ncf"),
            new("agy", "Google Antigravity ACP", agyVersion is not null ? "Provisioned" : (airGapped ? "Air-Gapped" : "Not Provisioned"), agyVersion is not null, false, agyVersion ?? "Not provisioned")
        };

        return new SandboxToolchainSnapshot(
            HostOsDescription: "Fedora Linux 42",
            HostArchitecture: "X64",
            Runtime: new ContainerRuntimeCapabilities(ContainerRuntimeFlavor.PodmanRootless, "podman", "amd64", IsRootless: true, IsSelinuxEnforcing: selinux),
            ActiveUserMappingStrategy: "--user 1000:1000 (Podman rootless)",
            AirGappedMode: airGapped,
            UseWsl: false,
            WslDistribution: null,
            Images: images,
            Volumes: volumes,
            CompanionTools: tools,
            AgyVersion: agyVersion,
            DiagnosticError: null);
    }

    [Fact]
    public void RendersAllFourOperationalCards_RuntimeImagesVolumesAndTools()
    {
        _serviceMock.Setup(s => s.LoadSnapshotAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildSampleSnapshot());

        var cut = Render<ContainerToolchainsTab>();

        Assert.NotNull(cut.Find("#ct-card-runtime"));
        Assert.NotNull(cut.Find("#ct-card-images"));
        Assert.NotNull(cut.Find("#ct-card-volumes"));
        Assert.NotNull(cut.Find("#ct-card-tools"));

        Assert.Contains("PodmanRootless", cut.Markup);
        Assert.Contains("SELinux Enforcing", cut.Find("#ct-selinux-badge").TextContent);
        Assert.Contains("ncf-agent-base:v7", cut.Markup);
        Assert.Contains("ncf-agent-dotnet:v7", cut.Markup);
        Assert.Contains("Stale >30d", cut.Find("#ct-card-images").TextContent);
        Assert.Contains("maui-android", cut.Markup);
        Assert.Contains("ncf-stack-abc123def456:v7", cut.Markup);
        Assert.Contains("ncf-cache-cargo-amd64", cut.Markup);
        Assert.Contains("ncf-acp-tools-amd64", cut.Markup);
        Assert.Contains("csnav", cut.Markup);
        Assert.Contains("mdfetch", cut.Markup);
        Assert.Contains("Tool Missing", cut.Markup);
        Assert.Contains("codecondenser", cut.Markup);
        Assert.Contains("ncf", cut.Markup);
        Assert.Contains("agy", cut.Markup);
    }

    [Fact]
    public void ShowsImageNotBuilt_AndDisablesAgyProvision_WhenAirGapped()
    {
        _serviceMock.Setup(s => s.LoadSnapshotAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildSampleSnapshot(airGapped: true, imageMissing: true, agyVersion: null));

        var cut = Render<ContainerToolchainsTab>();

        Assert.Contains("Image Not Built", cut.Markup);
        Assert.NotNull(cut.Find("#ct-airgap-guidance"));
        var provisionBtn = cut.Find("#btn-provision-agy");
        Assert.True(provisionBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void Actions_TriggerBuildPruneConfirmClearAndReprobe()
    {
        _serviceMock.Setup(s => s.LoadSnapshotAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildSampleSnapshot());
        _serviceMock.Setup(s => s.BuildOrRebuildImageAsync("ncf-agent-base:v7", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Built."));
        _serviceMock.Setup(s => s.PruneUnusedImagesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Pruned."));
        _serviceMock.Setup(s => s.ClearVolumeAsync("ncf-ms-playwright-amd64", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Cleared."));
        _serviceMock.Setup(s => s.ProvisionAgyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Provisioned."));
        _serviceMock.Setup(s => s.ReprovisionVolumeAsync("ncf-android-sdk-amd64", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Provisioned Android SDK."));
        _serviceMock.Setup(s => s.ReprovisionVolumeAsync("ncf-acp-tools-amd64", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolchainActionResult(true, "Provisioned agy."));

        var cut = Render<ContainerToolchainsTab>();

        cut.Find("#btn-reprobe-runtime").Click();
        _serviceMock.Verify(s => s.LoadSnapshotAsync(true, It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("[data-image-tag='ncf-agent-base:v7'] button").Click();
        _serviceMock.Verify(s => s.BuildOrRebuildImageAsync("ncf-agent-base:v7", It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("#btn-prune-images").Click();
        _serviceMock.Verify(s => s.PruneUnusedImagesAsync(It.IsAny<CancellationToken>()), Times.Once);

        // Clear requires explicit confirmation
        cut.Find("[data-clear-volume='ncf-ms-playwright-amd64']").Click();
        _serviceMock.Verify(s => s.ClearVolumeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        cut.Find("[data-confirm-clear='ncf-ms-playwright-amd64']").Click();
        _serviceMock.Verify(s => s.ClearVolumeAsync("ncf-ms-playwright-amd64", It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("[data-reprovision-volume='ncf-android-sdk-amd64']").Click();
        _serviceMock.Verify(s => s.ReprovisionVolumeAsync("ncf-android-sdk-amd64", It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("[data-reprovision-volume='ncf-acp-tools-amd64']").Click();
        _serviceMock.Verify(s => s.ReprovisionVolumeAsync("ncf-acp-tools-amd64", It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("#btn-provision-agy").Click();
        _serviceMock.Verify(s => s.ProvisionAgyAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
