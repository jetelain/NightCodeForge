using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class DevSkimSastIntegrationTests : IDisposable
{
    private readonly string _repoDir;

    public DevSkimSastIntegrationTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ncf-devskim-integ-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        DeleteTempRepoDirectory(_repoDir);
    }

    private static void DeleteTempRepoDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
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
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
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

    private string ReadGitStatusPorcelain()
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("status");
        psi.ArgumentList.Add("--porcelain");

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return stdout.Trim();
    }

    private void InitializeRepoWithPreExistingVulnerability()
    {
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");

        File.WriteAllText(Path.Combine(_repoDir, "LegacyCrypto.cs"), """
            using System.Security.Cryptography;
            public class LegacyCrypto { public static byte[] Hash(byte[] d) => MD5.HashData(d); }
            """);
        RunGit("add", "LegacyCrypto.cs");
        RunGit("commit", "-m", "Initial commit with untouched legacy MD5");
        RunGit("checkout", "-b", "feature/task-1");
    }

    private DevSkimSastRunner CreateRunner(
        IProcessRunner processRunner,
        ICompanionToolInstaller? installer = null,
        bool airGappedMode = false,
        bool? isWindowsOverride = null)
    {
        var wslMetadata = new Mock<IWslMetadataService>();
        wslMetadata.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetadata.Setup(m => m.GetDefaultUserName()).Returns("user");

        var envOptions = Options.Create(new ExecutionEnvironmentProviderOptions());
        var pathResolver = new WorkspacePathResolver(wslMetadata.Object, envOptions);
        var gitCliRunner = new GitCliRunner(
            new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance),
            pathResolver,
            wslMetadata.Object,
            NullLogger<GitCliRunner>.Instance);

        var gitManagerMock = new Mock<IGitWorkspaceManager>();
        gitManagerMock
            .Setup(m => m.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("main");

        if (installer == null)
        {
            var installerMock = new Mock<ICompanionToolInstaller>();
            installerMock
                .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            installer = installerMock.Object;
        }

        return new DevSkimSastRunner(
            processRunner,
            gitCliRunner,
            gitManagerMock.Object,
            pathResolver,
            installer,
            Options.Create(new SecurityOptions { AirGappedMode = airGappedMode }),
            isWindowsOverride,
            NullLogger<DevSkimSastRunner>.Instance);
    }

    private static string ExtractOutputSarifPath(ProcessStartSpec spec)
    {
        var args = spec.ArgumentList!.ToList();
        var idx = args.IndexOf("-O");
        Assert.True(idx >= 0 && idx + 1 < args.Count, "Expected -O <sarifPath> argument in DevSkim invocation.");
        return WslPathConverter.ToWindowsPath(args[idx + 1]);
    }

    [Fact]
    public async Task TaskDiffWithNewVulnerability_FailsGateAndLoopsBack_WhileUntouchedLegacyFileIsExcluded_AndWorktreeStaysClean()
    {
        InitializeRepoWithPreExistingVulnerability();

        // Add vulnerable file in task diff (committed on feature branch)
        File.WriteAllText(Path.Combine(_repoDir, "NewFeature.cs"), """
            using System.Security.Cryptography;
            public class NewFeature { public static HashAlgorithm Create() => MD5.Create(); }
            """);
        RunGit("add", "NewFeature.cs");
        RunGit("commit", "-m", "Add NewFeature");

        var capturedSarifHostPath = string.Empty;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSarifHostPath = ExtractOutputSarifPath(spec);
                var sarif = $$"""
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": {
                        "driver": {
                          "name": "DevSkim",
                          "rules": [
                            {
                              "id": "DS126858",
                              "shortDescription": { "text": "Weak/Broken Hash Algorithm" },
                              "help": { "text": "Use SHA256 instead of MD5." }
                            }
                          ]
                        }
                      },
                      "results": [
                        {
                          "ruleId": "DS126858",
                          "level": "error",
                          "message": { "text": "Use of MD5 in untouched file" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [
                            { "physicalLocation": { "artifactLocation": { "uri": "{{WslPathConverter.ToWslPath(_repoDir)}}/LegacyCrypto.cs" }, "region": { "startLine": 2 } } }
                          ]
                        },
                        {
                          "ruleId": "DS126858",
                          "level": "error",
                          "message": { "text": "Use of MD5 in new feature" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [
                            { "physicalLocation": { "artifactLocation": { "uri": "{{WslPathConverter.ToWslPath(_repoDir)}}/NewFeature.cs" }, "region": { "startLine": 2 } } }
                          ]
                        }
                      ]
                    }
                  ]
                }
                """;
                File.WriteAllText(capturedSarifHostPath, sarif);
                return new ProcessExecutionResult(0, "Analysis complete", string.Empty);
            });

        var runner = CreateRunner(processMock.Object);
        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(It.IsAny<int?>(), It.IsAny<WorkspaceProjectConfig?>(), It.IsAny<DeterministicStageConfig?>(), It.IsAny<PipelineDataBag?>(), It.IsAny<string?>()))
            .Returns(new SecuritySastOptions());

        var stage = new DeterministicSastStage(
            new Mock<IExecutionEnvironmentProvider>().Object,
            runner,
            settingsMock.Object,
            new Mock<IWorkspacePathResolver> { CallBase = true }.Object,
            new Mock<IAgentActivityStreamer>().Object,
            NullLogger<DeterministicSastStage>.Instance);

        var workspace = new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" };
        var ctx = new PipelineContext(task, workspace) { WorkingDirectory = _repoDir };

        var result = await stage.ExecuteAsync(ctx);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);

        var report = ctx.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SastReport);
        Assert.NotNull(report);
        Assert.Equal(1, report!.BlockingCount);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("NewFeature.cs", finding.FilePath);
        Assert.Equal("DS126858", finding.RuleId);

        // Temp SARIF deleted outside worktree and git status completely clean
        Assert.False(File.Exists(capturedSarifHostPath));
        Assert.Equal(string.Empty, ReadGitStatusPorcelain());
    }

    [Fact]
    public async Task CleanDiff_WithPreExistingVulnerableUntouchedFile_PassesGate()
    {
        InitializeRepoWithPreExistingVulnerability();

        File.WriteAllText(Path.Combine(_repoDir, "CleanFile.cs"), "public class CleanFile { public int Value => 42; }");
        RunGit("add", "CleanFile.cs");
        RunGit("commit", "-m", "Add clean file");

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var sarifPath = ExtractOutputSarifPath(spec);
                var sarif = $$"""
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": { "driver": { "name": "DevSkim", "rules": [] } },
                      "results": [
                        {
                          "ruleId": "DS126858",
                          "level": "error",
                          "message": { "text": "Untouched legacy MD5" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [
                            { "physicalLocation": { "artifactLocation": { "uri": "{{WslPathConverter.ToWslPath(_repoDir)}}/LegacyCrypto.cs" }, "region": { "startLine": 2 } } }
                          ]
                        }
                      ]
                    }
                  ]
                }
                """;
                File.WriteAllText(sarifPath, sarif);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var runner = CreateRunner(processMock.Object);
        var scanResult = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 2, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Passed, scanResult.Status);
        Assert.Equal(1, scanResult.ScannedFilesCount);
        Assert.Empty(scanResult.Findings);
        Assert.Equal(string.Empty, ReadGitStatusPorcelain());
    }

    [Fact]
    public async Task ZeroChangedFiles_UsesFastPathWithoutInvokingDevSkim()
    {
        InitializeRepoWithPreExistingVulnerability();

        var processMock = new Mock<IProcessRunner>(MockBehavior.Strict);
        var runner = CreateRunner(processMock.Object);

        var scanResult = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 3, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Passed, scanResult.Status);
        Assert.Equal(0, scanResult.ScannedFilesCount);
        Assert.Empty(scanResult.Findings);
        processMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DiffScoping_HandlesUnicodeUncommittedStagedUntracked_AndExcludesDeletedAndIgnoredGlobs()
    {
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");

        Directory.CreateDirectory(Path.Combine(_repoDir, "src"));
        Directory.CreateDirectory(Path.Combine(_repoDir, "bin"));
        File.WriteAllText(Path.Combine(_repoDir, "src", "Tracked.cs"), "public class Tracked { }");
        File.WriteAllText(Path.Combine(_repoDir, "src", "ToDelete.cs"), "public class ToDelete { }");
        RunGit("add", ".");
        RunGit("commit", "-m", "Base commit");
        RunGit("checkout", "-b", "feature/diff-scope");

        // Uncommitted modification
        File.WriteAllText(Path.Combine(_repoDir, "src", "Tracked.cs"), "public class Tracked { public int A => 1; }");
        // Deleted file (must be excluded)
        File.Delete(Path.Combine(_repoDir, "src", "ToDelete.cs"));
        // Staged non-ASCII Unicode file (must NOT be octal-escaped by git)
        File.WriteAllText(Path.Combine(_repoDir, "src", "café.cs"), "public class Cafe { }");
        RunGit("add", "src/café.cs");
        // Untracked scannable file
        File.WriteAllText(Path.Combine(_repoDir, "src", "Untracked.cs"), "public class Untracked { }");
        // Untracked file under ignored default glob **/bin/**
        File.WriteAllText(Path.Combine(_repoDir, "bin", "Generated.cs"), "public class Generated { }");

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var sarifPath = ExtractOutputSarifPath(spec);
                var sarif = """
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": { "driver": { "name": "DevSkim", "rules": [] } },
                      "results": [
                        {
                          "ruleId": "DS100001",
                          "level": "warning",
                          "message": { "text": "Unicode path finding" },
                          "properties": { "DevSkimSeverity": "Moderate" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/café.cs" }, "region": { "startLine": 1 } } }]
                        },
                        {
                          "ruleId": "DS100002",
                          "level": "warning",
                          "message": { "text": "Untracked finding" },
                          "properties": { "DevSkimSeverity": "Moderate" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Untracked.cs" }, "region": { "startLine": 1 } } }]
                        },
                        {
                          "ruleId": "DS100003",
                          "level": "warning",
                          "message": { "text": "Modified finding" },
                          "properties": { "DevSkimSeverity": "Moderate" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Tracked.cs" }, "region": { "startLine": 1 } } }]
                        },
                        {
                          "ruleId": "DS999999",
                          "level": "error",
                          "message": { "text": "Deleted file should be excluded" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/ToDelete.cs" }, "region": { "startLine": 1 } } }]
                        },
                        {
                          "ruleId": "DS999998",
                          "level": "error",
                          "message": { "text": "Ignored glob should be excluded" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "bin/Generated.cs" }, "region": { "startLine": 1 } } }]
                        }
                      ]
                    }
                  ]
                }
                """;
                File.WriteAllText(sarifPath, sarif);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var runner = CreateRunner(processMock.Object);
        var scanResult = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 4, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Warning, scanResult.Status);
        Assert.Equal(3, scanResult.ScannedFilesCount);
        Assert.Equal(3, scanResult.TotalAdvisoryCount);
        Assert.Equal(0, scanResult.TotalBlockingCount);
        Assert.Contains(scanResult.Findings, f => f.FilePath == "src/café.cs");
        Assert.Contains(scanResult.Findings, f => f.FilePath == "src/Untracked.cs");
        Assert.Contains(scanResult.Findings, f => f.FilePath == "src/Tracked.cs");
        Assert.DoesNotContain(scanResult.Findings, f => f.FilePath == "src/ToDelete.cs");
        Assert.DoesNotContain(scanResult.Findings, f => f.FilePath == "bin/Generated.cs");
    }

    [Fact]
    public async Task MissingTool_And_AirGappedMode_RespectAllowMissingToolPolicy()
    {
        InitializeRepoWithPreExistingVulnerability();
        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");

        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var onlineRunner = CreateRunner(new Mock<IProcessRunner>(MockBehavior.Strict).Object, installerMock.Object, airGappedMode: false);
        await Assert.ThrowsAsync<SecurityToolUnavailableException>(() => onlineRunner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 5, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions { AllowMissingTool = false },
            DeterministicSastStage.DefaultStageId)));
        installerMock.Verify(i => i.EnsureToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        var airGappedInstallerMock = new Mock<ICompanionToolInstaller>();
        airGappedInstallerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var airGappedRunner = CreateRunner(new Mock<IProcessRunner>(MockBehavior.Strict).Object, airGappedInstallerMock.Object, airGappedMode: true);
        await Assert.ThrowsAsync<SecurityToolUnavailableException>(() => airGappedRunner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 6, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions { AllowMissingTool = false },
            DeterministicSastStage.DefaultStageId)));

        var skipped = await airGappedRunner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 7, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions { AllowMissingTool = true },
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Skipped, skipped.Status);
        Assert.Contains(DeterministicStageConstants.UnavailableCommandSuffix, skipped.ExecutedCommand);
        Assert.Contains("AirGappedMode", skipped.Notice);
        airGappedInstallerMock.Verify(
            i => i.EnsureToolInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AutoInstallSequence_InstallsAndReprobesBeforeExecutingDevSkim()
    {
        InitializeRepoWithPreExistingVulnerability();
        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");

        var probeCount = 0;
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++probeCount >= 2);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var sarifPath = ExtractOutputSarifPath(spec);
                File.WriteAllText(sarifPath, """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var runner = CreateRunner(processMock.Object, installerMock.Object);
        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 8, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Passed, result.Status);
        Assert.Equal(2, probeCount);
        installerMock.Verify(i => i.EnsureToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(1, "CLI crash")]
    [InlineData(WorkflowDefaults.ProcessTimeoutExitCode, "Process timed out")]
    public async Task DevSkimFailureOrTimeout_ThrowsSecurityScanExecutionException_AndCleansUpTempSarif(int exitCode, string stderr)
    {
        InitializeRepoWithPreExistingVulnerability();
        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");

        var capturedSarifHostPath = string.Empty;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSarifHostPath = ExtractOutputSarifPath(spec);
                File.WriteAllText(capturedSarifHostPath, "partial output");
                return new ProcessExecutionResult(exitCode, string.Empty, stderr);
            });

        var runner = CreateRunner(processMock.Object);
        var ex = await Assert.ThrowsAsync<SecurityScanExecutionException>(() => runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 9, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId)));

        Assert.Equal(exitCode, ex.ExitCode);
        Assert.False(string.IsNullOrEmpty(capturedSarifHostPath));
        Assert.False(File.Exists(capturedSarifHostPath));
    }

    [Fact]
    public void ResolveHostWorkingDirectory_UsesWorkspaceSpecificWslDistributionWhenSpecified()
    {
        var wslMetadata = new Mock<IWslMetadataService>();
        wslMetadata.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu-Default");
        wslMetadata.Setup(m => m.GetDefaultUserName(It.IsAny<string?>())).Returns("alice");

        var pathResolver = new WorkspacePathResolver(wslMetadata.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var runner = new DevSkimSastRunner(
            new Mock<IProcessRunner>().Object,
            new Mock<IGitCliRunner>().Object,
            new Mock<IGitWorkspaceManager>().Object,
            pathResolver,
            new Mock<ICompanionToolInstaller>().Object,
            Options.Create(new SecurityOptions()),
            NullLogger<DevSkimSastRunner>.Instance);

        var resolved = runner.ResolveHostWorkingDirectory("/home/alice/repo", useWsl: true, wslDistro: "Debian-Custom");
        Assert.Equal(@"\\wsl.localhost\Debian-Custom\home\alice\repo", resolved);

        var gitTarget = DevSkimSastRunner.ResolveGitWorkingDirectory("/home/alice/repo", resolved, useWsl: true);
        Assert.Equal(@"\\wsl.localhost\Debian-Custom\home\alice\repo", gitTarget);
    }

    [Fact]
    public async Task DiffScoping_HandlesRenamedFiles_SpacesInFilenames_AndOriginBaseBranchFallback()
    {
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");

        Directory.CreateDirectory(Path.Combine(_repoDir, "src"));
        File.WriteAllText(Path.Combine(_repoDir, "src", "OldName.cs"), "public class OldName { }");
        RunGit("add", ".");
        RunGit("commit", "-m", "Base commit");

        // Create remote-tracking origin/release ref and delete local release branch to test origin/{baseBranch} fallback
        RunGit("branch", "release");
        var releaseSha = RunGitCapture("rev-parse", "release").Trim();
        RunGit("update-ref", "refs/remotes/origin/release", releaseSha);
        RunGit("branch", "-D", "release");

        RunGit("checkout", "-b", "feature/renames-and-spaces");
        RunGit("mv", "src/OldName.cs", "src/New Name With Spaces.cs");
        RunGit("commit", "-m", "Rename with spaces");

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("analyze")), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var sarifPath = ExtractOutputSarifPath(spec);
                var sarif = """
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": { "driver": { "name": "DevSkim", "rules": [] } },
                      "results": [
                        {
                          "ruleId": "DS100001",
                          "level": "error",
                          "message": { "text": "Renamed file finding" },
                          "properties": { "DevSkimSeverity": "Important" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/New%20Name%20With%20Spaces.cs" }, "region": { "startLine": 1 } } }]
                        }
                      ]
                    }
                  ]
                }
                """;
                File.WriteAllText(sarifPath, sarif);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var wslMetadataMock = new Mock<IWslMetadataService>();
        wslMetadataMock.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetadataMock.Setup(m => m.GetDefaultUserName()).Returns("tester");
        var pathResolver = new WorkspacePathResolver(wslMetadataMock.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var gitCliRunner = new GitCliRunner(
            new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance),
            pathResolver,
            wslMetadataMock.Object,
            NullLogger<GitCliRunner>.Instance);

        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var gitManagerMock = new Mock<IGitWorkspaceManager>();
        gitManagerMock
            .Setup(m => m.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DirectoryNotFoundException("canonical clone missing"));

        var runner = new DevSkimSastRunner(
            processMock.Object,
            gitCliRunner,
            gitManagerMock.Object,
            pathResolver,
            installerMock.Object,
            Options.Create(new SecurityOptions()),
            NullLogger<DevSkimSastRunner>.Instance);

        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 12, WorkspaceId = 1, BaseBranch = "release" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Failed, result.Status);
        Assert.Equal(1, result.ScannedFilesCount);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("src/New Name With Spaces.cs", finding.FilePath);
    }

    private string RunGitCapture(params string[] args)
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
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    [Theory]
    [InlineData(@"C:\repo", @"C:\repo", true, true)]
    [InlineData("/mnt/c/Users/dev/repo", @"C:\Users\dev\repo", true, true)]
    [InlineData("/home/user/repo", @"\\wsl.localhost\Ubuntu\home\user\repo", true, false)]
    [InlineData("~/repo", @"\\wsl.localhost\Ubuntu\home\user\repo", true, false)]
    [InlineData("/home/user/repo", "/home/user/repo", false, false)]
    public void IsCaseInsensitiveWorkingDirectory_DistinguishesNtfsMountsFromWslExt4AndPosix(
        string workingDirectory,
        string hostWorkingDirectory,
        bool isWindowsHost,
        bool expected)
    {
        Assert.Equal(
            expected,
            DevSkimSastRunner.IsCaseInsensitiveWorkingDirectory(workingDirectory, hostWorkingDirectory, isWindowsHost));
    }

    [Fact]
    public void BuildProcessStartSpec_WindowsBareHost_ResolvesExeDirectlyWithArgumentListAndPrependedPath()
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "ncf-devskim-win-profile");
        var expectedToolsDir = Path.Combine(userProfile, ".dotnet", "tools");
        var expectedExe = Path.Combine(expectedToolsDir, "devskim.exe");

        var specWithExe = DevSkimSastRunner.BuildProcessStartSpec(
            ["analyze", "-I", _repoDir, "-O", "out.sarif", "-f", "sarif", "-g", "**/.git/**,**/bin/**"],
            useWsl: false,
            wslDistro: null,
            timeoutSeconds: 90,
            isWindowsHost: true,
            hostWorkingDirectory: "~/repo",
            userProfileOverride: userProfile,
            existingPathOverride: @"C:\Windows\System32",
            fileExists: p => string.Equals(p, expectedExe, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expectedExe, specWithExe.FileName);
        Assert.Contains("**/.git/**,**/bin/**", specWithExe.ArgumentList!);
        Assert.DoesNotContain("bash", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wsl", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cmd", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(userProfile, "repo"), specWithExe.WorkingDirectory);
        Assert.NotNull(specWithExe.EnvironmentVariables);
        Assert.Equal($"{expectedToolsDir};C:\\Windows\\System32", specWithExe.EnvironmentVariables!["PATH"]);

        var specFallback = DevSkimSastRunner.BuildProcessStartSpec(
            ["analyze", "-I", _repoDir],
            useWsl: false,
            wslDistro: null,
            timeoutSeconds: 90,
            isWindowsHost: true,
            hostWorkingDirectory: _repoDir,
            userProfileOverride: userProfile,
            existingPathOverride: $"{expectedToolsDir};C:\\Windows\\System32",
            fileExists: _ => false);

        Assert.Equal(SecurityConstants.DevSkimToolCommand, specFallback.FileName);
        Assert.Equal($"{expectedToolsDir};C:\\Windows\\System32", specFallback.EnvironmentVariables!["PATH"]);
    }

    [Fact]
    public async Task RunAsync_WindowsBareHost_RunsNativelyWithoutWsl_ExpandsWorkingDirectory_AndAutoInstallsWithHostDotnet()
    {
        InitializeRepoWithPreExistingVulnerability();
        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");

        var probeCount = 0;
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++probeCount >= 2);
        installerMock
            .Setup(i => i.EnsureToolInstalledAsync(SecurityConstants.DevSkimToolCommand, false, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        ProcessStartSpec? capturedSpec = null;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var args = spec.ArgumentList!.ToList();
                var sarifPath = args[args.IndexOf("-O") + 1];
                File.WriteAllText(sarifPath, """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var runner = CreateRunner(processMock.Object, installerMock.Object, isWindowsOverride: true);
        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace
            {
                Id = 1,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                WslDistribution = "Ubuntu-24.04"
            },
            new ForgeTask { Id = 19, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Passed, result.Status);
        Assert.NotNull(capturedSpec);
        Assert.NotEqual("wsl.exe", capturedSpec!.FileName);
        Assert.NotEqual("bash", capturedSpec.FileName);
        Assert.NotEqual("cmd.exe", capturedSpec.FileName);
        var argsList = capturedSpec.ArgumentList!.ToList();
        Assert.Equal("analyze", argsList[0]);
        Assert.Equal(_repoDir, argsList[argsList.IndexOf("-I") + 1]);
        Assert.NotNull(capturedSpec.EnvironmentVariables);
        Assert.True(capturedSpec.EnvironmentVariables!.ContainsKey("PATH"));

        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, false, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        installerMock.Verify(i => i.EnsureToolInstalledAsync(SecurityConstants.DevSkimToolCommand, false, null, It.IsAny<CancellationToken>()), Times.Once);
        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, true, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_WindowsContainerSandbox_UsesWslAndPropagatesWorkspaceWslDistribution()
    {
        InitializeRepoWithPreExistingVulnerability();
        File.WriteAllText(Path.Combine(_repoDir, "Changed.cs"), "public class Changed { }");

        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        ProcessStartSpec? capturedSpec = null;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var sarifPath = ExtractOutputSarifPath(spec);
                File.WriteAllText(sarifPath, """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var runner = CreateRunner(processMock.Object, installerMock.Object, isWindowsOverride: true);
        var result = await runner.RunAsync(new DevSkimScanRequest(
            new Workspace
            {
                Id = 1,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.ContainerSandbox,
                WslDistribution = "Ubuntu-24.04"
            },
            new ForgeTask { Id = 20, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecuritySastOptions(),
            DeterministicSastStage.DefaultStageId));

        Assert.Equal(SecurityScanStatus.Passed, result.Status);
        Assert.NotNull(capturedSpec);
        Assert.Equal("wsl.exe", capturedSpec!.FileName);
        var argsList = capturedSpec.ArgumentList!.ToList();
        Assert.Equal("-d", argsList[0]);
        Assert.Equal("Ubuntu-24.04", argsList[1]);
        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()), Times.Once);
    }
}
