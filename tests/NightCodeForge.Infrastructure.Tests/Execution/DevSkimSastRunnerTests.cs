using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class DevSkimSastRunnerTests : IDisposable
{
    private readonly string _repoDir;

    public DevSkimSastRunnerTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ncf-devskim-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_repoDir))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_repoDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repoDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp directory cleanup
        }
    }

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    private void InitializeRepoWithChangedFile()
    {
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");

        File.WriteAllText(Path.Combine(_repoDir, "Initial.cs"), "public class Initial { }");
        RunGit("add", "Initial.cs");
        RunGit("commit", "-m", "Initial commit");
        RunGit("checkout", "-b", "feature/task-325");

        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");
    }

    private static DevSkimSastRunner CreateRunner(
        IProcessRunner processRunner,
        bool isWindowsOverride,
        string wslDistro = "Ubuntu-24.04",
        string wslUser = "gruearbre")
    {
        var wslMetadata = new Mock<IWslMetadataService>();
        wslMetadata.Setup(m => m.GetDefaultDistributionName()).Returns(wslDistro);
        wslMetadata.Setup(m => m.GetDefaultUserName()).Returns(wslUser);
        wslMetadata.Setup(m => m.GetDefaultUserName(It.IsAny<string?>())).Returns(wslUser);

        var pathResolver = new WorkspacePathResolver(wslMetadata.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var gitCliRunner = new GitCliRunner(
            new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance),
            pathResolver,
            wslMetadata.Object,
            NullLogger<GitCliRunner>.Instance);

        var gitManagerMock = new Mock<IGitWorkspaceManager>();
        gitManagerMock
            .Setup(m => m.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("main");

        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        return new DevSkimSastRunner(
            processRunner,
            gitCliRunner,
            gitManagerMock.Object,
            pathResolver,
            installerMock.Object,
            Options.Create(new SecurityOptions()),
            isWindowsOverride,
            NullLogger<DevSkimSastRunner>.Instance);
    }

    private static string ExtractArgValue(ProcessStartSpec spec, string flag)
    {
        var args = spec.ArgumentList!.ToList();
        var idx = args.IndexOf(flag);
        Assert.True(idx >= 0 && idx + 1 < args.Count, $"Expected {flag} argument in DevSkim invocation.");
        return args[idx + 1];
    }

    [Fact]
    public void BuildDevSkimDisplayArgs_WithNoIgnores_MatchesDefaultSastCommand()
    {
        var command = $"{SecurityConstants.DevSkimToolCommand} {string.Join(' ', DevSkimSastRunner.BuildDevSkimDisplayArgs([], []))}";
        Assert.Equal(DeterministicStageConstants.DefaultSastCommand, command);
    }

    [Fact]
    public async Task RunAsync_WindowsWslMode_SanitizesExecutedCommand_KeepsHostArgs_AndScrubsRawOutput()
    {
        InitializeRepoWithChangedFile();

        var customGlobs = new List<string> { "**/generated/**" };
        var ignoreRules = new List<string> { "DS126858", "DS173237" };

        ProcessStartSpec? capturedSpec = null;
        string? capturedCliSource = null;
        string? capturedCliSarif = null;
        string? capturedHostSarif = null;
        var hostTempDir = Path.Combine(Path.GetTempPath(), "ncf-devskim");
        var wslTempDir = WslPathConverter.ToWslPath(hostTempDir);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                capturedCliSource = ExtractArgValue(spec, "-I");
                capturedCliSarif = ExtractArgValue(spec, "-O");
                capturedHostSarif = WslPathConverter.ToWindowsPath(capturedCliSarif);

                File.WriteAllText(
                    capturedHostSarif,
                    """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");

                var stdout = $"Scanning {capturedCliSource}/Changed.cs\nWrote {capturedCliSarif}\nTemp dir {wslTempDir}/scratch";
                var stderr = $"Host path {_repoDir}\\Changed.cs\nHost sarif {capturedHostSarif}\nHost temp {hostTempDir}\\log.txt";
                return new ProcessExecutionResult(0, stdout, stderr);
            });

        var runner = CreateRunner(processMock.Object, isWindowsOverride: true);
        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace
            {
                Id = 2,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.ContainerSandbox,
                WslDistribution = "Ubuntu-24.04"
            },
            new ForgeTask { Id = 325, WorkspaceId = 2, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions
            {
                IgnoreGlobs = customGlobs,
                IgnoreRules = ignoreRules
            },
            "sast"));

        Assert.NotNull(capturedSpec);
        Assert.Equal("wsl.exe", capturedSpec!.FileName);
        Assert.Equal(WslPathConverter.ToWslPath(_repoDir), capturedCliSource);
        Assert.StartsWith(wslTempDir, capturedCliSarif!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".sarif", capturedCliSarif!, StringComparison.OrdinalIgnoreCase);

        // ExecutedCommand is sanitized and reproducible
        Assert.StartsWith($"{SecurityConstants.DevSkimToolCommand} analyze -I . -f sarif", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.Contains(" -g ", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.Contains("**/generated/**", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.Contains("--ignore-rule-ids DS126858,DS173237", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.DoesNotContain(" -O ", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.DoesNotContain(".sarif", result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_repoDir, result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(capturedCliSource!, result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hostTempDir, result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wslTempDir, result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ncf-devskim", result.ExecutedCommand, StringComparison.OrdinalIgnoreCase);

        // RawOutput scrubs all host/WSL worktree and temp paths without mangling full .sarif paths
        Assert.Contains("Scanning ./Changed.cs", result.RawOutput, StringComparison.Ordinal);
        Assert.Contains("Wrote <sarif-output>", result.RawOutput, StringComparison.Ordinal);
        Assert.Contains("Temp dir <temp-dir>/scratch", result.RawOutput, StringComparison.Ordinal);
        Assert.Contains("Host path .\\Changed.cs", result.RawOutput, StringComparison.Ordinal);
        Assert.Contains("Host sarif <sarif-output>", result.RawOutput, StringComparison.Ordinal);
        Assert.Contains("Host temp <temp-dir>\\log.txt", result.RawOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("<temp-dir>/devskim-", result.RawOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("<temp-dir>\\devskim-", result.RawOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(capturedCliSource!, result.RawOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_repoDir, result.RawOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(capturedHostSarif!, result.RawOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(capturedCliSarif!, result.RawOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_WindowsBareHostMode_SanitizesExecutedCommand_KeepsHostArgs_AndScrubsExceptionMessage()
    {
        InitializeRepoWithChangedFile();

        ProcessStartSpec? capturedSpec = null;
        string? capturedSource = null;
        string? capturedSarif = null;
        var hostTempDir = Path.Combine(Path.GetTempPath(), "ncf-devskim");

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                capturedSource = ExtractArgValue(spec, "-I");
                capturedSarif = ExtractArgValue(spec, "-O");

                var stderr = $"Fatal error analyzing {capturedSource.ToLowerInvariant()}/Changed.cs; failed writing {capturedSarif} in {hostTempDir}";
                return new ProcessExecutionResult(2, string.Empty, stderr);
            });

        var runner = CreateRunner(processMock.Object, isWindowsOverride: true);
        var ex = await Assert.ThrowsAsync<SecurityScanExecutionException>(() => runner.RunAsync(new DevSkimScanRequest(
            new Workspace
            {
                Id = 3,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost
            },
            new ForgeTask { Id = 41, WorkspaceId = 3, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions
            {
                IgnoreGlobs = ["**/dist/**"],
                IgnoreRules = ["DS100001"]
            },
            "sast")));

        Assert.NotNull(capturedSpec);
        Assert.NotEqual("wsl.exe", capturedSpec!.FileName);
        Assert.Equal(_repoDir, capturedSource);
        Assert.StartsWith(hostTempDir, capturedSarif!, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, ex.ExitCode);
        Assert.Contains("Fatal error analyzing ./Changed.cs; failed writing <sarif-output> in <temp-dir>", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_repoDir, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(capturedSarif!, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hostTempDir, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<temp-dir>\\devskim-", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LinuxHostMode_SanitizesExecutedCommand_AndPreservesFlags()
    {
        if (OperatingSystem.IsWindows())
        {
            // Verify display command & scrubbing logic directly when running on Windows NTFS paths
            var scrubbed = DevSkimSastRunner.ScrubHostAndTempPaths(
                "Scanning /home/alice/repo/src/App.cs and /tmp/ncf-devskim/devskim-9-abc.sarif in /tmp/ncf-devskim",
                cliSourcePath: "/home/alice/repo",
                hostWorkingDirectory: "/home/alice/repo",
                requestWorkingDirectory: "/home/alice/repo",
                hostSarifPath: "/tmp/ncf-devskim/devskim-9-abc.sarif",
                cliSarifPath: "/tmp/ncf-devskim/devskim-9-abc.sarif",
                hostTempDir: "/tmp/ncf-devskim",
                caseInsensitivePaths: false);

            Assert.Equal("Scanning ./src/App.cs and <sarif-output> in <temp-dir>", scrubbed);
            return;
        }

        InitializeRepoWithChangedFile();
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var sarif = ExtractArgValue(spec, "-O");
                File.WriteAllText(sarif, """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");
                return new ProcessExecutionResult(0, $"Scanned {_repoDir}/Changed.cs -> {sarif}", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, isWindowsOverride: false);
        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 4, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 42, WorkspaceId = 4, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions { IgnoreRules = ["DS126858"] },
            "sast"));

        Assert.StartsWith("devskim analyze -I . -f sarif -g ", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.Contains("--ignore-rule-ids DS126858", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.DoesNotContain(_repoDir, result.ExecutedCommand, StringComparison.Ordinal);
        Assert.DoesNotContain(" -O ", result.ExecutedCommand, StringComparison.Ordinal);
        Assert.Equal("Scanned ./Changed.cs -> <sarif-output>", result.RawOutput);
    }

    [Fact]
    public void ScrubHostAndTempPaths_RespectsCaseSensitivity_RootGuards_AndPathBoundaries()
    {
        const string input = "root / kept /repo /repo/src/A.cs /repo-backup/B.cs /other/repo/C.cs /REPO/src/D.cs";

        var caseSensitive = DevSkimSastRunner.ScrubHostAndTempPaths(
            input,
            cliSourcePath: "/repo",
            hostWorkingDirectory: "/",
            requestWorkingDirectory: "",
            hostSarifPath: ".",
            cliSarifPath: "..",
            hostTempDir: "C:\\",
            caseInsensitivePaths: false);

        Assert.Equal("root / kept . ./src/A.cs /repo-backup/B.cs /other/repo/C.cs /REPO/src/D.cs", caseSensitive);

        var caseInsensitive = DevSkimSastRunner.ScrubHostAndTempPaths(
            input,
            cliSourcePath: "/repo",
            hostWorkingDirectory: "/",
            requestWorkingDirectory: "   ",
            hostSarifPath: "D:/",
            cliSarifPath: "\\",
            hostTempDir: "",
            caseInsensitivePaths: true);

        Assert.Equal("root / kept . ./src/A.cs /repo-backup/B.cs /other/repo/C.cs ./src/D.cs", caseInsensitive);
    }
}
