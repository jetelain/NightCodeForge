namespace NightCodeForge.Installer.Tests;

using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class EnvironmentProvisionerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task ProbeAsync_Windows_StripsNullCharsAndDetectsDistroAndToolchain()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "dotnet" && joined == "--list-sdks")
                {
                    return new ProcessExecutionResult(0, "10.0.403 [C:\\Program Files\\dotnet\\sdk]", string.Empty);
                }

                if (req.FileName == "git")
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == "rg")
                {
                    return new ProcessExecutionResult(1, string.Empty, "not found");
                }

                if (req.FileName == "wsl.exe" && joined == "--status")
                {
                    return new ProcessExecutionResult(0, "D\0e\0f\0a\0u\0l\0t\0 \0V\0e\0r\0s\0i\0o\0n\0:\0 \02\0", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined == "-l -q")
                {
                    return new ProcessExecutionResult(0, "U\0b\0u\0n\0t\0u\0-\02\04\0.\00\04\0\r\n", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined.Contains("bash -lc", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=1\nRG=1\n", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync("Ubuntu");

        Assert.True(probe.WslInstalled);
        Assert.True(probe.WslDistroInstalled);
        Assert.Equal("Ubuntu-24.04", probe.ResolvedWslDistroName);
        Assert.True(probe.HostDotNet10Installed);
        Assert.True(probe.HostGitInstalled);
        Assert.True(probe.WslDotNet10Installed);
        Assert.True(probe.WslDockerInstalled);
        Assert.True(probe.WslRipgrepInstalled);
    }

    [Fact]
    public async Task ProvisionAsync_WindowsWslInstallReturns3010_ShortCircuitsWithRebootRequired()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var elevatedWslInstallCalled = false;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "wsl.exe" && joined == "--status")
                {
                    return new ProcessExecutionResult(1, string.Empty, "WSL not installed");
                }

                if (req.FileName == "wsl.exe" && joined == "--list --verbose")
                {
                    return new ProcessExecutionResult(1, string.Empty, "WSL not installed");
                }

                if (req.FileName == "wsl.exe" && joined == "--install --no-launch" && req.RunAsAdmin)
                {
                    elevatedWslInstallCalled = true;
                    return new ProcessExecutionResult(InstallerConstants.ExitCodeRebootRequired, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(1, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: "Ubuntu",
            ProvisionWsl: true,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: true,
            SkipDocker: false));

        Assert.True(elevatedWslInstallCalled);
        Assert.Equal(ProvisioningStatus.RebootRequired, report.OverallStatus);
        Assert.Contains(report.Steps, s => s.Status == ProvisioningStatus.RebootRequired);
        runner.Verify(
            r => r.RunAsync(
                It.Is<ProcessRunRequest>(q => q.FileName == "winget"),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProvisionAsync_WindowsHostDotNet_FallsBackToDotNetInstallScriptWhenWingetFails()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var psFallbackCalled = false;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "dotnet" && joined == "--list-sdks")
                {
                    return new ProcessExecutionResult(0, psFallbackCalled ? "10.0.403" : "8.0.400", string.Empty);
                }

                if (req.FileName == "winget")
                {
                    return new ProcessExecutionResult(1, string.Empty, "winget failed");
                }

                if (req.FileName == "powershell.exe" && joined.Contains("dotnet-install.ps1", StringComparison.Ordinal))
                {
                    psFallbackCalled = true;
                    return new ProcessExecutionResult(0, "Installed .NET 10", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: "Ubuntu",
            ProvisionWsl: false,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: false,
            SkipDocker: true));

        Assert.True(psFallbackCalled);
        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains(report.Steps, s => s.StepName == ProvisioningStepNames.HostDotNet && s.Status == ProvisioningStatus.Completed);
    }

    [Fact]
    public void BuildLinuxToolchainScript_ContainsRequiredPackagesSystemdAndProfile()
    {
        var wslScript = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: true, skipDocker: false);

        Assert.Contains("dotnet-sdk-10.0", wslScript, StringComparison.Ordinal);
        Assert.Contains("/etc/profile.d/dotnet.sh", wslScript, StringComparison.Ordinal);
        Assert.Contains("ripgrep", wslScript, StringComparison.Ordinal);
        Assert.Contains("libicu-dev", wslScript, StringComparison.Ordinal);
        Assert.Contains("locales", wslScript, StringComparison.Ordinal);
        Assert.Contains("docker.io", wslScript, StringComparison.Ordinal);
        Assert.Contains("systemd=true", wslScript, StringComparison.Ordinal);
        Assert.Contains("/etc/wsl.conf", wslScript, StringComparison.Ordinal);
        Assert.Contains("usermod -aG docker", wslScript, StringComparison.Ordinal);
        Assert.DoesNotContain("safe.directory '*'", wslScript, StringComparison.Ordinal);

        var nativeLinuxNoDocker = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: false, skipDocker: true);
        Assert.DoesNotContain("/etc/wsl.conf", nativeLinuxNoDocker, StringComparison.Ordinal);
        Assert.DoesNotContain("docker.io", nativeLinuxNoDocker, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_MacOs_DetectsColimaDockerRuntime()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.MacOS, InstallerConstants.RuntimeOsxArm64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == "dotnet")
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == "docker")
                {
                    return new ProcessExecutionResult(1, string.Empty, "cannot connect");
                }

                if (req.FileName == "colima")
                {
                    return new ProcessExecutionResult(0, "colima is running", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, "ok", string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync("Ubuntu");

        Assert.True(probe.HostDockerAvailable);
        Assert.True(probe.HostDotNet10Installed);
        Assert.True(probe.HostGitInstalled);
        Assert.True(probe.HostRipgrepInstalled);
    }

    [Fact]
    public async Task ProbeAsync_Windows_DoesNotFalselyDetectWslWhenErrorContainsVersionWord()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "wsl.exe" && joined == "--status")
                {
                    return new ProcessExecutionResult(1, string.Empty, "Windows Subsystem for Linux is not installed.");
                }

                if (req.FileName == "wsl.exe" && joined == "--list --verbose")
                {
                    return new ProcessExecutionResult(1, string.Empty, "Usage: wsl.exe --version");
                }

                return new ProcessExecutionResult(1, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync("Ubuntu");

        Assert.False(probe.WslInstalled);
        Assert.False(probe.WslDistroInstalled);
    }

    [Fact]
    public void StripNullCharacters_RemovesNullsUtf16BomAndReplacementChars()
    {
        var raw = "\uFEFF\uFFFD" + "U\0b\0u\0n\0t\0u\0\r\n";
        var cleaned = EnvironmentProvisioner.StripNullCharacters(raw);
        Assert.Equal("Ubuntu\r\n", cleaned);
    }

    [Fact]
    public void BuildLinuxToolchainScript_UsesOsReleaseVersionIdSafeDotNetRootAndUpdatesSystemdFalse()
    {
        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: true, skipDocker: false);

        Assert.Contains("/etc/os-release", script, StringComparison.Ordinal);
        Assert.Contains("${DISTRO_ID}/${DISTRO_VERSION}/packages-microsoft-prod.deb", script, StringComparison.Ordinal);
        Assert.DoesNotContain("packages.microsoft.com/config/ubuntu/${UBUNTU_CODENAME}", script, StringComparison.Ordinal);
        Assert.Contains("${DOTNET_ROOT:+:$DOTNET_ROOT}", script, StringComparison.Ordinal);
        Assert.Contains("$HOME/.dotnet", script, StringComparison.Ordinal);
        Assert.Contains("in_boot && $0 ~ /^[[:space:]]*systemd[[:space:]]*=/", script, StringComparison.Ordinal);
        Assert.Contains("print \"systemd=true\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_MacOs_RespectsSkipDockerAndInstallsMissingToolsViaBrew()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.MacOS, InstallerConstants.RuntimeOsxArm64, _workspace.RootPath);
        platform.Setup(p => p.IsCommandOnPath("brew")).Returns(true);

        var brewInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == "dotnet")
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == "brew" && req.Arguments.Count >= 2 && req.Arguments[0] == "install")
                {
                    brewInstalled.Add(req.Arguments[1]);
                    return new ProcessExecutionResult(0, "installed", string.Empty);
                }

                if (req.FileName == "git")
                {
                    return brewInstalled.Contains("git")
                        ? new ProcessExecutionResult(0, "git 2.47", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "missing");
                }

                if (req.FileName == "rg")
                {
                    return brewInstalled.Contains("ripgrep")
                        ? new ProcessExecutionResult(0, "ripgrep 14", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "missing");
                }

                // Docker runtime is absent/stopped on macOS.
                return new ProcessExecutionResult(1, string.Empty, "docker unavailable");
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: "Ubuntu",
            ProvisionWsl: false,
            ProvisionHostDotNet: false,
            ProvisionLinuxOrWslToolchain: true,
            SkipDocker: true));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains("ripgrep", brewInstalled);
        Assert.Contains("git", brewInstalled);
    }

    [Fact]
    public async Task ProvisionAsync_Linux_RunsSudoForNonRootAndBashForRoot()
    {
        var runner = new Mock<IProcessRunner>();
        var executedCommands = new List<(string FileName, IReadOnlyList<string> Args)>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                executedCommands.Add((req.FileName, req.Arguments));
                if (req.FileName is InstallerConstants.GitExecutable or InstallerConstants.RipgrepExecutable or InstallerConstants.DockerExecutable)
                {
                    return new ProcessExecutionResult(1, string.Empty, "missing");
                }

                return new ProcessExecutionResult(0, "ok", string.Empty);
            });

        var nonRootPlatform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, InstallerConstants.RuntimeLinuxX64, _workspace.RootPath);
        nonRootPlatform.Setup(p => p.GetEnvironmentVariable("USER")).Returns("devuser");
        var nonRootSut = new EnvironmentProvisioner(nonRootPlatform.Object, runner.Object);
        var nonRootReport = await nonRootSut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, false, true, SkipDocker: false));
        Assert.Equal(ProvisioningStatus.Completed, nonRootReport.OverallStatus);
        Assert.Contains(executedCommands, c =>
            c.FileName == InstallerConstants.SudoExecutable &&
            c.Args.Count >= 2 &&
            c.Args[0] == "-n" &&
            c.Args[1] == InstallerConstants.ShExecutable);

        executedCommands.Clear();
        nonRootPlatform.Setup(p => p.GetEnvironmentVariable(InstallerConstants.EnvDisplayUnix)).Returns(":0");
        nonRootPlatform.Setup(p => p.IsCommandOnPath(InstallerConstants.PkexecExecutable)).Returns(true);
        var guiReport = await nonRootSut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, false, true, SkipDocker: false));
        Assert.Equal(ProvisioningStatus.Completed, guiReport.OverallStatus);
        Assert.Contains(executedCommands, c =>
            c.FileName == InstallerConstants.PkexecExecutable &&
            c.Args.Count >= 1 &&
            c.Args[0] == InstallerConstants.ShExecutable);

        executedCommands.Clear();
        var rootPlatform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, InstallerConstants.RuntimeLinuxX64, _workspace.RootPath);
        rootPlatform.Setup(p => p.GetEnvironmentVariable("USER")).Returns("root");
        var rootSut = new EnvironmentProvisioner(rootPlatform.Object, runner.Object);
        var rootReport = await rootSut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, false, true, SkipDocker: false));
        Assert.Equal(ProvisioningStatus.Completed, rootReport.OverallStatus);
        Assert.Contains(executedCommands, c => c.FileName == InstallerConstants.ShExecutable);
        Assert.DoesNotContain(executedCommands, c => c.FileName == "sudo");
    }

    [Fact]
    public async Task ProvisionAsync_WindowsHostDotNet_FallbackScriptPersistsLocalAppDataDotNetToUserPath()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        string? capturedPowerShellCommand = null;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == "dotnet")
                {
                    return new ProcessExecutionResult(0, capturedPowerShellCommand is null ? "8.0.400" : "10.0.100", string.Empty);
                }

                if (req.FileName == "winget")
                {
                    return new ProcessExecutionResult(1, string.Empty, "winget failed");
                }

                if (req.FileName == "powershell.exe")
                {
                    capturedPowerShellCommand = string.Join(' ', req.Arguments);
                    return new ProcessExecutionResult(0, "ok", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.NotNull(capturedPowerShellCommand);
        Assert.Contains(@"Microsoft\dotnet", capturedPowerShellCommand, StringComparison.Ordinal);
        Assert.Contains("SetEnvironmentVariable('Path'", capturedPowerShellCommand, StringComparison.Ordinal);
        Assert.Contains("SecurityProtocolType]::Tls12", capturedPowerShellCommand, StringComparison.Ordinal);
        platform.Verify(p => p.RefreshProcessPath(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ProvisionAsync_WindowsHostDotNet_FallbackFailsWhenSdkStillMissingAfterExitZero()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "8.0.400", string.Empty);
                }

                if (req.FileName == InstallerConstants.WingetExecutable)
                {
                    return new ProcessExecutionResult(1, string.Empty, "winget failed");
                }

                if (req.FileName == InstallerConstants.PowerShellExecutable)
                {
                    return new ProcessExecutionResult(0, "ok", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true));

        Assert.Equal(ProvisioningStatus.Failed, report.OverallStatus);
        var dotNetStep = report.Steps.Single(s => s.StepName == ProvisioningStepNames.HostDotNet);
        Assert.Equal(ProvisioningStatus.Failed, dotNetStep.Status);
        Assert.Contains("not detected on PATH", dotNetStep.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WslDockerVerifyCommand_RequiresNonRootDockerInfoAndGatesSystemdOnNativeDockerEngine()
    {
        const string cmd = EnvironmentProvisioner.WslDockerVerifyCommand;
        Assert.Contains("[ \"$(id -u)\" -ne 0 ] && docker info >/dev/null 2>&1", cmd, StringComparison.Ordinal);
        Assert.Contains("/mnt/wsl/docker-desktop*", cmd, StringComparison.Ordinal);
        Assert.Contains("IS_NATIVE_DOCKER", cmd, StringComparison.Ordinal);
        Assert.Contains("[ \"$IS_NATIVE_DOCKER\" -eq 0 ] || { [ -d /run/systemd/system ] && systemctl is-active --quiet docker; }", cmd, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_ReportsPerItemProgressForVerifiedInstalledAndSkippedSteps()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var wslToolchainRan = false;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == "dotnet" && joined == "--list-sdks")
                {
                    return new ProcessExecutionResult(0, "10.0.403 [C:\\Program Files\\dotnet\\sdk]", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined == "--status")
                {
                    return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined == "-l -q")
                {
                    return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined.Contains("bash -lc", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, wslToolchainRan ? "DOTNET=1\nDOCKER=0\nRG=1\n" : "DOTNET=0\nDOCKER=0\nRG=0\n", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined.Contains("wslpath", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                }

                if (req.FileName == "wsl.exe" && joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal))
                {
                    wslToolchainRan = true;
                    return new ProcessExecutionResult(0, "ok", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var itemEvents = new List<InstallerProgressEvent>();
        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(
            new ProvisioningOptions(
                WslDistroName: "Ubuntu",
                ProvisionWsl: true,
                ProvisionHostDotNet: true,
                ProvisionLinuxOrWslToolchain: true,
                SkipDocker: true),
            new SynchronousProgress<InstallerProgressEvent>(e =>
            {
                if (!string.IsNullOrWhiteSpace(e.ItemKey) && e.ItemStatus.HasValue)
                {
                    itemEvents.Add(e);
                }
            }));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.Wsl2 && e.ItemStatus == ProvisioningStatus.Verified);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.Wsl2Distro && e.ItemStatus == ProvisioningStatus.Verified);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.HostDotNet && e.ItemStatus == ProvisioningStatus.Verified);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.SubsystemToolchain && e.ItemStatus == ProvisioningStatus.InProgress);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.SubsystemToolchain && e.ItemStatus == ProvisioningStatus.Completed);
        Assert.Contains(itemEvents, e => e.ItemKey == ProvisioningStepNames.DockerEngine && e.ItemStatus == ProvisioningStatus.Skipped);
    }

    [Fact]
    public async Task ProvisionAsync_Linux_HostDotNetOnlyWithSkipDockerFalse_SkipsDockerAndExcludesDockerFromScript()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, InstallerConstants.RuntimeLinuxX64, _workspace.RootPath);
        platform.Setup(p => p.GetEnvironmentVariable(InstallerConstants.EnvUserUnix)).Returns(InstallerConstants.RootUserUnix);

        string? capturedScript = null;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(1, string.Empty, "not installed");
                }

                if (req.FileName == InstallerConstants.ShExecutable && req.Arguments.Count > 0 && File.Exists(req.Arguments[0]))
                {
                    capturedScript = File.ReadAllText(req.Arguments[0]);
                    return new ProcessExecutionResult(0, "ok", string.Empty);
                }

                return new ProcessExecutionResult(0, "ok", string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: InstallerConstants.DefaultWslDistro,
            ProvisionWsl: false,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: false,
            SkipDocker: false));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains(report.Steps, s => s.StepName == ProvisioningStepNames.DockerEngine && s.Status == ProvisioningStatus.Skipped);
        Assert.NotNull(capturedScript);
        Assert.Contains("dotnet-sdk-10.0", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("docker.io", capturedScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_MacOs_ReportsMonotonicProgressPercentages()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.MacOS, InstallerConstants.RuntimeOsxArm64, _workspace.RootPath);
        platform.Setup(p => p.IsCommandOnPath(InstallerConstants.BrewExecutable)).Returns(true);

        var gitInstalled = false;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.BrewExecutable && req.Arguments.Count >= 2 && req.Arguments[1] == InstallerConstants.GitExecutable)
                {
                    gitInstalled = true;
                    return new ProcessExecutionResult(0, "installed git", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return gitInstalled
                        ? new ProcessExecutionResult(0, "git 2.47", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "missing");
                }

                if (req.FileName == InstallerConstants.RipgrepExecutable)
                {
                    return new ProcessExecutionResult(0, "rg 14", string.Empty);
                }

                if (req.FileName == InstallerConstants.DockerExecutable)
                {
                    return new ProcessExecutionResult(0, "Docker running", string.Empty);
                }

                return new ProcessExecutionResult(0, "ok", string.Empty);
            });

        var percentages = new List<double>();
        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(
            new ProvisioningOptions(
                WslDistroName: InstallerConstants.DefaultWslDistro,
                ProvisionWsl: false,
                ProvisionHostDotNet: true,
                ProvisionLinuxOrWslToolchain: true,
                SkipDocker: false),
            new SynchronousProgress<InstallerProgressEvent>(e =>
            {
                if (e.ProgressPercent.HasValue)
                {
                    percentages.Add(e.ProgressPercent.Value);
                }
            }));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.True(percentages.Count >= 4);
        for (var i = 1; i < percentages.Count; i++)
        {
            Assert.True(percentages[i] >= percentages[i - 1], $"Progress went backwards: {percentages[i - 1]} -> {percentages[i]}");
        }
    }

    [Theory]
    [InlineData("Julien", "julien")]
    [InlineData("John.Doe@Corp", "johndoecorp")]
    [InlineData("123admin", "admin")]
    [InlineData("", "ncf")]
    [InlineData("   ", "ncf")]
    [InlineData("root", "ncf")]
    [InlineData("nobody", "ncf")]
    [InlineData("a_very_long_windows_username_exceeding_32_characters", "a_very_long_windows_username_exc")]
    public void SanitizeWslUserName_NormalizesAndFallsBackForInvalidOrReservedInputs(string raw, string expected)
    {
        Assert.Equal(expected, EnvironmentProvisioner.SanitizeWslUserName(raw));
    }

    [Fact]
    public void BuildLinuxToolchainScript_WslProvisionsDefaultNonRootUserAndSystemdWithoutMaskingErrors()
    {
        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: true, skipDocker: false, "Julien");

        Assert.Contains("DEFAULT_WSL_USER=\"julien\"", script, StringComparison.Ordinal);
        Assert.Contains("if id -u \"$DEFAULT_WSL_USER\" >/dev/null 2>&1; then", script, StringComparison.Ordinal);
        Assert.Contains($"DEFAULT_WSL_USER=\"{InstallerConstants.FallbackWslUserName}\"", script, StringComparison.Ordinal);
        Assert.Contains("useradd -m -s /bin/bash \"$DEFAULT_WSL_USER\"", script, StringComparison.Ordinal);
        Assert.Contains("[user]\\ndefault=%s", script, StringComparison.Ordinal);
        Assert.Contains("val != \"root\"", script, StringComparison.Ordinal);
        Assert.Contains("in_user", script, StringComparison.Ordinal);
        Assert.Contains("in_boot", script, StringComparison.Ordinal);
        Assert.Contains("[Tt][Rr][Uu][Ee]", script, StringComparison.Ordinal);
        Assert.Contains("gsub(/\\r$/, \"\")", script, StringComparison.Ordinal);
        Assert.Contains("chmod 644 /etc/wsl.conf", script, StringComparison.Ordinal);
        Assert.Contains("if getent group docker >/dev/null 2>&1; then", script, StringComparison.Ordinal);
        Assert.Contains("usermod -aG docker \"$u\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("usermod -aG docker \"$u\" || true", script, StringComparison.Ordinal);
        Assert.DoesNotContain("service docker start >/dev/null 2>&1 || true", script, StringComparison.Ordinal);
        Assert.Contains(InstallerConstants.WslRestartRequiredMarker, script, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildNativeLinuxMultiDistroScript_UsesPosixShWithoutBashismsAndIncludesDotNetFallbacks()
    {
        var script = EnvironmentProvisioner.BuildNativeLinuxMultiDistroScript(skipDocker: false, installDotNet: true);

        Assert.StartsWith("#!/usr/bin/env sh\n", script, StringComparison.Ordinal);
        Assert.Contains("set -eu\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("set -euo pipefail", script, StringComparison.Ordinal);
        Assert.DoesNotContain("#!/usr/bin/env bash", script, StringComparison.Ordinal);
        Assert.DoesNotContain("[[ ", script, StringComparison.Ordinal);
        Assert.Contains("packages-microsoft-prod.deb", script, StringComparison.Ordinal);
        Assert.Contains("[ -f /etc/os-release ] && . /etc/os-release 2>/dev/null", script, StringComparison.Ordinal);
        Assert.Contains($"DISTRO_VERSION=\"{InstallerConstants.DefaultUbuntuFallbackVersion}\"", script, StringComparison.Ordinal);
        Assert.Contains("install_dotnet_via_script", script, StringComparison.Ordinal);
        Assert.Contains(InstallerConstants.DotNetInstallUnixScriptUrl, script, StringComparison.Ordinal);
        Assert.Contains("if bash \"$DOTNET_SCRIPT_TMP\" --channel", script, StringComparison.Ordinal);
        Assert.Contains("if sh \"$DOTNET_SCRIPT_TMP\" --channel", script, StringComparison.Ordinal);
        Assert.Contains("zypper --non-interactive install dotnet-sdk-10.0", script, StringComparison.Ordinal);
        Assert.Contains("apk add --no-cache dotnet10-sdk", script, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildLinuxToolchainScript_NativeLinuxDoesNotTouchWslConfOrMaskDockerErrors()
    {
        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: false, skipDocker: false, "Julien");

        Assert.DoesNotContain("/etc/wsl.conf", script, StringComparison.Ordinal);
        Assert.DoesNotContain("useradd -m", script, StringComparison.Ordinal);
        Assert.DoesNotContain(InstallerConstants.WslRestartRequiredMarker, script, StringComparison.Ordinal);
        Assert.DoesNotContain("service docker start >/dev/null 2>&1 || true", script, StringComparison.Ordinal);
        Assert.DoesNotContain("usermod -aG docker \"$u\" || true", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_TerminatesWslAndVerifiesDockerAsDefaultNonRootUser()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        platform.Setup(p => p.GetEnvironmentVariable(InstallerConstants.EnvUsernameWindows)).Returns("DevUser");

        var terminated = false;
        var verifiedAsNonRoot = false;
        var wslExecutions = new List<string>();
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    wslExecutions.Add(joined);
                    if (joined == "--status")
                    {
                        return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    }

                    if (joined == "-l -q")
                    {
                        return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                    }

                    if (joined.Contains("DOTNET=", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, terminated ? "DOTNET=1\nDOCKER=1\nRG=1\n" : "DOTNET=0\nDOCKER=0\nRG=0\n", string.Empty);
                    }

                    if (joined.Contains("wslpath", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                    }

                    if (joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, InstallerConstants.WslRestartRequiredMarker + "\n", string.Empty);
                    }

                    if (joined == "--terminate Ubuntu")
                    {
                        terminated = true;
                        return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    }

                    if (joined.Contains("DOCKER_READY=1", StringComparison.Ordinal))
                    {
                        Assert.DoesNotContain("-u root", joined, StringComparison.Ordinal);
                        Assert.Contains("[ \"$(id -u)\" -ne 0 ]", joined, StringComparison.Ordinal);
                        Assert.True(terminated);
                        verifiedAsNonRoot = true;
                        return new ProcessExecutionResult(0, "DOCKER_READY=1\n", string.Empty);
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(
            platform.Object,
            runner.Object,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(10));
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: "Ubuntu",
            ProvisionWsl: true,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: true,
            SkipDocker: false,
            ProvisionHostGit: true));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.True(terminated);
        Assert.True(verifiedAsNonRoot);
        Assert.Contains("--terminate Ubuntu", wslExecutions);
        Assert.Contains(report.Steps, s => s.StepName == ProvisioningStepNames.DockerEngine && s.Status == ProvisioningStatus.Completed);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_SurfacesDockerFailureAfterWslTerminate()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                    if (joined.Contains("DOTNET=", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=0\nRG=1\n", string.Empty);
                    if (joined.Contains("wslpath", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                    if (joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal)) return new ProcessExecutionResult(0, InstallerConstants.WslRestartRequiredMarker, string.Empty);
                    if (joined == "--terminate Ubuntu") return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    if (joined.Contains("DOCKER_READY=1", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(1, "DOCKER_READY=0\nSYSTEMD=inactive\nUSER=ncf\n", "permission denied");
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(
            platform.Object,
            runner.Object,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(10));
        var report = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: false, ProvisionHostGit: true));

        Assert.Equal(ProvisioningStatus.Failed, report.OverallStatus);
        var dockerStep = report.Steps.Single(s => s.StepName == ProvisioningStepNames.DockerEngine);
        Assert.Equal(ProvisioningStatus.Failed, dockerStep.Status);
        Assert.Contains("SYSTEMD=inactive", dockerStep.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_Windows_DetectsGitFromStandardInstallPathFallback()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var fallbackGitDir = Path.Combine(platform.Object.LocalApplicationDataDirectory, "Programs", "Git", "cmd");
        Directory.CreateDirectory(fallbackGitDir);
        var fallbackGitExe = Path.Combine(fallbackGitDir, "git.exe");
        await File.WriteAllTextAsync(fallbackGitExe, "git");

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(1, string.Empty, "not on path");
                }

                if (string.Equals(req.FileName, fallbackGitExe, StringComparison.OrdinalIgnoreCase))
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0.windows.1", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable && string.Join(' ', req.Arguments) == "--status")
                {
                    return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable && string.Join(' ', req.Arguments) == "-l -q")
                {
                    return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                }

                return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=1\nRG=1\n", string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync("Ubuntu");

        Assert.True(probe.HostGitInstalled);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_InstallsMissingGitViaWingetAndSurfacesManualUrlOnFailure()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var gitInstalled = false;
        var wingetSucceeds = true;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.WingetExecutable && joined.Contains(InstallerConstants.WingetGitPackageId, StringComparison.Ordinal))
                {
                    if (wingetSucceeds)
                    {
                        gitInstalled = true;
                        return new ProcessExecutionResult(0, "Successfully installed", string.Empty);
                    }

                    return new ProcessExecutionResult(1, string.Empty, "winget unavailable");
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return gitInstalled
                        ? new ProcessExecutionResult(0, "git version 2.47.0.windows.1", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "not found");
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var successReport = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true, ProvisionHostGit: true));

        Assert.Equal(ProvisioningStatus.Completed, successReport.OverallStatus);
        Assert.Contains(successReport.Steps, s => s.StepName == ProvisioningStepNames.Git && s.Status == ProvisioningStatus.Completed);
        platform.Verify(p => p.RefreshProcessPath(), Times.AtLeastOnce);

        // Failure case when winget is unavailable
        gitInstalled = false;
        wingetSucceeds = false;
        var failureReport = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true, ProvisionHostGit: true));

        Assert.Equal(ProvisioningStatus.Failed, failureReport.OverallStatus);
        var gitFailure = failureReport.Steps.Single(s => s.StepName == ProvisioningStepNames.Git);
        Assert.Equal(ProvisioningStatus.Failed, gitFailure.Status);
        Assert.Contains(InstallerConstants.GitForWindowsDownloadUrl, gitFailure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_SkipDockerWslRestartWarnsWhenReentryFails()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var terminated = false;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                    if (joined.Contains("DOTNET=", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "DOTNET=0\nDOCKER=0\nRG=0\n", string.Empty);
                    if (joined.Contains("wslpath", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                    if (joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal)) return new ProcessExecutionResult(0, InstallerConstants.WslRestartRequiredMarker + "\n", string.Empty);
                    if (joined == "--terminate Ubuntu")
                    {
                        terminated = true;
                        return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    }

                    if (joined == "-d Ubuntu --exec id -un")
                    {
                        return new ProcessExecutionResult(1, string.Empty, "reentry error");
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var events = new List<InstallerProgressEvent>();
        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(
            new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: true, ProvisionHostGit: true),
            new SynchronousProgress<InstallerProgressEvent>(e => events.Add(e)));

        Assert.True(terminated);
        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains(events, e =>
            e.Level == InstallerLogLevel.Warning &&
            e.Message.Contains("Failed to re-enter WSL2 distribution 'Ubuntu'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProvisionAsync_Windows_AddsFallbackGitDirectoryToUserPathAfterWingetAndWhenPreinstalled()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var fallbackGitDir = Path.Combine(platform.Object.LocalApplicationDataDirectory, "Programs", "Git", "cmd");
        Directory.CreateDirectory(fallbackGitDir);
        var fallbackGitExe = Path.Combine(fallbackGitDir, "git.exe");

        var currentUserPath = @"C:\Windows\System32";
        var updatedUserPaths = new List<string>();
        platform.Setup(p => p.GetUserPathVariable()).Returns(() => currentUserPath);
        platform.Setup(p => p.SetUserPathVariable(It.IsAny<string>()))
            .Callback<string>(val =>
            {
                currentUserPath = val;
                updatedUserPaths.Add(val);
            });

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.WingetExecutable && joined.Contains(InstallerConstants.WingetGitPackageId, StringComparison.Ordinal))
                {
                    File.WriteAllText(fallbackGitExe, "git");
                    return new ProcessExecutionResult(0, "Installed", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(1, string.Empty, "not on path");
                }

                if (string.Equals(req.FileName, fallbackGitExe, StringComparison.OrdinalIgnoreCase))
                {
                    return File.Exists(fallbackGitExe)
                        ? new ProcessExecutionResult(0, "git version 2.47.0.windows.1", string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "missing");
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);

        // Case 1: winget installs Git into fallback directory without updating current process PATH
        var wingetReport = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true, ProvisionHostGit: true));
        Assert.Equal(ProvisioningStatus.Completed, wingetReport.OverallStatus);
        Assert.Contains(updatedUserPaths, p => p.Contains(fallbackGitDir, StringComparison.OrdinalIgnoreCase));

        // Case 2: Git is already installed at fallback path while missing from PATH -> repairs user PATH without invoking winget
        currentUserPath = @"C:\Windows\System32";
        updatedUserPaths.Clear();
        runner.Invocations.Clear();

        var preinstalledReport = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, true, ProvisionHostGit: true));
        Assert.Equal(ProvisioningStatus.Verified, preinstalledReport.OverallStatus);
        Assert.Contains(updatedUserPaths, p => p.Contains(fallbackGitDir, StringComparison.OrdinalIgnoreCase));
        runner.Verify(
            r => r.RunAsync(It.Is<ProcessRunRequest>(req => req.FileName == InstallerConstants.WingetExecutable), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("10.0.100 [C:\\Program Files\\dotnet\\sdk]", true)]
    [InlineData("11.0.100 [C:\\Program Files\\dotnet\\sdk]", true)]
    [InlineData("11.0.100-preview.2.26159.112 [C:\\Program Files\\dotnet\\sdk]", true)]
    [InlineData("12.0.100 [/usr/share/dotnet/sdk]", true)]
    [InlineData("8.0.400 [C:\\Program Files\\dotnet\\sdk]\n11.0.100 [C:\\Program Files\\dotnet\\sdk]", true)]
    [InlineData("  11.0.100 [C:\\Program Files\\dotnet\\sdk]", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("8.0.400 [C:\\Program Files\\dotnet\\sdk]", false)]
    [InlineData("9.0.300 [C:\\Program Files\\dotnet\\sdk]", false)]
    [InlineData("9.10.100 [C:\\Program Files\\dotnet\\sdk]", false)]
    [InlineData("01.0.100 [C:\\Program Files\\dotnet\\sdk]", false)]
    [InlineData("10 errors", false)]
    public void HasSupportedDotNetSdk_DetectsDotNet10PlusSdks(string listSdksOutput, bool expected)
    {
        Assert.Equal(expected, EnvironmentProvisioner.HasSupportedDotNetSdk(listSdksOutput));
    }

    [Fact]
    public async Task ProvisionAsync_Windows_WhenDotNet11SdkInstalled_VerifiesWithoutInstallingDotNet10()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable && joined == "--list-sdks")
                {
                    return new ProcessExecutionResult(0, "11.0.100 [C:\\Program Files\\dotnet\\sdk]", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync(InstallerConstants.DefaultWslDistro);
        Assert.True(probe.HostDotNet10Installed);

        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: InstallerConstants.DefaultWslDistro,
            ProvisionWsl: false,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: false,
            SkipDocker: true,
            ProvisionHostGit: true));

        Assert.Equal(ProvisioningStatus.Verified, report.OverallStatus);
        Assert.Contains(report.Steps, s => s.StepName == ProvisioningStepNames.HostDotNet && s.Status == ProvisioningStatus.Verified);
        runner.Verify(
            r => r.RunAsync(It.Is<ProcessRunRequest>(req => req.FileName == InstallerConstants.WingetExecutable), It.IsAny<CancellationToken>()),
            Times.Never);
        runner.Verify(
            r => r.RunAsync(It.Is<ProcessRunRequest>(req => req.FileName == InstallerConstants.PowerShellExecutable), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_WhenOnlyDotNet9SdkInstalled_InstallsDotNet10Sdk()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var wingetInstalledDotNet10 = false;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable && joined == "--list-sdks")
                {
                    var output = wingetInstalledDotNet10
                        ? "9.0.300 [C:\\Program Files\\dotnet\\sdk]\n10.0.100 [C:\\Program Files\\dotnet\\sdk]"
                        : "9.0.300 [C:\\Program Files\\dotnet\\sdk]";
                    return new ProcessExecutionResult(0, output, string.Empty);
                }

                if (req.FileName == InstallerConstants.WingetExecutable && joined.Contains(InstallerConstants.WingetDotNet10PackageId, StringComparison.Ordinal))
                {
                    wingetInstalledDotNet10 = true;
                    return new ProcessExecutionResult(0, "Installed", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(new ProvisioningOptions(
            WslDistroName: InstallerConstants.DefaultWslDistro,
            ProvisionWsl: false,
            ProvisionHostDotNet: true,
            ProvisionLinuxOrWslToolchain: false,
            SkipDocker: true,
            ProvisionHostGit: true));

        Assert.True(wingetInstalledDotNet10);
        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.Contains(report.Steps, s => s.StepName == ProvisioningStepNames.HostDotNet && s.Status == ProvisioningStatus.Completed);
        runner.Verify(
            r => r.RunAsync(
                It.Is<ProcessRunRequest>(req =>
                    req.FileName == InstallerConstants.WingetExecutable &&
                    req.Arguments.Contains(InstallerConstants.WingetDotNet10PackageId)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LinuxAndWslProbesAndScripts_CheckDotNet10PlusPatternAndInstallDotNet10WhenMissing()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        string? capturedProbeCommand = null;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.WslExecutable && joined == "--status")
                {
                    return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable && joined == "-l -q")
                {
                    return new ProcessExecutionResult(0, "Ubuntu-24.04\r\n", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable && joined.Contains("bash -lc", StringComparison.Ordinal))
                {
                    capturedProbeCommand = joined;
                    return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=1\nRG=1\n", string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        await sut.ProbeAsync(InstallerConstants.DefaultWslDistro);

        Assert.NotNull(capturedProbeCommand);
        Assert.Contains(InstallerConstants.DotNet10PlusGrepPattern, capturedProbeCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("^10\\.", capturedProbeCommand, StringComparison.Ordinal);
        Assert.Contains("-d Ubuntu-24.04 --exec bash -lc", capturedProbeCommand, StringComparison.Ordinal);

        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: true, skipDocker: false);
        Assert.Contains(InstallerConstants.DotNet10PlusGrepPattern, script, StringComparison.Ordinal);
        Assert.DoesNotContain("^10\\.", script, StringComparison.Ordinal);
        Assert.Contains("dotnet-sdk-10.0", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProvisionAsync_Windows_UsesWslExecAndSkipsSetVersionWhenAlreadyWsl2AndReportsStepsSequentially()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var distroInstalled = false;
        var terminated = false;
        var setVersionCalled = false;
        var wslArgsList = new List<string>();

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    wslArgsList.Add(joined);
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, distroInstalled ? "Ubuntu\r\n" : string.Empty, string.Empty);
                    if (joined == "--list --verbose")
                    {
                        return new ProcessExecutionResult(0, "  NAME      STATE     VERSION\r\n* Ubuntu    Stopped   2\r\n", string.Empty);
                    }

                    if (joined.StartsWith("--install -d Ubuntu", StringComparison.Ordinal))
                    {
                        distroInstalled = true;
                        return new ProcessExecutionResult(0, "Installed", string.Empty);
                    }

                    if (joined.StartsWith("--set-version", StringComparison.Ordinal))
                    {
                        setVersionCalled = true;
                        return new ProcessExecutionResult(-1, "WSL_E_VM_MODE_INVALID_STATE", string.Empty);
                    }

                    if (joined.Contains("DOTNET=", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, terminated ? "DOTNET=1\nDOCKER=1\nRG=1\n" : "DOTNET=0\nDOCKER=0\nRG=0\n", string.Empty);
                    }

                    if (joined.Contains("wslpath", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                    }

                    if (joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, InstallerConstants.WslRestartRequiredMarker + "\n", string.Empty);
                    }

                    if (joined == "--terminate Ubuntu")
                    {
                        terminated = true;
                        return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    }

                    if (joined.Contains("DOCKER_READY=1", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, "DOCKER_READY=1\n", string.Empty);
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var itemEvents = new List<(string Key, ProvisioningStatus Status)>();
        var sut = new EnvironmentProvisioner(
            platform.Object,
            runner.Object,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(10));
        var report = await sut.ProvisionAsync(
            new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: false, ProvisionHostGit: true),
            new SynchronousProgress<InstallerProgressEvent>(e =>
            {
                if (!string.IsNullOrWhiteSpace(e.ItemKey) && e.ItemStatus.HasValue)
                {
                    itemEvents.Add((e.ItemKey, e.ItemStatus.Value));
                }
            }));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.False(setVersionCalled);
        Assert.DoesNotContain(wslArgsList, a => a.Contains(" -- ", StringComparison.Ordinal));
        Assert.Contains(wslArgsList, a => a.Contains("-d Ubuntu --exec", StringComparison.Ordinal));

        var toolchainCompletedIdx = itemEvents.FindIndex(e => e.Key == ProvisioningStepNames.SubsystemToolchain && e.Status == ProvisioningStatus.Completed);
        var dockerInProgressIdx = itemEvents.FindIndex(e => e.Key == ProvisioningStepNames.DockerEngine && e.Status == ProvisioningStatus.InProgress);
        Assert.True(toolchainCompletedIdx >= 0);
        Assert.True(dockerInProgressIdx > toolchainCompletedIdx, "DockerEngine must become InProgress only after SubsystemToolchain completes.");
    }

    [Theory]
    [InlineData("  NAME      STATE     VERSION\r\n* Ubuntu    Running   2\r\n", "Ubuntu", true)]
    [InlineData("  NAME      STATE     VERSION\r\n  Ubuntu    Stopped   1\r\n", "Ubuntu", false)]
    [InlineData("  NAME      STATE     VERSION\r\n  Debian    Stopped   2\r\n", "Ubuntu", false)]
    [InlineData("  NAME\tSTATE\tVERSION\r\n* Ubuntu\tEn cours d'exécution\t2\r\n", "Ubuntu", true)]
    [InlineData(" \0 \0N\0A\0M\0E\0 \0 \0S\0T\0A\0T\0E\0 \0 \0V\0E\0R\0S\0I\0O\0N\0\r\0\n\0*\0 \0U\0b\0u\0n\0t\0u\0 \0 \0R\0u\0n\0n\0i\0n\0g\0 \0 \02\0\r\0\n\0", "Ubuntu", true)]
    public void IsWslDistroVersion2_ParsesVerboseOutput(string output, string distro, bool expected)
    {
        Assert.Equal(expected, EnvironmentProvisioner.IsWslDistroVersion2(output, distro));
    }

    [Fact]
    public async Task ProvisionAsync_Windows_SetVersionInvalidState_ReProbesInsteadOfShortCircuiting()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var distroInstalled = false;
        var listVerboseCalls = 0;
        var setVersionCalled = false;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, distroInstalled ? "Ubuntu\r\n" : string.Empty, string.Empty);
                    if (joined.StartsWith("--install -d Ubuntu", StringComparison.Ordinal))
                    {
                        distroInstalled = true;
                        return new ProcessExecutionResult(0, "Installed", string.Empty);
                    }

                    if (joined == "--list --verbose")
                    {
                        listVerboseCalls++;
                        // 1st probe sees v1, re-probe after WSL_E_VM_MODE_INVALID_STATE still sees v1 -> warning must be emitted.
                        return new ProcessExecutionResult(0, "  NAME      STATE     VERSION\r\n  Ubuntu    Stopped   1\r\n", string.Empty);
                    }

                    if (joined.StartsWith("--set-version", StringComparison.Ordinal))
                    {
                        setVersionCalled = true;
                        return new ProcessExecutionResult(-1, "WSL_E_VM_MODE_INVALID_STATE", string.Empty);
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var events = new List<InstallerProgressEvent>();
        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var report = await sut.ProvisionAsync(
            new ProvisioningOptions("Ubuntu", true, true, false, SkipDocker: true, ProvisionHostGit: true),
            new SynchronousProgress<InstallerProgressEvent>(e => events.Add(e)));

        Assert.Equal(ProvisioningStatus.Completed, report.OverallStatus);
        Assert.True(setVersionCalled);
        Assert.Equal(2, listVerboseCalls);
        Assert.Contains(events, e =>
            e.Level == InstallerLogLevel.Warning &&
            e.Message.Contains("wsl --set-version Ubuntu 2", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildLinuxToolchainScript_NativeLinuxSupportsMultiDistroAndImmutableWithoutForcingDotNet()
    {
        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(
            isWsl: false,
            skipDocker: false,
            defaultWslUserName: "ncf",
            installDotNet: false);

        Assert.Contains("apt-get", script, StringComparison.Ordinal);
        Assert.Contains("dnf", script, StringComparison.Ordinal);
        Assert.Contains("pacman", script, StringComparison.Ordinal);
        Assert.Contains("zypper", script, StringComparison.Ordinal);
        Assert.Contains("apk", script, StringComparison.Ordinal);
        Assert.Contains("nixos|silverblue|bazzite", script, StringComparison.Ordinal);
        Assert.Contains("systemctl --user enable --now podman.socket", script, StringComparison.Ordinal);
        Assert.Contains("Skipping host .NET 10 SDK", script, StringComparison.Ordinal);
        Assert.DoesNotContain("docker-sdk-10.0", script, StringComparison.Ordinal);
        Assert.Contains("#!/usr/bin/env sh", script, StringComparison.Ordinal);
        Assert.Contains("set -eu", script, StringComparison.Ordinal);
        Assert.DoesNotContain("set -euo pipefail", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_Linux_AcceptsRootlessPodmanWhenDockerIsAbsent()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Linux, InstallerConstants.RuntimeLinuxX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.DockerExecutable)
                {
                    return new ProcessExecutionResult(127, string.Empty, "docker: not found");
                }
                if (req.FileName == InstallerConstants.PodmanExecutable)
                {
                    return new ProcessExecutionResult(0, "host: rootless: true", string.Empty);
                }
                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }
                if (req.FileName == InstallerConstants.RipgrepExecutable)
                {
                    return new ProcessExecutionResult(0, "ripgrep 14.1.0", string.Empty);
                }
                return new ProcessExecutionResult(1, string.Empty, "not found");
            });

        var sut = new EnvironmentProvisioner(platform.Object, runner.Object);
        var probe = await sut.ProbeAsync(InstallerConstants.DefaultWslDistro);

        Assert.True(probe.HostDockerAvailable);
        Assert.False(probe.HostDotNet10Installed);
        Assert.Contains(probe.DiagnosticNotes, n => n.Contains("optional for ContainerSandbox", StringComparison.Ordinal));
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
