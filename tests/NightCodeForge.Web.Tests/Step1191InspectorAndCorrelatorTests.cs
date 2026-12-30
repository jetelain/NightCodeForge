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
    public void ContainerToolchainsTab_RendersAllContainerCompanionToolsIncludingNcfAndAgy()
    {
        var snapshot = new SandboxToolchainSnapshot(
            HostOsDescription: "Linux",
            HostArchitecture: "X64",
            Runtime: new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false),
            ActiveUserMappingStrategy: "--user 1000:1000",
            AirGappedMode: false,
            UseWsl: false,
            WslDistribution: null,
            Images: [],
            Volumes: [],
            CompanionTools:
            [
                new("csnav", "Pmad.CSharpNav", "Installed", true, false, "/opt/ncf-dotnet-tools/csnav"),
                new("mdfetch", "Pmad.MarkdownFetch", "Installed", true, false, "/opt/ncf-dotnet-tools/mdfetch"),
                new("codecondenser", "Pmad.CodeCondenser", "Installed", true, false, "/opt/ncf-dotnet-tools/codecondenser"),
                new("ncf", "NightCodeForge.Cli", "Installed", true, false, "/opt/ncf-dotnet-tools/ncf"),
                new("agy", "Google Antigravity ACP", "Provisioned", true, false, "/opt/ncf-acp/agy")
            ],
            AgyVersion: "1.2.3",
            DiagnosticError: null);

        var toolchainMock = new Mock<ISandboxToolchainManagementService>();
        toolchainMock.Setup(s => s.LoadSnapshotAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

        Services.AddSingleton(toolchainMock.Object);
        Services.AddSingleton(new Mock<IBackgroundTaskRunner>().Object);
        Services.AddSingleton<ToastService>();

        var cut = Render<ContainerToolchainsTab>();
        var cardsText = cut.Find(".ct-tools-grid").TextContent;

        foreach (var tool in snapshot.CompanionTools)
        {
            Assert.Contains(tool.Command, cardsText, StringComparison.Ordinal);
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
