using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class HostSdkInspectorTabTests : BunitContext
{
    private readonly Mock<IContainerRuntimeDetector> _runtimeDetectorMock = new();
    private readonly Mock<IContainerAcpProvisioner> _acpProvisionerMock = new();
    private readonly Mock<ICompanionToolInstaller> _companionInstallerMock = new();
    private readonly Mock<IWslMetadataService> _wslServiceMock = new();
    private readonly ToastService _toastService;

    public HostSdkInspectorTabTests()
    {
        _toastService = TestServices.CreateToastService();
        _wslServiceMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-22.04");

        var knownTools = new List<CompanionToolSpec>
        {
            new("csnav", "Pmad.CSharpNav", new[] { "dotnet" }),
            new("mdfetch", "Pmad.MarkdownFetch", new[] { "universal" }),
            new("codecondenser", "Pmad.CodeCondenser", new[] { "dotnet" })
        };
        _companionInstallerMock.SetupGet(c => c.KnownTools).Returns(knownTools);
        _companionInstallerMock.Setup(c => c.IsToolInstalledAsync("csnav", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _companionInstallerMock.Setup(c => c.IsToolInstalledAsync("mdfetch", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _companionInstallerMock.Setup(c => c.IsToolInstalledAsync("codecondenser", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        _runtimeDetectorMock.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));

        _acpProvisionerMock.Setup(p => p.GetAcpToolsVolumeName(It.IsAny<string>()))
            .Returns<string>(arch => $"ncf-acp-tools-{arch}");
        _acpProvisionerMock.Setup(p => p.ProbeAgyVersionAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("1.2.3");

        Services.AddSingleton(_runtimeDetectorMock.Object);
        Services.AddSingleton(_acpProvisionerMock.Object);
        Services.AddSingleton(_companionInstallerMock.Object);
        Services.AddSingleton(_wslServiceMock.Object);
        Services.AddSingleton(_toastService);
    }

    [Fact]
    public void HostSdkInspectorTab_RendersRuntimeVolumesAndCompanionToolsStatuses()
    {
        var cut = Render<HostSdkInspectorTab>();

        Assert.Contains("Container Runtime", cut.Markup);
        Assert.Contains("docker", cut.Markup);
        Assert.Contains("amd64", cut.Markup);
        Assert.Contains("ncf-acp-tools-amd64", cut.Markup);
        Assert.Contains("Stack Companion Tools (csnav, mdfetch, codecondenser)", cut.Markup);

        Assert.Contains("csnav", cut.Markup);
        Assert.Contains("🟢 Installed", cut.Markup);
        Assert.Contains("mdfetch", cut.Markup);
        Assert.Contains("codecondenser", cut.Markup);
        Assert.Contains("🟡 Missing", cut.Markup);
    }

    [Fact]
    public void HostSdkInspectorTab_ClickingInstallHostTools_InvokesCompanionInstaller()
    {
        var isWindows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
        _companionInstallerMock.Setup(c => c.EnsureToolsInstalledAsync("dotnet", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<HostSdkInspectorTab>();

        var installBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Install Host Tools"));
        installBtn.Click();

        if (isWindows)
        {
            _companionInstallerMock.Verify(c => c.EnsureToolsInstalledAsync("dotnet", true, "Ubuntu-22.04", It.IsAny<CancellationToken>()), Times.Once);
            _companionInstallerMock.Verify(c => c.EnsureToolsInstalledAsync("dotnet", false, null, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            _companionInstallerMock.Verify(c => c.EnsureToolsInstalledAsync("dotnet", false, null, It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
