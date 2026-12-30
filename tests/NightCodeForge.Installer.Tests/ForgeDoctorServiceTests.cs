namespace NightCodeForge.Installer.Tests;

using System.Net;
using System.Text;
using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class ForgeDoctorServiceTests
{
    [Fact]
    public async Task RunDiagnosticsAsync_AllHealthyWithValidSqliteDatabase_ReturnsAllSixPassing()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf");
        var dataDir = Path.Combine(installDir, InstallerConstants.DataDirectoryName);
        Directory.CreateDirectory(dataDir);

        var dbPath = Path.Combine(dataDir, InstallerConstants.MainDatabaseFileName);
        var headerBytes = Encoding.ASCII.GetBytes(InstallerConstants.SqliteFileHeaderMagic);
        var fullDbBytes = new byte[4096];
        headerBytes.CopyTo(fullDbBytes, 0);
        await File.WriteAllBytesAsync(dbPath, fullDbBytes);

        await File.WriteAllTextAsync(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"Urls": "http://localhost:5270"}""");

        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"isRouter":true}"""));
            }

            if (req.RequestUri!.AbsoluteUri.Contains("/api/router/recommendations", StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("{}"));
            }

            if (req.RequestUri!.AbsoluteUri.EndsWith(InstallerConstants.WebHealthApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"ready":true,"ownershipState":"Active","bootId":"boot-1"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath);
        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        var toolStatuses = CompanionToolCatalog.All
            .Select(spec => new CompanionToolStatus(spec, true, "1.0.0", spec.InstallInWsl, spec.InstallInWsl ? "1.0.0" : null))
            .ToList();
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(toolStatuses);

        var processControl = new Mock<IProcessControlService>();
        processControl.Setup(c => c.IsAnyProcessRunning(InstallerConstants.NightCodeForgeWebProcesses)).Returns(true);

        var sut = new ForgeDoctorService(
            httpClient,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            processControl.Object,
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            InstallerConstants.DefaultOllamaRouterEndpoint,
            CancellationToken.None);

        Assert.Equal(7, report.Checks.Count);
        Assert.Equal(7, report.PassedCount);
        Assert.Equal(0, report.WarningCount);
        Assert.Equal(0, report.FailedCount);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_MixedFailureAndWarnings_AggregatesCountsAccurately()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-mixed");
        var dataDir = Path.Combine(installDir, InstallerConstants.DataDirectoryName);
        Directory.CreateDirectory(dataDir); // data/ exists, no DB file yet -> Warning

        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"isRouter":true}"""));
            }

            if (req.RequestUri!.AbsoluteUri.Contains("/api/router/recommendations", StringComparison.Ordinal))
            {
                // 404 from OllamaRouter -> Warning ("run Setup Wizard")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            throw new HttpRequestException("Connection refused");
        }));

        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, "linux-x64", workspace.RootPath);
        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentProbeResult(
                HostPlatformType.Linux,
                "linux-x64",
                WslInstalled: false,
                WslDistroInstalled: false,
                ResolvedWslDistroName: null,
                HostDotNet10Installed: true,
                HostGitInstalled: true,
                HostDockerAvailable: false, // Fail
                HostRipgrepInstalled: true,
                WslDotNet10Installed: false,
                WslDockerInstalled: false,
                WslRipgrepInstalled: false,
                DiagnosticNotes: []));

        var toolStatuses = CompanionToolCatalog.All
            .Select(spec => new CompanionToolStatus(spec, spec.ToolCommand == "ncf", "1.0.0", false, null))
            .ToList(); // 4 missing -> Fail
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(toolStatuses);

        var sut = new ForgeDoctorService(
            httpClient,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            InstallerConstants.DefaultOllamaRouterEndpoint,
            CancellationToken.None);

        // Linux Host Toolchain + WSL2 check pass (2 Pass); OllamaRouter 404 + fresh DB (2 Warnings); Docker, Web Port, Tools (3 Fails)
        Assert.Equal(2, report.PassedCount);
        Assert.Equal(2, report.WarningCount);
        Assert.Equal(3, report.FailedCount);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_CorruptSqliteHeader_FailsDatabaseCheck()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-corrupt");
        var dataDir = Path.Combine(installDir, InstallerConstants.DataDirectoryName);
        Directory.CreateDirectory(dataDir);
        await File.WriteAllTextAsync(Path.Combine(dataDir, InstallerConstants.MainDatabaseFileName), "not a sqlite file");

        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"isRouter":true}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompanionToolCatalog.All
                .Select(s => new CompanionToolStatus(s, true, "1.0.0", s.InstallInWsl, s.InstallInWsl ? "1.0.0" : null))
                .ToList());

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            InstallerConstants.DefaultOllamaRouterEndpoint,
            CancellationToken.None);

        var dbCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckDatabase);
        Assert.Equal(DoctorCheckStatus.Fail, dbCheck.Status);
        Assert.Contains("invalid", dbCheck.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_StandaloneOllamaStoppedWebAndMissingWslDotNet_EmitExpectedFailuresAndWarnings()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-warns");
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        // Simulate standalone Ollama (404 on /api/router/info) while Web port answers valid health JSON without NightCodeForge.Web running.
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (req.RequestUri.AbsoluteUri.EndsWith(InstallerConstants.WebHealthApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"ready":true,"ownershipState":"Active","bootId":"boot-1"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var probeWithoutDotNetInWsl = new EnvironmentProbeResult(
            HostPlatformType.Windows,
            "win-x64",
            WslInstalled: true,
            WslDistroInstalled: true,
            ResolvedWslDistroName: InstallerConstants.DefaultWslDistro,
            HostDotNet10Installed: true,
            HostGitInstalled: true,
            HostDockerAvailable: false,
            HostRipgrepInstalled: true,
            WslDotNet10Installed: false,
            WslDockerInstalled: true,
            WslRipgrepInstalled: true,
            DiagnosticNotes: []);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(probeWithoutDotNetInWsl);

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompanionToolCatalog.All
                .Select(s => new CompanionToolStatus(s, true, "1.0.0", s.InstallInWsl, s.InstallInWsl ? "1.0.0" : null))
                .ToList());

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            wslDistroName: null,
            routerBaseUrl: InstallerConstants.DefaultOllamaRouterEndpoint,
            CancellationToken.None);

        var routerCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOllamaRouter);
        Assert.Equal(DoctorCheckStatus.Fail, routerCheck.Status);

        var wslCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckWsl2);
        Assert.Equal(DoctorCheckStatus.Warning, wslCheck.Status);

        var webCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.FormatDoctorWebPortCheckName(InstallerConstants.DefaultWebPort));
        Assert.Equal(DoctorCheckStatus.Warning, webCheck.Status);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_OpenAiCompatibleProvider_SkipsOllamaRouterCheckWithoutCallingLocalhost()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-openai");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName)).FullName;

        var dbPath = Path.Combine(dataDir, InstallerConstants.MainDatabaseFileName);
        var fullDbBytes = new byte[4096];
        Encoding.ASCII.GetBytes(InstallerConstants.SqliteFileHeaderMagic).CopyTo(fullDbBytes, 0);
        await File.WriteAllBytesAsync(dbPath, fullDbBytes);

        // Even with a stale LlmProvider:Endpoint, ProviderType == OpenAiCompatible must take precedence and skip router check.
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "Endpoint": "http://localhost:11434",
                "OpenAiCompatible": {
                  "Endpoint": "https://api.openai.com/v1"
                }
              }
            }
            """);

        var routerProbed = false;
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("11434", StringComparison.Ordinal))
            {
                routerProbed = true;
                throw new HttpRequestException("Should not probe localhost:11434 for OpenAiCompatible.");
            }

            if (req.RequestUri.AbsoluteUri == "https://api.openai.com/v1/models")
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"data":[{"id":"gpt-5.4"}]}"""));
            }

            if (req.RequestUri.AbsoluteUri.EndsWith(InstallerConstants.WebHealthApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"ready":true,"ownershipState":"Active","bootId":"boot-1"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompanionToolCatalog.All
                .Select(s => new CompanionToolStatus(s, true, "1.0.0", s.InstallInWsl, s.InstallInWsl ? "1.0.0" : null))
                .ToList());

        var processControl = new Mock<IProcessControlService>();
        processControl.Setup(c => c.IsAnyProcessRunning(InstallerConstants.NightCodeForgeWebProcesses)).Returns(true);

        var secretStore = new Mock<IInstallerSecretStore>();
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey("https://api.openai.com/v1")).Returns("sk-test-key");

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            processControl.Object,
            secretStore.Object);

        // Even if caller passes a routerBaseUrl, OpenAiCompatible must validate OpenAI endpoint and skip localhost router.
        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            routerBaseUrl: InstallerConstants.DefaultOllamaRouterEndpoint,
            CancellationToken.None);

        Assert.False(routerProbed);
        Assert.Equal(7, report.PassedCount);
        Assert.Equal(0, report.WarningCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal(0, report.SkippedCount);

        var openAiCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOpenAiCompatible);
        Assert.Equal(DoctorCheckStatus.Pass, openAiCheck.Status);
        Assert.Contains("1 model(s)", openAiCheck.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_RemoteOllamaRouterEndpointAndLayerPrecedence_ProbesConfiguredEndpoint()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-remote-router");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        // Lower precedence appsettings.Production.json has stale localhost; config/config.json wins with omitted ProviderType (defaults to OllamaRouter).
        await File.WriteAllTextAsync(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"LlmProvider": {"Endpoint": "http://localhost:11434"}}""");
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"llmProvider": {"endpoint": "http://remote-gpu.internal:18434/"}}""");

        var requestedUris = new List<string>();
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            if (req.RequestUri.AbsoluteUri == "http://remote-gpu.internal:18434/api/router/info")
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"isRouter":true}"""));
            }

            if (req.RequestUri.AbsoluteUri == "http://remote-gpu.internal:18434/api/router/recommendations")
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("{}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            routerBaseUrl: null,
            CancellationToken.None);

        var routerCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOllamaRouter);
        Assert.Equal(DoctorCheckStatus.Pass, routerCheck.Status);
        Assert.Contains("http://remote-gpu.internal:18434.", routerCheck.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("http://remote-gpu.internal:18434/.", routerCheck.Summary, StringComparison.Ordinal);
        Assert.Contains("http://remote-gpu.internal:18434/api/router/info", requestedUris);
        Assert.DoesNotContain(requestedUris, u => u.Contains("localhost:11434", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunDiagnosticsAsync_StandaloneOllamaProvider_ProbesApiTagsInsteadOfRouterInfo()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-standalone-ollama");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"LlmProvider": {"ProviderType": "Ollama", "Endpoint": "http://ollama.lan:11434"}}""");

        var requestedUris = new List<string>();
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            if (req.RequestUri.AbsoluteUri.EndsWith(InstallerConstants.OllamaTagsApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"models":[]}"""));
            }

            if (req.RequestUri.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            routerBaseUrl: null,
            CancellationToken.None);

        var ollamaCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOllama);
        Assert.Equal(DoctorCheckStatus.Pass, ollamaCheck.Status);
        Assert.Contains("http://ollama.lan:11434/api/tags", requestedUris);
        Assert.DoesNotContain(requestedUris, u => u.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunDiagnosticsAsync_UnrecognizedProviderType_ReturnsFailWithoutProbingLocalhost()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-unknown-provider");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"LlmProvider": {"ProviderType": "OpenAiCompat", "Endpoint": "http://localhost:11434"}}""");

        var requestedUris = new List<string>();
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            routerBaseUrl: null,
            CancellationToken.None);

        var llmCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOllamaRouter);
        Assert.Equal(DoctorCheckStatus.Fail, llmCheck.Status);
        Assert.Contains("OpenAiCompat", llmCheck.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(requestedUris, u => u.Contains("11434", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolveDoctorEndpointOverride_AndRunDiagnosticsAsync_WithMalformedConfiguredEndpoint_PreservesEndpointAndFailsWithInvalidUrl()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-bad-endpoint");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        const string malformedEndpoint = "ftp://bad-router:11434";
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            $$$"""{"LlmProvider": {"ProviderType": "OllamaRouter", "Endpoint": "{{{malformedEndpoint}}}"}}""");

        var resolvedOverride = InstalledAppConfigReader.ResolveDoctorEndpointOverride(installDir);
        Assert.Equal(malformedEndpoint, resolvedOverride);

        var requestedUris = new List<string>();
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(
            installDir,
            InstallerConstants.DefaultWslDistro,
            resolvedOverride,
            CancellationToken.None);

        var routerCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckOllamaRouter);
        Assert.Equal(DoctorCheckStatus.Fail, routerCheck.Status);
        Assert.Contains("Invalid OllamaRouter base URL", routerCheck.Summary, StringComparison.Ordinal);
        Assert.Contains(malformedEndpoint, routerCheck.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(requestedUris, u => u.Contains("11434", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunDiagnosticsAsync_CustomWebPortUnrelated200Html_WarnsAndDisplaysDynamicPort()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-port-5280");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"Urls": "http://127.0.0.1:5280", "ExecutionEnvironment": {"DefaultWslDistribution": "Ubuntu-24.04"}}""");

        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == "http://localhost:5280/api/handoff/health")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>unrelated app</html>", Encoding.UTF8, "text/html")
                });
            }

            if (req.RequestUri.AbsoluteUri.Contains(InstallerConstants.OllamaRouterInfoApiPath, StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("""{"isRouter":true}"""));
            }

            if (req.RequestUri.AbsoluteUri.Contains("/api/router/recommendations", StringComparison.Ordinal))
            {
                return Task.FromResult(TestArchiveHelper.JsonResponse("{}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync("Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe("Ubuntu-24.04"));
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync("Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompanionToolCatalog.All
                .Select(s => new CompanionToolStatus(s, true, "1.0.0", s.InstallInWsl, s.InstallInWsl ? "1.0.0" : null))
                .ToList());

        var processControl = new Mock<IProcessControlService>();
        processControl.Setup(c => c.IsAnyProcessRunning(InstallerConstants.NightCodeForgeWebProcesses)).Returns(true);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            processControl.Object,
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(installDir, wslDistroName: null, routerBaseUrl: null, CancellationToken.None);

        envProvisioner.Verify(e => e.ProbeAsync("Ubuntu-24.04", It.IsAny<CancellationToken>()), Times.Once);
        var webCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.FormatDoctorWebPortCheckName(5280));
        Assert.Equal(DoctorCheckStatus.Fail, webCheck.Status);
        Assert.Contains("non-NightCodeForge JSON", webCheck.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_MissingHostToolchainAndWslRipgrep_FailsExpectedChecks()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-missing-tools");
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentProbeResult(
                HostPlatformType.Windows,
                "win-x64",
                WslInstalled: true,
                WslDistroInstalled: true,
                ResolvedWslDistroName: InstallerConstants.DefaultWslDistro,
                HostDotNet10Installed: false,
                HostGitInstalled: false,
                HostDockerAvailable: false,
                HostRipgrepInstalled: false,
                WslDotNet10Installed: true,
                WslDockerInstalled: true,
                WslRipgrepInstalled: false,
                DiagnosticNotes: []));

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath).Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, CancellationToken.None);

        var hostCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckHostToolchain);
        Assert.Equal(DoctorCheckStatus.Fail, hostCheck.Status);
        Assert.Contains("Git", hostCheck.Summary, StringComparison.Ordinal);
        Assert.Contains(".NET 10+ SDK", hostCheck.Summary, StringComparison.Ordinal);

        var wslCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckWsl2);
        Assert.Equal(DoctorCheckStatus.Warning, wslCheck.Status);
        Assert.Contains("ripgrep", wslCheck.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_OpenAiLocalNoKeyAndNotFoundOrAirGapped_BehaveAsSpecified()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-openai-variants");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.DataDirectoryName));

        // 1) Local preset (LM Studio) without key + HTTP 501 on /models -> Pass
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "OpenAiCompatible": { "Endpoint": "http://localhost:1234/v1" }
              }
            }
            """);

        using var http501 = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/models", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath);

        var sutLocal = new ForgeDoctorService(
            http501,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var localReport = await sutLocal.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, CancellationToken.None);
        var localCheck = Assert.Single(localReport.Checks, c => c.Name == InstallerConstants.DoctorCheckOpenAiCompatible);
        Assert.Equal(DoctorCheckStatus.Pass, localCheck.Status);
        Assert.Contains("404/501", localCheck.Detail, StringComparison.Ordinal);

        // 2) AirGappedMode via env override + non-loopback endpoint -> Skipped without HTTP request
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "OpenAiCompatible": { "Endpoint": "https://api.openai.com/v1" }
              }
            }
            """);
        platform.Setup(p => p.GetEnvironmentVariable(InstallerConstants.EnvAirGapped)).Returns("true");

        var probedRemote = false;
        using var httpNoRemote = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.openai.com")
            {
                probedRemote = true;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var sutAirGap = new ForgeDoctorService(
            httpNoRemote,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var airGapReport = await sutAirGap.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, CancellationToken.None);
        Assert.False(probedRemote);
        var airGapCheck = Assert.Single(airGapReport.Checks, c => c.Name == InstallerConstants.DoctorCheckOpenAiCompatible);
        Assert.Equal(DoctorCheckStatus.Skipped, airGapCheck.Status);
        Assert.Contains("Air-Gapped", airGapCheck.Summary, StringComparison.OrdinalIgnoreCase);

        // 3) Loopback endpoint still probes even when AirGappedMode = true; 401 -> Fail
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "Security": { "AirGappedMode": true },
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "OpenAiCompatible": { "Endpoint": "http://127.0.0.1:8000/v1" }
              }
            }
            """);

        using var http401 = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/models", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var sutLoopback401 = new ForgeDoctorService(
            http401,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var unauthorizedReport = await sutLoopback401.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, CancellationToken.None);
        var unauthorizedCheck = Assert.Single(unauthorizedReport.Checks, c => c.Name == InstallerConstants.DoctorCheckOpenAiCompatible);
        Assert.Equal(DoctorCheckStatus.Fail, unauthorizedCheck.Status);
        Assert.Contains("401", unauthorizedCheck.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_OnLinuxWithoutHostDotNet_MarksHostToolchainWarningInsteadOfFail()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-linux-container");
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, InstallerConstants.RuntimeLinuxX64, workspace.RootPath);
        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentProbeResult(
                HostPlatformType.Linux,
                InstallerConstants.RuntimeLinuxX64,
                WslInstalled: false,
                WslDistroInstalled: false,
                ResolvedWslDistroName: null,
                HostDotNet10Installed: false,
                HostGitInstalled: true,
                HostDockerAvailable: true,
                HostRipgrepInstalled: true,
                WslDotNet10Installed: false,
                WslDockerInstalled: false,
                WslRipgrepInstalled: false,
                DiagnosticNotes: [],
                HostGitVersion: "2.47.0"));

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new ForgeDoctorService(
            httpClient,
            platform.Object,
            envProvisioner.Object,
            nuGetProvisioner.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await sut.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, CancellationToken.None);
        var hostCheck = Assert.Single(report.Checks, c => c.Name == InstallerConstants.DoctorCheckHostToolchain);
        Assert.Equal(DoctorCheckStatus.Warning, hostCheck.Status);
        Assert.Contains("optional", hostCheck.Detail, StringComparison.OrdinalIgnoreCase);
    }
}
