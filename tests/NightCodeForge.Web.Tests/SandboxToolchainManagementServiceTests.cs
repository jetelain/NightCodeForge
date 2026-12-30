using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class SandboxToolchainManagementServiceTests
{
    private readonly Mock<IContainerRuntimeDetector> _detector = new();
    private readonly Mock<IHostUserIdentityResolver> _identity = new();
    private readonly Mock<IContainerStackImageBuilder> _imageBuilder = new();
    private readonly Mock<IContainerAcpProvisioner> _acp = new();
    private readonly Mock<IContainerAndroidSdkProvisioner> _androidSdk = new();
    private readonly IContainerToolchainProvisioner _toolchains;
    private readonly Mock<IProcessRunner> _runner = new();
    private readonly Mock<IWslMetadataService> _wsl = new();
    private readonly Mock<IOptionsMonitor<SecurityOptions>> _security = new();

    public SandboxToolchainManagementServiceTests()
    {
        _detector.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.MacOsOrbStack,
                "docker",
                "arm64",
                IsRootless: false,
                IsSelinuxEnforcing: false));

        _identity.Setup(i => i.ResolveUserIdentity(It.IsAny<ContainerRuntimeCapabilities>(), false, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns("1000:1000");

        _acp.Setup(a => a.GetAcpToolsVolumeName(It.IsAny<string>())).Returns<string>(a => $"ncf-acp-tools-{a}");
        _acp.Setup(a => a.ProbeAgyVersionAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("2.0.1");

        _androidSdk.Setup(a => a.GetAndroidSdkVolumeName(It.IsAny<string>())).Returns<string>(a => $"ncf-android-sdk-{a}");
        _androidSdk.Setup(a => a.ProbeAndroidSdkAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAndroidSdkStatus(
                IsReady: true,
                HasCmdlineTools: true,
                HasPlatformTools: true,
                HasAcceptedLicenses: true,
                InstalledPlatforms: ["android-36"],
                DiagnosticMessage: null));

        _toolchains = new ContainerToolchainProvisioner(_acp.Object, _androidSdk.Object);

        _security.SetupGet(s => s.CurrentValue).Returns(new SecurityOptions { AirGappedMode = false });
    }

    private SandboxToolchainManagementService CreateSut() => new(
        _detector.Object,
        _identity.Object,
        _imageBuilder.Object,
        _toolchains,
        _runner.Object,
        _wsl.Object,
        _security.Object,
        Options.Create(new ExecutionEnvironmentProviderOptions()),
        NullLogger<SandboxToolchainManagementService>.Instance)
    {
        IsWindowsOverride = false
    };

    [Fact]
    public async Task LoadSnapshotAsync_OnMacOs_IncludesNamedCacheVolumes_AndDetectsStaleImageAndTools()
    {
        var staleDate = DateTimeOffset.UtcNow.AddDays(-40).ToString("yyyy-MM-dd HH:mm:ss") + " +0000 UTC";
        _runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.StartsWith("image ls"))
                {
                    return new ProcessExecutionResult(
                        0,
                        $"ncf-agent-base:v7|aaa111|{staleDate}|500MB\nncf-agent-dotnet:v7|bbb222|{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} +0000 UTC|1.1GB\n",
                        string.Empty);
                }
                if (args.StartsWith("volume ls"))
                {
                    return new ProcessExecutionResult(
                        0,
                        "ncf-ms-playwright-arm64\nncf-cache-cargo-arm64\nncf-acp-tools-arm64\n",
                        string.Empty);
                }
                if (args.StartsWith("run --rm"))
                {
                    return new ProcessExecutionResult(
                        0,
                        "TOOL|csnav|/opt/ncf-dotnet-tools/csnav\nTOOL|mdfetch|\nTOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser\nTOOL|ncf|/opt/ncf-dotnet-tools/ncf\n",
                        string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var snapshot = await sut.LoadSnapshotAsync(clearCache: true);

        _detector.Verify(d => d.ClearCache(), Times.Once);
        Assert.Equal(ManagedImageStatus.Stale, snapshot.Images.Single(i => i.ImageTag == "ncf-agent-base:v7").Status);
        Assert.Equal(ManagedImageStatus.Ready, snapshot.Images.Single(i => i.ImageTag == "ncf-agent-dotnet:v7").Status);
        Assert.Contains(snapshot.Volumes, v => v.VolumeName == "ncf-cache-cargo-arm64" && v.Status == VolumeStatus.Present);
        Assert.Contains(snapshot.Volumes, v => v.VolumeName == "ncf-cache-nuget-arm64" && v.Status == VolumeStatus.Missing);

        Assert.True(snapshot.CompanionTools.Single(t => t.Command == "csnav").IsAvailable);
        Assert.Equal("Tool Missing", snapshot.CompanionTools.Single(t => t.Command == "mdfetch").StatusLabel);
        Assert.False(snapshot.CompanionTools.Single(t => t.Command == "mdfetch").IsImageMissing);
        Assert.True(snapshot.CompanionTools.Single(t => t.Command == "agy").IsAvailable);

        var androidVol = snapshot.Volumes.Single(v => v.VolumeName == "ncf-android-sdk-arm64");
        Assert.True(androidVol.CanReprovision);
        Assert.Contains("android-36", androidVol.Detail);
    }

    [Fact]
    public async Task ReprovisionVolumeAsync_DispatchesAndroidSdkAndAgyVolumes()
    {
        _androidSdk.Setup(a => a.EnsureAndroidSdkProvisionedAsync(
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                null,
                null,
                null,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAndroidSdkProvisionResult(
                Succeeded: true,
                VolumeName: "ncf-android-sdk-arm64",
                Architecture: "arm64",
                Status: new ContainerAndroidSdkStatus(true, true, true, true, ["android-36"], null),
                DiagnosticMessage: null));

        _acp.Setup(a => a.EnsureAgyProvisionedAsync(
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAcpProvisionResult(true, "ncf-acp-tools-arm64", "arm64", "2.0.1", null));

        var sut = CreateSut();

        var androidResult = await sut.ReprovisionVolumeAsync("ncf-android-sdk-arm64");
        Assert.True(androidResult.Succeeded);
        Assert.Contains("android-36", androidResult.Message);

        var acpResult = await sut.ReprovisionVolumeAsync("ncf-acp-tools-arm64");
        Assert.True(acpResult.Succeeded);
        Assert.Contains("2.0.1", acpResult.Message);

        var otherResult = await sut.ReprovisionVolumeAsync("ncf-cache-nuget-arm64");
        Assert.False(otherResult.Succeeded);
    }

    [Fact]
    public async Task ProvisionAndroidSdkAsync_FailsFast_WhenAirGappedModeEnabled()
    {
        _security.SetupGet(s => s.CurrentValue).Returns(new SecurityOptions { AirGappedMode = true });
        var sut = CreateSut();

        var result = await sut.ProvisionAndroidSdkAsync();

        Assert.False(result.Succeeded);
        Assert.Contains("AirGappedMode", result.Message);
        _androidSdk.Verify(a => a.EnsureAndroidSdkProvisionedAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProvisionAgyAsync_FailsFastWithGuidance_WhenAirGappedModeEnabled()
    {
        _security.SetupGet(s => s.CurrentValue).Returns(new SecurityOptions { AirGappedMode = true });
        var sut = CreateSut();

        var result = await sut.ProvisionAgyAsync();

        Assert.False(result.Succeeded);
        Assert.Contains("AirGappedMode", result.Message);
        _acp.Verify(a => a.EnsureAgyProvisionedAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClearVolumeAsync_RejectsNonManagedVolumes()
    {
        var sut = CreateSut();
        var result = await sut.ClearVolumeAsync("postgres-prod-data");

        Assert.False(result.Succeeded);
        Assert.Contains("non-managed", result.Message);
        _runner.Verify(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.Never);

        var badSuffix = await sut.ClearVolumeAsync("ncf-cache-cargo-../evil");
        Assert.False(badSuffix.Succeeded);
        Assert.Contains("non-managed", badSuffix.Message);
        _runner.Verify(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LoadSnapshotAsync_InspectsDotnetCatalogWorkloads_AndFallsBackToOtherBuiltStackImageForToolProbe()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " +0000 UTC";
        _runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.StartsWith("image ls"))
                {
                    return new ProcessExecutionResult(0, $"ncf-agent-dotnet:v7|bbb222|{now}|1.1GB\n", string.Empty);
                }
                if (args.StartsWith("image inspect") && args.Contains("ncf-agent-dotnet:v7"))
                {
                    return new ProcessExecutionResult(0, "android,maui-android\n", string.Empty);
                }
                if (args.StartsWith("volume ls"))
                {
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }
                if (args.StartsWith("run --rm"))
                {
                    return new ProcessExecutionResult(0, "TOOL|csnav|/opt/ncf-dotnet-tools/csnav\nTOOL|mdfetch|/opt/ncf-dotnet-tools/mdfetch\nTOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser\nTOOL|ncf|/opt/ncf-dotnet-tools/ncf\n", string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = CreateSut();
        var snapshot = await sut.LoadSnapshotAsync(clearCache: false);
        Assert.Equal(["android", "maui-android"], snapshot.Images.Single(i => i.ImageTag == "ncf-agent-dotnet:v7").DotnetWorkloads);

        // Now test fallback when ONLY ncf-agent-node:v7 is built (neither dotnet nor base present)
        string? probedImage = null;
        _runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.StartsWith("image ls"))
                {
                    return new ProcessExecutionResult(0, $"ncf-agent-node:v7|ccc333|{now}|700MB\n", string.Empty);
                }
                if (args.StartsWith("volume ls"))
                {
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }
                if (args.StartsWith("run --rm"))
                {
                    probedImage = spec.ArgumentList?.FirstOrDefault(a => a.StartsWith("ncf-agent-", StringComparison.OrdinalIgnoreCase));
                    return new ProcessExecutionResult(0, "TOOL|mdfetch|/opt/ncf-dotnet-tools/mdfetch\n", string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var fallbackSnapshot = await sut.LoadSnapshotAsync(clearCache: false);
        Assert.Equal("ncf-agent-node:v7", probedImage);
        Assert.True(fallbackSnapshot.CompanionTools.Single(t => t.Command == "mdfetch").IsAvailable);
        Assert.False(fallbackSnapshot.CompanionTools.Single(t => t.Command == "csnav").IsImageMissing);
    }
}
