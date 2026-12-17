using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerJavaAndroidSdkWiringTests
{
    [Fact]
    public void BuildVolumeMounts_CollapsesNestedReadOnlySdkMountsToParentMount()
    {
        var options = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/wks/2",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths =
            [
                "/usr/lib/jvm/default-java",
                "/usr/lib/jvm/java-21-openjdk-amd64",
                "/usr/lib/jvm",
                "/opt/android-sdk/platform-tools",
                "/opt/android-sdk"
            ]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);

        Assert.Single(mounts, m => m.ContainerPath == "/usr/lib/jvm" && m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/usr/lib/jvm/", StringComparison.Ordinal));
        Assert.Single(mounts, m => m.ContainerPath == "/opt/android-sdk" && m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/opt/android-sdk/", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildVolumeMounts_PreservesSpecificJdkMountWhenParentJvmRootIsAbsent()
    {
        var options = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/wks/2",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths =
            [
                "/usr/lib/jvm/java-21-openjdk-amd64",
                "/etc/java-21-openjdk"
            ]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);

        Assert.Single(mounts, m => m.ContainerPath == "/usr/lib/jvm/java-21-openjdk-amd64" && m.IsReadOnly);
        Assert.Single(mounts, m => m.ContainerPath == "/etc/java-21-openjdk" && m.IsReadOnly);
    }

    [Fact]
    public void ComputePathEnvironmentVariable_IncludesBinForJdkMountPaths()
    {
        var options = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/opt/jdk-21"]
        };

        var path = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(options);
        Assert.Contains("/opt/jdk-21/bin", path.Split(':'));
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_WiresJavaAndAndroidEnvAcrossRunArgsDriftAndShellSession()
    {
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.GetWslUserName()).Returns("julien");

        const string probeOutput = """
            ---ENV---
            ANDROID_HOME=/opt/android-sdk
            ANDROID_SDK_ROOT=/opt/android-sdk
            JAVA_HOME=/usr/lib/jvm/default-java
            DOTNET_ROOT=/usr/lib/dotnet
            ---CMD---
            dotnet=/usr/bin/dotnet=/usr/lib/dotnet/dotnet
            java=/usr/lib/jvm/default-java/bin/java=/usr/lib/jvm/java-21-openjdk-amd64/bin/java
            javac=/usr/lib/jvm/default-java/bin/javac=/usr/lib/jvm/java-21-openjdk-amd64/bin/javac
            adb=/opt/android-sdk/platform-tools/adb=/opt/android-sdk/platform-tools/adb
            sdkmanager=/opt/android-sdk/cmdline-tools/latest/bin/sdkmanager=/opt/android-sdk/cmdline-tools/latest/bin/sdkmanager
            ---DIR---
            /usr/share/dotnet
            /usr/lib/dotnet
            /usr/lib/jvm
            /opt/android-sdk
            /etc/ssl/certs
            /etc/java-21-openjdk
            """;

        var sdkDetails = HostSdkDiscoveryService.ParseDiscoveryOutput(probeOutput);
        var sdkMock = new Mock<IHostSdkDiscoveryService>();
        sdkMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>())).Returns(sdkDetails);
        sdkMock.Setup(s => s.DiscoverSdkMountPaths(It.IsAny<string?>())).Returns(sdkDetails.MountPaths);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

        var factory = new ContainerEnvironmentFactory(
            runnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            Options.Create(new SecurityOptions()),
            pathResolverMock.Object,
            sdkMock.Object,
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = false
        };

        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            SandboxMountTable.ForWorkspace("/tmp/wks-android", isReadOnly: false),
            containerName: "ncf-android-test",
            repositoryPath: "/tmp/wks-android",
            hostWorkspacePath: "/tmp/wks-android",
            mountHostDotnetTools: false,
            mountAcpHostPaths: false);

        var executor = Assert.IsType<NightCodeForgeContainerExecutor>(await factory.CreateContainerEnvironmentAsync(scope));
        Assert.Equal("/usr/lib/jvm/default-java", executor.Options.JavaHomePath);
        Assert.Equal("/opt/android-sdk", executor.Options.AndroidHomePath);

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(executor.Options);
        Assert.Single(mounts, m => m.ContainerPath == "/usr/lib/jvm" && m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/usr/lib/jvm/", StringComparison.Ordinal));
        Assert.Single(mounts, m => m.ContainerPath == "/opt/android-sdk" && m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/opt/android-sdk/", StringComparison.Ordinal));
        Assert.Single(mounts, m => m.ContainerPath == "/etc/java-21-openjdk" && m.IsReadOnly);

        var runArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(executor.Options);
        Assert.Contains("JAVA_HOME=/usr/lib/jvm/default-java", runArgs);
        Assert.Contains("ANDROID_HOME=/opt/android-sdk", runArgs);
        Assert.Contains("ANDROID_SDK_ROOT=/opt/android-sdk", runArgs);

        // Drift detection passes when env matches and flags missing JAVA_HOME / ANDROID_HOME / ANDROID_SDK_ROOT
        var mountsInspect = string.Concat(mounts.Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var matchingEnv = string.Join('\n',
            runArgs.Where((a, idx) => idx > 0 && runArgs[idx - 1] == "-e")
                .Append(string.Empty));

        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(executor.Options, mountsInspect, matchingEnv).Object,
            executor.Options));

        foreach (var missingKey in new[] { "JAVA_HOME=", "ANDROID_HOME=", "ANDROID_SDK_ROOT=" })
        {
            var envWithoutKey = string.Join('\n', matchingEnv.Split('\n').Where(l => !l.StartsWith(missingKey, StringComparison.Ordinal)));
            var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
                CreateDriftRunner(executor.Options, mountsInspect, envWithoutKey).Object,
                executor.Options);
            Assert.NotNull(drift);
            Assert.Contains(missingKey.TrimEnd('='), drift);
        }

        // Shell preamble exports JAVA_HOME, ANDROID_HOME, ANDROID_SDK_ROOT
        var preamble = await CaptureShellPreambleAsync(executor.Options);
        Assert.Contains("export JAVA_HOME='/usr/lib/jvm/default-java'", preamble);
        Assert.Contains("export ANDROID_HOME='/opt/android-sdk'", preamble);
        Assert.Contains("export ANDROID_SDK_ROOT='/opt/android-sdk'", preamble);

        // When MountHostSdks = false, none of the Java/Android env vars are emitted
        executor.Options.MountHostSdks = false;
        var noSdkRunArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(executor.Options);
        Assert.DoesNotContain(noSdkRunArgs, a => a.StartsWith("JAVA_HOME=", StringComparison.Ordinal));
        Assert.DoesNotContain(noSdkRunArgs, a => a.StartsWith("ANDROID_HOME=", StringComparison.Ordinal));
        Assert.DoesNotContain(noSdkRunArgs, a => a.StartsWith("ANDROID_SDK_ROOT=", StringComparison.Ordinal));

        var noSdkPreamble = await CaptureShellPreambleAsync(executor.Options);
        Assert.DoesNotContain("export JAVA_HOME=", noSdkPreamble);
        Assert.DoesNotContain("export ANDROID_HOME=", noSdkPreamble);
        Assert.DoesNotContain("export ANDROID_SDK_ROOT=", noSdkPreamble);
    }

    [Fact]
    public void ComputePathEnvironmentVariable_PrioritizesJavaHomeAndHandlesCustomRootsWithoutDoubleBin()
    {
        var jvmOnlyOptions = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/usr/lib/jvm"],
            JavaHomePath = "/usr/lib/jvm/java-21-openjdk-amd64"
        };
        var jvmOnlyEntries = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(jvmOnlyOptions).Split(':');
        var javaHomeBinIdx = Array.IndexOf(jvmOnlyEntries, "/usr/lib/jvm/java-21-openjdk-amd64/bin");
        var defaultJavaBinIdx = Array.IndexOf(jvmOnlyEntries, "/usr/lib/jvm/default-java/bin");
        Assert.True(javaHomeBinIdx >= 0);
        Assert.True(defaultJavaBinIdx > javaHomeBinIdx);

        var customNamedRoots = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/opt/temurin-21", "/opt/mobile-sdk"],
            JavaHomePath = "/opt/temurin-21",
            AndroidHomePath = "/opt/mobile-sdk"
        };
        var customEntries = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(customNamedRoots).Split(':');
        Assert.Contains("/opt/temurin-21/bin", customEntries);
        Assert.Contains("/opt/mobile-sdk/platform-tools", customEntries);
        Assert.Contains("/opt/mobile-sdk/cmdline-tools/latest/bin", customEntries);

        var trailingBinOptions = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/opt/jdk-21/bin"],
            JavaHomePath = "/opt/jdk-21/bin"
        };
        var trailingBinEntries = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(trailingBinOptions).Split(':');
        Assert.Contains("/opt/jdk-21/bin", trailingBinEntries);
        Assert.DoesNotContain("/opt/jdk-21/bin/bin", trailingBinEntries);
    }

    [Fact]
    public void ResolveJavaAndAndroidHomePath_IgnoreSkippedMultiarchAndRemappedUserDotnetPaths()
    {
        var customImageMultiarch = new ContainerExecutorOptions
        {
            ContainerImage = "eclipse-temurin:21-jdk",
            MountHostSdks = true,
            SdkMountPaths = ["/usr/lib/x86_64-linux-gnu"],
            JavaHomePath = "/usr/lib/x86_64-linux-gnu/jdk",
            AndroidHomePath = "/usr/lib/x86_64-linux-gnu/android"
        };
        Assert.Null(ContainerMountAndDriftBuilder.ResolveJavaHomePath(customImageMultiarch));
        Assert.Null(ContainerMountAndDriftBuilder.ResolveAndroidHomePath(customImageMultiarch));

        var remappedDotnet = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/home/user/.dotnet"],
            JavaHomePath = "/home/user/.dotnet/jdk",
            AndroidHomePath = "/home/user/.dotnet/android"
        };
        Assert.Null(ContainerMountAndDriftBuilder.ResolveJavaHomePath(remappedDotnet));
        Assert.Null(ContainerMountAndDriftBuilder.ResolveAndroidHomePath(remappedDotnet));
    }

    [Fact]
    public void BuildVolumeMounts_DoesNotCollapseChildSdkMountWhenParentDestinationAlreadyMounted()
    {
        var options = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/other-workspace",
            ContainerWorkspacePath = "/opt/android-sdk",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths =
            [
                "/opt/android-sdk",
                "/opt/android-sdk/platform-tools"
            ]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);

        Assert.Single(mounts, m => m.ContainerPath == "/opt/android-sdk" && m.HostPath == "/tmp/other-workspace");
        Assert.Single(mounts, m => m.ContainerPath == "/opt/android-sdk/platform-tools" && m.IsReadOnly);
    }

    [Fact]
    public async Task DetectContainerDrift_FlagsStaleSdkEnvVarsOnManagedImageOnly()
    {
        var managedOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-managed-stale-env",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/wks-stale",
            MountPackageCaches = false,
            MountHostSdks = false,
            JavaHomePath = "/usr/lib/jvm/default-java",
            AndroidHomePath = "/opt/android-sdk"
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(managedOptions);
        var mountsOut = string.Concat(mounts.Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        foreach (var (envVarName, envValue) in new[]
        {
            ("JAVA_HOME", "/usr/lib/jvm/default-java"),
            ("ANDROID_HOME", "/opt/android-sdk"),
            ("ANDROID_SDK_ROOT", "/opt/android-sdk"),
            ("RUSTUP_HOME", "/home/user/.rustup")
        })
        {
            var staleRunner = CreateDriftRunner(managedOptions, mountsOut, $"DOTNET_ROOT=/usr/share/dotnet\n{envVarName}={envValue}\n");
            var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleRunner.Object, managedOptions);
            Assert.NotNull(drift);
            Assert.Contains($"stale {envVarName}='{envValue}'", drift);
            Assert.Equal(drift, ContainerMountAndDriftBuilder.DetectContainerDrift(staleRunner.Object, managedOptions));
        }

        // Custom images may bake JAVA_HOME/ANDROID_HOME into the image itself and must not trigger drift.
        var customImageOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-custom-temurin",
            ContainerImage = "eclipse-temurin:21-jdk",
            HostWorkspacePath = "/tmp/wks-custom",
            MountPackageCaches = false,
            MountHostSdks = false
        };
        var customMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(customImageOptions);
        var customMountsOut = string.Concat(customMounts.Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var customRunner = CreateDriftRunner(
            customImageOptions,
            customMountsOut,
            "JAVA_HOME=/opt/java/openjdk\nANDROID_HOME=/opt/android-sdk\nANDROID_SDK_ROOT=/opt/android-sdk\n");
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(customRunner.Object, customImageOptions));
        Assert.Null(ContainerMountAndDriftBuilder.DetectContainerDrift(customRunner.Object, customImageOptions));
    }

    [Fact]
    public async Task WriteEnvironmentPreambleAsync_AndBuildFramedCommand_KeepBaseJavaAndAndroidExportsAndScopeOverridesInSubshell()
    {
        var options = new ContainerExecutorOptions
        {
            MountHostSdks = true,
            SdkMountPaths = ["/usr/lib/jvm", "/opt/android-sdk"],
            JavaHomePath = "/usr/lib/jvm/default-java",
            AndroidHomePath = "/opt/android-sdk"
        };

        var overrides = new Dictionary<string, string>
        {
            ["JAVA_HOME"] = "/opt/custom-jdk",
            ["ANDROID_HOME"] = "/opt/custom-android"
        };

        var preamble = await CaptureShellPreambleAsync(options);

        Assert.Contains("export JAVA_HOME='/usr/lib/jvm/default-java'", preamble);
        Assert.Contains("export ANDROID_HOME='/opt/android-sdk'", preamble);
        Assert.Contains("export ANDROID_SDK_ROOT='/opt/android-sdk'", preamble);

        var framed = PersistentContainerShellSession.BuildFramedCommand(
            "/workspace",
            "env",
            overrides,
            isRestrictedReadOnly: false,
            NullLogger.Instance);
        Assert.Contains("export JAVA_HOME='/opt/custom-jdk'", framed);
        Assert.Contains("export ANDROID_HOME='/opt/custom-android'", framed);
        Assert.DoesNotContain("ANDROID_SDK_ROOT", framed);
    }

    private static Mock<IProcessRunner> CreateDriftRunner(ContainerExecutorOptions options, string mountsOut, string envOut)
    {
        var runner = new Mock<IProcessRunner>();
        void SetupInspect(string formatToken, string output)
        {
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(formatToken)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
            runner.Setup(r => r.Run(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(formatToken))))
                .Returns(new ProcessExecutionResult(0, output, string.Empty));
        }

        SetupInspect("{{.Config.Image}}", options.ContainerImage ?? ContainerExecutorOptions.DefaultAgentBaseImage);
        SetupInspect("{{.Image}}", "sha256:testimageid");
        SetupInspect("{{.Id}}", "sha256:testimageid");
        SetupInspect("{{.Config.User}}", options.UserUidGid ?? string.Empty);
        SetupInspect("{{range .Mounts}}{{.Destination}}={{.Source}}={{.RW}};{{end}}", mountsOut);
        SetupInspect("{{.HostConfig.ReadonlyRootfs}}", "false");
        SetupInspect("{{.HostConfig.NetworkMode}}", "bridge");
        SetupInspect("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
        SetupInspect("{{range .Config.Env}}{{.}}\n{{end}}", envOut);
        return runner;
    }

    private static async Task<string> CaptureShellPreambleAsync(
        ContainerExecutorOptions options)
    {
        var memoryStream = new MemoryStream();
        var writer = new StreamWriter(memoryStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var sessionMock = new Mock<IProcessStreamSession>();
        sessionMock.SetupGet(s => s.StandardInput).Returns(writer);
        sessionMock.SetupGet(s => s.StandardOutput).Returns(new StreamReader(new MemoryStream()));

        var shellRunnerMock = new Mock<IProcessRunner>();
        shellRunnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(sessionMock.Object);

        var shell = new PersistentContainerShellSession(
            options,
            shellRunnerMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger.Instance);
        shell.Start();
        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();

        return Encoding.UTF8.GetString(memoryStream.ToArray());
    }
}
