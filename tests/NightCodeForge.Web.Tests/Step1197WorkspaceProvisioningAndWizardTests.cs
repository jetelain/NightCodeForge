using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Components.Workspaces.Steps;
using NightCodeForge.Web.Models;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class Step1197WorkspaceProvisioningAndWizardTests : BunitContext, IDisposable
{
    private readonly string _tempDir;

    public Step1197WorkspaceProvisioningAndWizardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NCF_1197_WebTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public new void Dispose()
    {
        base.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task ProvisionWorkspaceAsync_RejectsUninstalledExplicitWslDistribution()
    {
        var repoDir = Path.Combine(_tempDir, "repo-missing-distro");
        Directory.CreateDirectory(repoDir);

        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.ProbeEnvironment())
            .Returns(new WslProbeResult(true, "Ubuntu", ["Ubuntu", "Debian"], null));

        var service = new WorkspaceProvisioningService(
            new InMemoryWorkspaceRepository(),
            Mock.Of<IGitMirrorSyncService>(),
            Mock.Of<IWorkspacePathResolver>(),
            wslMock.Object,
            Mock.Of<IGitCliRunner>(),
            Mock.Of<ITaskMarkdownSyncService>(),
            Mock.Of<ITaskDiskSyncCoordinator>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkspaceProvisioningService>.Instance)
        {
            IsWindowsOverride = true
        };

        var model = new WorkspaceCreationModel
        {
            Name = "MissingDistroWorkspace",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = "Fedora-NonExistent"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProvisionWorkspaceAsync(model));
        Assert.Contains("Fedora-NonExistent", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Ubuntu, Debian", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "feature/a", "Main" }, "Main")]
    [InlineData(new[] { "Master", "develop" }, "Master")]
    [InlineData(new[] { "Develop" }, "Develop")]
    [InlineData(new[] { "trunk", "release" }, "trunk")]
    public void ResolveDefaultBaseBranch_PreservesExactBranchCasing(string[] branches, string expected)
    {
        var resolved = WorkspaceProvisioningService.ResolveDefaultBaseBranch(branches);
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void WizardStep3Environment_SurfacesMissingConfiguredDistroWarningEvenWhenFallbackIsAvailable()
    {
        const string fallbackWarning = "Configured WSL2 distribution 'MissingDistro' is not installed. Falling back to default distribution 'Ubuntu-24.04'.";
        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.ProbeEnvironment())
            .Returns(new WslProbeResult(true, "Ubuntu-24.04", ["Ubuntu-24.04", "Debian"], fallbackWarning));

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        Services.AddSingleton(wslMock.Object);
        Services.AddSingleton(catalogMock.Object);
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

        var model = new WorkspaceCreationModel { ExecutionMode = ExecutionMode.ContainerSandbox };
        var cut = Render<WizardStep3Environment>(ps => ps
            .Add(p => p.Model, model)
            .Add(p => p.IsWindowsOverride, true));

        Assert.Equal("Ubuntu-24.04", model.WslDistribution);
        var banner = cut.Find("#wsl-probe-status-banner");
        Assert.Contains("Ubuntu-24.04", banner.TextContent);
        var warningNote = cut.Find("#wsl-probe-warning-note");
        Assert.Contains(fallbackWarning, warningNote.TextContent);
    }
}
