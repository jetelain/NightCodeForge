using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class Step1191InspectorAndCorrelatorTests : BunitContext
{
    [Fact]
    public void HostSdkInspectorTab_DynamicallyRendersAllKnownCompanionToolsIncludingDevSkimAndDiffGuard()
    {
        var details = new HostSdkDiscoveryDetails(
            ["/usr/share/dotnet"],
            new Dictionary<string, string>
            {
                ["dotnet"] = "/usr/share/dotnet/dotnet",
                ["devskim"] = "/home/agent/.dotnet/tools/devskim"
            },
            new Dictionary<string, string>());

        var discoveryMock = new Mock<IHostSdkDiscoveryService>();
        discoveryMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>())).Returns(details);
        discoveryMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>(), It.IsAny<bool>())).Returns(details);
        discoveryMock.Setup(s => s.DiscoverSdkDetailsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(details);
        discoveryMock.Setup(s => s.DiscoverSdkDetailsAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(details);

        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMock.Setup(w => w.ProbeEnvironment()).Returns(new WslProbeResult(false, null, [], null));

        var realInstaller = new CompanionToolInstaller(
            new Mock<IProcessRunner>().Object,
            Options.Create(new SecurityOptions()),
            wslMock.Object,
            NullLogger<CompanionToolInstaller>.Instance);

        Services.AddSingleton(discoveryMock.Object);
        Services.AddSingleton<ICompanionToolInstaller>(realInstaller);
        Services.AddSingleton(wslMock.Object);
        Services.AddSingleton(new Mock<IBackgroundTaskRunner>().Object);
        Services.AddSingleton<ToastService>();

        var cut = Render<HostSdkInspectorTab>();
        var heading = cut.FindAll(".hs-section-panel-wide .hs-panel-title").Last().TextContent;

        foreach (var tool in realInstaller.KnownTools)
        {
            Assert.Contains(tool.ToolCommand, heading, StringComparison.Ordinal);
        }

        var cardsText = cut.Find(".hs-companion-grid").TextContent;
        Assert.Contains("devskim", cardsText, StringComparison.Ordinal);
        Assert.Contains("diffguard", cardsText, StringComparison.Ordinal);
        foreach (var tool in realInstaller.KnownTools)
        {
            Assert.Contains(tool.ToolCommand, cardsText, StringComparison.Ordinal);
            Assert.Contains(tool.PackageId, cardsText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DiagnosticLiveStreamCorrelator_UnwrapsWslAndBashDotnetBootstrapPrefixes_AndRejectsWrongWorkDir()
    {
        const string workDir = "/home/agent/wks/1/task-7";
        const string innerCmd = "dotnet --version";
        const string bootstrap = "{ if [ -x \"$HOME/.dotnet/dotnet\" ]; then export DOTNET_ROOT=\"$HOME/.dotnet\"; fi; export DOTNET_CLI_TELEMETRY_OPTOUT=\"1\"; } && ";

        var correlator1 = new DiagnosticLiveStreamCorrelator();
        correlator1.BeginExecution(innerCmd, workDir);
        correlator1.HandleShellCommandChanged(new ShellCommandRecord(
            CommandId: "cmd-wsl-bootstrap",
            CommandLine: $"wsl.exe -d Ubuntu --exec bash -lc mkdir -p '{workDir}' && cd '{workDir}' && {bootstrap}{innerCmd}",
            WorkingDirectory: "",
            StartTime: DateTime.UtcNow,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null));
        Assert.Equal("cmd-wsl-bootstrap", correlator1.GetSnapshot().TrackedCommandId);

        var correlator2 = new DiagnosticLiveStreamCorrelator();
        correlator2.BeginExecution(innerCmd, workDir);
        correlator2.HandleShellCommandChanged(new ShellCommandRecord(
            CommandId: "cmd-bash-bootstrap",
            CommandLine: $"/bin/bash -lc cd '{workDir}' && {bootstrap}{innerCmd}",
            WorkingDirectory: "",
            StartTime: DateTime.UtcNow,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null));
        Assert.Equal("cmd-bash-bootstrap", correlator2.GetSnapshot().TrackedCommandId);

        var correlatorWrongDir = new DiagnosticLiveStreamCorrelator();
        correlatorWrongDir.BeginExecution(innerCmd, workDir);
        correlatorWrongDir.HandleShellCommandChanged(new ShellCommandRecord(
            CommandId: "cmd-other-dir",
            CommandLine: $"wsl.exe -d Ubuntu --exec bash -lc cd '/home/agent/wks/999' && {bootstrap}{innerCmd}",
            WorkingDirectory: "",
            StartTime: DateTime.UtcNow,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null));
        Assert.Null(correlatorWrongDir.GetSnapshot().TrackedCommandId);
    }

    [Fact]
    public void DiagnosticLiveStreamCorrelator_UnwrapsBootstrapGroupContainingUnbalancedBracesInDoubleQuotes()
    {
        const string workDir = "/home/agent/wks/1/task-8";
        const string innerCmd = "dotnet --version";
        const string bootstrap = "{ export FOO=\"}\"; export BAR=\"{\"; } && ";

        var correlator = new DiagnosticLiveStreamCorrelator();
        correlator.BeginExecution(innerCmd, workDir);
        correlator.HandleShellCommandChanged(new ShellCommandRecord(
            CommandId: "cmd-quoted-braces",
            CommandLine: $"wsl.exe -d Ubuntu --exec bash -lc cd '{workDir}' && {bootstrap}{innerCmd}",
            WorkingDirectory: "",
            StartTime: DateTime.UtcNow,
            DurationMs: 0,
            ExitCode: null,
            Status: ShellCommandStatus.Running,
            OutputPreview: null,
            ErrorPreview: null));

        Assert.Equal("cmd-quoted-braces", correlator.GetSnapshot().TrackedCommandId);
    }
}
