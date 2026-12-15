using Moq;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using Xunit;

namespace NightCodeForge.Cli.Tests;

public sealed class Step1191CliAuditAndInitTests : IDisposable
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
        var dir = Path.Combine(Path.GetTempPath(), $"ncf-step1191-cli-{Guid.NewGuid():N}");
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

    [Fact]
    public async Task CliProcessHelper_RunCommandAsync_ForwardsEnvironmentVariablesToProcessSpec()
    {
        var (runner, specs) = CreateMockRunner(_ => new ProcessExecutionResult(0, string.Empty, string.Empty));
        var env = new Dictionary<string, string>
        {
            [DotNetCliEnvironmentConstants.CliUiLanguageEnvVar] = DotNetCliEnvironmentConstants.EnglishUiLanguage,
            ["CUSTOM_FLAG"] = "yes"
        };

        await CliProcessHelper.RunCommandAsync(runner, "dotnet --version", Path.GetTempPath(), 10, CancellationToken.None, env);

        var captured = Assert.Single(specs);
        Assert.NotNull(captured.EnvironmentVariables);
        Assert.Equal("en", captured.EnvironmentVariables![DotNetCliEnvironmentConstants.CliUiLanguageEnvVar]);
        Assert.Equal("yes", captured.EnvironmentVariables["CUSTOM_FLAG"]);
    }

    [Fact]
    public async Task AuditCommand_InsertsFlagsBeforeDoubleDash_SetsHygieneEnv_AndReportsDotNetCompatibilityAndMsbGuidance()
    {
        var repoDir = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(repoDir, "App.slnx"), "");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "global.json"), """{"sdk":{"version":"10.0.100"}}""");
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "WinApp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0-windows</TargetFramework>
                <UseWPF>true</UseWPF>
              </PropertyGroup>
            </Project>
            """);

        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "stack": "dotnet",
              "buildCommand": "dotnet build",
              "testCommand": "dotnet test App.slnx -- RunConfiguration.DisableAppDomain=true"
            }
            """);

        var (runner, specs) = CreateMockRunner(spec =>
        {
            var fullCmd = $"{spec.FileName} {spec.Arguments}";
            if (fullCmd.Contains("build", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(
                    1,
                    string.Empty,
                    "MSBUILD : error MSB1011: Specify which project or solution file to use because this folder contains more than one project or solution file.");
            }
            if (fullCmd.Contains("test", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, "Passed: 1, Failed: 0, Total: 1", string.Empty);
            }
            if (fullCmd.Contains("git status", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            }
            if (fullCmd.Contains("git branch", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            }
            return new ProcessExecutionResult(0, "true", string.Empty);
        });

        var logs = new List<string>();
        var audit = new AuditCommand(runner);
        await audit.ExecuteAsync(new AuditOptions { TargetPath = repoDir }, logs.Add);

        var joinedLog = string.Join("\n", logs);
        Assert.Contains("global.json", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("net10.0-windows", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UseWPF", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MSB1011", joinedLog, StringComparison.Ordinal);

        var testSpec = Assert.Single(specs, s => $"{s.FileName} {s.Arguments}".Contains("dotnet test", StringComparison.OrdinalIgnoreCase));
        var idxFilter = testSpec.Arguments!.IndexOf("--filter", StringComparison.Ordinal);
        var idxNoLogo = testSpec.Arguments.IndexOf("--nologo", StringComparison.Ordinal);
        var idxDashDash = testSpec.Arguments.IndexOf(" -- ", StringComparison.Ordinal);
        Assert.True(idxFilter >= 0 && idxNoLogo >= 0 && idxDashDash > idxFilter && idxDashDash > idxNoLogo, testSpec.Arguments);
        Assert.NotNull(testSpec.EnvironmentVariables);
        Assert.Equal("en", testSpec.EnvironmentVariables![DotNetCliEnvironmentConstants.CliUiLanguageEnvVar]);
        Assert.Equal("1", testSpec.EnvironmentVariables[DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar]);
    }

    [Fact]
    public async Task InitCommand_AutoTargetsSingleNestedSolution_AndWarnsOnMultipleSolutions()
    {
        var singleRepo = CreateTempGitDir();
        Directory.CreateDirectory(Path.Combine(singleRepo, "nested"));
        await File.WriteAllTextAsync(Path.Combine(singleRepo, "nested", "Solution.slnx"), "");

        var (runner, _) = CreateMockRunner(_ => new ProcessExecutionResult(0, "Build succeeded.", string.Empty));
        var singleLogs = new List<string>();
        var init = new InitCommand(runner);

        var code1 = await init.ExecuteAsync(
            new InitOptions { TargetPath = singleRepo, DryRun = false, SkipFormat = true },
            singleLogs.Add);

        Assert.Equal(0, code1);
        var generatedConfig = await File.ReadAllTextAsync(Path.Combine(singleRepo, ".nightcodeforge", "config.json"));
        Assert.Contains("nested/Solution.slnx", generatedConfig, StringComparison.Ordinal);

        var multiRepo = CreateTempGitDir();
        Directory.CreateDirectory(Path.Combine(multiRepo, "a"));
        Directory.CreateDirectory(Path.Combine(multiRepo, "b"));
        await File.WriteAllTextAsync(Path.Combine(multiRepo, "a", "First.sln"), "");
        await File.WriteAllTextAsync(Path.Combine(multiRepo, "b", "Second.slnx"), "");

        var multiLogs = new List<string>();
        await init.ExecuteAsync(
            new InitOptions { TargetPath = multiRepo, DryRun = true, SkipFormat = true },
            multiLogs.Add);

        Assert.Contains(multiLogs, l => l.Contains("Multiple nested .NET solutions found", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AuditCommand_FlagsVersionedWindowsTfmsWinFormsAndMaui_WhileIgnoringComments()
    {
        var repoDir = CreateTempGitDir();
        await File.WriteAllTextAsync(Path.Combine(repoDir, "App.slnx"), "");
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "SdkApp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <!-- <TargetFramework>net8.0-windows</TargetFramework> -->
                <TargetFramework>net8.0-windows7.0</TargetFramework>
                <UseWindowsForms>true</UseWindowsForms>
                <UseMaui>true</UseMaui>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "SdkApp10.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "CommentedOnly.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <!-- <TargetFramework>net8.0-windows</TargetFramework> -->
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "stack": "dotnet",
              "buildCommand": "dotnet build App.slnx",
              "testCommand": "dotnet test App.slnx"
            }
            """);

        var (runner, _) = CreateMockRunner(spec =>
        {
            var fullCmd = $"{spec.FileName} {spec.Arguments}";
            if (fullCmd.Contains("git status", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            }
            if (fullCmd.Contains("git branch", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, "main\n", string.Empty);
            }
            return new ProcessExecutionResult(0, "Passed: 1, Failed: 0, Total: 1", string.Empty);
        });

        var logs = new List<string>();
        var audit = new AuditCommand(runner);
        await audit.ExecuteAsync(new AuditOptions { TargetPath = repoDir }, logs.Add);

        var joinedLog = string.Join("\n", logs);
        Assert.Contains("net8.0-windows7.0", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("net10.0-windows10.0.19041.0", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UseWindowsForms", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UseMaui", joinedLog, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CommentedOnly.csproj", joinedLog, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InitCommand_ExtractFormatTarget_AndResolveDotNetRestoreCommand_IgnoreTrailingFlags()
    {
        Assert.Equal("src/App.slnx", InitCommand.ExtractFormatTarget("dotnet format src/App.slnx --verify-no-changes"));
        Assert.Equal("\"src/My App/App.slnx\"", InitCommand.ExtractFormatTarget("dotnet format \"src/My App/App.slnx\" --no-restore"));
        Assert.Equal("'src/My App/App.slnx'", InitCommand.ExtractFormatTarget("dotnet format 'src/My App/App.slnx' --include Foo.cs"));
        Assert.Null(InitCommand.ExtractFormatTarget("dotnet format --no-restore --verify-no-changes"));
        Assert.Null(InitCommand.ExtractFormatTarget("dotnet format"));

        var presetWithFlags = CodeStackPresets.DotNet with
        {
            FormatCommand = "dotnet format \"src/My App/App.slnx\" --no-restore"
        };
        Assert.Equal("dotnet restore \"src/My App/App.slnx\"", InitCommand.ResolveDotNetRestoreCommand(presetWithFlags));

        var presetFlagsOnly = CodeStackPresets.DotNet with
        {
            FormatCommand = "dotnet format --no-restore"
        };
        Assert.Equal("dotnet restore", InitCommand.ResolveDotNetRestoreCommand(presetFlagsOnly));
    }
}
