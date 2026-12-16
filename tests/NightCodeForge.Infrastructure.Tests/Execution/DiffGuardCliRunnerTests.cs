using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class DiffGuardCliRunnerTests : IDisposable
{
    private readonly string _repoDir;

    public DiffGuardCliRunnerTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ncf-diffguard-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);
        RunGit("init", "-b", "main");
        RunGit("config", "user.name", "Test User");
        RunGit("config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(_repoDir, "Program.cs"), "Console.WriteLine(\"init\");\n");
        RunGit("add", "Program.cs");
        RunGit("commit", "-m", "initial");
        RunGit("checkout", "-b", "feature/test");
        File.WriteAllText(Path.Combine(_repoDir, "Program.cs"), "Console.WriteLine(\"changed\");\n// new line\n");
        RunGit("add", "Program.cs");
        RunGit("commit", "-m", "feature edit");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_repoDir))
            {
                foreach (var file in Directory.EnumerateFiles(_repoDir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(_repoDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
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
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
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

    private DiffGuardCliRunner CreateRunner(
        IProcessRunner processRunner,
        IDiffGuardEndpointResolver? endpointResolver = null,
        ICompanionToolInstaller? installer = null,
        bool airGappedMode = false,
        bool useWslOverride = false)
    {
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var wslMetadata = new Mock<IWslMetadataService>();
        wslMetadata.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetadata.Setup(m => m.GetDefaultUserName()).Returns("user");

        var pathResolverMock = new Mock<IWorkspacePathResolver> { CallBase = true };
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu");
        pathResolverMock.Setup(p => p.GetWslUserName()).Returns("user");

        var gitWorkspaceMock = new Mock<IGitWorkspaceManager>();
        gitWorkspaceMock
            .Setup(g => g.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Workspace _, int _, string candidate, CancellationToken _) => candidate);

        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(
                UseLlmJudge: true,
                LlmProvider: "ollama",
                LlmModel: "jetelain/Flint",
                LlmEndpoint: "http://172.24.16.1:11434",
                ApiKey: null,
                JudgeModelUnavailable: false,
                ImplementationModelId: "qwen3.8",
                ModelFamilyWarningNotice: null));

        IGitCliRunner gitCliRunner = new GitCliRunner(
            new NightCodeForge.Core.Execution.SystemProcessRunner(),
            pathResolverMock.Object,
            wslMetadata.Object,
            NullLogger<GitCliRunner>.Instance);

        if (useWslOverride && !OperatingSystem.IsWindows())
        {
            gitCliRunner = new SimulatedWslUncGitCliRunner(gitCliRunner);
        }

        return new DiffGuardCliRunner(
            processRunner,
            gitCliRunner,
            gitWorkspaceMock.Object,
            pathResolverMock.Object,
            installer ?? installerMock.Object,
            new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance),
            endpointResolver ?? endpointMock.Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<SecurityOptions>(new SecurityOptions { AirGappedMode = airGappedMode }),
            useWslOverride,
            NullLogger<DiffGuardCliRunner>.Instance);
    }

    [Fact]
    public async Task ScanAsync_WslOpenAiMode_ForwardsApiKeyViaWslEnv_DoesNotPassCliKey_AndCleansScratchFiles()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(
                UseLlmJudge: true,
                LlmProvider: "openai",
                LlmModel: "gpt-4.1",
                LlmEndpoint: "https://api.example.com/v1",
                ApiKey: "sk-super-secret",
                JudgeModelUnavailable: false,
                ImplementationModelId: "qwen3.8",
                ModelFamilyWarningNotice: null));

        ProcessStartSpec? capturedSpec = null;
        string? sarifPathOnDisk = null;
        string? configPathOnDisk = null;

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var args = spec.ArgumentList!.ToList();
                var cfgWsl = args[args.IndexOf("--config") + 1];
                var sarifWsl = args[args.IndexOf("--sarif") + 1];
                var mdWsl = args[args.IndexOf("--markdown") + 1];

                configPathOnDisk = WslPathConverter.ToWindowsPath(cfgWsl);
                sarifPathOnDisk = WslPathConverter.ToWindowsPath(sarifWsl);
                var mdPathOnDisk = WslPathConverter.ToWindowsPath(mdWsl);

                Assert.True(File.Exists(configPathOnDisk));
                File.WriteAllText(sarifPathOnDisk, """
                {
                  "version": "2.1.0",
                  "runs": [{
                    "tool": { "driver": { "name": "diffguard" } },
                    "results": [{
                      "ruleId": "NET-URL-001",
                      "level": "warning",
                      "message": { "text": "Unverified endpoint https://evil.example/api" },
                      "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "Program.cs" }, "region": { "startLine": 2 } } }]
                    }]
                  }]
                }
                """);
                File.WriteAllText(mdPathOnDisk, "### DiffGuard Markdown\n1 warning");
                spec.OnStandardOutput?.Invoke("Detected NET-URL-001");
                return new ProcessExecutionResult(2, "Detected NET-URL-001", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: true);
        var streamedLines = new List<string>();
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main", WslDistribution = "Ubuntu" },
            new ForgeTask { Id = 77, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { TimeoutSeconds = 450, FilterDeletedLines = true, FailClosedOnError = false },
            "post-review-verification-security-guardrail",
            line => streamedLines.Add(line)));

        Assert.NotNull(capturedSpec);
        Assert.Equal("wsl.exe", capturedSpec!.FileName);
        Assert.Equal(450, capturedSpec.TimeoutSeconds);
        var cmdArgs = capturedSpec.ArgumentList!.ToList();
        Assert.Contains("--no-prompt-injection", cmdArgs);
        Assert.Contains("--filter-deleted-lines", cmdArgs);
        Assert.Contains("--fail-open-on-llm-error", cmdArgs);
        Assert.DoesNotContain("--llm-api-key", cmdArgs);
        Assert.DoesNotContain("sk-super-secret", cmdArgs);
        Assert.DoesNotContain("sk-super-secret", result.ExecutedCommand);
        Assert.Contains($"{WslDotnetShellBootstrap.BootstrapSnippet} && exec diffguard", string.Join(' ', cmdArgs));

        Assert.NotNull(capturedSpec.EnvironmentVariables);
        Assert.Equal("sk-super-secret", capturedSpec.EnvironmentVariables![SecurityConstants.DiffGuardApiKeyEnvironmentVariable]);
        Assert.Contains("DIFFGUARD_API_KEY/u", capturedSpec.EnvironmentVariables[SecurityConstants.WslEnvEnvironmentVariable]);

        Assert.Single(streamedLines);
        Assert.Equal(1, result.Report.BlockingCount);
        Assert.Equal("evil.example", Assert.Single(result.Report.Findings).AllowlistTarget);
        Assert.Equal("### DiffGuard Markdown\n1 warning", result.Report.MarkdownSummary);
        Assert.True(result.Report.AddedLinesCount > 0);
        Assert.Equal(1, result.Report.ScannedFilesCount);

        // Scratch files deleted and git working tree untouched
        Assert.False(File.Exists(configPathOnDisk!));
        Assert.False(File.Exists(sarifPathOnDisk!));
        Assert.Equal(string.Empty, ReadGitStatusPorcelain());
    }

    [Fact]
    public async Task ScanAsync_WhenJudgeUnavailable_RunsNoLlmAndAppendsSyntheticFindingRespectingFailClosedOnError()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(
                UseLlmJudge: false,
                LlmProvider: "ollama",
                LlmModel: null,
                LlmEndpoint: "http://localhost:11434",
                ApiKey: null,
                JudgeModelUnavailable: true,
                ImplementationModelId: "qwen3.8",
                ModelFamilyWarningNotice: null));

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                Assert.Contains("--no-llm", args);
                var sarifPath = args[args.IndexOf("--sarif") + 1];
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: false);

        var failClosedResult = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { FailClosedOnError = true },
            "stage6"));

        Assert.Equal(SecurityScanStatus.Failed, failClosedResult.Report.Status);
        Assert.Equal(1, failClosedResult.Report.BlockingCount);
        var closedFinding = Assert.Single(failClosedResult.Report.Findings);
        Assert.Equal(SecurityConstants.LlmJudgeUnavailableRuleId, closedFinding.RuleId);
        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, closedFinding.Disposition);
        Assert.DoesNotContain("jetelain/", closedFinding.Recommendation ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jetelain/", closedFinding.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jetelain/", failClosedResult.Report.MarkdownSummary, StringComparison.OrdinalIgnoreCase);

        var failOpenResult = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { FailClosedOnError = false },
            "stage6"));

        Assert.Equal(SecurityScanStatus.Warning, failOpenResult.Report.Status);
        Assert.Equal(0, failOpenResult.Report.BlockingCount);
        Assert.Equal(1, failOpenResult.Report.AdvisoryCount);
        Assert.Equal(SecurityFindingDisposition.Advisory, Assert.Single(failOpenResult.Report.Findings).Disposition);
    }

    [Fact]
    public async Task ScanAsync_ExitCode1OrTimeoutOrAirGappedMissingTool_ThrowsSecurityGuardrailExecutionException()
    {
        var installerMissingMock = new Mock<ICompanionToolInstaller>();
        installerMissingMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var airGappedRunner = CreateRunner(new Mock<IProcessRunner>(MockBehavior.Strict).Object, installer: installerMissingMock.Object, airGappedMode: true);
        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => airGappedRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));
        installerMissingMock.Verify(
            i => i.EnsureToolInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var processErrorMock = new Mock<IProcessRunner>();
        processErrorMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "invalid config"));

        var errorRunner = CreateRunner(processErrorMock.Object);
        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => errorRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));

        var timeoutMock = new Mock<IProcessRunner>();
        timeoutMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(124, string.Empty, "timed out"));

        var timeoutRunner = CreateRunner(timeoutMock.Object);
        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => timeoutRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { TimeoutSeconds = 15 },
            "stage6")));
    }

    [Fact]
    public async Task ScanAsync_ExitCode130_ThrowsOperationCanceledException()
    {
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(130, string.Empty, "canceled"));

        var runner = CreateRunner(processMock.Object);
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 1, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));
    }

    [Fact]
    public async Task ScanAsync_MissingOrMalformedSarif_ThrowsSecurityGuardrailExecutionExceptionWrappingSarifParseException()
    {
        var missingSarifMock = new Mock<IProcessRunner>();
        missingSarifMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "Clean", string.Empty));

        var missingRunner = CreateRunner(missingSarifMock.Object);
        var missingEx = await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => missingRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 2, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));
        Assert.IsType<SarifParseException>(missingEx.InnerException);

        var malformedSarifMock = new Mock<IProcessRunner>();
        malformedSarifMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = args[args.IndexOf("--sarif") + 1];
                File.WriteAllText(sarifPath, "{ invalid json");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var malformedRunner = CreateRunner(malformedSarifMock.Object);
        var malformedEx = await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => malformedRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 3, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));
        Assert.IsType<SarifParseException>(malformedEx.InnerException);
    }

    [Fact]
    public async Task ScanAsync_RedactsApiKeyInStreamedLines_RawOutput_AndExceptions()
    {
        const string secret = "sk-live-secret-999";
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(
                UseLlmJudge: true,
                LlmProvider: "openai",
                LlmModel: "gpt-4.1",
                LlmEndpoint: "https://api.example.com/v1",
                ApiKey: secret,
                JudgeModelUnavailable: false,
                ImplementationModelId: "qwen3.8",
                ModelFamilyWarningNotice: null));

        var streamedLines = new List<string>();
        var successProcessMock = new Mock<IProcessRunner>();
        successProcessMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = args[args.IndexOf("--sarif") + 1];
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                spec.OnStandardOutput?.Invoke($"Bearer {secret} rejected");
                return new ProcessExecutionResult(0, $"stdout {secret}", $"stderr {secret}");
            });

        var runner = CreateRunner(successProcessMock.Object, endpointMock.Object, useWslOverride: false);
        var scanResult = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 4, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6",
            line => streamedLines.Add(line)));

        Assert.Single(streamedLines);
        Assert.DoesNotContain(secret, streamedLines[0]);
        Assert.Contains("[REDACTED]", streamedLines[0]);
        Assert.DoesNotContain(secret, scanResult.RawOutput);
        Assert.DoesNotContain(secret, scanResult.ExecutedCommand);

        var failProcessMock = new Mock<IProcessRunner>();
        failProcessMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, $"auth failed for {secret}"));

        var failRunner = CreateRunner(failProcessMock.Object, endpointMock.Object, useWslOverride: false);
        var failEx = await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => failRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 5, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6")));
        Assert.DoesNotContain(secret, failEx.Message);
        Assert.Contains("[REDACTED]", failEx.Message);
    }

    [Fact]
    public async Task ScanAsync_WhenUseLlmJudgeFalse_DoesNotForwardApiKeyEvenIfPresent()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(
                UseLlmJudge: false,
                LlmProvider: "openai",
                LlmModel: null,
                LlmEndpoint: "https://api.example.com/v1",
                ApiKey: "sk-should-not-leak",
                JudgeModelUnavailable: true,
                ImplementationModelId: null,
                ModelFamilyWarningNotice: null));

        ProcessStartSpec? capturedSpec = null;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                var mdPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--markdown") + 1]);
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                File.WriteAllText(mdPath, "### DiffGuard\nClean");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: true);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main", WslDistribution = "Ubuntu" },
            new ForgeTask { Id = 6, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { FailClosedOnError = true },
            "stage6"));

        Assert.NotNull(capturedSpec);
        Assert.Null(capturedSpec!.EnvironmentVariables);
        Assert.Contains(SecurityConstants.LlmJudgeUnavailableRuleId, result.Report.MarkdownSummary);
        Assert.Contains("FailClosedOnError=true", result.Report.MarkdownSummary);
    }

    [Theory]
    [InlineData(null, "DIFFGUARD_API_KEY/u")]
    [InlineData("FOO/u", "FOO/u:DIFFGUARD_API_KEY/u")]
    [InlineData("DIFFGUARD_API_KEY/u:FOO/p", "DIFFGUARD_API_KEY/u:FOO/p")]
    [InlineData("DIFFGUARD_API_KEY", "DIFFGUARD_API_KEY")]
    [InlineData("DIFFGUARD_API_KEY/w", "DIFFGUARD_API_KEY")]
    [InlineData("DIFFGUARD_API_KEY/w/p", "DIFFGUARD_API_KEY/p")]
    [InlineData("DIFFGUARD_API_KEY/wp", "DIFFGUARD_API_KEY/p")]
    public void BuildEnvironmentVariables_HandlesWslEnvFlagsCorrectly(string? existingWslEnv, string expectedWslEnv)
    {
        var env = DiffGuardCliRunner.BuildEnvironmentVariables(useWsl: true, "sk-test", existingWslEnv);

        Assert.NotNull(env);
        Assert.Equal("sk-test", env![SecurityConstants.DiffGuardApiKeyEnvironmentVariable]);
        Assert.Equal(expectedWslEnv, env[SecurityConstants.WslEnvEnvironmentVariable]);
    }

    [Fact]
    public void BuildProcessStartSpec_PreambleExpandsTildeSafely()
    {
        var spec = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/work/repo",
            "/tmp/repo",
            ["--base", "main"],
            useWsl: true,
            wslDistribution: "Ubuntu",
            timeoutSeconds: 60,
            apiKey: null,
            onOutputLine: null);

        var joined = string.Join(' ', spec.ArgumentList!);
        Assert.Contains("case \"$dir\" in '~')", joined);
        Assert.Contains("'~/'" , joined);
        Assert.Contains($"{WslDotnetShellBootstrap.BootstrapSnippet} && exec diffguard", joined);
    }

    [Fact]
    public void BuildCliArgs_DefensivelyMapsInfoSeverityToLow()
    {
        var args = DiffGuardCliRunner.BuildCliArgs(
            "main",
            "/tmp/cfg.json",
            "/tmp/out.sarif",
            "/tmp/out.md",
            new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Info, EnableLlmJudge = false },
            new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        var idx = args.IndexOf("--min-severity");
        Assert.True(idx >= 0);
        Assert.Equal("low", args[idx + 1]);
    }

    [Fact]
    public async Task ScanAsync_ExitCode2WithOnlyErrorFindingsUnderCriticalThreshold_FailsClosedWithHumanReviewRequired()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                var mdPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--markdown") + 1]);
                File.WriteAllText(sarifPath, """
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": { "driver": { "name": "diffguard" } },
                      "results": [
                        {
                          "ruleId": "LLM-JUDGE-001",
                          "level": "error",
                          "message": { "text": "Critical LLM backdoor" },
                          "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Auth.cs" }, "region": { "startLine": 7 } } }]
                        }
                      ]
                    }
                  ]
                }
                """);
                File.WriteAllText(mdPath, "### DiffGuard\n1 risk detected");
                return new ProcessExecutionResult(2, "Risk detected", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: false);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 15, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Critical, EnableLlmJudge = false },
            "stage6"));

        Assert.Equal(SecurityScanStatus.Failed, result.Report.Status);
        Assert.Equal(1, result.Report.BlockingCount);
        var finding = Assert.Single(result.Report.Findings);
        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, finding.Disposition);
        Assert.Equal(SecurityFindingSeverity.Critical, finding.Severity);
    }

    [Fact]
    public async Task ScanAsync_AutoInstallSequence_SucceedsAndThrowsWhenPostInstallVerifyFails()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        var probeCount = 0;
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++probeCount >= 2);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, installerMock.Object, useWslOverride: false);
        var ok = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 16, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { EnableLlmJudge = false },
            "stage6"));

        Assert.Equal(SecurityScanStatus.Passed, ok.Report.Status);
        installerMock.Verify(i => i.EnsureToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()), Times.Once);

        // Now simulate post-install verification failure
        var failingInstallerMock = new Mock<ICompanionToolInstaller>();
        failingInstallerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var failingRunner = CreateRunner(processMock.Object, endpointMock.Object, failingInstallerMock.Object, useWslOverride: false);
        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => failingRunner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 17, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { EnableLlmJudge = false },
            "stage6")));
    }

    [Fact]
    public async Task ScanAsync_ImpactEstimation_SkipsLockedAndBinaryFilesWithoutCollapsingToZero()
    {
        var textFile = Path.Combine(_repoDir, "Text.cs");
        var lockedFile = Path.Combine(_repoDir, "Locked.cs");
        var binFile = Path.Combine(_repoDir, "Data.bin");
        File.WriteAllText(textFile, string.Join('\n', Enumerable.Range(1, 100).Select(i => $"// line {i}")));
        File.WriteAllText(lockedFile, "// locked");
        File.WriteAllBytes(binFile, [0x00, 0x0A, 0x0A, 0x0A]);
        RunGit("add", "Text.cs", "Locked.cs", "Data.bin");
        RunGit("commit", "-m", "Add files");

        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        // Exclusively lock Locked.cs so FileStream read fails with IOException
        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: false);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 18, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { EnableLlmJudge = false },
            "stage6"));

        Assert.True(result.Report.CodebaseImpactPercent > 0);
    }

    [Fact]
    public async Task ScanAsync_CustomWslDistroExt4WorkingDir_RoutesGitToWslUnc_ResolvesOriginBase_AndDecodesNullSeparatedImpact()
    {
        var tempExt4HostDir = Path.Combine(Path.GetTempPath(), $"ncf-diffguard-unc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempExt4HostDir);
        File.WriteAllText(Path.Combine(tempExt4HostDir, "App.cs"), "line1\nline2\nline3\nline4\n");

        try
        {
            var gitCliMock = new Mock<IGitCliRunner>();
            var recordedWorkingDirs = new List<string>();

            gitCliMock
                .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string workDir, IEnumerable<string> args, int? _, CancellationToken _) =>
                {
                    recordedWorkingDirs.Add(workDir);
                    var argList = args.ToList();
                    if (argList.Contains("rev-parse"))
                    {
                        var refArg = argList[^1];
                        return refArg.StartsWith("origin/main", StringComparison.Ordinal)
                            ? new GitCommandResult(0, "abc123", string.Empty, TimeSpan.FromMilliseconds(1))
                            : new GitCommandResult(1, string.Empty, "missing", TimeSpan.FromMilliseconds(1));
                    }

                    if (argList.Contains("--numstat"))
                    {
                        return new GitCommandResult(0, "2\t0\tApp.cs\n", string.Empty, TimeSpan.FromMilliseconds(1));
                    }

                    return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(1));
                });

            gitCliMock
                .Setup(g => g.ExecuteRawAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string workDir, IEnumerable<string> args, int? _, CancellationToken _) =>
                {
                    recordedWorkingDirs.Add(workDir);
                    var bytes = System.Text.Encoding.UTF8.GetBytes("App.cs\0");
                    return new GitRawCommandResult(0, bytes, string.Empty, TimeSpan.FromMilliseconds(1));
                });

            var pathResolverMock = new Mock<IWorkspacePathResolver> { CallBase = true };
            pathResolverMock.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu");
            pathResolverMock.Setup(p => p.GetWslUserName()).Returns("dev");

            var gitWorkspaceMock = new Mock<IGitWorkspaceManager>();
            gitWorkspaceMock
                .Setup(g => g.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DirectoryNotFoundException("no canonical clone"));

            var installerMock = new Mock<ICompanionToolInstaller>();
            installerMock
                .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            installerMock
                .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var endpointMock = new Mock<IDiffGuardEndpointResolver>();
            endpointMock
                .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

            var processMock = new Mock<IProcessRunner>();
            processMock
                .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
                {
                    var args = spec.ArgumentList!.ToList();
                    Assert.Equal("origin/main", args[args.IndexOf("--base") + 1]);
                    var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                    File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                    return new ProcessExecutionResult(0, "Clean", string.Empty);
                });

            // Use a mock for WslUnc resolution? Wait: ResolveHostWorkingDirectory returns \\wsl.localhost\Ubuntu-24.04\home\dev\repo.
            // To exercise ResolveGitWorkingDirectory AND Directory.Exists(hostWorkingDirectory) without a real WSL share,
            // verify ResolveGitWorkingDirectory directly + execute with host path fallback for ls-files.
            const string expectedUnc = @"\\wsl.localhost\Ubuntu-24.04\home\dev\repo";
            Assert.Equal(expectedUnc, DiffGuardCliRunner.ResolveGitWorkingDirectory("/home/dev/repo", expectedUnc, useWsl: true));

            var runner = new DiffGuardCliRunner(
                processMock.Object,
                gitCliMock.Object,
                gitWorkspaceMock.Object,
                pathResolverMock.Object,
                installerMock.Object,
                new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance),
                endpointMock.Object,
                new NightCodeForge.Core.Inference.StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
                isWindowsOverride: true,
                NullLogger<DiffGuardCliRunner>.Instance);

            var scanResult = await runner.ScanAsync(new DiffGuardScanRequest(
                new Workspace { Id = 1, RepositoryPath = "/home/dev/repo", DefaultBaseBranch = "main", WslDistribution = "Ubuntu-24.04" },
                new ForgeTask { Id = 41, WorkspaceId = 1, BaseBranch = "main" },
                "/home/dev/repo",
                new SecurityGuardrailOptions { EnableLlmJudge = false },
                "stage6"));

            Assert.Equal(SecurityScanStatus.Passed, scanResult.Report.Status);
            Assert.NotEmpty(recordedWorkingDirs);
            Assert.All(recordedWorkingDirs, dir => Assert.Equal(expectedUnc, dir));

            // Also verify ExecuteRawAsync ls-files -z decodes null-separated files when hostWorkingDirectory exists
            pathResolverMock.Setup(p => p.ToHostPath(tempExt4HostDir, null)).Returns(tempExt4HostDir);
            var hostRunner = new DiffGuardCliRunner(
                processMock.Object,
                gitCliMock.Object,
                gitWorkspaceMock.Object,
                pathResolverMock.Object,
                installerMock.Object,
                new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance),
                endpointMock.Object,
                new NightCodeForge.Core.Inference.StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
                isWindowsOverride: false,
                NullLogger<DiffGuardCliRunner>.Instance);

            var impactResult = await hostRunner.ScanAsync(new DiffGuardScanRequest(
                new Workspace { Id = 1, RepositoryPath = tempExt4HostDir, DefaultBaseBranch = "main" },
                new ForgeTask { Id = 42, WorkspaceId = 1, BaseBranch = "main" },
                tempExt4HostDir,
                new SecurityGuardrailOptions { EnableLlmJudge = false },
                "stage6"));

            Assert.Equal(50.0, impactResult.Report.CodebaseImpactPercent);
            gitCliMock.Verify(
                g => g.ExecuteRawAsync(
                    tempExt4HostDir,
                    It.Is<IEnumerable<string>>(a => a.Contains("ls-files") && a.Contains("-z")),
                    It.IsAny<int?>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
        finally
        {
            Directory.Delete(tempExt4HostDir, recursive: true);
        }
    }

    [Fact]
    public void BuildProcessStartSpec_NonWslWithTildeCliWorkDir_UsesExistingHostWorkDirOrNull()
    {
        var specExisting = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/repo",
            _repoDir,
            ["--base", "main"],
            useWsl: false,
            wslDistribution: null,
            timeoutSeconds: 60,
            apiKey: null,
            onOutputLine: null,
            isWindowsHost: false);

        Assert.Equal("bash", specExisting.FileName);
        Assert.Equal(_repoDir, specExisting.WorkingDirectory);

        var missingHostDir = Path.Combine(Path.GetTempPath(), $"ncf-missing-{Guid.NewGuid():N}");
        var specMissing = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/repo",
            missingHostDir,
            ["--base", "main"],
            useWsl: false,
            wslDistribution: null,
            timeoutSeconds: 60,
            apiKey: null,
            onOutputLine: null,
            isWindowsHost: false);

        Assert.Null(specMissing.WorkingDirectory);
    }

    [Fact]
    public void BuildProcessStartSpec_WindowsBareHost_ResolvesExeDirectlyWithArgumentListExpandedWorkDirAndPrependedPath()
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "ncf-win-profile");
        var expectedToolsDir = Path.Combine(userProfile, ".dotnet", "tools");
        var expectedExe = Path.Combine(expectedToolsDir, "diffguard.exe");

        var specWithExe = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/repo",
            "~/repo",
            ["--base", "main", "--head", "HEAD"],
            useWsl: false,
            wslDistribution: null,
            timeoutSeconds: 120,
            apiKey: "sk-win-secret",
            onOutputLine: null,
            isWindowsHost: true,
            userProfileOverride: userProfile,
            existingPathOverride: @"C:\Windows\System32",
            fileExists: p => string.Equals(p, expectedExe, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expectedExe, specWithExe.FileName);
        Assert.Equal(["--base", "main", "--head", "HEAD"], specWithExe.ArgumentList!.ToList());
        Assert.DoesNotContain("bash", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wsl", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cmd", specWithExe.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(userProfile, "repo"), specWithExe.WorkingDirectory);
        Assert.NotNull(specWithExe.EnvironmentVariables);
        Assert.Equal($"{expectedToolsDir};C:\\Windows\\System32", specWithExe.EnvironmentVariables!["PATH"]);
        Assert.Equal("sk-win-secret", specWithExe.EnvironmentVariables[SecurityConstants.DiffGuardApiKeyEnvironmentVariable]);
        Assert.False(specWithExe.EnvironmentVariables.ContainsKey(SecurityConstants.WslEnvEnvironmentVariable));

        // Falls back to bare command when .exe is absent, avoids duplicate PATH prefixing, and keeps PATH when apiKey is null
        var specFallback = DiffGuardCliRunner.BuildProcessStartSpec(
            _repoDir,
            _repoDir,
            ["--base", "main"],
            useWsl: false,
            wslDistribution: null,
            timeoutSeconds: 60,
            apiKey: null,
            onOutputLine: null,
            isWindowsHost: true,
            userProfileOverride: userProfile,
            existingPathOverride: $"{expectedToolsDir};C:\\Windows\\System32",
            fileExists: _ => false);

        Assert.Equal(SecurityConstants.DiffGuardToolCommand, specFallback.FileName);
        Assert.NotNull(specFallback.EnvironmentVariables);
        Assert.Equal($"{expectedToolsDir};C:\\Windows\\System32", specFallback.EnvironmentVariables!["PATH"]);
        Assert.False(specFallback.EnvironmentVariables.ContainsKey(SecurityConstants.DiffGuardApiKeyEnvironmentVariable));
    }

    [Fact]
    public async Task ScanAsync_WindowsBareHost_RunsNativelyWithoutWsl_AndAutoInstallsWithHostDotnet()
    {
        var probeCount = 0;
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++probeCount >= 2);
        installerMock
            .Setup(i => i.EnsureToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(
                It.Is<DiffGuardEndpointResolutionRequest>(r => !r.UseWsl && r.WslDistribution == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        ProcessStartSpec? capturedSpec = null;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var args = spec.ArgumentList!.ToList();
                var sarifPath = args[args.IndexOf("--sarif") + 1];
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, installerMock.Object, useWslOverride: true);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace
            {
                Id = 1,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                WslDistribution = "Ubuntu"
            },
            new ForgeTask { Id = 88, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6"));

        Assert.Equal(SecurityScanStatus.Passed, result.Report.Status);
        Assert.NotNull(capturedSpec);
        Assert.NotEqual("wsl.exe", capturedSpec!.FileName);
        Assert.NotEqual("bash", capturedSpec.FileName);
        Assert.NotEqual("cmd.exe", capturedSpec.FileName);
        Assert.Contains("--no-llm", capturedSpec.ArgumentList!);
        Assert.NotNull(capturedSpec.EnvironmentVariables);
        Assert.True(capturedSpec.EnvironmentVariables!.ContainsKey("PATH"));

        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        installerMock.Verify(i => i.EnsureToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, false, null, It.IsAny<CancellationToken>()), Times.Once);
        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, true, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ScanAsync_WindowsContainerSandbox_UsesWslAndPropagatesWslDistribution()
    {
        var installerMock = new Mock<ICompanionToolInstaller>();
        installerMock
            .Setup(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(
                It.Is<DiffGuardEndpointResolutionRequest>(r => r.UseWsl && r.WslDistribution == "Ubuntu-24.04"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        ProcessStartSpec? capturedSpec = null;
        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpec = spec;
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(0, "Clean", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, installerMock.Object, useWslOverride: true);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace
            {
                Id = 1,
                RepositoryPath = _repoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.ContainerSandbox,
                WslDistribution = "Ubuntu-24.04"
            },
            new ForgeTask { Id = 89, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions(),
            "stage6"));

        Assert.Equal(SecurityScanStatus.Passed, result.Report.Status);
        Assert.NotNull(capturedSpec);
        Assert.Equal("wsl.exe", capturedSpec!.FileName);
        var argsList = capturedSpec.ArgumentList!.ToList();
        Assert.Equal("-d", argsList[0]);
        Assert.Equal("Ubuntu-24.04", argsList[1]);
        installerMock.Verify(i => i.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()), Times.Once);
        endpointMock.Verify(
            e => e.ResolveAsync(
                It.Is<DiffGuardEndpointResolutionRequest>(r => r.UseWsl && r.WslDistribution == "Ubuntu-24.04"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ScanAsync_ExitCode2WithEmptySarifAndInfoMinSeverity_UsesCanonicalRuleIdAndClampsToLow()
    {
        var endpointMock = new Mock<IDiffGuardEndpointResolver>();
        endpointMock
            .Setup(e => e.ResolveAsync(It.IsAny<DiffGuardEndpointResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiffGuardEndpointResolution(false, null, null, null, null, false, null, null));

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = spec.ArgumentList!.ToList();
                var sarifPath = WslPathConverter.ToWindowsPath(args[args.IndexOf("--sarif") + 1]);
                File.WriteAllText(sarifPath, """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"diffguard"}},"results":[]}]}""");
                return new ProcessExecutionResult(2, "Risk detected", string.Empty);
            });

        var runner = CreateRunner(processMock.Object, endpointMock.Object, useWslOverride: false);
        var result = await runner.ScanAsync(new DiffGuardScanRequest(
            new Workspace { Id = 1, RepositoryPath = _repoDir, DefaultBaseBranch = "main" },
            new ForgeTask { Id = 43, WorkspaceId = 1, BaseBranch = "main" },
            _repoDir,
            new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Info, EnableLlmJudge = false },
            "stage6"));

        Assert.Equal(SecurityScanStatus.Failed, result.Report.Status);
        var finding = Assert.Single(result.Report.Findings);
        Assert.Equal(SecurityConstants.DiffGuardRiskDetectedRuleId, finding.RuleId);
        Assert.Equal(SecurityFindingSeverity.Low, finding.Severity);
        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, finding.Disposition);
    }

    [Fact]
    public async Task SimulatedWslUncGitCliRunner_ExtractsLinuxPathFromWslUncWorkingDirectory()
    {
        const string uncLocalhostPath = @"\\wsl.localhost\Ubuntu\tmp\ncf-repo";
        const string uncDollarPath = @"\\wsl$\Ubuntu\tmp\ncf-repo";
        const string expectedLinuxPath = "/tmp/ncf-repo";
        const string nativePath = "/tmp/native-repo";
        var env = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };

        var innerMock = new Mock<IGitCliRunner>();
        innerMock
            .Setup(g => g.ExecuteAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "ok", string.Empty, TimeSpan.Zero));
        innerMock
            .Setup(g => g.ExecuteAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), 30, env, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "ok-env", string.Empty, TimeSpan.Zero));
        innerMock
            .Setup(g => g.ExecuteRawAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitRawCommandResult(0, [1, 2], string.Empty, TimeSpan.Zero));
        innerMock
            .Setup(g => g.ExecuteRawAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), 45, env, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitRawCommandResult(0, [3, 4], string.Empty, TimeSpan.Zero));
        innerMock
            .Setup(g => g.ExecuteAsync(nativePath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "native", string.Empty, TimeSpan.Zero));

        var sim = new SimulatedWslUncGitCliRunner(innerMock.Object);

        var res = await sim.ExecuteAsync(uncLocalhostPath, ["status"]);
        var resDollarEnv = await sim.ExecuteAsync(uncDollarPath, ["status"], 30, env);
        var raw = await sim.ExecuteRawAsync(uncLocalhostPath, ["ls-files", "-z"]);
        var rawDollarEnv = await sim.ExecuteRawAsync(uncDollarPath, ["ls-files", "-z"], 45, env);
        var nativeRes = await sim.ExecuteAsync(nativePath, ["status"]);

        Assert.Equal("ok", res.StandardOutput);
        Assert.Equal("ok-env", resDollarEnv.StandardOutput);
        Assert.Equal([1, 2], raw.StandardOutputBytes);
        Assert.Equal([3, 4], rawDollarEnv.StandardOutputBytes);
        Assert.Equal("native", nativeRes.StandardOutput);
        innerMock.Verify(g => g.ExecuteAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()), Times.Once);
        innerMock.Verify(g => g.ExecuteAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), 30, env, It.IsAny<CancellationToken>()), Times.Once);
        innerMock.Verify(g => g.ExecuteRawAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()), Times.Once);
        innerMock.Verify(g => g.ExecuteRawAsync(expectedLinuxPath, It.IsAny<IEnumerable<string>>(), 45, env, It.IsAny<CancellationToken>()), Times.Once);
        innerMock.Verify(g => g.ExecuteAsync(nativePath, It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class SimulatedWslUncGitCliRunner(IGitCliRunner inner) : IGitCliRunner
    {
        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(NormalizeWorkingDirectory(workingDirectory), argumentsList, timeoutSeconds, cancellationToken);

        public Task<GitCommandResult> ExecuteAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(NormalizeWorkingDirectory(workingDirectory), argumentsList, timeoutSeconds, environmentVariables, cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(NormalizeWorkingDirectory(workingDirectory), argumentsList, timeoutSeconds, cancellationToken);

        public Task<GitRawCommandResult> ExecuteRawAsync(
            string workingDirectory,
            IEnumerable<string> argumentsList,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? environmentVariables,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteRawAsync(NormalizeWorkingDirectory(workingDirectory), argumentsList, timeoutSeconds, environmentVariables, cancellationToken);

        private static string NormalizeWorkingDirectory(string workingDirectory) =>
            WslPathConverter.TryExtractWslUnc(workingDirectory, out _, out var linuxPath)
                ? linuxPath
                : workingDirectory;
    }
}
