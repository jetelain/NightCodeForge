using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class CompanionToolInstallerTests
{
    private readonly Mock<IProcessRunner> _processRunnerMock = new();

    private CompanionToolInstaller CreateInstaller(bool airGappedMode = false) =>
        new(
            _processRunnerMock.Object,
            Options.Create(new SecurityOptions { AirGappedMode = airGappedMode }),
            new Mock<IWslMetadataService>().Object,
            NullLogger<CompanionToolInstaller>.Instance);

    private static string GetCommandArgs(ProcessStartSpec spec) =>
        spec.ArgumentList != null && spec.ArgumentList.Any()
            ? string.Join(' ', spec.ArgumentList)
            : spec.Arguments ?? string.Empty;

    [Fact]
    public async Task IsToolInstalledAsync_HostMode_ReturnsTrue_WhenOutputContainsTool()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\npmad.csharpnav  1.2.0        csnav\n", ""));

        var installer = CreateInstaller();
        var installed = await installer.IsToolInstalledAsync("csnav", useWsl: false);

        Assert.True(installed);
    }

    [Fact]
    public async Task IsToolInstalledAsync_WslMode_RunsWslCommandWithDistro()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList != null &&
                s.ArgumentList.SequenceEqual(new[]
                {
                    "-d",
                    "Ubuntu-22.04",
                    "--exec",
                    "bash",
                    "-c",
                    $"{WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\"",
                    "_",
                    "tool",
                    "list",
                    "-g"
                })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\nmarkdownfetch   0.9.0        mdfetch\n", ""));

        var installer = CreateInstaller();
        var installed = await installer.IsToolInstalledAsync("mdfetch", useWsl: true, wslDistribution: "Ubuntu-22.04");

        Assert.True(installed);
    }

    [Fact]
    public async Task EnsureToolsInstalledAsync_InstallsMissingTools_ForDotNetStack()
    {
        // First tool list -g says no tools installed
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));

        // Captures install commands
        var installCommands = new List<string>();
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s).StartsWith("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                installCommands.Add(GetCommandArgs(spec));
                return new ProcessExecutionResult(0, "Installed successfully", "");
            });

        var installer = CreateInstaller();
        await installer.EnsureToolsInstalledAsync("dotnet", useWsl: false);

        Assert.Contains("tool install -g Pmad.CSharpNav", installCommands);
        Assert.Contains("tool install -g Pmad.MarkdownFetch", installCommands);
        Assert.Contains("tool install -g Pmad.CodeCondenser", installCommands);
        Assert.Contains("tool install -g Microsoft.CST.DevSkim.CLI", installCommands);
        Assert.Contains("tool install -g Pmad.DiffGuard", installCommands);
        Assert.Equal(5, installCommands.Count);
    }

    [Fact]
    public async Task EnsureToolsInstalledAsync_WslMode_FormatsWslInstallCommands()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && GetCommandArgs(s).Contains("tool list -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));

        var installCommands = new List<string>();
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && GetCommandArgs(s).Contains("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                installCommands.Add(GetCommandArgs(spec));
                return new ProcessExecutionResult(0, "Installed", "");
            });

        var installer = CreateInstaller();
        await installer.EnsureToolsInstalledAsync("node", useWsl: true, wslDistribution: "Ubuntu");

        // node stack gets universal tools (Pmad.MarkdownFetch + Microsoft.CST.DevSkim.CLI + Pmad.DiffGuard)
        Assert.Equal(3, installCommands.Count);
        Assert.Contains($"-d Ubuntu --exec bash -c {WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\" _ tool install -g Pmad.MarkdownFetch", installCommands);
        Assert.Contains($"-d Ubuntu --exec bash -c {WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\" _ tool install -g Microsoft.CST.DevSkim.CLI", installCommands);
        Assert.Contains($"-d Ubuntu --exec bash -c {WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\" _ tool install -g Pmad.DiffGuard", installCommands);
    }

    [Fact]
    public async Task EnsureToolsInstalledAsync_CachesEnsuredEnvironments_UntilCacheCleared()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\npmad.csharpnav  1.2.0        csnav\nmarkdownfetch   0.9.0        mdfetch\npmad.codecondenser 1.0.0 codecondenser\nmicrosoft.cst.devskim.cli 1.0.0 devskim\npmad.diffguard 1.0.0 diffguard\n", ""));

        var installer = CreateInstaller();

        // First call probes tools
        await installer.EnsureToolsInstalledAsync("dotnet", useWsl: false);

        // Second call should return immediately without executing any commands
        _processRunnerMock.Invocations.Clear();
        await installer.EnsureToolsInstalledAsync("dotnet", useWsl: false);
        _processRunnerMock.Verify(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.Never);

        // After ClearCache(), should execute again
        installer.ClearCache();
        await installer.EnsureToolsInstalledAsync("dotnet", useWsl: false);
        _processRunnerMock.Verify(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task EnsureToolInstalledAsync_InstallsDevSkim_AndRespectsAirGappedMode()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));

        var installCommands = new List<string>();
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s).StartsWith("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                installCommands.Add(GetCommandArgs(spec));
                return new ProcessExecutionResult(0, "Installed", "");
            });

        // Air-gapped mode blocks downloads
        var airGappedInstaller = CreateInstaller(airGappedMode: true);
        await airGappedInstaller.EnsureToolInstalledAsync("devskim", useWsl: false);
        await airGappedInstaller.EnsureToolsInstalledAsync("dotnet", useWsl: false);
        Assert.Empty(installCommands);

        // Non-air-gapped installs devskim via Microsoft.CST.DevSkim.CLI
        var onlineInstaller = CreateInstaller(airGappedMode: false);
        await onlineInstaller.EnsureToolInstalledAsync("devskim", useWsl: false);
        Assert.Single(installCommands);
        Assert.Equal("tool install -g Microsoft.CST.DevSkim.CLI", installCommands[0]);
    }

    [Fact]
    public async Task EnsureToolInstalledAsync_InstallsDiffGuard_OnHostAndWsl_AndRespectsAirGappedMode()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && GetCommandArgs(s).Contains("tool list -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));

        var hostInstalls = new List<string>();
        var wslInstalls = new List<string>();
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s).StartsWith("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                hostInstalls.Add(GetCommandArgs(spec));
                return new ProcessExecutionResult(0, "Installed", "");
            });
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && GetCommandArgs(s).Contains("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                wslInstalls.Add(GetCommandArgs(spec));
                return new ProcessExecutionResult(0, "Installed", "");
            });

        var airGapped = CreateInstaller(airGappedMode: true);
        await airGapped.EnsureToolInstalledAsync("diffguard", useWsl: false);
        await airGapped.EnsureToolInstalledAsync("diffguard", useWsl: true, wslDistribution: "Ubuntu");
        Assert.Empty(hostInstalls);
        Assert.Empty(wslInstalls);

        var online = CreateInstaller(airGappedMode: false);
        await online.EnsureToolInstalledAsync("diffguard", useWsl: false);
        await online.EnsureToolInstalledAsync("diffguard", useWsl: true, wslDistribution: "Ubuntu");

        Assert.Equal(["tool install -g Pmad.DiffGuard"], hostInstalls);
        Assert.Equal([$" -d Ubuntu --exec bash -c {WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\" _ tool install -g Pmad.DiffGuard".TrimStart()], wslInstalls);
    }

    [Fact]
    public async Task EnsureToolsInstalledAsync_DoesNotCacheFailure_AndRetriesOnNextCall()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\n", ""));

        var installAttempts = 0;
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s).StartsWith("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                installAttempts++;
                if (GetCommandArgs(spec).Contains("Microsoft.CST.DevSkim.CLI", StringComparison.Ordinal) && installAttempts <= 2)
                {
                    return new ProcessExecutionResult(1, string.Empty, "transient network failure");
                }

                return new ProcessExecutionResult(0, "Installed", string.Empty);
            });

        var installer = CreateInstaller();

        // First call fails to install devskim -> must NOT mark environment as cached
        await installer.EnsureToolsInstalledAsync("node", useWsl: false);
        var attemptsAfterFirst = installAttempts;
        Assert.Equal(3, attemptsAfterFirst);

        // Second call must retry because first call did not succeed for all tools
        await installer.EnsureToolsInstalledAsync("node", useWsl: false);
        Assert.True(installAttempts > attemptsAfterFirst);

        // Third call after full success hits cache
        var attemptsAfterSecond = installAttempts;
        await installer.EnsureToolsInstalledAsync("node", useWsl: false);
        Assert.Equal(attemptsAfterSecond, installAttempts);
    }

    [Theory]
    [InlineData("Ubuntu --exec bash -c id")]
    [InlineData("-d")]
    [InlineData("Ubuntu\"22")]
    [InlineData("Ubuntu\nEvil")]
    public async Task WslMethods_RejectUnsafeWslDistribution(string unsafeDistro)
    {
        var installer = CreateInstaller();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            installer.IsToolInstalledAsync("devskim", useWsl: true, wslDistribution: unsafeDistro));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            installer.EnsureToolInstalledAsync("devskim", useWsl: true, wslDistribution: unsafeDistro));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            installer.EnsureToolsInstalledAsync("dotnet", useWsl: true, wslDistribution: unsafeDistro));
    }

    [Fact]
    public async Task IsToolInstalledAsync_MatchesCommaSeparatedMultiCommandOutput()
    {
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\nsome.multi.pkg  1.0.0        othercmd, devskim\n", ""));

        var installer = CreateInstaller();
        var installed = await installer.IsToolInstalledAsync("devskim", useWsl: false);

        Assert.True(installed);
    }

    [Fact]
    public async Task IsToolInstalledAsync_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _processRunnerMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var installer = CreateInstaller();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            installer.IsToolInstalledAsync("devskim", useWsl: false, ct: cts.Token));
    }

    [Fact]
    public async Task IsToolInstalledAsync_ReturningFalse_InvalidatesSingleToolCache_SoNextEnsureReinstalls()
    {
        var listOutput = "Package Id      Version      Commands\n";
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ProcessExecutionResult(0, listOutput, ""));

        var installCount = 0;
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool install -g Microsoft.CST.DevSkim.CLI"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                installCount++;
                return new ProcessExecutionResult(0, "Installed", "");
            });

        var installer = CreateInstaller();
        await installer.EnsureToolInstalledAsync("devskim", useWsl: false);
        Assert.Equal(1, installCount);

        // Cached call does not reinstall while still considered cached
        await installer.EnsureToolInstalledAsync("devskim", useWsl: false);
        Assert.Equal(1, installCount);

        // Probe returns false -> must invalidate single-tool cache
        var installed = await installer.IsToolInstalledAsync("devskim", useWsl: false);
        Assert.False(installed);

        // Next EnsureToolInstalledAsync must reinstall
        await installer.EnsureToolInstalledAsync("devskim", useWsl: false);
        Assert.Equal(2, installCount);
    }

    [Fact]
    public async Task IsToolInstalledAsync_ReturningFalse_InvalidatesStackCache_SoNextEnsureToolsReinstalls()
    {
        var toolInstalled = false;
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s) == "tool list -g"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ProcessExecutionResult(
                0,
                toolInstalled
                    ? "Package Id      Version      Commands\npkg 1.0.0 csnav, mdfetch, codecondenser, devskim, diffguard\n"
                    : "Package Id      Version      Commands\npkg 1.0.0 csnav, mdfetch, codecondenser, diffguard\n",
                ""));

        var devSkimInstallCount = 0;
        _processRunnerMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.FileName == "dotnet" && GetCommandArgs(s).StartsWith("tool install -g")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                if (GetCommandArgs(spec).Contains("Microsoft.CST.DevSkim.CLI", StringComparison.Ordinal))
                {
                    devSkimInstallCount++;
                    toolInstalled = true;
                }
                return new ProcessExecutionResult(0, "Installed", "");
            });

        var installer = CreateInstaller();
        await installer.EnsureToolsInstalledAsync(CodeStack.DotNet, useWsl: false);
        Assert.Equal(1, devSkimInstallCount);

        // Cached stack call does not reinstall
        await installer.EnsureToolsInstalledAsync(CodeStack.DotNet, useWsl: false);
        Assert.Equal(1, devSkimInstallCount);

        // Tool disappears -> IsToolInstalledAsync returns false -> must invalidate stack cache too
        toolInstalled = false;
        Assert.False(await installer.IsToolInstalledAsync("devskim", useWsl: false));

        await installer.EnsureToolsInstalledAsync(CodeStack.DotNet, useWsl: false);
        Assert.Equal(2, devSkimInstallCount);
    }
}

