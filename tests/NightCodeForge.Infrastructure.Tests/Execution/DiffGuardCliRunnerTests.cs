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

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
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

        return new DiffGuardCliRunner(
            processRunner,
            new GitCliRunner(
                new NightCodeForge.Core.Execution.SystemProcessRunner(),
                pathResolverMock.Object,
                wslMetadata.Object,
                NullLogger<GitCliRunner>.Instance),
            gitWorkspaceMock.Object,
            pathResolverMock.Object,
            installer ?? installerMock.Object,
            new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance),
            endpointResolver ?? endpointMock.Object,
            Options.Create(new SecurityOptions { AirGappedMode = airGappedMode }),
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
        Assert.Contains("export PATH=\"$HOME/.dotnet/tools:$PATH\" && exec diffguard", string.Join(' ', cmdArgs));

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
        Assert.Contains("export PATH=\"$HOME/.dotnet/tools:$PATH\" && exec diffguard", joined);
    }
}
