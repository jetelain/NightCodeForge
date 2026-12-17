using Moq;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using Xunit;

namespace NightCodeForge.Cli.Tests;

public sealed class Step1196CliHardeningTests : IDisposable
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

    private string CreateTempGitDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ncf-step1196-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        _tempDirs.Add(dir);
        return dir;
    }

    private static (IProcessRunner Runner, List<ProcessStartSpec> Specs) CreateMockRunner(Func<ProcessStartSpec, ProcessExecutionResult> handler)
    {
        var specs = new List<ProcessStartSpec>();
        var mock = new Mock<IProcessRunner>();
        mock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                specs.Add(spec);
                return handler(spec);
            });
        return (mock.Object, specs);
    }

    [Theory]
    [InlineData("dotnet test -- --coverage --report-trx")]
    [InlineData("dotnet test --project tests/App.Tests.csproj --treenode-filter /MyNs/*")]
    public async Task AuditCommand_DoesNotInjectVsTestFlagsOrNoLogo_ForMtpTestCommands(string mtpTestCommand)
    {
        var repoDir = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".gitignore"), GitignorePreparer.Prepare(null));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".editorconfig"), EditorConfigPreparer.Prepare(null));
        SkillsInstaller.InstallSkills(repoDir);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "App.slnx"), "");

        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            $$"""
            {
              "codeStack": "dotnet",
              "buildCommand": "dotnet build App.slnx",
              "testCommand": "{{mtpTestCommand}}",
              "ncfVersion": "{{Constants.NcfVersion}}",
              "baseBranch": "main"
            }
            """);

        var (runner, specs) = CreateMockRunner(spec =>
        {
            var fullCmd = $"{spec.FileName} {spec.Arguments}";
            if (fullCmd.Contains("git status", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            if (fullCmd.Contains("git branch", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            if (fullCmd.Contains("test", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, "Passed! - Failed: 0, Passed: 3, Total: 3", string.Empty);
            return new ProcessExecutionResult(0, "true", string.Empty);
        });

        var audit = new AuditCommand(runner);
        var exitCode = await audit.ExecuteAsync(new AuditOptions { TargetPath = repoDir });

        Assert.Equal(0, exitCode);
        var testSpec = Assert.Single(specs, s => $"{s.FileName} {s.Arguments}".Contains("dotnet test", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("--filter ", testSpec.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("--nologo", testSpec.Arguments, StringComparison.Ordinal);
        Assert.Equal(mtpTestCommand, $"dotnet {testSpec.Arguments}");
    }

    [Fact]
    public async Task InitCommand_HonorsCustomSingleDotNetFormatCommand_InNormalAndDryRunModes_OnReRun()
    {
        var repoDir = CreateTempGitDir();
        Directory.CreateDirectory(Path.Combine(repoDir, "a"));
        Directory.CreateDirectory(Path.Combine(repoDir, "b"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "a", "One.sln"), "");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "b", "Two.sln"), "");
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "codeStack": "dotnet",
              "buildCommand": "dotnet build a/One.sln",
              "testCommand": "dotnet test a/One.sln",
              "formatCommand": "dotnet format a/One.sln"
            }
            """);

        var (runner, specs) = CreateMockRunner(spec =>
        {
            if (spec.Arguments != null && spec.Arguments.Contains("is-inside-work-tree"))
                return new ProcessExecutionResult(0, "true\n", string.Empty);
            if (spec.Arguments != null && spec.Arguments.Contains("branch --show-current"))
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            return new ProcessExecutionResult(0, string.Empty, string.Empty);
        });

        var init = new InitCommand(runner);

        // 1. Dry-run honors existing custom formatCommand
        var dryLogs = new List<string>();
        var dryCode = await init.ExecuteAsync(new InitOptions { TargetPath = repoDir, DryRun = true }, dryLogs.Add);
        Assert.Equal(0, dryCode);
        Assert.Contains(dryLogs, l => l.Contains("[dry-run] Would run initial restore command: dotnet restore a/One.sln", StringComparison.Ordinal));
        Assert.Contains(dryLogs, l => l.Contains("[dry-run] Would run initial format command: dotnet format a/One.sln --no-restore", StringComparison.Ordinal));
        Assert.DoesNotContain(specs, s => s.FileName == "dotnet");

        // 2. Normal re-run honors existing custom formatCommand (no MSB1011 bare restore/format)
        var normalCode = await init.ExecuteAsync(new InitOptions { TargetPath = repoDir, DryRun = false });
        Assert.Equal(0, normalCode);
        Assert.Contains(specs, s => s.FileName == "dotnet" && s.Arguments == "restore a/One.sln");
        Assert.Contains(specs, s => s.FileName == "dotnet" && s.Arguments == "format a/One.sln --no-restore");
    }

    [Fact]
    public async Task InitCommand_HonorsChainedAndEmptyCustomFormatCommand_WithoutBareDotNetRestore()
    {
        // Chained custom formatCommand runs directly without bare dotnet restore
        var chainedRepo = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(chainedRepo, "App.sln"), "");
        Directory.CreateDirectory(Path.Combine(chainedRepo, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(chainedRepo, ".nightcodeforge", "config.json"),
            """
            {
              "codeStack": "dotnet",
              "formatCommand": "dotnet format A.sln && dotnet format B.sln"
            }
            """);

        var (chainedRunner, chainedSpecs) = CreateMockRunner(spec =>
        {
            if (spec.Arguments != null && spec.Arguments.Contains("branch --show-current"))
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            return new ProcessExecutionResult(0, string.Empty, string.Empty);
        });

        var chainedInit = new InitCommand(chainedRunner);
        var dryLogs = new List<string>();
        await chainedInit.ExecuteAsync(new InitOptions { TargetPath = chainedRepo, DryRun = true }, dryLogs.Add);
        Assert.Contains(dryLogs, l => l.Contains("[dry-run] Would run initial format command: dotnet format A.sln && dotnet format B.sln", StringComparison.Ordinal));
        Assert.DoesNotContain(dryLogs, l => l.Contains("Would run initial restore command", StringComparison.Ordinal));

        await chainedInit.ExecuteAsync(new InitOptions { TargetPath = chainedRepo, DryRun = false });
        Assert.DoesNotContain(chainedSpecs, s => s.FileName == "dotnet" && s.Arguments == "restore");

        // Explicitly empty formatCommand skips formatting in both dry-run and normal modes
        var emptyRepo = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(emptyRepo, "App.sln"), "");
        Directory.CreateDirectory(Path.Combine(emptyRepo, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(emptyRepo, ".nightcodeforge", "config.json"),
            """
            {
              "codeStack": "dotnet",
              "formatCommand": ""
            }
            """);

        var (emptyRunner, emptySpecs) = CreateMockRunner(spec =>
        {
            if (spec.Arguments != null && spec.Arguments.Contains("branch --show-current"))
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            return new ProcessExecutionResult(0, string.Empty, string.Empty);
        });

        var emptyInit = new InitCommand(emptyRunner);
        var emptyDryLogs = new List<string>();
        await emptyInit.ExecuteAsync(new InitOptions { TargetPath = emptyRepo, DryRun = true }, emptyDryLogs.Add);
        Assert.Contains(emptyDryLogs, l => l.Contains("Would skip initial format pass (no format command configured)", StringComparison.Ordinal));

        await emptyInit.ExecuteAsync(new InitOptions { TargetPath = emptyRepo, DryRun = false });
        Assert.DoesNotContain(emptySpecs, s => s.FileName == "dotnet");
    }

    [Fact]
    public void CliProcessHelper_CreateCommandSpec_ParsesLeadingPosixEnvPrefixes_OnWindowsAndUnix()
    {
        var baseEnv = new Dictionary<string, string>
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
            ["FOO"] = "base_value"
        };

        var cmd = "FOO=override BAR=\"hello world\" BAZ='a=b c' EMPTY= dotnet test --no-build";

        foreach (var isWindows in new[] { true, false })
        {
            var spec = CliProcessHelper.CreateCommandSpec(cmd, "/repo", 120, isWindows, baseEnv);
            Assert.Equal("dotnet", spec.FileName);
            Assert.Equal("test --no-build", spec.Arguments);
            Assert.Null(spec.ArgumentList);
            Assert.NotNull(spec.EnvironmentVariables);
            Assert.Equal("en", spec.EnvironmentVariables!["DOTNET_CLI_UI_LANGUAGE"]);
            Assert.Equal("override", spec.EnvironmentVariables["FOO"]);
            Assert.Equal("hello world", spec.EnvironmentVariables["BAR"]);
            Assert.Equal("a=b c", spec.EnvironmentVariables["BAZ"]);
            Assert.Equal(string.Empty, spec.EnvironmentVariables["EMPTY"]);
        }

        // Compound command with env prefix dispatches remaining command via platform shell
        var compoundCmd = "ASPNETCORE_ENVIRONMENT=Testing dotnet build && dotnet test";
        var winCompound = CliProcessHelper.CreateCommandSpec(compoundCmd, "C:\\repo", 120, isWindows: true);
        Assert.Equal("cmd.exe", winCompound.FileName);
        Assert.Equal("/d /s /c \"dotnet build && dotnet test\"", winCompound.Arguments);
        Assert.Equal("Testing", winCompound.EnvironmentVariables!["ASPNETCORE_ENVIRONMENT"]);

        var unixCompound = CliProcessHelper.CreateCommandSpec(compoundCmd, "/repo", 120, isWindows: false);
        Assert.Equal("/bin/sh", unixCompound.FileName);
        Assert.Equal(["-c", "dotnet build && dotnet test"], unixCompound.ArgumentList);
        Assert.Equal("Testing", unixCompound.EnvironmentVariables!["ASPNETCORE_ENVIRONMENT"]);

        // Non-env tokens are NOT stripped
        var runSettings = CliProcessHelper.CreateCommandSpec("dotnet test -- RunConfiguration.DisableAppDomain=true", "/repo", 120, isWindows: true);
        Assert.Equal("dotnet", runSettings.FileName);
        Assert.Equal("test -- RunConfiguration.DisableAppDomain=true", runSettings.Arguments);
        Assert.Null(runSettings.EnvironmentVariables);

        var envOnly = CliProcessHelper.CreateCommandSpec("FOO=bar", "/repo", 120, isWindows: true);
        Assert.Equal("FOO=bar", envOnly.FileName);

        // Multiple env-only assignments without a command or followed directly by a shell operator are NOT half-stripped
        var multiEnvOnly = CliProcessHelper.CreateCommandSpec("FOO=1 BAR=2", "/repo", 120, isWindows: true);
        Assert.Equal("FOO=1", multiEnvOnly.FileName);
        Assert.Equal("BAR=2", multiEnvOnly.Arguments);
        Assert.Null(multiEnvOnly.EnvironmentVariables);

        var envThenOperator = CliProcessHelper.CreateCommandSpec("FOO=1 && echo hi", "/repo", 120, isWindows: false);
        Assert.Equal("/bin/sh", envThenOperator.FileName);
        Assert.Equal(["-c", "FOO=1 && echo hi"], envThenOperator.ArgumentList);
        Assert.Null(envThenOperator.EnvironmentVariables);

        var envThenSemicolon = CliProcessHelper.CreateCommandSpec("FOO=1 ; echo hi", "C:\\repo", 120, isWindows: true);
        Assert.Equal("cmd.exe", envThenSemicolon.FileName);
        Assert.Equal("/d /s /c \"FOO=1 ; echo hi\"", envThenSemicolon.Arguments);
        Assert.Null(envThenSemicolon.EnvironmentVariables);
    }

    [Fact]
    public async Task AuditCommand_ExecutesEnvPrefixedBuildAndTestCommandsCleanly()
    {
        var repoDir = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".gitignore"), GitignorePreparer.Prepare(null));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".editorconfig"), EditorConfigPreparer.Prepare(null));
        SkillsInstaller.InstallSkills(repoDir);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "App.slnx"), "");
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            $$"""
            {
              "codeStack": "dotnet",
              "buildCommand": "DOTNET_TIERED_COMPILATION=0 dotnet build App.slnx",
              "testCommand": "ASPNETCORE_ENVIRONMENT=Testing dotnet test App.slnx",
              "ncfVersion": "{{Constants.NcfVersion}}",
              "baseBranch": "main"
            }
            """);

        var (runner, specs) = CreateMockRunner(spec =>
        {
            var fullCmd = $"{spec.FileName} {spec.Arguments}";
            if (fullCmd.Contains("git status", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            if (fullCmd.Contains("git branch", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            if (fullCmd.Contains("test", StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(0, "Passed! - Failed: 0, Passed: 4, Total: 4", string.Empty);
            return new ProcessExecutionResult(0, "Build succeeded.", string.Empty);
        });

        var audit = new AuditCommand(runner);
        var exitCode = await audit.ExecuteAsync(new AuditOptions { TargetPath = repoDir });
        Assert.Equal(0, exitCode);

        var buildSpec = Assert.Single(specs, s => s.FileName == "dotnet" && s.Arguments == "build App.slnx");
        Assert.Equal("0", buildSpec.EnvironmentVariables!["DOTNET_TIERED_COMPILATION"]);

        var testSpec = Assert.Single(specs, s => s.FileName == "dotnet" && s.Arguments == "test App.slnx");
        Assert.Equal("Testing", testSpec.EnvironmentVariables!["ASPNETCORE_ENVIRONMENT"]);
    }
}
