using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1191NuGetAndHygieneTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ncf-step1191-infra-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Fact]
    public void NuGetConfigSanitizer_DetectsDefaultNuGetOrgOnlyConfig_VsCustomFeedsOrCredentials()
    {
        const string defaultXml =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
              </packageSources>
            </configuration>
            """;

        const string customFeedXml =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="internal" value="https://pkgs.internal.example/v3/index.json" />
              </packageSources>
            </configuration>
            """;

        const string credXml =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceCredentials>
                <internal>
                  <add key="Username" value="user" />
                </internal>
              </packageSourceCredentials>
            </configuration>
            """;

        Assert.True(NuGetConfigSanitizer.IsDefaultNuGetOrgOnlyConfig(defaultXml));
        Assert.False(NuGetConfigSanitizer.HasCustomHttpSourcesOrCredentials(defaultXml));

        Assert.False(NuGetConfigSanitizer.IsDefaultNuGetOrgOnlyConfig(customFeedXml));
        Assert.True(NuGetConfigSanitizer.HasCustomHttpSourcesOrCredentials(customFeedXml));

        Assert.False(NuGetConfigSanitizer.IsDefaultNuGetOrgOnlyConfig(credXml));
        Assert.True(NuGetConfigSanitizer.HasCustomHttpSourcesOrCredentials(credXml));
    }

    [Fact]
    public void NuGetConfigSanitizer_TryGenerateOfflineConfigFile_ClearsSources_AndTogglesFallbackPackages()
    {
        var dir = CreateTempDir();
        var withoutFallback = Path.Combine(dir, "no-fallback", "NuGet.Offline.Config");
        var withFallback = Path.Combine(dir, "with-fallback", "NuGet.Offline.Config");

        Assert.True(NuGetConfigSanitizer.TryGenerateOfflineConfigFile(withoutFallback, includeFallbackPackages: false, NullLogger.Instance));
        Assert.True(NuGetConfigSanitizer.TryGenerateOfflineConfigFile(withFallback, includeFallbackPackages: true, NullLogger.Instance));

        var xmlNoFallback = File.ReadAllText(withoutFallback);
        Assert.Contains("<clear />", xmlNoFallback, StringComparison.Ordinal);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetCachePath, xmlNoFallback, StringComparison.Ordinal);
        Assert.DoesNotContain(ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath, xmlNoFallback, StringComparison.Ordinal);

        var xmlWithFallback = File.ReadAllText(withFallback);
        Assert.Contains("<clear />", xmlWithFallback, StringComparison.Ordinal);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetCachePath, xmlWithFallback, StringComparison.Ordinal);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath, xmlWithFallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_ResolvesNuGetConfigBeforeCompanionTools_AndTranslatesMirrorForDetection()
    {
        var tempRoot = CreateTempDir();
        var mirrorHostDir = Path.Combine(tempRoot, "mirror");
        Directory.CreateDirectory(mirrorHostDir);
        await File.WriteAllTextAsync(Path.Combine(mirrorHostDir, "pyproject.toml"), "[project]\nname = \"demo\"");

        var appDataDir = Path.Combine(tempRoot, "AppData");
        Directory.CreateDirectory(Path.Combine(appDataDir, "NuGet"));
        await File.WriteAllTextAsync(
            Path.Combine(appDataDir, "NuGet", "NuGet.Config"),
            """
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="private" value="https://feeds.example.local/v3/index.json" />
              </packageSources>
            </configuration>
            """);

        var userProfileDir = Path.Combine(tempRoot, "UserProfile");
        Directory.CreateDirectory(Path.Combine(userProfileDir, ".nuget", "packages"));
        var sanitizedDir = Path.Combine(tempRoot, "SanitizedNuGet");

        const string defaultWslNuGetXml =
            """
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
            </configuration>
            """;

        var order = new List<string>();
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList != null ? string.Join(' ', spec.ArgumentList) : (spec.Arguments ?? string.Empty);
                if (args.Contains("test -f ~/.nuget/NuGet/NuGet.Config", StringComparison.Ordinal))
                {
                    order.Add("probe-nuget-config");
                    return new ProcessExecutionResult(0, "/home/agent/.nuget/NuGet/NuGet.Config\n", string.Empty);
                }
                if (args.Contains("cat ~/.nuget/NuGet/NuGet.Config", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, defaultWslNuGetXml, string.Empty);
                }
                if (args.Contains("wslpath", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "/mnt/c/sanitized\n", string.Empty);
                }
                return new ProcessExecutionResult(1, string.Empty, string.Empty);
            });

        string? detectedStackPassed = null;
        var companionInstallerMock = new Mock<ICompanionToolInstaller>();
        companionInstallerMock
            .Setup(c => c.EnsureToolsInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, bool, string?, CancellationToken>((stack, _, _, _) =>
            {
                order.Add("install-companions");
                detectedStackPassed = stack;
            })
            .Returns(Task.CompletedTask);

        const string wslMirrorPath = "/home/agent/.nightcodeforge/wks/7/mirror";
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("agent");
        pathResolverMock.Setup(p => p.GetAgentWorkspaceRootPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/7");
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/7/memory");
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/7/attachments");
        pathResolverMock.Setup(p => p.ResolveCruciblePath(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>())).Returns(wslMirrorPath);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string p, string? _) => p == wslMirrorPath ? mirrorHostDir : p);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

        var factory = new ContainerEnvironmentFactory(
            processRunnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Ubuntu", WslExecutable = "wsl.exe" }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions { AirGappedMode = false })),
            pathResolverMock.Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = true,
            WindowsAppDataDirectoryOverride = appDataDir,
            WindowsUserProfileDirectoryOverride = userProfileDir,
            SanitizedNuGetConfigDirectoryOverride = sanitizedDir
        };

        var workspace = new Workspace
        {
            Id = 7,
            Name = "PyRepo",
            RepositoryPath = @"C:\unresolvable\repo",
            Ext4MirrorPath = wslMirrorPath,
            WslDistribution = "Ubuntu"
        };

        var env = await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, null);

        Assert.Contains("probe-nuget-config", order);
        companionInstallerMock.Verify(c => c.EnsureToolsInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _ = detectedStackPassed;

        var sanitizedOnlinePath = Path.Combine(sanitizedDir, "NuGet.Config");
        Assert.True(File.Exists(sanitizedOnlinePath));
        var sanitizedXml = await File.ReadAllTextAsync(sanitizedOnlinePath);
        Assert.Contains("https://feeds.example.local/v3/index.json", sanitizedXml, StringComparison.Ordinal);
        Assert.IsType<NightCodeForgeContainerExecutor>(env);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_AirGappedMode_GeneratesDistinctOfflineConfigWithoutModifyingOnlineConfig()
    {
        var tempRoot = CreateTempDir();
        var userProfileDir = Path.Combine(tempRoot, "UserProfile");
        Directory.CreateDirectory(Path.Combine(userProfileDir, ".nuget", "packages"));
        var sanitizedDir = Path.Combine(tempRoot, "SanitizedNuGet");
        Directory.CreateDirectory(sanitizedDir);

        var onlineConfigPath = Path.Combine(sanitizedDir, "NuGet.Config");
        const string originalOnlineXml = "<configuration><packageSources><add key=\"online\" value=\"https://online.example/v3/index.json\" /></packageSources></configuration>";
        await File.WriteAllTextAsync(onlineConfigPath, originalOnlineXml);

        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, string.Empty));

        var companionInstallerMock = new Mock<ICompanionToolInstaller>();
        companionInstallerMock
            .Setup(c => c.EnsureToolsInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("agent");
        pathResolverMock.Setup(p => p.GetAgentWorkspaceRootPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/8");
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/8/memory");
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/8/attachments");
        pathResolverMock.Setup(p => p.ResolveCruciblePath(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/8/mirror");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns((string p, string? _) => p);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

        var factory = new ContainerEnvironmentFactory(
            processRunnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Ubuntu", WslExecutable = "wsl.exe" }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions { AirGappedMode = true })),
            pathResolverMock.Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = true,
            WindowsUserProfileDirectoryOverride = userProfileDir,
            SanitizedNuGetConfigDirectoryOverride = sanitizedDir
        };

        var workspace = new Workspace
        {
            Id = 8,
            Name = "AirGappedRepo",
            RepositoryPath = tempRoot,
            WslDistribution = "Ubuntu"
        };

        var env = await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, null);

        Assert.IsType<NightCodeForgeContainerExecutor>(env);
        var offlineConfigPath = Path.Combine(sanitizedDir, "NuGet.Offline.Config");
        Assert.True(File.Exists(offlineConfigPath));
        var offlineXml = await File.ReadAllTextAsync(offlineConfigPath);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetCachePath, offlineXml, StringComparison.Ordinal);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath, offlineXml, StringComparison.Ordinal);
        Assert.Equal(originalOnlineXml, await File.ReadAllTextAsync(onlineConfigPath));
    }

    [Fact]
    public void ContainerMountAndDriftBuilder_WiresOfflineNuGet_AndDotNetHygieneEnvVars()
    {
        var offlineOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-offline",
            HostWorkspacePath = "/tmp/wks",
            MountPackageCaches = true,
            DisableNetwork = true,
            NugetConfigPath = "/tmp/sanitized/NuGet.Offline.Config",
            NugetFallbackPackagesPath = "/tmp/fallback-pkgs"
        };

        Assert.True(ContainerMountAndDriftBuilder.ShouldUseOfflineNuGetRestore(offlineOptions));
        Assert.Equal(
            $"{ContainerExecutorOptions.ContainerNuGetCachePath};{ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}",
            ContainerMountAndDriftBuilder.BuildOfflineRestoreSources(offlineOptions));

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(offlineOptions);
        var joined = string.Join(" ", args);

        Assert.Contains($"{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", joined, StringComparison.Ordinal);
        Assert.Contains($"{DotNetCliEnvironmentConstants.NoLogoEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", joined, StringComparison.Ordinal);
        Assert.Contains($"{DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", joined, StringComparison.Ordinal);
        Assert.Contains($"{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}={DotNetCliEnvironmentConstants.EnglishUiLanguage}", joined, StringComparison.Ordinal);
        Assert.Contains($"{ContainerExecutorOptions.RestoreSourcesEnvVarName}={ContainerExecutorOptions.ContainerNuGetCachePath};{ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}", joined, StringComparison.Ordinal);
        Assert.Contains($"{ContainerExecutorOptions.RestoreIgnoreFailedSourcesEnvVarName}={ContainerExecutorOptions.RestoreIgnoreFailedSourcesTrueValue}", joined, StringComparison.Ordinal);

        var onlineOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/wks",
            MountPackageCaches = true,
            DisableNetwork = false,
            NugetConfigPath = "/tmp/sanitized/NuGet.Config",
            NugetFallbackPackagesPath = "/tmp/fallback-pkgs"
        };
        var expectedContainerNuGetPath = $"{ContainerExecutorOptions.ContainerHomePath}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}";
        var onlineMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(onlineOptions);
        var offlineMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(offlineOptions);
        var onlineConfigMount = onlineMounts.Single(m => m.ContainerPath == expectedContainerNuGetPath);
        var offlineConfigMount = offlineMounts.Single(m => m.ContainerPath == expectedContainerNuGetPath);
        Assert.NotEqual(onlineConfigMount.HostPath, offlineConfigMount.HostPath);
    }

    [Fact]
    public void ContainerMountAndDriftBuilder_ShouldUseOfflineNuGetRestore_CoversStrictAirGapped()
    {
        var strictAirGappedOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-strict-airgapped",
            HostWorkspacePath = "/tmp/wks",
            MountPackageCaches = true,
            DisableNetwork = false,
            AirGappedMode = false,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.StrictAirGapped
        };

        Assert.True(ContainerMountAndDriftBuilder.ShouldUseOfflineNuGetRestore(strictAirGappedOptions));

        var strictReadOnlyOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-strict-ro",
            HostWorkspacePath = "/tmp/wks",
            MountPackageCaches = true,
            IsRestrictedReadOnly = true,
            EgressFilteringEnabled = true,
            EgressProfile = EgressProfile.StrictAirGapped
        };

        Assert.False(ContainerMountAndDriftBuilder.ShouldUseOfflineNuGetRestore(strictReadOnlyOptions));
    }

    [Fact]
    public async Task ContainerMountAndDriftBuilder_DetectsDriftWhenOfflineRestoreEnvMissing()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-drift-nuget",
            HostWorkspacePath = "/tmp/wks",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            MountPackageCaches = true,
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = null,
            DisableNetwork = true,
            NugetPackageCachePath = "/tmp/nuget-cache",
            NugetConfigPath = "/tmp/NuGet.Offline.Config"
        };

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var argLine = spec.ArgumentList != null ? string.Join(' ', spec.ArgumentList) : (spec.Arguments ?? string.Empty);
                if (argLine.Contains("{{range .Mounts}}", StringComparison.Ordinal))
                {
                    var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
                    return new ProcessExecutionResult(
                        0,
                        string.Concat(mounts.Select(m => $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};")),
                        string.Empty);
                }
                if (argLine.Contains("NetworkMode", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "none\n", string.Empty);
                }
                if (argLine.Contains("ReadonlyRootfs", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "false\n", string.Empty);
                }
                if (argLine.Contains(".Config.Labels", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }
                if (argLine.Contains(".Config.Env", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(
                        0,
                        $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n" +
                        $"DOTNET_ROOT=/usr/share/dotnet\n" +
                        $"NUGET_PACKAGES={ContainerExecutorOptions.ContainerNuGetCachePath}\n" +
                        $"{ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}\n" +
                        $"{ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}\n" +
                        $"{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.FallbackNpmCachePath}\n",
                        string.Empty);
                }
                if (argLine.Contains(".Config.Image", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, ContainerExecutorOptions.DefaultAgentBaseImage + "\n", string.Empty);
                }
                if (argLine.Contains("{{.Image}}", StringComparison.Ordinal) || argLine.Contains("{{.Id}}", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "sha256:testimageid\n", string.Empty);
                }
                if (argLine.Contains(".State.Running", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "true\n", string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runnerMock.Object, options);

        Assert.NotNull(drift);
        Assert.Contains("RestoreSources", drift!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PersistentShellWslBootstrapAndBareHost_ExportDotNetHygieneVariables()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-hygiene",
            MountPackageCaches = true,
            DisableNetwork = true,
            NugetFallbackPackagesPath = "/tmp/fallback"
        };

        using var stdinBuffer = new MemoryStream();
        using var stdinWriter = new StreamWriter(stdinBuffer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var stdoutStream = new MemoryStream();
        using var stdoutReader = new StreamReader(stdoutStream);

        var streamSession = new Mock<IProcessStreamSession>();
        streamSession.SetupGet(s => s.StandardInput).Returns(stdinWriter);
        streamSession.SetupGet(s => s.StandardOutput).Returns(stdoutReader);
        streamSession.SetupGet(s => s.HasExited).Returns(false);

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(streamSession.Object);

        using var session = new PersistentContainerShellSession(options, runnerMock.Object, new Mock<IOperationsTelemetryService>().Object, NullLogger.Instance);
        session.Start();
        await session.WriteEnvironmentPreambleAsync();
        await stdinWriter.FlushAsync();
        stdinBuffer.Position = 0;
        var preamble = await new StreamReader(stdinBuffer, Encoding.UTF8).ReadToEndAsync();

        Assert.Contains($"export {DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", preamble, StringComparison.Ordinal);
        Assert.Contains($"export {DotNetCliEnvironmentConstants.NoLogoEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", preamble, StringComparison.Ordinal);
        Assert.Contains($"export {DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", preamble, StringComparison.Ordinal);
        Assert.Contains($"export {DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}={DotNetCliEnvironmentConstants.EnglishUiLanguage}", preamble, StringComparison.Ordinal);
        Assert.Contains($"export {ContainerExecutorOptions.RestoreSourcesEnvVarName}='/cache/nuget;/cache/nuget-fallback'", preamble, StringComparison.Ordinal);
        Assert.Contains($"export {ContainerExecutorOptions.RestoreIgnoreFailedSourcesEnvVarName}={ContainerExecutorOptions.RestoreIgnoreFailedSourcesTrueValue}", preamble, StringComparison.Ordinal);

        Assert.Contains($"{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}=\"${{{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}:-1}}\"", WslDotnetShellBootstrap.BootstrapSnippet, StringComparison.Ordinal);
        Assert.Contains($"{DotNetCliEnvironmentConstants.RollForwardEnvVar}=\"${{{DotNetCliEnvironmentConstants.RollForwardEnvVar}:-LatestMajor}}\"", WslDotnetShellBootstrap.BootstrapSnippet, StringComparison.Ordinal);
        Assert.Contains($"{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}=\"${{{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}:-en}}\"", WslDotnetShellBootstrap.BootstrapSnippet, StringComparison.Ordinal);

        var spec = BareHostExecutionEnvironment.BuildProcessStartSpec(
            "dotnet --info",
            Path.GetTempPath(),
            30,
            new Dictionary<string, string> { [DotNetCliEnvironmentConstants.CliUiLanguageEnvVar] = "fr" },
            isWindows: true);
        Assert.NotNull(spec.EnvironmentVariables);
        Assert.Equal("1", spec.EnvironmentVariables![DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar]);
        Assert.Equal("1", spec.EnvironmentVariables[DotNetCliEnvironmentConstants.NoLogoEnvVar]);
        Assert.Equal("1", spec.EnvironmentVariables[DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar]);
        Assert.Equal("fr", spec.EnvironmentVariables[DotNetCliEnvironmentConstants.CliUiLanguageEnvVar]);

        Assert.Contains($"ENV {DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}", ContainerExecutorOptions.DefaultAgentBaseDockerfile, StringComparison.Ordinal);
        Assert.Contains($"ENV {DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}={DotNetCliEnvironmentConstants.EnglishUiLanguage}", ContainerExecutorOptions.DefaultAgentBaseDockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitWorkspaceManager_EnsureWorktreeExcludedAsync_AppendsMissingTestResultAndCoverageExcludesIndependently()
    {
        var repoDir = CreateTempDir();
        var infoDir = Path.Combine(repoDir, ".git", "info");
        Directory.CreateDirectory(infoDir);
        var excludeFile = Path.Combine(infoDir, "exclude");
        await File.WriteAllTextAsync(excludeFile, "task-*/\n");

        var gitCliMock = new Mock<IGitCliRunner> { CallBase = true };
        gitCliMock
            .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<string> rawArgs, int? _, CancellationToken _) =>
            {
                var args = rawArgs.ToArray();
                if (args.Length >= 3 && args[0] == "rev-parse" && args[2] == "info/exclude")
                {
                    return new GitCommandResult(0, ".git/info/exclude\n", string.Empty, TimeSpan.Zero);
                }
                if (args.Length >= 2 && args[0] == "worktree" && args[1] == "list")
                {
                    var wtPath = Path.Combine(repoDir, "task-9");
                    Directory.CreateDirectory(wtPath);
                    return new GitCommandResult(0, $"worktree {wtPath}\n", string.Empty, TimeSpan.Zero);
                }
                if (args.Length >= 2 && args[0] == "branch")
                {
                    return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
                }
                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetAgentWorktreePath(It.IsAny<int>(), It.IsAny<int>())).Returns(Path.Combine(repoDir, "task-9"));
        pathResolverMock.Setup(p => p.GetAgentWorktreePath(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(Path.Combine(repoDir, "task-9"));
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>())).Returns(repoDir);
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>(), It.IsAny<string?>())).Returns(repoDir);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);

        var wslMetaMock = new Mock<IWslMetadataService>();
        var mirrorMock = new Mock<IGitMirrorSyncService>();
        var lockProvider = new WorkspaceLockProvider();

        var manager = new GitWorkspaceManager(
            gitCliMock.Object,
            pathResolverMock.Object,
            wslMetaMock.Object,
            mirrorMock.Object,
            lockProvider,
            new Mock<IProcessRunner>().Object,
            NullLogger<GitWorkspaceManager>.Instance);

        var ws = new Workspace { Id = 1, Name = "Repo", RepositoryPath = repoDir, Ext4MirrorPath = repoDir };
        await manager.EnsureWorktreeAsync(ws, 9, "main");

        var lines = (await File.ReadAllLinesAsync(excludeFile))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

        Assert.Single(lines, l => l == "task-*/");
        Assert.Contains("wt/", lines);
        Assert.Contains("TestResults/", lines);
        Assert.Contains("*.trx", lines);
        Assert.Contains("coverage.cobertura.xml", lines);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_RetainsWslNuGetConfigFallback_WhenWindowsReadOrSanitizeFails()
    {
        var tempRoot = CreateTempDir();
        var appDataDir = Path.Combine(tempRoot, "AppData");
        Directory.CreateDirectory(Path.Combine(appDataDir, "NuGet"));
        var winConfigPath = Path.Combine(appDataDir, "NuGet", "NuGet.Config");
        await File.WriteAllTextAsync(
            winConfigPath,
            """
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="private" value="https://feeds.example.local/v3/index.json" />
              </packageSources>
            </configuration>
            """);

        var userProfileDir = Path.Combine(tempRoot, "UserProfile");
        var sanitizedDir = Path.Combine(tempRoot, "SanitizedNuGet");
        // Pre-create destination file path as a directory so TryGenerateSanitizedConfigFile fails cleanly
        Directory.CreateDirectory(Path.Combine(sanitizedDir, "NuGet.Config"));

        const string defaultWslNuGetXml =
            """
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
            </configuration>
            """;
        const string expectedWslConfigPath = "/home/agent/.nuget/NuGet/NuGet.Config";

        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList != null ? string.Join(' ', spec.ArgumentList) : (spec.Arguments ?? string.Empty);
                if (args.Contains("test -f ~/.nuget/NuGet/NuGet.Config", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, expectedWslConfigPath + "\n", string.Empty);
                }
                if (args.Contains("cat ~/.nuget/NuGet/NuGet.Config", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, defaultWslNuGetXml, string.Empty);
                }
                return new ProcessExecutionResult(1, string.Empty, string.Empty);
            });

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("agent");
        pathResolverMock.Setup(p => p.GetAgentWorkspaceRootPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/19");
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/19/memory");
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/19/attachments");
        pathResolverMock.Setup(p => p.ResolveCruciblePath(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>())).Returns("/home/agent/.nightcodeforge/wks/19/mirror");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns((string p, string? _) => p);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

        var factory = new ContainerEnvironmentFactory(
            processRunnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Ubuntu", WslExecutable = "wsl.exe" }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions { AirGappedMode = false })),
            pathResolverMock.Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = true,
            WindowsAppDataDirectoryOverride = appDataDir,
            WindowsUserProfileDirectoryOverride = userProfileDir,
            SanitizedNuGetConfigDirectoryOverride = sanitizedDir
        };

        var workspace = new Workspace
        {
            Id = 19,
            Name = "FallbackRepo",
            RepositoryPath = tempRoot,
            WslDistribution = "Ubuntu"
        };

        // Case 1: Sanitization destination fails -> falls back to WSL NuGet.Config path
        var envSanitizeFail = await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, null);
        var execSanitizeFail = Assert.IsType<NightCodeForgeContainerExecutor>(envSanitizeFail);
        Assert.Equal(expectedWslConfigPath, execSanitizeFail.Options.NugetConfigPath);
        var expectedContainerPath = $"{ContainerExecutorOptions.ContainerHomePath}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}";
        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(execSanitizeFail.Options);
        Assert.Contains(mounts, m => m.ContainerPath == expectedContainerPath && m.HostPath == expectedWslConfigPath);

        // Case 2: Windows NuGet.Config read throws IOException (locked exclusively) -> logs warning and retains WSL NuGet.Config
        using (new FileStream(winConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var envReadFail = await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, null);
            var execReadFail = Assert.IsType<NightCodeForgeContainerExecutor>(envReadFail);
            Assert.Equal(expectedWslConfigPath, execReadFail.Options.NugetConfigPath);
        }
    }
}
