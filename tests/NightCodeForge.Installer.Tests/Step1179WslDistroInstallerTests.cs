namespace NightCodeForge.Installer.Tests;

using System.Net;
using System.Text.Json;
using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class Step1179WslDistroInstallerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task PersistDefaultWslDistributionAsync_CreatesAndUpdatesConfigPreservingExistingKeys()
    {
        var installDir = _workspace.CreateSubdirectory("install-dir");

        await InstallerUserConfigWriter.PersistDefaultWslDistributionAsync(
            installDir,
            "Ubuntu-24.04",
            (msg, ex) => new InvalidOperationException(msg, ex),
            CancellationToken.None);

        var configPath = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.UserConfigFileName);
        Assert.True(File.Exists(configPath));
        using (var firstDoc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath)))
        {
            Assert.Equal(
                "Ubuntu-24.04",
                firstDoc.RootElement
                    .GetProperty(InstallerConstants.ExecutionEnvironmentSectionName)
                    .GetProperty(InstallerConstants.DefaultWslDistributionKey)
                    .GetString());
        }

        await File.WriteAllTextAsync(configPath, """
        {
          "UserSetting": "keep-value",
          "ExecutionEnvironment": {
            "DefaultWslDistribution": "Ubuntu-22.04",
            "MaxParallelContainers": 4
          }
        }
        """);

        await InstallerUserConfigWriter.PersistDefaultWslDistributionAsync(
            installDir,
            "Debian",
            (msg, ex) => new InvalidOperationException(msg, ex),
            CancellationToken.None);

        using var updatedDoc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
        Assert.Equal("keep-value", updatedDoc.RootElement.GetProperty("UserSetting").GetString());
        var execSection = updatedDoc.RootElement.GetProperty(InstallerConstants.ExecutionEnvironmentSectionName);
        Assert.Equal("Debian", execSection.GetProperty(InstallerConstants.DefaultWslDistributionKey).GetString());
        Assert.Equal(4, execSection.GetProperty("MaxParallelContainers").GetInt32());
    }

    [Fact]
    public async Task DeployNightCodeForgeAsync_Windows_WithWslDistribution_PersistsDefaultWslDistribution()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var installDir = _workspace.CreateSubdirectory("deploy-with-distro");
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName));
        await File.WriteAllTextAsync(
            Path.Combine(installDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.UserConfigFileName),
            """{"ExistingKey":"preserve-me"}""");

        var bundleDir = _workspace.CreateSubdirectory("bundle");
        var archivePath = Path.Combine(bundleDir, "NightCodeForge-Web-win-x64.zip");
        TestArchiveHelper.CreateZipArchive(archivePath, new Dictionary<string, string>
        {
            ["NightCodeForge.Web.exe"] = "web-v1",
            ["nightcodeforge-web.exe"] = "launcher-v1",
            ["bin/nightcodeforge-web.exe"] = "launcher-v1",
            ["bin/ncf-web.exe"] = "launcher-v1",
            ["VERSION"] = "1.0.0"
        });

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        var processControlMock = new Mock<IProcessControlService>();
        processControlMock.SetupGet(c => c.CurrentProcessId).Returns(99999);
        processControlMock.SetupGet(c => c.CurrentProcessPath).Returns((string?)null);
        var registryMock = new Mock<IWindowsRegistryAccessor>();

        var sut = new ReleaseManager(
            httpClient,
            platform.Object,
            runnerMock.Object,
            processControlMock.Object,
            new InstallationDetector(platform.Object, registryMock.Object),
            new OsIntegrationService(platform.Object, registryMock.Object, runnerMock.Object, TimeProvider.System));

        var asset = await sut.ResolveLatestNightCodeForgeReleaseAsync(new InstallSourceOptions(InstallSourceMode.AirGappedBundle, bundleDir));
        await sut.DeployNightCodeForgeAsync(
            asset,
            targetInstallDirectory: installDir,
            desktopShortcutPreference: DesktopShortcutPreference.PreserveExisting,
            wslDistribution: "Ubuntu-24.04");

        var configPath = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.UserConfigFileName);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
        Assert.Equal("preserve-me", doc.RootElement.GetProperty("ExistingKey").GetString());
        Assert.Equal(
            "Ubuntu-24.04",
            doc.RootElement
                .GetProperty(InstallerConstants.ExecutionEnvironmentSectionName)
                .GetProperty(InstallerConstants.DefaultWslDistributionKey)
                .GetString());
    }

    [Fact]
    public async Task ProbeAsync_Windows_SkipsDockerDesktopDistrosAndProbesUserLocalDotnet()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        string? capturedProbeCommand = null;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "wsl.exe" && joined == "--status")
                {
                    return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined == "-l -q")
                {
                    return new ProcessExecutionResult(0, "docker-desktop\ndocker-desktop-data\nUbuntu-24.04\n", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined.Contains("bash -lc", StringComparison.Ordinal))
                {
                    capturedProbeCommand = joined;
                    return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=1\nRG=1\n", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync(InstallerConstants.DefaultWslDistro);

        Assert.True(probe.WslInstalled);
        Assert.True(probe.WslDistroInstalled);
        Assert.Equal("Ubuntu-24.04", probe.ResolvedWslDistroName);
        Assert.NotNull(capturedProbeCommand);
        Assert.Contains("$HOME/.dotnet", capturedProbeCommand, StringComparison.Ordinal);
        Assert.Contains("-d Ubuntu-24.04", capturedProbeCommand, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstalledAppConfigReader_LayeredConfig_ReadsWslDistroAndAirGappedModePrecedence()
    {
        var installDir = _workspace.CreateSubdirectory("layered-config");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;

        await File.WriteAllTextAsync(
            Path.Combine(installDir, InstallerConstants.AppSettingsFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Ubuntu-20.04"},"Security":{"AirGappedMode":false}}""");
        await File.WriteAllTextAsync(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Ubuntu-22.04"},"Security":{"AirGappedMode":false}}""");
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Debian"},"Security":{"AirGappedMode":true}}""");

        Assert.Equal("Debian", InstalledAppConfigReader.ReadConfiguredWslDistribution(installDir));
        Assert.Equal("Ubuntu-24.04", InstalledAppConfigReader.ResolveEffectiveWslDistribution("Ubuntu-24.04", installDir));
        Assert.Equal("Debian", InstalledAppConfigReader.ResolveEffectiveWslDistribution(null, installDir));
        Assert.True(InstalledAppConfigReader.ReadAirGappedMode(installDir));
        // Fail-closed parity with SecurityOptions: NCF_AIR_GAPPED=false does not disable config.json true
        Assert.True(InstalledAppConfigReader.ReadAirGappedMode(installDir, name => name == InstallerConstants.EnvAirGapped ? "false" : null));

        // When config.json disables or omits AirGappedMode, NCF_AIR_GAPPED=true still forces air-gapped mode
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Debian"},"Security":{"AirGappedMode":false}}""");
        Assert.False(InstalledAppConfigReader.ReadAirGappedMode(installDir));
        Assert.True(InstalledAppConfigReader.ReadAirGappedMode(installDir, name => name == InstallerConstants.EnvAirGapped ? "true" : null));
    }
}
