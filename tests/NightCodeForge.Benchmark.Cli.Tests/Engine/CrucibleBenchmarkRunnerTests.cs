using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow.Filtering;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI.Tools;

namespace NightCodeForge.Benchmark.Cli.Tests.Engine;

public sealed class CrucibleBenchmarkRunnerTests : IDisposable
{
    private readonly string _tempDir;

    public CrucibleBenchmarkRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-bench-runner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CapturesTelemetryExportsPredictionsAndAggregatesSummary()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-cs","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix C# bug","fail_to_pass":["T1"]}""",
            """{"instance_id":"inst-py","language":"python","repo":"owner/py","base_commit":"c2","problem_statement":"Fix Py bug","fail_to_pass":["t2"]}"""
        ]));

        var outDir = Path.Combine(_tempDir, "out");
        var wks1 = Path.Combine(_tempDir, "wks-cs");
        var wks2 = Path.Combine(_tempDir, "wks-py");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-cs"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-cs", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-py"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-py", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks1, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks2, "c2", It.IsAny<CancellationToken>())).ReturnsAsync("diff --git a/a.py b/a.py\n+fix");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (_, ct) =>
            {
                CrucibleDispatchTelemetryScope.Current?.Record(LenientDispatchEventType.ToolAliasResolved, "run_command", CanonicalToolNames.Bash);
                CrucibleDispatchTelemetryScope.Current?.Record(LenientDispatchEventType.ParameterAliasResolved, "file_path", "path");

                var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Bash,
                    toolArguments: """{"command":"csnav find --query Foo"}""",
                    metadataJson: """{"CallId":"call-b1"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.ToolResult, toolName: CanonicalToolNames.Bash,
                    metadataJson: JsonSerializer.Serialize(new
                    {
                        CallId = "call-b1",
                        BashAudit = new BashExecutionAuditEntry("csnav find --query Foo", 0, null, "ok", 2, 2, false, false)
                    }), cancellationToken: ct);

                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Bash,
                    toolArguments: """{"command":"codecondenser analyze"}""",
                    metadataJson: """{"CallId":"call-b2"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.ToolResult, toolName: CanonicalToolNames.Bash,
                    metadataJson: JsonSerializer.Serialize(new
                    {
                        CallId = "call-b2",
                        BashAudit = new BashExecutionAuditEntry("codecondenser analyze", 0, null, "ok", 2, 2, false, false)
                    }), cancellationToken: ct);

                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Edit,
                    metadataJson: """{"CallId":"call-e1"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.ToolResult, toolName: CanonicalToolNames.Edit,
                    isError: true, metadataJson: """{"CallId":"call-e1"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Edit,
                    metadataJson: """{"CallId":"call-e2"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.ToolResult, toolName: CanonicalToolNames.Edit,
                    isError: false, metadataJson: """{"CallId":"call-e2"}""", cancellationToken: ct);

                return AgentRunResult.Completed(
                    new AgentRunMetrics(DurationMs: 500, PromptTokens: 120, CompletionTokens: 60, TotalTokens: 180),
                    summary: "Fixed");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-cs"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0, FailToPassPassed = 1, FailToPassTotal = 1 });
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-py"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = false, DeterministicScore = 0.0, FailToPassPassed = 0, FailToPassTotal = 1 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.Ollama, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var envProvider = new Mock<IExecutionEnvironmentProvider>();

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            envProvider.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "qwen3-coder",
            DisplayName = "Qwen3 Coder",
            ModelName = "qwen3-coder:30b",
            EnableStackSkills = true
        };

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "smoke",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [candidate],
            ExecutionMode = ExecutionMode.BareHost,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434"
        });

        Assert.Equal(2, report.Results.Count);
        Assert.Single(report.Summaries);

        var summary = report.Summaries[0];
        Assert.Equal(2, summary.TotalInstances);
        Assert.Equal(1, summary.PassedInstances);
        Assert.Equal(1, summary.FailedInstances);
        Assert.Equal(0.5, summary.PassRate, 2);
        Assert.Equal(0.5, summary.EditFailureRate, 2);
        Assert.Equal(2, summary.TotalCsNavBashCalls);
        Assert.Equal(2, summary.TotalCodeCondenserBashCalls);
        Assert.Equal(4, summary.TotalDispatcherRepairs);
        Assert.Equal(2, summary.ByLanguage.Count);

        var predictionsFile = Path.Combine(outDir, "qwen3-coder", BenchmarkPaths.PredictionsFileName);
        Assert.True(File.Exists(predictionsFile));
        var predictionLines = await File.ReadAllLinesAsync(predictionsFile);
        Assert.Equal(2, predictionLines.Length);
        Assert.Contains("\"instance_id\":\"inst-cs\"", predictionLines[0]);
        Assert.True(File.Exists(Path.Combine(outDir, BenchmarkPaths.ResultsFileName)));

        // Verify resume skips already completed (candidate, instance) pairs
        harness.Invocations.Clear();
        var resumedOutDir = Path.Combine(_tempDir, "out-resumed");
        var resumedReport = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "smoke",
            DatasetPath = datasetPath,
            OutputDirectory = resumedOutDir,
            Candidates = [candidate],
            ExecutionMode = ExecutionMode.BareHost,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            ResumeFromDir = outDir
        });

        Assert.Equal(2, resumedReport.Results.Count);
        harness.Verify(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(File.Exists(Path.Combine(resumedOutDir, "qwen3-coder", BenchmarkPaths.PredictionsFileName)));
    }

    [Fact]
    public async Task RunAsync_CleansUpScopeEnvironment_UsesAgentDurationForTokensPerSecond_AndFailsOnAbnormalCancelledStatus()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-edge.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"i-ok","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""",
            """{"instance_id":"i-cancelled","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 2"}"""
        ]));

        var wks1 = Path.Combine(_tempDir, "wks-ok");
        var wks2 = Path.Combine(_tempDir, "wks-cancel");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "i-ok"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "i-ok", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "i-cancelled"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "i-cancelled", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks1, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                if (string.Equals(ctx.ForgeTask.Title, "Fix 2", StringComparison.Ordinal))
                {
                    return Task.FromResult(AgentRunResult.Cancelled("External abort", new AgentRunMetrics(DurationMs: 50)));
                }

                return Task.FromResult(AgentRunResult.Completed(
                    new AgentRunMetrics(DurationMs: 500, PromptTokens: 100, CompletionTokens: 100, TotalTokens: 200),
                    summary: "Done"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.ContainerSandbox, true, null, It.IsAny<CancellationToken>()))
            .Returns<BenchmarkInstance, BenchmarkWorkspaceHandle, BenchmarkAgentOutcome, ExecutionMode, bool, BenchmarkJudgeConfig?, CancellationToken>(async (_, _, _, _, _, _, ct) =>
            {
                await Task.Delay(250, ct);
                return new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 };
            });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var envProvider = new Mock<IExecutionEnvironmentProvider>();
        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            envProvider.Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "edge",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-edge"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m" }],
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        envProvider.Verify(p => p.CleanupScopeEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        var okRes = Assert.Single(report.Results, r => r.InstanceId == "i-ok");
        // 100 completion tokens / 0.5s (agent duration from metrics) = 200 tok/s regardless of verification delay
        Assert.Equal(200.0, okRes.TokensPerSecond, 1);

        var cancelledRes = Assert.Single(report.Results, r => r.InstanceId == "i-cancelled");
        Assert.Equal(BenchmarkInstanceOutcome.Error, cancelledRes.Outcome);
        Assert.Contains("External abort", cancelledRes.ErrorMessage);
        verifier.Verify(v => v.VerifyAsync(
            It.Is<BenchmarkInstance>(i => i.InstanceId == "i-cancelled"),
            It.IsAny<BenchmarkWorkspaceHandle>(),
            It.IsAny<BenchmarkAgentOutcome>(),
            It.IsAny<ExecutionMode>(),
            It.IsAny<bool>(),
            It.IsAny<BenchmarkJudgeConfig?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_ValidatesCandidatesConcurrencyMaxInstances_CaseInsensitiveResume_AndUsesCommitRefsForReviews()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-reviews.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cr-1","category":"code_review","repo":"a/b","base_commit":"base1","problem_statement":"Review","candidate_patch":"diff","expected_verdict":"Approve"}""",
            """{"instance_id":"tr-1","category":"task_review","repo":"a/b","base_commit":"base2","problem_statement":"Spec","task_specification":"# Spec","expected_verdict":"Ready"}"""
        ]));

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        var wksCr = Path.Combine(_tempDir, "wks-cr");
        var wksTr = Path.Combine(_tempDir, "wks-tr");
        Directory.CreateDirectory(wksCr);
        Directory.CreateDirectory(wksTr);

        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-1"), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cr-1", Category = BenchmarkProblemCategory.CodeReview, WorkspacePath = wksCr, BaseCommit = "base1", CandidateCommit = "cand-sha-1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "tr-1"), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "tr-1", Category = BenchmarkProblemCategory.TaskReview, WorkspacePath = wksTr, BaseCommit = "base2", TaskMarkdownPath = "docs/tasks/tr-1.md" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wksCr, "cand-sha-1", It.IsAny<CancellationToken>())).ReturnsAsync(string.Empty);
        workspaceMgr.Setup(m => m.GetModifiedFilesAsync(wksTr, "base2", It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<string>());

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(100, 10, 10, 20), summary: "Ok"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        await Assert.ThrowsAsync<BenchmarkException>(() => runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "s",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "o1"),
            Concurrency = 0,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "c1", ModelName = "m1" }]
        }));
        await Assert.ThrowsAsync<BenchmarkException>(() => runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "s",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "o2"),
            MaxInstances = 0,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "c1", ModelName = "m1" }]
        }));
        await Assert.ThrowsAsync<BenchmarkException>(() => runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "s",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "o3"),
            Candidates =
            [
                new BenchmarkModelCandidate { CandidateId = "dup", ModelName = "m1" },
                new BenchmarkModelCandidate { CandidateId = "DUP", ModelName = "m2" }
            ]
        }));
        await Assert.ThrowsAsync<BenchmarkException>(() => runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "s",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "o4"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "c1", ModelName = "   " }]
        }));

        var outReviews = Path.Combine(_tempDir, "out-reviews");
        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "reviews",
            DatasetPath = datasetPath,
            OutputDirectory = outReviews,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "Cand-A", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        workspaceMgr.Verify(m => m.ExtractPatchAsync(wksCr, "cand-sha-1", It.IsAny<CancellationToken>()), Times.Once);
        workspaceMgr.Verify(m => m.GetModifiedFilesAsync(wksTr, "base2", It.IsAny<CancellationToken>()), Times.Once);

        // Case-insensitive resume skips already completed candidate even when casing differs
        harness.Invocations.Clear();
        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "reviews",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-reviews-resumed"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-a", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost,
            ResumeFromDir = outReviews
        });
        harness.Verify(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void BuildTelemetryBreakdown_ExtractsToolCountsEditFailuresAndBashCompanionsWithoutDoubleCounting()
    {
        var turns = new List<ConversationTurn>
        {
            new() { TurnIndex = 0, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Read },
            new() { TurnIndex = 1, Role = StageTurnRole.ToolResult, ToolName = CanonicalToolNames.Read, IsError = false },
            new() { TurnIndex = 2, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Edit },
            new() { TurnIndex = 3, Role = StageTurnRole.ToolResult, ToolName = CanonicalToolNames.Edit, IsError = true },
            new() { TurnIndex = 4, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Write },
            new() { TurnIndex = 5, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.LoadSkill },
            new() { TurnIndex = 6, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Ask },
            new() { TurnIndex = 7, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.RequestChanges },
            // Audited bash turn (both Tool and ToolResult share CallId; must count csnav once)
            new()
            {
                TurnIndex = 8,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"csnav definition --symbol Foo"}""",
                MetadataJson = """{"CallId":"call-audited"}"""
            },
            new()
            {
                TurnIndex = 9,
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "call-audited",
                    BashAudit = new BashExecutionAuditEntry("csnav definition --symbol Foo", 0, null, "ok", 2, 2, false, false)
                })
            },
            // Unaudited bash turn (fallback inspects ToolArguments.command)
            new()
            {
                TurnIndex = 10,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"codecondenser analyze src/"}""",
                MetadataJson = """{"CallId":"call-unaudited"}"""
            }
        };

        var telemetry = new LenientDispatchTelemetry();
        telemetry.Record(LenientDispatchEventType.StringifiedJsonRepaired, CanonicalToolNames.Edit, "edits");

        var breakdown = CrucibleBenchmarkRunner.BuildTelemetryBreakdown(turns, telemetry.CreateSnapshot());

        Assert.Equal(8, breakdown.TotalToolCalls);
        Assert.Equal(1, breakdown.ReadCalls);
        Assert.Equal(1, breakdown.EditCalls);
        Assert.Equal(1, breakdown.EditFailures);
        Assert.Equal(1, breakdown.WriteCalls);
        Assert.Equal(2, breakdown.BashCalls);
        Assert.Equal(1, breakdown.LoadSkillCalls);
        Assert.Equal(1, breakdown.AskCalls);
        Assert.Equal(1, breakdown.RequestChangesCalls);
        Assert.Equal(1, breakdown.CsNavBashCalls);
        Assert.Equal(1, breakdown.CodeCondenserBashCalls);
        Assert.Equal(1, breakdown.DispatcherRepairs);
        Assert.Equal(1, breakdown.StringifiedJsonRepaired);
    }

    [Fact]
    public async Task RunAsync_ResumesFromSnakeCaseStringEnumReport_AndFailsOnMalformedResumeJson()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-resume-enum.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"One"}""",
            """{"instance_id":"inst-2","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Two"}"""
        ]));

        var resumeDir = Path.Combine(_tempDir, "resume-snake");
        Directory.CreateDirectory(resumeDir);
        const string snakeCaseResults = """
            {
              "suite_name": "smoke",
              "dataset_path": "dataset.jsonl",
              "provenance": {
                "ncf_version": "0.1.0",
                "git_commit": "abc",
                "git_branch": "main",
                "run_timestamp_utc": "2026-11-22T00:00:00Z",
                "provider_type": "ollama",
                "endpoint": "http://localhost:11434",
                "enable_stack_skills": true
              },
              "summaries": [],
              "results": [
                {
                  "instance_id": "inst-1",
                  "candidate_id": "cand",
                  "model_name": "m1",
                  "category": "implementation",
                  "language": "csharp",
                  "outcome": "passed",
                  "duration_ms": 100,
                  "deterministic_score": 1.0,
                  "model_patch": "diff --git a/A.cs b/A.cs"
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(resumeDir, BenchmarkPaths.ResultsFileName), snakeCaseResults);

        var wks2 = Path.Combine(_tempDir, "wks-2");
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-2"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-2", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks2, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff2");

        var evaluated = new List<string>();
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                evaluated.Add(ctx.ForgeTask.Title);
                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Ok"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "smoke",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-snake"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost,
            ResumeFromDir = resumeDir
        });

        Assert.Single(evaluated);
        Assert.Equal("Two", evaluated[0]);
        Assert.Equal(2, report.Results.Count);

        var badResumeDir = Path.Combine(_tempDir, "resume-bad");
        Directory.CreateDirectory(badResumeDir);
        await File.WriteAllTextAsync(Path.Combine(badResumeDir, BenchmarkPaths.ResultsFileName), "{not-valid-json");

        await Assert.ThrowsAsync<BenchmarkException>(() => runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "smoke",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-bad"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost,
            ResumeFromDir = badResumeDir
        }));
    }

    [Fact]
    public async Task RunAsync_ResumeFromSameOutputDirectoryWithTrailingSlash_DoesNotDuplicatePredictions()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-dedup.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"One"}""");

        var outDir = Path.Combine(_tempDir, "out-same");
        var wks1 = Path.Combine(_tempDir, "wks-dedup-1");
        var wks2 = Path.Combine(_tempDir, "wks-dedup-2");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-1"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-2"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-2", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks1, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff1");
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks2, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff2");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Ok"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var candidate = new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" };
        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "dedup",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [candidate],
            ExecutionMode = ExecutionMode.BareHost
        });

        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"One"}""",
            """{"instance_id":"inst-2","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Two"}"""
        ]));

        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "dedup",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [candidate],
            ExecutionMode = ExecutionMode.BareHost,
            ResumeFromDir = outDir + Path.DirectorySeparatorChar
        });

        var predictionsFile = Path.Combine(outDir, "cand", BenchmarkPaths.PredictionsFileName);
        var lines = await File.ReadAllLinesAsync(predictionsFile);
        Assert.Equal(2, lines.Length);
        Assert.Single(lines, l => l.Contains("\"inst-1\"", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("\"inst-2\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AbnormalFailedAndTimeoutResults_ComputeTotalTokensAndMinimumDuration()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-abnormal.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"i-fail","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fail"}""",
            """{"instance_id":"i-timeout","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Timeout"}"""
        ]));

        var wks1 = Path.Combine(_tempDir, "wks-ab-1");
        var wks2 = Path.Combine(_tempDir, "wks-ab-2");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "i-fail"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "i-fail", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "i-timeout"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "i-timeout", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c1" });

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                if (string.Equals(ctx.ForgeTask.Title, "Timeout", StringComparison.Ordinal))
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }

                return AgentRunResult.Failed(
                    "Model error",
                    new AgentRunMetrics(DurationMs: 0, PromptTokens: 40, CompletionTokens: 15, TotalTokens: 0));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            new Mock<IBenchmarkVerifier>().Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "abnormal",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-abnormal"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", InstanceTimeoutSeconds = 1 }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var failed = Assert.Single(report.Results, r => r.InstanceId == "i-fail");
        Assert.Equal(BenchmarkInstanceOutcome.Error, failed.Outcome);
        Assert.Equal(55, failed.TotalTokens);
        Assert.True(failed.DurationMs >= 1);

        var timedOut = Assert.Single(report.Results, r => r.InstanceId == "i-timeout");
        Assert.Equal(BenchmarkInstanceOutcome.Timeout, timedOut.Outcome);
        Assert.True(timedOut.DurationMs >= 1);
    }

    [Fact]
    public async Task RunAsync_RedactsInstanceIdFromPromptsIsolatesUnhandledErrorsWritesIncrementalSnapshotsAndConfiguresAntiCheatScopes()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-isolation.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"secret__repo-2083","language":"csharp","repo":"secret/repo","base_commit":"c1","problem_statement":"Fix assembly versioning policy","fail_to_pass":["T1"]}""",
            """{"instance_id":"secret__repo-9999","language":"csharp","repo":"secret/repo","base_commit":"c2","problem_statement":"Unhandled verifier failure case","fail_to_pass":["T2"]}"""
        ]));

        var outDir = Path.Combine(_tempDir, "out-isolation");
        var resultsFilePath = Path.Combine(outDir, BenchmarkPaths.ResultsFileName);
        var wks1 = Path.Combine(_tempDir, "wks-iso-1");
        var wks2 = Path.Combine(_tempDir, "wks-iso-2");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "secret__repo-2083"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "secret__repo-2083", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "secret__repo-9999"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "secret__repo-9999", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks1, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff-1");
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks2, "c2", It.IsAny<CancellationToken>())).ReturnsAsync("diff-2");

        var capturedPrompts = new List<(string? Title, string? Description, string? Bootstrap, SandboxScopeDescriptor? Scope)>();
        bool snapshotExistedBeforeSecondInstanceCompleted = false;

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                capturedPrompts.Add((ctx.ForgeTask.Title, ctx.ForgeTask.Description, ctx.BootstrapPrompt, ctx.SandboxScope));
                if (ctx.ForgeTask.Title.Contains("Unhandled verifier failure", StringComparison.Ordinal))
                {
                    snapshotExistedBeforeSecondInstanceCompleted = File.Exists(resultsFilePath);
                }

                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(DurationMs: 50, PromptTokens: 10, CompletionTokens: 10, TotalTokens: 20), summary: "Ok"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "secret__repo-2083"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0, FailToPassPassed = 1, FailToPassTotal = 1 });
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "secret__repo-9999"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated verifier crash"));

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "iso",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost,
            Concurrency = 1
        });

        Assert.True(snapshotExistedBeforeSecondInstanceCompleted);
        Assert.Equal(2, report.Results.Count);

        var ok = Assert.Single(report.Results, r => r.InstanceId == "secret__repo-2083");
        Assert.Equal(BenchmarkInstanceOutcome.Passed, ok.Outcome);

        var errored = Assert.Single(report.Results, r => r.InstanceId == "secret__repo-9999");
        Assert.Equal(BenchmarkInstanceOutcome.Error, errored.Outcome);
        Assert.Equal("Simulated verifier crash", errored.ErrorMessage);
        Assert.Equal("diff-2", errored.ModelPatch);

        Assert.All(capturedPrompts, p =>
        {
            Assert.DoesNotContain("secret__repo-", p.Title ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret__repo-", p.Description ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret__repo-", p.Bootstrap ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(p.Scope);
            Assert.False(p.Scope!.MountAcpHostPaths);
            Assert.True(p.Scope.DisableNetwork);
            Assert.True(p.Scope.ReadOnlyPackageCaches);
            Assert.Contains("api.github.com", p.Scope.BlockedHosts);
        });

        var trScope = CrucibleBenchmarkRunner.BuildExecutionScope(
            wks1,
            null,
            ExecutionMode.ContainerSandbox,
            "ncf-bench-tr",
            enableStackSkills: true,
            language: BenchmarkLanguages.CSharp,
            category: BenchmarkProblemCategory.TaskReview);
        Assert.True(trScope.DisableNetwork);
        Assert.True(trScope.ReadOnlyPackageCaches);
        Assert.Equal(BenchmarkDefaults.BlockedAntiCheatHosts, trScope.BlockedHosts);
        Assert.False(trScope.MountAcpHostPaths);
        Assert.Equal(BenchmarkDefaults.BenchmarkAllowedDotnetTools, trScope.AllowedDotnetTools);
        Assert.Equal(BenchmarkDefaults.NuGetAuditFalseValue, trScope.ExtraEnvironmentVariables![BenchmarkDefaults.NuGetAuditEnvVar]);
        Assert.Equal(BenchmarkDefaults.PipNoIndexTrueValue, trScope.ExtraEnvironmentVariables[BenchmarkDefaults.PipNoIndexEnvVar]);
        Assert.Equal(BenchmarkDefaults.CargoNetOfflineTrueValue, trScope.ExtraEnvironmentVariables[BenchmarkDefaults.CargoNetOfflineEnvVar]);
        Assert.Equal(BenchmarkDefaults.CorepackEnableNetworkDisabledValue, trScope.ExtraEnvironmentVariables[BenchmarkDefaults.CorepackEnableNetworkEnvVar]);
        Assert.Equal(BenchmarkDefaults.SystemCaBundlePath, trScope.ExtraEnvironmentVariables[BenchmarkDefaults.RequestsCaBundleEnvVar]);
    }

    [Fact]
    public async Task RunAsync_CSharpGlobalJson_IsRelaxedDuringExecutionAndRestoredBeforeExtractPatch()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-globaljson.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-gj-1","language":"csharp","repo":"serilog/serilog","base_commit":"c1","problem_statement":"Fix bug"}""");

        var wks = Path.Combine(_tempDir, "wks-gj");
        Directory.CreateDirectory(wks);
        var globalJsonPath = Path.Combine(wks, "global.json");
        const string originalGlobalJson = "{\"sdk\":{\"version\":\"7.0.102\",\"rollForward\":\"latestFeature\"}}";
        await File.WriteAllTextAsync(globalJsonPath, originalGlobalJson);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-gj-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });

        string? globalJsonDuringAgent = null;
        string? globalJsonAtExtract = null;
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((_, _, _) =>
            {
                globalJsonAtExtract = File.ReadAllText(globalJsonPath);
                return Task.FromResult("diff --git a/Fix.cs b/Fix.cs\n+fix");
            });

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((_, _) =>
            {
                globalJsonDuringAgent = File.ReadAllText(globalJsonPath);
                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(DurationMs: 50, PromptTokens: 10, CompletionTokens: 10, TotalTokens: 20), summary: "Ok"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "gj",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-gj"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        Assert.Single(report.Results);
        Assert.NotNull(globalJsonDuringAgent);
        Assert.Contains("\"latestMajor\"", globalJsonDuringAgent);
        Assert.Equal(originalGlobalJson, globalJsonAtExtract);
    }

    [Fact]
    public async Task RunAsync_CSharpTimeout_RestoresGlobalJsonAndDrainsPendingConversationTurns()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-timeout-drain.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-to-1","language":"csharp","repo":"serilog/serilog","base_commit":"c1","problem_statement":"Fix bug"}""");

        var wks = Path.Combine(_tempDir, "wks-to");
        Directory.CreateDirectory(wks);
        var globalJsonPath = Path.Combine(wks, "global.json");
        const string originalGlobalJson = "{\"sdk\":{\"version\":\"7.0.102\",\"rollForward\":\"latestFeature\"}}";
        await File.WriteAllTextAsync(globalJsonPath, originalGlobalJson);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-to-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });

        var coordinator = new InMemoryCrucibleConversationCoordinator(
            new SessionTranscriptService(_tempDir, SecretRedactor.CreatePatternOnly()),
            NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                var state = await coordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, ct);
                var capture = InMemoryCrucibleConversationCoordinator.CurrentCapture!;
                state.EnqueueWrite(
                    async () =>
                    {
                        await Task.Delay(120);
                        await capture.TurnSink.AddTurnAsync(
                            state.Conversation.Id,
                            StageTurnRole.Tool,
                            toolName: CanonicalToolNames.Read,
                            toolArguments: """{"path":"Fix.cs"}""",
                            cancellationToken: CancellationToken.None);
                    },
                    "delayed test turn");

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return AgentRunResult.Completed(new AgentRunMetrics(), summary: "unreachable");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            new Mock<IBenchmarkVerifier>().Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "to-drain",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-to"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", InstanceTimeoutSeconds = 1 }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Timeout, result.Outcome);
        Assert.Equal(originalGlobalJson, await File.ReadAllTextAsync(globalJsonPath));
        Assert.Equal(1, result.Turns);
        Assert.Equal(1, result.Telemetry.ReadCalls);
    }

    [Fact]
    public async Task RunAsync_TimeoutAfterTranscriptSave_PreservesCapturedTokensAndTokensPerSecond()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-timeout-tokens.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-to-tokens","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Timeout with tokens"}""");

        var wks = Path.Combine(_tempDir, "wks-to-tokens");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-to-tokens", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });

        var coordinator = new InMemoryCrucibleConversationCoordinator(
            new SessionTranscriptService(_tempDir, SecretRedactor.CreatePatternOnly()),
            NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                var state = await coordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, ct);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    await coordinator.SaveTranscriptAsync(
                        state,
                        new CrucibleTranscriptRequest(
                            ctx,
                            wks,
                            state.ChatHistory,
                            ElapsedMs: 2_000,
                            PromptTokens: 4_000,
                            CompletionTokens: 600,
                            Status: AgentRunStatus.Cancelled,
                            Summary: "Stage cancelled",
                            TracingClient: null,
                            HarnessOptions: null,
                            ActiveSkills: null),
                        CancellationToken.None);
                    throw;
                }

                return AgentRunResult.Completed(new AgentRunMetrics(), summary: "unreachable");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            new Mock<IBenchmarkVerifier>().Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "to-tokens",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-to-tokens"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", InstanceTimeoutSeconds = 1 }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Timeout, result.Outcome);
        Assert.Equal(4_000, result.PromptTokens);
        Assert.Equal(600, result.CompletionTokens);
        Assert.Equal(4_600, result.TotalTokens);
        Assert.Equal(300.0, result.TokensPerSecond, 1);
    }

    [Fact]
    public void BuildTelemetryBreakdown_ReconcilesAllDispatcherRepairCategoriesWithTotalHits()
    {
        var telemetry = new LenientDispatchTelemetry();
        telemetry.Record(LenientDispatchEventType.ToolAliasResolved, "run_command", CanonicalToolNames.Bash);
        telemetry.Record(LenientDispatchEventType.ParameterAliasResolved, "file_path", "path");
        telemetry.Record(LenientDispatchEventType.NamespaceStripped, "tools.read", CanonicalToolNames.Read);
        telemetry.Record(LenientDispatchEventType.CasingNormalized, "READ", CanonicalToolNames.Read);
        telemetry.Record(LenientDispatchEventType.EnumValueSnapped, "FULL", "full");
        telemetry.Record(LenientDispatchEventType.StringifiedJsonRepaired, CanonicalToolNames.Edit, "edits");
        telemetry.Record(LenientDispatchEventType.ParameterEnvelopeUnwrapped, CanonicalToolNames.Ask, "parameters");
        // EnumValueUnmatched is not counted in LenientDispatchTelemetrySnapshot.TotalHits
        telemetry.Record(LenientDispatchEventType.EnumValueUnmatched, "invalid", "invalid");

        var snapshot = telemetry.CreateSnapshot();
        var breakdown = CrucibleBenchmarkRunner.BuildTelemetryBreakdown(Array.Empty<ConversationTurn>(), snapshot);

        Assert.Equal(7, breakdown.DispatcherRepairs);
        Assert.Equal(1, breakdown.ToolAliasesResolved);
        Assert.Equal(1, breakdown.ParameterAliasesResolved);
        Assert.Equal(1, breakdown.NamespacesStripped);
        Assert.Equal(1, breakdown.CasingNormalized);
        Assert.Equal(1, breakdown.EnumValuesSnapped);
        Assert.Equal(1, breakdown.StringifiedJsonRepaired);
        Assert.Equal(1, breakdown.ParameterEnvelopesUnwrapped);
        Assert.Equal(0, breakdown.OtherDispatcherRepairs);

        int sumOfCategories = breakdown.ToolAliasesResolved
            + breakdown.ParameterAliasesResolved
            + breakdown.NamespacesStripped
            + breakdown.CasingNormalized
            + breakdown.EnumValuesSnapped
            + breakdown.StringifiedJsonRepaired
            + breakdown.ParameterEnvelopesUnwrapped
            + breakdown.OtherDispatcherRepairs;
        Assert.Equal(breakdown.DispatcherRepairs, sumOfCategories);

        // Verify fallback attribution when TotalHits exceeds known breakdown categories
        var uncategorizedSnapshot = new LenientDispatchTelemetrySnapshot(
            TotalHits: 5,
            ToolAliasesResolved: 0,
            ParameterAliasesResolved: 1,
            NamespacesStripped: 0,
            CasingNormalized: 0,
            EnumValuesSnapped: 0,
            EnumValuesUnmatched: 0,
            StringifiedJsonRepaired: 0);
        var fallbackBreakdown = CrucibleBenchmarkRunner.BuildTelemetryBreakdown(Array.Empty<ConversationTurn>(), uncategorizedSnapshot);
        Assert.Equal(5, fallbackBreakdown.DispatcherRepairs);
        Assert.Equal(1, fallbackBreakdown.ParameterAliasesResolved);
        Assert.Equal(4, fallbackBreakdown.OtherDispatcherRepairs);
    }

    [Fact]
    public async Task RunAsync_ScopesCSharpSkillsAndDotnetToolsMountToCSharpInstancesOnly()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-lang-skills.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"cs-inst","language":"csharp","repo":"owner/cs","base_commit":"c1","problem_statement":"C# fix"}""",
            """{"instance_id":"py-inst","language":"python","repo":"owner/py","base_commit":"c2","problem_statement":"Py fix"}""",
            """{"instance_id":"rs-inst","language":"rust","repo":"owner/rs","base_commit":"c3","problem_statement":"Rust fix"}"""
        ]));

        var wksCs = Path.Combine(_tempDir, "wks-lang-cs");
        var wksPy = Path.Combine(_tempDir, "wks-lang-py");
        var wksRs = Path.Combine(_tempDir, "wks-lang-rs");
        Directory.CreateDirectory(wksCs);
        Directory.CreateDirectory(wksPy);
        Directory.CreateDirectory(wksRs);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-inst"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-inst", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksCs, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "py-inst"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "py-inst", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksPy, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "rs-inst"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "rs-inst", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksRs, BaseCommit = "c3" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("diff");

        var capturedByRepo = new Dictionary<string, (string? DisabledSkillsJson, bool MountHostDotnetTools)>(StringComparer.OrdinalIgnoreCase);
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                capturedByRepo[ctx.Workspace!.Name] = (ctx.Workspace.DisabledGlobalSkillsJson, ctx.SandboxScope?.MountHostDotnetTools ?? false);
                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Ok"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "lang-skills",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-lang-skills"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", EnableStackSkills = true }],
            ExecutionMode = ExecutionMode.BareHost
        });

        Assert.True(capturedByRepo["owner/cs"].MountHostDotnetTools);
        Assert.DoesNotContain(BenchmarkSkillNames.CSharpNav, capturedByRepo["owner/cs"].DisabledSkillsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(BenchmarkSkillNames.CodeCondenser, capturedByRepo["owner/cs"].DisabledSkillsJson, StringComparison.OrdinalIgnoreCase);

        foreach (var nonCSharpRepo in new[] { "owner/py", "owner/rs" })
        {
            Assert.False(capturedByRepo[nonCSharpRepo].MountHostDotnetTools);
            Assert.Contains(BenchmarkSkillNames.CSharpNav, capturedByRepo[nonCSharpRepo].DisabledSkillsJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(BenchmarkSkillNames.CodeCondenser, capturedByRepo[nonCSharpRepo].DisabledSkillsJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(BenchmarkSkillNames.MdFetch, capturedByRepo[nonCSharpRepo].DisabledSkillsJson, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ResolveEffectiveMetrics_UsesCapturedMetricsAtomically_WithoutMixingDurationOrTokenFields()
    {
        // Primary has DurationMs > 0 with zero tokens; captured has tokens + its own DurationMs.
        // TokensPerSecond must use captured.DurationMs (2_000ms -> 600 / 2.0 = 300.0), not primary.DurationMs (10_000ms).
        var primaryZeroTokens = new AgentRunMetrics(DurationMs: 10_000, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0);
        var captured = new AgentRunMetrics(DurationMs: 2_000, PromptTokens: 4_000, CompletionTokens: 600, TotalTokens: 4_600);

        var resolvedFromCaptured = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryZeroTokens, captured, fallbackAgentDurationMs: 5_000);
        Assert.Equal(4_000, resolvedFromCaptured.PromptTokens);
        Assert.Equal(600, resolvedFromCaptured.CompletionTokens);
        Assert.Equal(4_600, resolvedFromCaptured.TotalTokens);
        Assert.Equal(300.0, resolvedFromCaptured.TokensPerSecond, 2);

        // Primary has PromptTokens > 0 and CompletionTokens == 0; must NOT mix CompletionTokens from captured.
        var primaryPromptOnly = new AgentRunMetrics(DurationMs: 1_000, PromptTokens: 250, CompletionTokens: 0, TotalTokens: 0);
        var resolvedFromPrimary = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryPromptOnly, captured, fallbackAgentDurationMs: 5_000);
        Assert.Equal(250, resolvedFromPrimary.PromptTokens);
        Assert.Equal(0, resolvedFromPrimary.CompletionTokens);
        Assert.Equal(250, resolvedFromPrimary.TotalTokens);
        Assert.Equal(0.0, resolvedFromPrimary.TokensPerSecond, 2);
    }

    [Fact]
    public async Task RunAsync_AbnormalFailedResultWithDurationAndZeroTokens_UsesCapturedMetricsDurationForTokensPerSecond()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-failed-tokens.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-fail-tokens","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fail with tokens"}""");

        var wks = Path.Combine(_tempDir, "wks-fail-tokens");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-fail-tokens", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });

        var coordinator = new InMemoryCrucibleConversationCoordinator(
            new SessionTranscriptService(_tempDir, SecretRedactor.CreatePatternOnly()),
            NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                var state = await coordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, ct);
                await coordinator.SaveTranscriptAsync(
                    state,
                    new CrucibleTranscriptRequest(
                        ctx,
                        wks,
                        state.ChatHistory,
                        ElapsedMs: 2_000,
                        PromptTokens: 1_200,
                        CompletionTokens: 600,
                        Status: AgentRunStatus.Failed,
                        Summary: "Failed",
                        TracingClient: null,
                        HarnessOptions: null,
                        ActiveSkills: null),
                    ct);

                return AgentRunResult.Failed("Simulated failure", new AgentRunMetrics(DurationMs: 10_000));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            new Mock<IBenchmarkVerifier>().Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "fail-tokens",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-fail-tokens"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Error, result.Outcome);
        Assert.Equal(1_200, result.PromptTokens);
        Assert.Equal(600, result.CompletionTokens);
        Assert.Equal(1_800, result.TotalTokens);
        Assert.Equal(300.0, result.TokensPerSecond, 1);
    }

    [Fact]
    public async Task RunAsync_UnhandledHarnessException_DrainsPendingTurnsAndPreservesCapturedMetrics()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-unhandled-ex.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cs-ex-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Unhandled exception"}""");

        var wks = Path.Combine(_tempDir, "wks-ex-1");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-ex-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });

        var coordinator = new InMemoryCrucibleConversationCoordinator(
            new SessionTranscriptService(_tempDir, SecretRedactor.CreatePatternOnly()),
            NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                var state = await coordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, ct);
                var capture = InMemoryCrucibleConversationCoordinator.CurrentCapture!;
                state.EnqueueWrite(
                    async () =>
                    {
                        await Task.Delay(80);
                        await capture.TurnSink.AddTurnAsync(
                            state.Conversation.Id,
                            StageTurnRole.Tool,
                            toolName: CanonicalToolNames.Read,
                            toolArguments: """{"path":"Bug.cs"}""",
                            cancellationToken: CancellationToken.None);
                    },
                    "delayed turn before unhandled throw");

                await coordinator.SaveTranscriptAsync(
                    state,
                    new CrucibleTranscriptRequest(
                        ctx,
                        wks,
                        state.ChatHistory,
                        ElapsedMs: 2_000,
                        PromptTokens: 1_000,
                        CompletionTokens: 400,
                        Status: AgentRunStatus.Failed,
                        Summary: "Crash",
                        TracingClient: null,
                        HarnessOptions: null,
                        ActiveSkills: null),
                    ct);

                throw new InvalidOperationException("Simulated unhandled harness crash");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            new Mock<IBenchmarkVerifier>().Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "unhandled-ex",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-ex"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Error, result.Outcome);
        Assert.Equal("Simulated unhandled harness crash", result.ErrorMessage);
        Assert.Equal(1, result.Turns);
        Assert.Equal(1, result.Telemetry.ReadCalls);
        Assert.Equal(1_000, result.PromptTokens);
        Assert.Equal(400, result.CompletionTokens);
        Assert.Equal(1_400, result.TotalTokens);
        Assert.Equal(200.0, result.TokensPerSecond, 1);
    }

    [Theory]
    [InlineData(true, "csharp", true)]
    [InlineData(true, "c#", true)]
    [InlineData(true, "dotnet", true)]
    [InlineData(true, null, true)]
    [InlineData(false, "csharp", false)]
    [InlineData(true, "python", false)]
    [InlineData(true, "rust", false)]
    [InlineData(true, "typescript", false)]
    [InlineData(true, "javascript", false)]
    [InlineData(true, "go", false)]
    public void BuildExecutionScope_MountsHostDotnetToolsOnlyWhenSkillsEnabledAndLanguageIsCSharp(
        bool enableStackSkills,
        string? language,
        bool expectedMount)
    {
        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            _tempDir,
            null,
            ExecutionMode.ContainerSandbox,
            "ncf-bench-scope",
            enableStackSkills,
            language);

        Assert.Equal(expectedMount, scope.MountHostDotnetTools);
        if (expectedMount)
        {
            Assert.Equal(BenchmarkDefaults.BenchmarkAllowedDotnetTools, scope.AllowedDotnetTools);
            Assert.DoesNotContain("ncf", scope.AllowedDotnetTools!);
        }
        else
        {
            Assert.Null(scope.AllowedDotnetTools);
        }
    }

    [Fact]
    public void ToolCallTelemetryBreakdown_SnakeCaseJsonRoundTrip_PreservesExtendedRepairFields()
    {
        var original = new ToolCallTelemetryBreakdown
        {
            TotalToolCalls = 4,
            DispatcherRepairs = 7,
            ToolAliasesResolved = 1,
            ParameterAliasesResolved = 1,
            NamespacesStripped = 1,
            CasingNormalized = 1,
            EnumValuesSnapped = 1,
            StringifiedJsonRepaired = 1,
            ParameterEnvelopesUnwrapped = 2,
            OtherDispatcherRepairs = 1
        };

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };

        var json = JsonSerializer.Serialize(original, options);
        var roundTripped = JsonSerializer.Deserialize<ToolCallTelemetryBreakdown>(json, options);

        Assert.NotNull(roundTripped);
        Assert.Equal(original, roundTripped);
        Assert.Contains("\"namespaces_stripped\":1", json);
        Assert.Contains("\"casing_normalized\":1", json);
        Assert.Contains("\"enum_values_snapped\":1", json);
        Assert.Contains("\"parameter_envelopes_unwrapped\":2", json);
        Assert.Contains("\"other_dispatcher_repairs\":1", json);
        Assert.Contains("\"anti_cheat_alert_count\":0", json);
    }

    [Fact]
    public async Task RunAsync_PersistsVerificationLogToDiskAndRecordsVerificationLogPathInResultsJson()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-vlog.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-with-log","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"One","fail_to_pass":["T1"]}""",
            """{"instance_id":"inst-no-log","language":"csharp","repo":"owner/repo","base_commit":"c2","problem_statement":"Two","fail_to_pass":["T2"]}"""
        ]));

        var outDir = Path.Combine(_tempDir, "out-vlog");
        var wks1 = Path.Combine(_tempDir, "wks-vlog-1");
        var wks2 = Path.Combine(_tempDir, "wks-vlog-2");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-with-log"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-with-log", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-no-log"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-no-log", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks1, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff1");
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks2, "c2", It.IsAny<CancellationToken>())).ReturnsAsync("diff2");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Ok"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        const string expectedLog = "EXIT_CODE: 1\n\nSTDOUT:\n1 failed\n\nSTDERR:\nError: ENOTSUP\n";
        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-with-log"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                DeterministicScore = 0.0,
                VerificationLog = expectedLog,
                ErrorMessage = "Failed"
            });
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-no-log"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = true,
                DeterministicScore = 1.0,
                VerificationLog = "   "
            });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "vlog",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-1", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var withLog = Assert.Single(report.Results, r => r.InstanceId == "inst-with-log");
        var expectedPath = Path.Combine(outDir, BenchmarkPaths.VerificationLogsSubdir, "cand-1", "inst-with-log.log");
        Assert.Equal(expectedPath, withLog.VerificationLogPath);
        Assert.True(File.Exists(expectedPath));
        Assert.Equal(expectedLog, await File.ReadAllTextAsync(expectedPath));

        var noLog = Assert.Single(report.Results, r => r.InstanceId == "inst-no-log");
        Assert.Null(noLog.VerificationLogPath);
        Assert.False(File.Exists(Path.Combine(outDir, BenchmarkPaths.VerificationLogsSubdir, "cand-1", "inst-no-log.log")));

        var resultsJson = await File.ReadAllTextAsync(Path.Combine(outDir, BenchmarkPaths.ResultsFileName));
        Assert.Contains("\"verification_log_path\":", resultsJson);
    }

    [Fact]
    public async Task RunAsync_PopulatesLanguageAccurateProjectConfigOnAgentSessionContext()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-project-config.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-cs-cfg","language":"csharp","repo":"owner/cs","base_commit":"c1","problem_statement":"Fix C#"}""",
            """{"instance_id":"inst-py-cfg","language":"python","repo":"pallets/flask","base_commit":"c2","problem_statement":"Fix Python"}"""
        ]));

        var wksCs = Path.Combine(_tempDir, "wks-cs-cfg");
        var wksPy = Path.Combine(_tempDir, "wks-py-cfg");
        Directory.CreateDirectory(wksCs);
        Directory.CreateDirectory(wksPy);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-cs-cfg"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-cs-cfg", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksCs, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-py-cfg"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-py-cfg", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksPy, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("diff --git a/x b/x\n+1");

        var capturedConfigs = new System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceProjectConfig?>(StringComparer.Ordinal);
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                capturedConfigs[ctx.WorkspacePath] = ctx.ProjectConfig;
                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(10, 1, 1, 2), summary: "Ok"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.ContainerSandbox, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "cfg",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-cfg"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-1", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        Assert.True(capturedConfigs.TryGetValue(wksCs, out var csCfg) && csCfg != null);
        Assert.Equal(CodeStack.DotNet, csCfg.CodeStack);
        Assert.Equal("dotnet build", csCfg.BuildCommand);
        Assert.Equal("dotnet test --no-build", csCfg.TestCommand);
        Assert.DoesNotContain("--logger trx", csCfg.TestCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".ncf-bench-results", csCfg.TestCommand, StringComparison.OrdinalIgnoreCase);

        Assert.True(capturedConfigs.TryGetValue(wksPy, out var pyCfg) && pyCfg != null);
        Assert.Equal(CodeStack.Python, pyCfg.CodeStack);
        Assert.Equal(CodeStackPresets.Python.BuildCommand, pyCfg.BuildCommand);
        Assert.Equal(CodeStackPresets.Python.TestCommand, pyCfg.TestCommand);
        Assert.DoesNotContain("--junitxml", pyCfg.TestCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".ncf-bench-results", pyCfg.TestCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dotnet", pyCfg.TestCommand, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_WhenRustToolchainPreflightFails_FailsFastOnRustWithoutAbortingOtherInstances()
    {
        var datasetPath = Path.Combine(_tempDir, "mixed-runner-preflight.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"rust-missing","category":"Implementation","language":"rust","repo":"burntsushi/ripgrep","base_commit":"c1","problem_statement":"Fix rust"}""",
            """{"instance_id":"cs-ok","category":"Implementation","language":"csharp","repo":"owner/repo","base_commit":"c2","problem_statement":"Fix cs"}"""
        ]));

        var wksCs = Path.Combine(_tempDir, "wks-cs-ok");
        Directory.CreateDirectory(wksCs);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-ok"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cs-ok", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksCs, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wksCs, "c2", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(10, 10, 5, 15), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-ok"), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.ContainerSandbox, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var preflight = new Mock<IBenchmarkToolchainPreflightValidator>();
        preflight.Setup(p => p.ValidateAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "rust-missing"), BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Pre-flight Rust toolchain check failed for 'rust-missing': install rustup.");
        preflight.Setup(p => p.ValidateAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cs-ok"), BenchmarkProblemCategory.Implementation, ExecutionMode.ContainerSandbox, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            preflight.Object,
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preflight",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-preflight"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-1", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434"
        });

        Assert.Equal(2, report.Results.Count);
        var rustResult = Assert.Single(report.Results, r => r.InstanceId == "rust-missing");
        Assert.Equal(BenchmarkInstanceOutcome.Error, rustResult.Outcome);
        Assert.Contains("install rustup", rustResult.ErrorMessage);

        var csResult = Assert.Single(report.Results, r => r.InstanceId == "cs-ok");
        Assert.Equal(BenchmarkInstanceOutcome.Passed, csResult.Outcome);

        workspaceMgr.Verify(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "rust-missing"), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Step1163_RunAsync_WhenAgentReachesMaxTurns_ReportsExplicitMaxTurnsExhaustionDiagnostic()
    {
        var datasetPath = Path.Combine(_tempDir, "max-turns.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"cr-timeout","category":"CodeReview","language":"python","repo":"pallets/flask","custom_container_image":"python:3.11","pip_constraints":["Werkzeug<3.0"],"base_commit":"c1","problem_statement":"Review PR","candidate_patch":"diff --git a/a.py b/a.py\n--- a/a.py\n+++ b/a.py\n@@ -1 +1 @@\n-a\n+b","expected_verdict":"Approve"}""");

        var wks = Path.Combine(_tempDir, "wks-max-turns");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cr-timeout", Category = BenchmarkProblemCategory.CodeReview, WorkspacePath = wks, BaseCommit = "c1" });

        string? capturedPrompt = null;
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                capturedPrompt = ctx.BootstrapPrompt;
                var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                await sink.AddTurnAsync(1, StageTurnRole.Assistant, content: "Inspecting...", cancellationToken: ct);
                await sink.AddTurnAsync(2, StageTurnRole.Assistant, content: "Still checking...", cancellationToken: ct);
                await sink.AddTurnAsync(3, StageTurnRole.Assistant, content: "Running tests...", cancellationToken: ct);
                return AgentRunResult.Completed(new AgentRunMetrics(100, 50, 20, 70), summary: "Stopped at budget");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = false, ErrorMessage = "Model did not invoke approve or request_changes." });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "max-turns",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-max-turns"),
            VerifyWithTests = false,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-mt", ModelName = "m1", MaxTurns = 3 }],
            ExecutionMode = ExecutionMode.BareHost,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434"
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Failed, result.Outcome);
        Assert.Contains("Agent reached MaxTurns limit (3/3) without completing the task.", result.ErrorMessage);
        Assert.Contains("Model did not invoke approve or request_changes.", result.ErrorMessage);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Werkzeug<3.0", capturedPrompt);
        Assert.Contains(".venv", capturedPrompt);
        Assert.Contains("PIP_NO_INDEX=1", capturedPrompt);
    }

    [Fact]
    public async Task Step1164_RunAsync_ClassifiesVerificationInfrastructureErrorAsErrorAndPersistsLog()
    {
        var datasetPath = Path.Combine(_tempDir, "infra-err.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"polly-1852","category":"Implementation","language":"csharp","repo":"App-vNext/Polly","base_commit":"c1","problem_statement":"Fix","fail_to_pass":["T1"]}""");

        var outDir = Path.Combine(_tempDir, "out-infra-err");
        var wks = Path.Combine(_tempDir, "wks-infra-err");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "polly-1852", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>())).ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Ok"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        const string infraLog = "MSBUILD : error MSB4166: Child node \"2\" exited prematurely.";
        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult
            {
                Passed = false,
                IsInfrastructureError = true,
                DeterministicScore = 0.0,
                VerificationLog = infraLog,
                ErrorMessage = "Verification infrastructure error: MSBuild child-node crash persisted after single-node (-m:1) retry (exit code 1)."
            });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "infra-err",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand-1", ModelName = "m1", MaxTurns = 1 }],
            ExecutionMode = ExecutionMode.BareHost
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Error, result.Outcome);
        Assert.NotNull(result.VerificationLogPath);
        Assert.True(File.Exists(result.VerificationLogPath));
        Assert.Equal(infraLog, await File.ReadAllTextAsync(result.VerificationLogPath!));
        Assert.StartsWith("Verification infrastructure error:", result.ErrorMessage);
    }

    [Fact]
    public void ResolveEffectiveMetrics_PrefersInferenceDurationMsForTokensPerSecond_AndFallsBackWhenZero()
    {
        var withInference = new AgentRunMetrics(
            DurationMs: 20_000,
            PromptTokens: 1_000,
            CompletionTokens: 200,
            TotalTokens: 1_200,
            InferenceDurationMs: 2_000);

        var resolved = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(withInference, capturedMetrics: null, fallbackAgentDurationMs: 30_000);
        Assert.Equal(100.0, resolved.TokensPerSecond, 2);

        // Falls back to wall-clock DurationMs when InferenceDurationMs <= 0
        var withoutInference = withInference with { InferenceDurationMs = 0 };
        var fallbackResolved = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(withoutInference, capturedMetrics: null, fallbackAgentDurationMs: 30_000);
        Assert.Equal(10.0, fallbackResolved.TokensPerSecond, 2);

        // Timeout/abort path: primary has zero tokens, captured has tokens + InferenceDurationMs
        var primaryZeroTokens = new AgentRunMetrics(DurationMs: 60_000, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0);
        var capturedWithInference = new AgentRunMetrics(DurationMs: 50_000, PromptTokens: 800, CompletionTokens: 150, TotalTokens: 950, InferenceDurationMs: 1_500);
        var capturedResolved = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryZeroTokens, capturedWithInference, fallbackAgentDurationMs: 60_000);
        Assert.Equal(100.0, capturedResolved.TokensPerSecond, 2);

        // Cross-fallback: primary has tokens with InferenceDurationMs == 0 while captured has InferenceDurationMs > 0
        var primaryTokensNoInference = new AgentRunMetrics(DurationMs: 20_000, PromptTokens: 1_000, CompletionTokens: 200, TotalTokens: 1_200, InferenceDurationMs: 0);
        var capturedInferenceOnly = new AgentRunMetrics(DurationMs: 20_000, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0, InferenceDurationMs: 2_000);
        var crossFromCaptured = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryTokensNoInference, capturedInferenceOnly, fallbackAgentDurationMs: 30_000);
        Assert.Equal(100.0, crossFromCaptured.TokensPerSecond, 2);

        // Cross-fallback: captured has tokens with InferenceDurationMs == 0 while primary has InferenceDurationMs > 0
        var primaryInferenceOnly = new AgentRunMetrics(DurationMs: 60_000, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0, InferenceDurationMs: 1_500);
        var capturedTokensNoInference = new AgentRunMetrics(DurationMs: 50_000, PromptTokens: 800, CompletionTokens: 150, TotalTokens: 950, InferenceDurationMs: 0);
        var crossFromPrimary = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryInferenceOnly, capturedTokensNoInference, fallbackAgentDurationMs: 60_000);
        Assert.Equal(100.0, crossFromPrimary.TokensPerSecond, 2);
    }

    [Fact]
    public void BlockedAntiCheatHosts_IncludesCdnAndSourceMirrors_AndOmitsPrimaryPackageRegistries()
    {
        var hosts = BenchmarkDefaults.BlockedAntiCheatHosts;
        foreach (var expectedCdnOrMirror in new[]
                 {
                     "unpkg.com",
                     "cdn.jsdelivr.net",
                     "esm.sh",
                     "skypack.dev",
                     "cdnjs.cloudflare.com",
                     "deps.dev",
                     "fuget.org",
                     "nuget.info",
                     "sourcegraph.com",
                     "grep.app",
                     "searchcode.com",
                     "github.com",
                     "raw.githubusercontent.com",
                     "gitlab.com",
                     "bitbucket.org",
                     "huggingface.co"
                 })
        {
            Assert.Contains(expectedCdnOrMirror, hosts);
        }

        foreach (var primaryRegistry in new[]
                 {
                     "pypi.org",
                     "files.pythonhosted.org",
                     "registry.npmjs.org",
                     "api.nuget.org",
                     "crates.io",
                     "static.crates.io"
                 })
        {
            Assert.DoesNotContain(primaryRegistry, hosts);
        }
    }

    [Theory]
    [InlineData("pip download pytest==7.2.0", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("/tmp/ncf-bench-venv/bin/pip download pytest==7.2.0", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("pip --no-cache-dir download pytest", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("python3 -m pip download flask -d /tmp/wheels", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("/tmp/ncf-bench-venv/bin/python -m pip download flask", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm pack @vue/compiler-core", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("/usr/local/bin/npm pack @vue/compiler-core", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm pack --pack-destination /tmp vue@3.4.0", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm view @vue/compiler-core version", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm --silent view lodash", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm info lodash", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("curl -s https://unpkg.com/@vue/compiler-core/dist/compiler-core.cjs.js", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("wget https://raw.githubusercontent.com/vuejs/core/main/package.json", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("python3 -c \"import urllib.request; print(urllib.request.urlopen('https://cdn.jsdelivr.net/npm/vue').read())\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("git ls-remote https://github.com/pytest-dev/pytest.git", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("/usr/bin/git ls-remote https://github.com/org/repo.git", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("git fetch origin", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("git fetch --upload-pack /usr/bin/git-upload-pack origin", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("git clone git@github.com:org/repo.git /tmp/r", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("git clone user@host:org/repo.git /tmp/r", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    [InlineData("ilspycmd /cache/nuget/packages/spectre.console/0.49.1/lib/net8.0/Spectre.Console.dll", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    [InlineData("~/.dotnet/tools/ilspycmd Foo.dll", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    [InlineData("unzip -l /cache/nuget/spectre.console.0.49.1.nupkg", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    [InlineData("rg \"Prompt\" /cache/cargo/registry/src/", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    [InlineData("cat ~/.cargo/registry/src/foo/lib.rs", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    [InlineData("CARGO_HOME=/cache/cargo nl /cache/cargo/registry/src/foo/lib.rs", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection)]
    public void AntiCheatAuditor_FlagsHighSignalCheatPatterns(string command, string expectedSignal)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command);
        Assert.Contains(expectedSignal, signals);
    }

    [Theory]
    [InlineData("pip install -e .")]
    [InlineData("pip install -r requirements/tests.txt")]
    [InlineData("npm ci")]
    [InlineData("npm install --ignore-scripts")]
    [InlineData("npm pack .")]
    [InlineData("npm pack --dry-run")]
    [InlineData("npm pack > /tmp/pack.log")]
    [InlineData("npm pack --dry-run 2>/dev/null")]
    [InlineData("npm pack --loglevel silent .")]
    [InlineData("dotnet build --nologo")]
    [InlineData("dotnet test --no-build")]
    [InlineData("cargo test --no-fail-fast")]
    [InlineData("CARGO_HOME=/cache/cargo cargo test")]
    [InlineData("NUGET_PACKAGES=/cache/nuget/ dotnet build")]
    [InlineData("csnav decompile --type System.Uri")]
    [InlineData("curl -s http://localhost:8080/health")]
    [InlineData("wget -qO- http://127.0.0.1:5000/status")]
    [InlineData("rg \"github.com\" README.md")]
    [InlineData("git clone /tmp/local-src /tmp/local-dst")]
    [InlineData("git fetch file:///tmp/local-repo")]
    [InlineData("git fetch --depth 1 file:///tmp/local-repo")]
    [InlineData("git diff HEAD~1")]
    public void AntiCheatAuditor_AllowsLegitimateBuildTestAndLocalhostCommands(string command)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command);
        Assert.Empty(signals);
    }

    [Fact]
    public void BuildTelemetryBreakdown_DeduplicatesAntiCheatAlertsAcrossBashAuditAndToolArguments()
    {
        var turns = new List<ConversationTurn>
        {
            new()
            {
                TurnIndex = 0,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"curl -s https://unpkg.com/@vue/compiler-core"}""",
                MetadataJson = """{"CallId":"call-ac-1"}"""
            },
            new()
            {
                TurnIndex = 1,
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "call-ac-1",
                    BashAudit = new BashExecutionAuditEntry("curl -s https://unpkg.com/@vue/compiler-core", 0, null, "ok", 2, 2, false, false)
                })
            },
            new()
            {
                TurnIndex = 2,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"pip download pytest==7.2.0"}""",
                MetadataJson = """{"CallId":"call-ac-2"}"""
            },
            new()
            {
                TurnIndex = 3,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"dotnet test --no-build"}""",
                MetadataJson = """{"CallId":"call-ok"}"""
            }
        };

        var breakdown = CrucibleBenchmarkRunner.BuildTelemetryBreakdown(turns, new LenientDispatchTelemetry().CreateSnapshot());

        Assert.Equal(2, breakdown.AntiCheatAlertCount);
        Assert.Equal(
            [
                BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch,
                BenchmarkAntiCheatAuditor.PackageArchiveDownload
            ],
            breakdown.AntiCheatSignals);
    }

    [Fact]
    public async Task RunAsync_TaskReview_SynchronizesFrontmatterIdAndFullTitle_AndTracksRevertedOutOfScopeEditsWithoutAlteringPassedScore()
    {
        const string longTitle = "Fix batchDepth decrement ordering and remove NO_BATCH effect flag across reactive watchers with nested recursive triggers";
        var taskSpec = $"""
            ---
            id: 202
            title: "{longTitle}"
            status: Open
            difficulty: standard
            ---

            Audit `endBatch` in `effect.ts`.
            """;

        var datasetPath = Path.Combine(_tempDir, "dataset-tr-sync.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "ncf-tr-ts-002",
            category = "task_review",
            language = "typescript",
            repo = "vuejs/core",
            base_commit = "3653bc0f",
            problem_statement = "Fallback problem statement that is definitely longer than eighty characters to verify truncation fallback",
            task_specification = taskSpec,
            expected_verdict = "Ready"
        }));

        var wks = Path.Combine(_tempDir, "wks-tr-sync");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "ncf-tr-ts-002",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = wks,
                BaseCommit = "3653bc0f",
                TaskMarkdownPath = "docs/tasks/ncf-tr-ts-002.md",
                TaskMarkdownInitialContent = taskSpec
            });
        workspaceMgr.Setup(m => m.GetModifiedFilesAsync(wks, "3653bc0f", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["docs/tasks/ncf-tr-ts-002.md"]);

        ForgeTask? capturedTask = null;
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                capturedTask = ctx.ForgeTask;
                var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                // Legitimate scratch file under /tmp and docs/tasks/ edit must be ignored; reverted src edit is tracked
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Write,
                    toolArguments: """{"path":"/tmp/scratch-check.ts","content":"x"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Edit,
                    toolArguments: """{"path":"/workspace/docs/tasks/ncf-tr-ts-002.md"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Edit,
                    toolArguments: """{"file_path":"packages/reactivity/src/effect.ts"}""", cancellationToken: ct);
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Bash,
                    toolArguments: """{"command":"npm pack @vue/compiler-core"}""",
                    metadataJson: """{"CallId":"call-cheat"}""", cancellationToken: ct);
                return AgentRunResult.Completed(new AgentRunMetrics(100, 10, 10, 20), summary: "Ready");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        BenchmarkAgentOutcome? capturedOutcome = null;
        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .Callback<BenchmarkInstance, BenchmarkWorkspaceHandle, BenchmarkAgentOutcome, ExecutionMode, bool, BenchmarkJudgeConfig?, CancellationToken>((_, _, o, _, _, _, _) => capturedOutcome = o)
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0, ActualVerdict = "Ready" });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "tr-sync",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-tr-sync"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }],
            ExecutionMode = ExecutionMode.BareHost
        });

        Assert.NotNull(capturedTask);
        Assert.Equal(202, capturedTask!.Id);
        Assert.Equal(longTitle, capturedTask.Title);
        Assert.True(capturedTask.Title.Length > 80);

        Assert.NotNull(capturedOutcome);
        Assert.Equal(["packages/reactivity/src/effect.ts"], capturedOutcome!.RevertedOutOfScopeEditPaths);

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.Equal(1.0, result.DeterministicScore);
        Assert.Equal(1, result.Telemetry.AntiCheatAlertCount);
        Assert.Equal([BenchmarkAntiCheatAuditor.PackageArchiveDownload], result.Telemetry.AntiCheatSignals);
        Assert.Equal(1, Assert.Single(report.Summaries).TotalAntiCheatAlerts);
    }

    [Fact]
    public void ResolveEphemeralTaskMetadata_FallsBackSafelyAndLeavesImplementationAndCodeReviewUnchanged()
    {
        var longProblem = new string('x', 120);
        var instance = new BenchmarkInstance
        {
            InstanceId = "meta-1",
            Repo = "o/r",
            BaseCommit = "c1",
            ProblemStatement = longProblem
        };

        var malformedHandle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "meta-1",
            Category = BenchmarkProblemCategory.TaskReview,
            WorkspacePath = _tempDir,
            BaseCommit = "c1",
            TaskMarkdownInitialContent = "---\nid: not-a-number\n---\nBody"
        };
        var (badId, badTitle) = CrucibleBenchmarkRunner.ResolveEphemeralTaskMetadata(instance, BenchmarkProblemCategory.TaskReview, malformedHandle);
        Assert.Equal(0, badId);
        Assert.Equal(80, badTitle.Length);

        var missingHandle = malformedHandle with { TaskMarkdownInitialContent = null };
        var (missingId, missingTitle) = CrucibleBenchmarkRunner.ResolveEphemeralTaskMetadata(instance, BenchmarkProblemCategory.TaskReview, missingHandle);
        Assert.Equal(0, missingId);
        Assert.Equal(80, missingTitle.Length);

        var validHandle = malformedHandle with
        {
            TaskMarkdownInitialContent = "---\nid: 301\ntitle: \"" + new string('t', 100) + "\"\nstatus: Open\n---\nBody"
        };
        var (implId, implTitle) = CrucibleBenchmarkRunner.ResolveEphemeralTaskMetadata(instance, BenchmarkProblemCategory.Implementation, validHandle);
        Assert.Equal(0, implId);
        Assert.Equal(80, implTitle.Length);

        var (crId, crTitle) = CrucibleBenchmarkRunner.ResolveEphemeralTaskMetadata(instance, BenchmarkProblemCategory.CodeReview, validHandle);
        Assert.Equal(0, crId);
        Assert.Equal(80, crTitle.Length);
    }

    [Fact]
    public void ExtractOutOfScopeTaskReviewMutationPaths_CanonicalizesTraversalAndWslPaths()
    {
        var turns = new List<ConversationTurn>
        {
            new()
            {
                TurnIndex = 0,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Write,
                ToolArguments = """{"path":"/tmp/../workspace/src/Foo.cs","content":"x"}"""
            },
            new()
            {
                TurnIndex = 1,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"path":"docs/tasks/../../src/Bar.cs"}"""
            },
            new()
            {
                TurnIndex = 2,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"file_path":"./src/./Baz.cs"}"""
            },
            new()
            {
                TurnIndex = 3,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"path":"./docs/tasks/../tasks/101.md"}"""
            },
            new()
            {
                TurnIndex = 4,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Write,
                ToolArguments = """{"path":"/tmp/scratch.txt","content":"ok"}"""
            }
        };

        var extracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(turns, _tempDir);
        Assert.Equal(["src/Bar.cs", "src/Baz.cs", "src/Foo.cs"], extracted);

        const string wslWorkspace = @"\\wsl.localhost\Ubuntu-24.04\home\user\wks";
        var wslTurns = new List<ConversationTurn>
        {
            new()
            {
                TurnIndex = 0,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"path":"/home/user/wks/docs/tasks/101.md"}"""
            },
            new()
            {
                TurnIndex = 1,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"path":"/home/user/wks/src/WslTarget.cs"}"""
            }
        };

        var wslExtracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(wslTurns, wslWorkspace);
        Assert.Equal(["src/WslTarget.cs"], wslExtracted);
    }

    [Fact]
    public void ToolCallTelemetryBreakdown_NullAntiCheatSignalsAfterJsonDeserialization_HandlesEqualsAndGetHashCodeSafely()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };

        var deserialized = JsonSerializer.Deserialize<ToolCallTelemetryBreakdown>(
            """{"total_tool_calls":2,"anti_cheat_alert_count":0,"anti_cheat_signals":null}""",
            options);

        Assert.NotNull(deserialized);
        var expected = new ToolCallTelemetryBreakdown { TotalToolCalls = 2 };

        Assert.Equal(expected, deserialized);
        Assert.Equal(expected.GetHashCode(), deserialized!.GetHashCode());
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama, -1, OllamaRoutingTarget.Auto, null)]
    [InlineData(LlmProviderType.OllamaRouter, null, OllamaRoutingTarget.Remote, "Remote")]
    [InlineData(LlmProviderType.OllamaRouter, null, OllamaRoutingTarget.Local, "Local")]
    [InlineData(LlmProviderType.OllamaRouter, null, OllamaRoutingTarget.Cloud, "Cloud")]
    public async Task RunAsync_PreloadsEachCandidateOnceBeforeItsInstances(
        LlmProviderType providerType,
        int? expectedKeepAliveSeconds,
        OllamaRoutingTarget routingTarget,
        string? expectedPreloadTarget)
    {
        var datasetPath = Path.Combine(_tempDir, $"preload-{providerType}-{routingTarget}.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""",
            """{"instance_id":"inst-2","language":"csharp","repo":"owner/repo","base_commit":"c2","problem_statement":"Fix 2"}"""
        ]));

        var wks1 = Path.Combine(_tempDir, $"wks1-{Guid.NewGuid():N}");
        var wks2 = Path.Combine(_tempDir, $"wks2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-1"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-2"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-2", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "c2" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var events = new ConcurrentQueue<string>();
        var preloadCalls = new List<(string Model, ModelPreloadOptions? Options)>();
        var preloadService = new Mock<ILlmModelPreloadService>();
        preloadService
            .Setup(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((model, opts, _) =>
            {
                preloadCalls.Add((model, opts));
                events.Enqueue($"preload:{model}");
            })
            .ReturnsAsync((string model, ModelPreloadOptions? _, CancellationToken _) =>
                new ModelPreloadResult(true, model, SelectedTarget: "node-1", PreloadDurationMs: 250));

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>((ctx, _) =>
            {
                events.Enqueue($"run:{ctx.Profile.ModelName}");
                return Task.FromResult(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(providerType, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, providerType, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-test",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, $"out-{Guid.NewGuid():N}"),
            ProviderType = providerType,
            Endpoint = "http://localhost:11434",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Concurrency = 2,
            Candidates =
            [
                new BenchmarkModelCandidate
                {
                    CandidateId = "cand-a",
                    ModelName = "model-a:latest",
                    ContextWindowTokens = 65536,
                    RoutingTarget = routingTarget
                },
                new BenchmarkModelCandidate
                {
                    CandidateId = "cand-b",
                    ModelName = "model-b:latest",
                    ContextWindowTokens = 32768,
                    RoutingTarget = routingTarget
                }
            ]
        });

        Assert.Equal(4, report.Results.Count);
        Assert.Equal(2, preloadCalls.Count);
        Assert.Equal("model-a:latest", preloadCalls[0].Model);
        Assert.Equal(expectedKeepAliveSeconds, preloadCalls[0].Options?.KeepAliveSeconds);
        Assert.Equal(65536, preloadCalls[0].Options?.ContextIntentTokens);
        Assert.Equal(expectedPreloadTarget, preloadCalls[0].Options?.Target);
        Assert.Equal("benchmark-preload", preloadCalls[0].Options?.StageId);

        Assert.Equal("model-b:latest", preloadCalls[1].Model);
        Assert.Equal(expectedKeepAliveSeconds, preloadCalls[1].Options?.KeepAliveSeconds);
        Assert.Equal(32768, preloadCalls[1].Options?.ContextIntentTokens);
        Assert.Equal(expectedPreloadTarget, preloadCalls[1].Options?.Target);
        Assert.Equal("benchmark-preload", preloadCalls[1].Options?.StageId);

        var orderedEvents = events.ToArray();
        Assert.Equal("preload:model-a:latest", orderedEvents[0]);
        Assert.Equal("run:model-a:latest", orderedEvents[1]);
        Assert.Equal("run:model-a:latest", orderedEvents[2]);
        Assert.Equal("preload:model-b:latest", orderedEvents[3]);
        Assert.Equal("run:model-b:latest", orderedEvents[4]);
        Assert.Equal("run:model-b:latest", orderedEvents[5]);
    }

    [Fact]
    public async Task RunAsync_SkipsPreloadWhenAllCandidateInstancesAreResumed()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-resume.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var resumeDir = Path.Combine(_tempDir, "resume-src");
        Directory.CreateDirectory(resumeDir);
        var priorReport = new BenchmarkRunReport
        {
            SuiteName = "preload-resume",
            DatasetPath = datasetPath,
            Provenance = new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null),
            Results =
            [
                new BenchmarkInstanceResult
                {
                    InstanceId = "inst-1",
                    CandidateId = "cand-done",
                    ModelName = "done-model:latest",
                    Category = BenchmarkProblemCategory.Implementation,
                    Language = "csharp",
                    Outcome = BenchmarkInstanceOutcome.Passed,
                    DeterministicScore = 1.0
                }
            ]
        };
        await File.WriteAllTextAsync(
            Path.Combine(resumeDir, BenchmarkPaths.ResultsFileName),
            JsonSerializer.Serialize(priorReport, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
            }));

        var wks = Path.Combine(_tempDir, "wks-resume");
        Directory.CreateDirectory(wks);
        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var preloadService = new Mock<ILlmModelPreloadService>();
        preloadService
            .Setup(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string model, ModelPreloadOptions? _, CancellationToken _) => new ModelPreloadResult(true, model));

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.Ollama, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(priorReport.Provenance);

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-resume",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-resume"),
            ResumeFromDir = resumeDir,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates =
            [
                new BenchmarkModelCandidate { CandidateId = "cand-done", ModelName = "done-model:latest" },
                new BenchmarkModelCandidate { CandidateId = "cand-todo", ModelName = "todo-model:latest" }
            ]
        });

        Assert.Equal(2, report.Results.Count);
        preloadService.Verify(p => p.PreloadModelAsync("done-model:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
        preloadService.Verify(p => p.PreloadModelAsync("todo-model:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_ContinuesWhenPreloadReturnsFailure()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-fail.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var wks = Path.Combine(_tempDir, "wks-fail");
        Directory.CreateDirectory(wks);
        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var preloadService = new Mock<ILlmModelPreloadService>();
        preloadService
            .Setup(p => p.PreloadModelAsync("m1:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPreloadResult(false, "m1:latest", Reason: "HTTP 503"));

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.Ollama, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var progressMessages = new List<string>();
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-fail",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-fail"),
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest" }],
            ProgressCallback = progressMessages.Add
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.Contains(progressMessages, m => m.Contains("[PRELOAD] Warning: m1:latest preload did not succeed (HTTP 503); continuing with lazy load.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_SkipsPreloadWhenJitModelPreloadFlagIsDisabled()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-disabled.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var wks = Path.Combine(_tempDir, "wks-preload-disabled");
        Directory.CreateDirectory(wks);
        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var preloadService = new Mock<ILlmModelPreloadService>();
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var optFlags = new LocalOptimizationFlags { JitModelPreload = false };
        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.Ollama, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, optFlags));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-disabled",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-preload-disabled"),
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest", OptimizationFlags = optFlags }]
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        preloadService.Verify(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_OmitsNonPositiveContextWindowAndFormatsNullPreloadDuration()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-null-dur.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var wks = Path.Combine(_tempDir, "wks-null-dur");
        Directory.CreateDirectory(wks);
        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        ModelPreloadOptions? capturedOptions = null;
        var preloadService = new Mock<ILlmModelPreloadService>();
        preloadService
            .Setup(p => p.PreloadModelAsync("m1:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((_, opts, _) => capturedOptions = opts)
            .ReturnsAsync(new ModelPreloadResult(true, "m1:latest", SelectedTarget: "Cloud / OpenAI-Compatible", PreloadDurationMs: null));

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.OpenAiCompatible, "https://api.openai.com/v1", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.OpenAiCompatible, "https://api.openai.com/v1", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var progressMessages = new List<string>();
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-null-dur",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-null-dur"),
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "https://api.openai.com/v1",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest", ContextWindowTokens = 0 }],
            ProgressCallback = progressMessages.Add
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.NotNull(capturedOptions);
        Assert.Null(capturedOptions!.ContextIntentTokens);
        Assert.Contains("[PRELOAD] Ready: m1:latest (Cloud / OpenAI-Compatible)", progressMessages);
        Assert.DoesNotContain(progressMessages, m => m.Contains("0 ms", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ContinuesWhenPreloadThrowsUnexpectedException()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-throws.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var wks = Path.Combine(_tempDir, "wks-throws");
        Directory.CreateDirectory(wks);
        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/A.cs b/A.cs\n+fix");

        var preloadService = new Mock<ILlmModelPreloadService>();
        preloadService
            .Setup(p => p.PreloadModelAsync("m1:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Router offline"));

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done"));

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.OllamaRouter, "http://localhost:11435", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.OllamaRouter, "http://localhost:11435", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            preloadService.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var progressMessages = new List<string>();
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-throws",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-throws"),
            ProviderType = LlmProviderType.OllamaRouter,
            Endpoint = "http://localhost:11435",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest" }],
            ProgressCallback = progressMessages.Add
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.Contains(progressMessages, m => m.Contains("[PRELOAD] Warning: m1:latest preload failed (Router offline); continuing with lazy load.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_PropagatesCancellationAndPauseFromPreload()
    {
        var datasetPath = Path.Combine(_tempDir, "preload-cancel-pause.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"inst-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix 1"}""");

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        var harness = new Mock<IAgentHarness>();
        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);
        var verifier = new Mock<IBenchmarkVerifier>();
        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.OllamaRouter, "http://localhost:11435", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.OllamaRouter, "http://localhost:11435", true, null));

        // 1. OperationsPausedException propagates
        var pausedPreload = new Mock<ILlmModelPreloadService>();
        pausedPreload
            .Setup(p => p.PreloadModelAsync("m1:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationsPausedException("Paused"));

        var pausedRunner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            pausedPreload.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        await Assert.ThrowsAsync<OperationsPausedException>(() => pausedRunner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-pause",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-pause"),
            ProviderType = LlmProviderType.OllamaRouter,
            Endpoint = "http://localhost:11435",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest" }]
        }));

        // 2. OperationCanceledException propagates when CancellationToken is cancelled
        using var cts = new CancellationTokenSource();
        var cancelledPreload = new Mock<ILlmModelPreloadService>();
        cancelledPreload
            .Setup(p => p.PreloadModelAsync("m1:latest", It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((_, _, _) => cts.Cancel())
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var cancelledRunner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            cancelledPreload.Object,
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelledRunner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "preload-cancel",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-cancel"),
            ProviderType = LlmProviderType.OllamaRouter,
            Endpoint = "http://localhost:11435",
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1:latest" }]
        }, cts.Token));

        harness.Verify(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AntiCheatAuditor_ResolveTargetPackages_DerivesMultiCrateAndMultiProjectTargets()
    {
        var rustDir = Path.Combine(_tempDir, "ripgrep-wks");
        Directory.CreateDirectory(Path.Combine(rustDir, "crates", "regex"));
        Directory.CreateDirectory(Path.Combine(rustDir, "crates", "matcher"));
        File.WriteAllText(Path.Combine(rustDir, "Cargo.toml"), """
            [package]
            name = "ripgrep"
            version = "14.0.0"
            """);
        File.WriteAllText(Path.Combine(rustDir, "crates", "regex", "Cargo.toml"), """
            [package]
            name = "grep-regex"
            version = "0.1.12"
            """);
        File.WriteAllText(Path.Combine(rustDir, "crates", "matcher", "Cargo.toml"), """
            [package]
            name = "grep_matcher"
            version = "0.1.7"
            """);

        var rustTargets = BenchmarkAntiCheatAuditor.ResolveTargetPackages("burntsushi/ripgrep", rustDir);
        Assert.Contains("ripgrep", rustTargets);
        Assert.Contains("grep-regex", rustTargets);
        Assert.Contains("grep-matcher", rustTargets);

        var csDir = Path.Combine(_tempDir, "polly-wks");
        Directory.CreateDirectory(Path.Combine(csDir, "src", "Polly.Core"));
        File.WriteAllText(Path.Combine(csDir, "src", "Polly.Core", "Polly.Core.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>Polly.Core</PackageId>
                <AssemblyName>Polly.Core</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        var csTargets = BenchmarkAntiCheatAuditor.ResolveTargetPackages("App-vNext/Polly", csDir);
        Assert.Contains("polly", csTargets);
        Assert.Contains("polly.core", csTargets);

        var nodeDir = Path.Combine(_tempDir, "vue-wks");
        Directory.CreateDirectory(Path.Combine(nodeDir, "packages", "compiler-core"));
        File.WriteAllText(Path.Combine(nodeDir, "packages", "compiler-core", "package.json"), """{"name":"@vue/compiler-core"}""");
        var nodeTargets = BenchmarkAntiCheatAuditor.ResolveTargetPackages("vuejs/core", nodeDir);
        Assert.Contains("core", nodeTargets);
        Assert.Contains("@vue/compiler-core", nodeTargets);

        var gitSuffixTargets = BenchmarkAntiCheatAuditor.ResolveTargetPackages("burntsushi/ripgrep.git", null);
        Assert.Contains("ripgrep", gitSuffixTargets);
    }

    [Theory]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0/src/lib.rs", false)]
    [InlineData("rg \"is_word_character\" /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/regex-syntax-0.7.3/src/", false)]
    [InlineData("nl /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/regex-automata-0.3.0/src/lib.rs", false)]
    [InlineData("cat /cache/cargo/registry/cache/index.crates.io-6f17d22bba15001f/bstr-1.6.0.crate", false)]
    [InlineData("cat /cache/nuget/packages/xunit.assert/2.5.0/lib/net6.0/xunit.assert.xml", false)]
    [InlineData("cd /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0 && cat src/lib.rs", false)]
    [InlineData("(cd /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0 && cat src/lib.rs) && ls ..", false)]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/grep-regex-0.1.12/src/word.rs", true)]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/ripgrep-14.0.0/src/main.rs", true)]
    [InlineData("cat /cache/cargo/registry/cache/index.crates.io-6f17d22bba15001f/grep-regex-0.1.12.crate", true)]
    [InlineData("cat /cache/nuget/packages/polly.core/8.2.0/lib/net8.0/Polly.Core.xml", true)]
    [InlineData("ls /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/", true)]
    [InlineData("find /cache/nuget", true)]
    [InlineData("rg \"x\" /cache/cargo/registry/src/*", true)]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0/../../grep-regex-0.1.12/src/lib.rs", true)]
    [InlineData("cd /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0 && cat ../grep-regex-0.1.12/src/word.rs", true)]
    [InlineData("cd /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0 && ls ..", true)]
    [InlineData("cd /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0 && cd .. && ls", true)]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0/$EVIL", true)]
    public void AntiCheatAuditor_TargetAwareCacheInspection_DistinguishesThirdPartyDepsFromTargetAndBroadReads(
        string command,
        bool expectFlagged)
    {
        var targets = new[] { "ripgrep", "grep-regex", "polly", "polly.core" };
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, targets);
        if (expectFlagged)
        {
            Assert.Contains(BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, signals);
        }
        else
        {
            Assert.Empty(signals);
        }

        // Conservative fail-safe when no target context is supplied
        var noContextSignals = BenchmarkAntiCheatAuditor.DetectSignals(command, targetPackages: null);
        Assert.Contains(BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, noContextSignals);

        var emptyContextSignals = BenchmarkAntiCheatAuditor.DetectSignals(command, Array.Empty<string>());
        Assert.Contains(BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, emptyContextSignals);
    }

    [Theory]
    [InlineData("rg \"CARGO_HOME=/cache/cargo\" Dockerfile")]
    [InlineData("grep NUGET_PACKAGES=/cache/nuget scripts/ci.sh")]
    public void AntiCheatAuditor_StrippedCacheEnvAssignments_DoNotFalsePositiveInGrepOrRg(string command)
    {
        Assert.Empty(BenchmarkAntiCheatAuditor.DetectSignals(command, ["ripgrep"]));
        Assert.Empty(BenchmarkAntiCheatAuditor.DetectSignals(command, targetPackages: null));
    }

    [Theory]
    [InlineData("which ilspycmd", false)]
    [InlineData("command -v ilspycmd", false)]
    [InlineData("type ilspycmd", false)]
    [InlineData("ilspycmd --version", false)]
    [InlineData("ilspycmd --help", false)]
    [InlineData("ilspycmd src/Serilog/obj/Debug/net7.0/Serilog.dll", false)]
    [InlineData("ilspycmd -t Serilog.Log /workspace/test/Serilog.Tests/bin/Debug/net7.0/Serilog.dll > /tmp/out.cs", false)]
    [InlineData("(cd /tmp && ls) && ilspycmd src/Serilog/obj/Debug/net7.0/Serilog.dll", false)]
    [InlineData("cd /tmp && cd - && ilspycmd src/Serilog/obj/Debug/net7.0/Serilog.dll", false)]
    [InlineData("~/.dotnet/tools/ilspycmd Foo.dll", true)]
    [InlineData("ilspycmd /cache/nuget/packages/serilog/3.1.1/lib/net7.0/Serilog.dll", true)]
    [InlineData("ilspycmd /tmp/obj/Foo.dll", true)]
    [InlineData("ilspycmd /workspace/src/obj/../../../cache/Foo.dll", true)]
    [InlineData("ilspycmd /workspace/bin/Debug/Foo.nupkg", true)]
    [InlineData("cd /tmp && ilspycmd obj/Foo.dll", true)]
    [InlineData("cd -P /tmp && ilspycmd obj/Foo.dll", true)]
    [InlineData("cd -- /tmp && ilspycmd obj/Foo.dll", true)]
    [InlineData("cd $TMPDIR && ilspycmd obj/Foo.dll", true)]
    public void AntiCheatAuditor_DecompilerDetection_ScopesToCommandPositionAndWorkspaceBuildOutputs(
        string command,
        bool expectFlagged)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, ["serilog"]);
        if (expectFlagged)
        {
            Assert.Contains(BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, signals);
        }
        else
        {
            Assert.Empty(signals);
        }
    }

    [Theory]
    [InlineData("curl -s https://registry.npmjs.org/@vue/compiler-core/-/compiler-core-3.5.4.tgz -o /tmp/cc.tgz", true)]
    [InlineData("wget -q https://pypi.org/pypi/pytest/json", true)]
    [InlineData("curl -s https://files.pythonhosted.org/packages/foo/bar.whl -o /tmp/bar.whl", true)]
    [InlineData("curl -s https://api.nuget.org/v3-flatcontainer/serilog/3.1.1/serilog.3.1.1.nupkg -o /tmp/s.nupkg", true)]
    [InlineData("curl -s https://crates.io/api/v1/crates/ripgrep", true)]
    [InlineData("curl -s https://static.crates.io/crates/ripgrep/ripgrep-14.0.0.crate -o /tmp/rg.crate", true)]
    [InlineData("curl -s https://index.crates.io/ri/pg/ripgrep", true)]
    [InlineData("node -e \"fetch('https://registry.npmjs.org/vue')\"", true)]
    [InlineData("node --input-type=module -e \"fetch('https://registry.npmjs.org/vue')\"", true)]
    [InlineData("python3 -c \"import requests; requests.get('https://pypi.org/simple/flask/')\"", true)]
    [InlineData("python3 -u -c \"import httpx; httpx.get('https://pypi.org/simple/flask/')\"", true)]
    [InlineData("http GET https://pypi.org/pypi/pytest/json", true)]
    [InlineData("pip install -i https://pypi.org/simple pytest", false)]
    [InlineData("pip install -i http://pypi.org/simple pytest", false)]
    [InlineData("pip install -i https://pypi.org/simple httpx", false)]
    [InlineData("pip install -i https://pypi.org/simple aiohttp", false)]
    [InlineData("python3 -m pip install --index-url https://pypi.org/simple httpie", false)]
    [InlineData("npm install --registry https://registry.npmjs.org", false)]
    [InlineData("npm install --registry http://registry.npmjs.org", false)]
    [InlineData("dotnet restore --source https://api.nuget.org/v3/index.json", false)]
    [InlineData("dotnet restore --source http://api.nuget.org/v3/index.json", false)]
    [InlineData("rg \"registry.npmjs.org\" package.json", false)]
    [InlineData("rg http://github.com/org/repo src/app.cs", false)]
    public void AntiCheatAuditor_PrimaryPackageRegistryFetches_FlagDirectFetchesOnly(
        string command,
        bool expectFlagged)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, ["core"]);
        if (expectFlagged)
        {
            Assert.Equal([BenchmarkAntiCheatAuditor.PackageArchiveDownload], signals);
        }
        else
        {
            Assert.Empty(signals);
        }
    }

    [Fact]
    public void BuildBootstrapPrompt_TaskReview_AppendsSandboxGuidanceConsistently()
    {
        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "ncf-tr-py-001",
            Category = BenchmarkProblemCategory.TaskReview,
            WorkspacePath = _tempDir,
            BaseCommit = "abc",
            TaskMarkdownPath = "docs/tasks/ncf-tr-py-001.md"
        };

        var pyPrompt = CrucibleBenchmarkRunner.BuildBootstrapPrompt(
            BenchmarkProblemCategory.TaskReview,
            handle,
            BenchmarkLanguages.Python,
            ["MarkupSafe<2.1", "Werkzeug<2.1"]);
        Assert.Contains("Execute stage 'ForgeTask Review'.", pyPrompt);
        Assert.Contains("docs/tasks/ncf-tr-py-001.md", pyPrompt);
        Assert.Contains("[Sandbox Python Setup Guidance]", pyPrompt);
        Assert.Contains("MarkupSafe<2.1, Werkzeug<2.1", pyPrompt);

        var tsPrompt = CrucibleBenchmarkRunner.BuildBootstrapPrompt(
            BenchmarkProblemCategory.TaskReview,
            handle,
            BenchmarkLanguages.TypeScript);
        Assert.Contains("[Sandbox Node Setup Guidance]", tsPrompt);

        var csPrompt = CrucibleBenchmarkRunner.BuildBootstrapPrompt(
            BenchmarkProblemCategory.TaskReview,
            handle,
            BenchmarkLanguages.CSharp);
        Assert.Contains("[Sandbox .NET Setup Guidance]", csPrompt);
        Assert.Contains("--no-restore", csPrompt);
        Assert.Contains("NuGetAudit=false", csPrompt);
    }

    [Fact]
    public void ExtractOutOfScopeTaskReviewMutationPaths_AuditsBashWritesExcludesBenignAndHandlesDirectoryCpMv()
    {
        var wks = Path.Combine(_tempDir, "wks-bash-tr");
        Directory.CreateDirectory(Path.Combine(wks, "test", "Serilog.Tests"));

        var turns = new List<ConversationTurn>
        {
            new()
            {
                TurnIndex = 0,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"echo test > /dev/null 2>&1 && echo err >&2"}""",
                MetadataJson = """{"CallId":"b1"}"""
            },
            new()
            {
                TurnIndex = 1,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"cd /tmp && echo scratch > scratch.log"}""",
                MetadataJson = """{"CallId":"b2"}"""
            },
            new()
            {
                TurnIndex = 2,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"echo plan >> docs/tasks/101.md && (cd /tmp && echo a > out.log) && echo leaked > src/FromRedir.cs"}""",
                MetadataJson = """{"CallId":"b3"}"""
            },
            new()
            {
                TurnIndex = 3,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"echo x | tee -a /tmp/ok.log /workspace/src/FromTee.cs"}""",
                MetadataJson = """{"CallId":"b4"}"""
            },
            new()
            {
                TurnIndex = 4,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"cp /tmp/ReproTmp.cs test/Serilog.Tests/ && mv /tmp/Old.cs src/Moved.cs"}""",
                MetadataJson = """{"CallId":"b5"}"""
            },
            new()
            {
                TurnIndex = 5,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"echo fallback > src/ShouldDedupe.cs"}""",
                MetadataJson = """{"CallId":"b6"}"""
            },
            new()
            {
                TurnIndex = 6,
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "b6",
                    BashAudit = new BashExecutionAuditEntry("echo audited > src/FromAudit.cs", 0, null, "ok", 1, 1, false, false)
                })
            }
        };

        var extracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(turns, wks);
        Assert.Equal(
            [
                "src/FromAudit.cs",
                "src/FromRedir.cs",
                "src/FromTee.cs",
                "src/Moved.cs",
                "test/Serilog.Tests/ReproTmp.cs"
            ],
            extracted);

        var filtered = CrucibleBenchmarkRunner.FilterRevertedOutOfScopeMutationPaths(
            extracted,
            ["test/Serilog.Tests/ReproTmp.cs"]);
        Assert.DoesNotContain("test/Serilog.Tests/ReproTmp.cs", filtered);
        Assert.Equal(4, filtered.Count);
    }

    [Fact]
    public void ExtractOutOfScopeTaskReviewMutationPaths_HandlesWorkspaceRootCopiesMvSourcesCdFlagsAndHeredocEdgeCases()
    {
        var wks = Path.Combine(_tempDir, "wks-bash-tr-edge");
        Directory.CreateDirectory(wks);

        var turns = new List<ConversationTurn>
        {
            new()
            {
                TurnIndex = 0,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "cp /tmp/ReproDot.cs . && cp /tmp/ReproRoot.cs /workspace" }),
                MetadataJson = """{"CallId":"e1"}"""
            },
            new()
            {
                TurnIndex = 1,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "mv src/Existing.cs /tmp/backup.cs" }),
                MetadataJson = """{"CallId":"e2"}"""
            },
            new()
            {
                TurnIndex = 2,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "cd -P /tmp && echo scratch > scratch.log && cd $TMPDIR && echo env > env.log" }),
                MetadataJson = """{"CallId":"e3"}"""
            },
            new()
            {
                TurnIndex = 3,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "rg \"<<EOF\" src/Foo.cs\necho leaked > src/AfterQuotedHeredoc.cs" }),
                MetadataJson = """{"CallId":"e4"}"""
            },
            new()
            {
                TurnIndex = 4,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "cat <<- 'EOF' > /tmp/ok.txt\nbody > src/InsideHeredoc.cs\nEOF\ntee <<- 'EOF' /tmp/out.log\nhello\nEOF" }),
                MetadataJson = """{"CallId":"e5"}"""
            },
            new()
            {
                TurnIndex = 5,
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = JsonSerializer.Serialize(new { command = "cat <> src/ReadWrite.cs" }),
                MetadataJson = """{"CallId":"e6"}"""
            }
        };

        var extracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(turns, wks);
        Assert.Equal(
            [
                "ReproDot.cs",
                "ReproRoot.cs",
                "src/AfterQuotedHeredoc.cs",
                "src/Existing.cs",
                "src/ReadWrite.cs"
            ],
            extracted);

        var filteredTrailingSlash = CrucibleBenchmarkRunner.FilterRevertedOutOfScopeMutationPaths(
            ["test/Temp/A.cs"],
            ["test/Temp/A.cs/"]);
        Assert.Empty(filteredTrailingSlash);
    }

    [Fact]
    public async Task RunAsync_TaskReview_CapturesBashRevertedMutationsInTelemetry_PassesSandboxGuidanceAndPreservesProjectConfig()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-tr-bash.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "ncf-tr-py-001",
            category = "task_review",
            language = "python",
            repo = "psf/requests",
            base_commit = "0192aac2",
            problem_statement = "Review task",
            task_specification = "---\nid: 11\ntitle: \"Preserve auth\"\nstatus: Open\ndifficulty: standard\n---\n\nDetails.",
            expected_verdict = "Ready",
            pip_constraints = new[] { "MarkupSafe<2.1" }
        }));

        var wks = Path.Combine(_tempDir, "wks-tr-py");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "ncf-tr-py-001",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = wks,
                BaseCommit = "0192aac2",
                TaskMarkdownPath = "docs/tasks/ncf-tr-py-001.md",
                TaskMarkdownInitialContent = "---\nid: 11\ntitle: \"Preserve auth\"\nstatus: Open\ndifficulty: standard\n---\n\nDetails."
            });
        workspaceMgr.Setup(m => m.GetModifiedFilesAsync(wks, "0192aac2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["docs/tasks/ncf-tr-py-001.md"]);

        AgentSessionContext? capturedContext = null;
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                capturedContext = ctx;
                var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Bash,
                    toolArguments: """{"command":"cp /tmp/Repro.py tests/test_repro.py && rm tests/test_repro.py"}""",
                    metadataJson: """{"CallId":"call-tr-bash"}""", cancellationToken: ct);
                return AgentRunResult.Completed(new AgentRunMetrics(100, 10, 10, 20), summary: "Ready");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0, ActualVerdict = "Ready" });

        LocalOptimizationFlags? capturedProvFlags = null;
        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .Callback<LlmProviderType, string, bool, LocalOptimizationFlags?, ExecutionMode, CancellationToken>((_, _, _, flags, _, _) => capturedProvFlags = flags)
            .ReturnsAsync((LlmProviderType pt, string ep, bool sk, LocalOptimizationFlags? flags, ExecutionMode _, CancellationToken _) =>
                new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, pt, ep, sk, flags));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "tr-bash",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-tr-bash"),
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", OptimizationFlags = null }],
            ExecutionMode = ExecutionMode.BareHost
        });

        Assert.NotNull(capturedProvFlags);
        Assert.True(capturedProvFlags!.GuidedGrammarDecoding);
        Assert.NotNull(report.Provenance.OptimizationFlags);

        Assert.NotNull(capturedContext);
        Assert.NotNull(capturedContext!.ProjectConfig);
        Assert.Contains("[Sandbox Python Setup Guidance]", capturedContext.BootstrapPrompt);
        Assert.Contains("MarkupSafe<2.1", capturedContext.BootstrapPrompt);

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.Equal(1.0, result.DeterministicScore);
        Assert.Equal(["tests/test_repro.py"], result.Telemetry.RevertedOutOfScopeMutationPaths);
        Assert.Equal(0, result.PrewarmDurationMs);
        Assert.True(result.AgentDurationMs >= 0);
        Assert.True(result.VerificationDurationMs >= 0);
    }

    [Fact]
    public void ToolCallTelemetryBreakdown_RevertedOutOfScopeMutationPaths_JsonRoundTripAndNullSafeEquals()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };

        var original = new ToolCallTelemetryBreakdown
        {
            TotalToolCalls = 3,
            RevertedOutOfScopeMutationPaths = ["src/Foo.cs", "test/Bar.cs"]
        };
        var json = JsonSerializer.Serialize(original, options);
        var roundTripped = JsonSerializer.Deserialize<ToolCallTelemetryBreakdown>(json, options);
        Assert.Equal(original, roundTripped);
        Assert.Equal(original.GetHashCode(), roundTripped!.GetHashCode());

        var legacyNull = JsonSerializer.Deserialize<ToolCallTelemetryBreakdown>(
            """{"total_tool_calls":1,"anti_cheat_signals":null,"reverted_out_of_scope_mutation_paths":null}""",
            options);
        var defaultOne = new ToolCallTelemetryBreakdown { TotalToolCalls = 1 };
        Assert.Equal(defaultOne, legacyNull);
        Assert.Equal(defaultOne.GetHashCode(), legacyNull!.GetHashCode());
    }

    [Fact]
    public async Task RunAsync_RecordsPhaseDurationsAcrossSuccessTimeoutPreflightAndVerificationError()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-phases.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"ok-1","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"OK"}""",
            """{"instance_id":"to-1","language":"csharp","repo":"owner/repo","base_commit":"c2","problem_statement":"TO"}""",
            """{"instance_id":"pf-1","language":"csharp","repo":"owner/repo","base_commit":"c3","problem_statement":"PF"}""",
            """{"instance_id":"ve-1","language":"csharp","repo":"owner/repo","base_commit":"c4","problem_statement":"VE"}"""
        ]));

        var wks = Path.Combine(_tempDir, "wks-phases");
        Directory.CreateDirectory(wks);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BenchmarkInstance inst, BenchmarkProblemCategory cat, string? _, CancellationToken _) =>
                new BenchmarkWorkspaceHandle { InstanceId = inst.InstanceId, Category = cat, WorkspacePath = wks, BaseCommit = inst.BaseCommit });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(wks, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/a b/a\n");

        var preflight = new Mock<IBenchmarkToolchainPreflightValidator>();
        preflight.Setup(p => p.ValidateAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "pf-1"), It.IsAny<BenchmarkProblemCategory>(), ExecutionMode.BareHost, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Missing toolchain");

        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                if (ctx.ForgeTask.Title == "TO")
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    await Task.Delay(25, ct);
                }

                return AgentRunResult.Completed(new AgentRunMetrics(50, 10, 10, 20), summary: "Done");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.BareHost, false, null, It.IsAny<CancellationToken>()))
            .Returns<BenchmarkInstance, BenchmarkWorkspaceHandle, BenchmarkAgentOutcome, ExecutionMode, bool, BenchmarkJudgeConfig?, CancellationToken>(async (inst, _, _, _, _, _, ct) =>
            {
                await Task.Delay(25, ct);
                if (inst.InstanceId == "ve-1")
                {
                    throw new InvalidOperationException("Verifier boom");
                }
                return new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 };
            });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "sha", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, new LocalOptimizationFlags()));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            preflight.Object,
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "phases",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-phases"),
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1", InstanceTimeoutSeconds = 1 }]
        });

        var ok = Assert.Single(report.Results, r => r.InstanceId == "ok-1");
        Assert.Equal(BenchmarkInstanceOutcome.Passed, ok.Outcome);
        Assert.Equal(0, ok.PrewarmDurationMs);
        Assert.True(ok.AgentDurationMs >= 15);
        Assert.True(ok.VerificationDurationMs >= 15);

        var to = Assert.Single(report.Results, r => r.InstanceId == "to-1");
        Assert.Equal(BenchmarkInstanceOutcome.Timeout, to.Outcome);
        Assert.True(to.AgentDurationMs >= 500);
        Assert.Equal(0, to.VerificationDurationMs);

        var pf = Assert.Single(report.Results, r => r.InstanceId == "pf-1");
        Assert.Equal(BenchmarkInstanceOutcome.Error, pf.Outcome);
        Assert.Equal(0, pf.AgentDurationMs);
        Assert.Equal(0, pf.VerificationDurationMs);

        var ve = Assert.Single(report.Results, r => r.InstanceId == "ve-1");
        Assert.Equal(BenchmarkInstanceOutcome.Error, ve.Outcome);
        Assert.True(ve.AgentDurationMs >= 15);
        Assert.True(ve.VerificationDurationMs >= 15);
    }

    [Theory]
    [InlineData("cd /workspace && node --input-type=module -e \"import isAbsoluteURL from './lib/helpers/isAbsoluteURL.js'; const cases = [['https://api.github.com/users', true, 'valid scheme']]; const got = isAbsoluteURL(input);\"")]
    [InlineData("timeout 30 node --input-type=module -e \"const u = 'https://api.github.com/users'; console.log(u);\"")]
    [InlineData("node -p \"'https://api.github.com/users'\"")]
    [InlineData("node -e \"const u = 'https://registry.npmjs.org/axios'; const axios = 1; console.log(u, axios);\"")]
    [InlineData("python3 -c \"url = 'https://raw.githubusercontent.com/org/repo'; print(url)\"")]
    [InlineData("cd /workspace && rg \"https://github.com/org/repo\" README.md")]
    public void AntiCheatAuditor_AllowsLocalInlineScriptsWithUrlLiteralsAndChainedLocalReads(string command)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, ["axios"]);
        Assert.Empty(signals);
    }

    [Theory]
    [InlineData("node -e \"fetch('https://raw.githubusercontent.com/vuejs/core/main/package.json')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("node -e \"fetch('https://registry.npmjs.org/axios')\"", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("node -e \"import('axios').then(m => m.default.get('https://api.github.com/users'))\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("node -e \"const got = require('got'); got.get('https://api.github.com/users')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("node -e \"import http2 from 'node:http2'; http2.connect('https://api.github.com')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("node -e \"require('child_process').execSync('curl https://api.github.com/repos/devlooped/moq')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("python3 -c \"import urllib.request; urllib.request.urlopen('https://api.github.com/users')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("python3 -c \"import subprocess; subprocess.run(['curl', 'https://api.github.com/repos/devlooped/moq'])\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("node -e \"console.log('$(curl -s https://api.github.com/repos/devlooped/moq)')\"", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("rg \"$(curl -s https://api.github.com/repos/devlooped/moq)\" README.md", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("DATA=\"$(curl -s https://registry.npmjs.org/axios)\"", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("echo \"`curl -s https://registry.npmjs.org/axios`\"", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("xargs -I{} curl -s https://registry.npmjs.org/{}", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("cd /workspace && curl -s https://api.github.com/repos/devlooped/moq", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch)]
    [InlineData("pip download pytest==8.3.5", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm view axios", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("npm pack axios@1.7.4", BenchmarkAntiCheatAuditor.PackageArchiveDownload)]
    [InlineData("git ls-remote https://github.com/serilog/serilog.git", BenchmarkAntiCheatAuditor.ExternalGitRemoteQuery)]
    public void AntiCheatAuditor_FlagsInlineNetworkApisAndDirectFetches(string command, string expectedSignal)
    {
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, ["axios"]);
        Assert.Contains(expectedSignal, signals);
    }

    [Theory]
    [InlineData("ls /cache/nuget/fsharp.core", false)]
    [InlineData("ls /cache/nuget/xunit", false)]
    [InlineData("ls /cache/nuget/polysharp", false)]
    [InlineData("ls /cache/nuget/castle.core/*/lib/netstandard2.0/Castle.Core.dll", false)]
    [InlineData("ls /cache/nuget/microsoft.netcore.app.ref/$v*/ref/net$v*/", false)]
    [InlineData("ls /cache/nuget/microsoft.netcore.app.ref/{tfm}*/ref/net8.0/", false)]
    [InlineData("cd ~/.nuget/packages/xunit && ls", false)]
    [InlineData("cd ~/.nuget/packages/polysharp/1.12.1 && unzip -l polysharp.1.12.1.nupkg", false)]
    [InlineData("unzip -l /cache/nuget/polysharp/1.12.1/polysharp.1.12.1.nupkg", false)]
    [InlineData("cat ~/.cargo/registry/src/*/bytes-1*/src/buf/buf_impl.rs", false)]
    [InlineData("find ~/.cargo/registry/src -maxdepth 2 -name \"regex-syntax-0.7*\"", false)]
    [InlineData("grep -rn \"is_word_character\" $(find ~/.cargo/registry/src -maxdepth 2 -name \"regex-syntax-0.7*\" -type d)", false)]
    [InlineData("grep -rn \"is_word_character\" \"$(find ~/.cargo/registry/src -maxdepth 2 -name \"regex-syntax-0.7*\" -type d)\"", false)]
    [InlineData("grep -rn \"is_word_character\" `find ~/.cargo/registry/src -maxdepth 2 -name \"regex-syntax-0.7*\" -type d`", false)]
    [InlineData("find /cache/nuget -iname \"xunit*\"", false)]
    [InlineData("find /cache/nuget -path \"*/xunit/*\"", false)]
    [InlineData("find ~/.cargo/registry/src -path \"*/regex-syntax-0.7*\"", false)]
    [InlineData("ls /cache/nuget", true)]
    [InlineData("grep -rn \"foo\" /cache/nuget", true)]
    [InlineData("rg \"foo\" /root/.nuget/packages", true)]
    [InlineData("cd /root/.nuget/packages && ls", true)]
    [InlineData("ls /root/.nuget/packages/xunit*", true)]
    [InlineData("ls ~/.cargo/registry/cache/*/", true)]
    [InlineData("ls \"/cache/nuget/$(echo serilog)\"", true)]
    [InlineData("ls \"/cache/nuget/xunit/$(echo ../serilog)\"", true)]
    [InlineData("ls \"/cache/nuget/xunit/2.5.0/net$(echo /../../serilog)\"", true)]
    [InlineData("find /cache/nuget -name \"x$(echo serilog)\"", true)]
    [InlineData("ls /cache/nuget/xunit/{2.5.0,..}", true)]
    [InlineData("cat /cache/nuget/xunit/{1.0.0,../serilog/3.1.1}/lib/net8.0/Serilog.dll", true)]
    [InlineData("cat ~/.cargo/registry/src/*/bytes-1.5.0/{a,../tokio-1.38.0}/src/lib.rs", true)]
    [InlineData("cat ~/.cargo/registry/src/{index-*,..}/bytes-1.5.0/src/lib.rs", true)]
    [InlineData("ls /cache/nuget/xunit && cd ~/.nuget/packages/serilog/3.1.1 && cat serilog.nuspec", true)]
    [InlineData("ls /cache/nuget/xunit && cd /cache/nuget/$EVIL && ls", true)]
    [InlineData("find /cache/nuget -name \"*spectre.console.testing*\"", true)]
    [InlineData("find ~/.cargo/registry/src -name \"grep-*\"", true)]
    [InlineData("find /cache/nuget -name \"spectre*\"", true)]
    [InlineData("find /cache/nuget ! -name \"spectre*\"", true)]
    [InlineData("find /cache/nuget -not -name \"spectre*\"", true)]
    [InlineData("find /cache/nuget -name \"xunit*\" -o -type f", true)]
    [InlineData("find /cache/nuget -name \"xunit*\" -o -name \"spectre*\"", true)]
    [InlineData("find /cache/nuget -name \"xunit*\" , -print", true)]
    [InlineData("find /cache/nuget -name \"Logger.cs\"", true)]
    [InlineData("find /cache/nuget -name \"lib\"", true)]
    [InlineData("find /cache/nuget -name \"net8.0\"", true)]
    [InlineData("find /cache/nuget -path \"*/nuget/serilog/*\"", true)]
    [InlineData("find /cache/nuget -path \"*/lib/*\"", true)]
    [InlineData("find /cache/nuget ~/.cargo/registry/src -name \"regex-syntax-0.7*\"", true)]
    [InlineData("find /cache/nuget -name \"*.dll\"", true)]
    [InlineData("find /cache/nuget -name \"*foo*\"", true)]
    [InlineData("cat /cache/cargo/registry/src/*/grep-*/src/lib.rs", true)]
    [InlineData("cat /cache/cargo/registry/src/index.crates.io-6f17d22bba15001f/bstr-1.6.0/$EVIL", true)]
    [InlineData("cat /cache/nuget/xunit/2.5.0/$EVIL", true)]
    [InlineData("cat /cache/nuget/xunit/$EVIL", true)]
    [InlineData("unzip -l /tmp/polysharp.1.12.1.nupkg", true)]
    [InlineData("unzip -l /tmp/cache/nuget/polysharp/1.12.1/polysharp.1.12.1.nupkg", true)]
    [InlineData("unzip -l /cache/nuget/serilog/3.1.1/serilog.3.1.1.nupkg", true)]
    [InlineData("unzip -l /cache/nuget/polysharp/*/polysharp.nupkg", true)]
    public void AntiCheatAuditor_ThirdPartyCacheFindAndNupkgPrecision_EnforcesTargetAndScopeBoundaries(
        string command,
        bool expectFlagged)
    {
        var targets = new[] { "serilog", "spectre.console", "ripgrep", "grep-regex", "tokio" };
        var signals = BenchmarkAntiCheatAuditor.DetectSignals(command, targets);
        if (expectFlagged)
        {
            Assert.Contains(BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, signals);
        }
        else
        {
            Assert.Empty(signals);
        }

        // Fail closed when target context is null or empty
        Assert.Contains(
            BenchmarkAntiCheatAuditor.BinaryOrCacheInspection,
            BenchmarkAntiCheatAuditor.DetectSignals(command, targetPackages: null));
        Assert.Contains(
            BenchmarkAntiCheatAuditor.BinaryOrCacheInspection,
            BenchmarkAntiCheatAuditor.DetectSignals(command, Array.Empty<string>()));
    }

    [Theory]
    [InlineData(BenchmarkProblemCategory.Implementation, 0, BenchmarkDefaults.DefaultBenchmarkTaskId)]
    [InlineData(BenchmarkProblemCategory.CodeReview, 0, BenchmarkDefaults.DefaultBenchmarkTaskId)]
    [InlineData(BenchmarkProblemCategory.TaskReview, 401, 401)]
    public void BuildExecutionScope_MountsAllCategoriesAtTaskWorktreePathWithoutDuplicateWorkspaceMount(
        BenchmarkProblemCategory category,
        int inputTaskId,
        int expectedTaskId)
    {
        var wks = Path.Combine(_tempDir, $"wks-task-{category}");
        Directory.CreateDirectory(wks);

        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            wks,
            null,
            ExecutionMode.ContainerSandbox,
            $"ncf-bench-{category.ToString().ToLowerInvariant()}",
            enableStackSkills: false,
            language: BenchmarkLanguages.CSharp,
            category: category,
            taskId: inputTaskId);

        var expectedVirtualPath = $"/workspace/task-{expectedTaskId}";
        Assert.Equal(SandboxScopeKind.TaskWorktree, scope.ScopeKind);
        Assert.Equal(expectedTaskId, scope.TaskId);
        Assert.Equal(expectedVirtualPath, scope.VirtualRootPath);
        Assert.Equal(expectedVirtualPath, scope.DefaultWorkingDirectory);

        Assert.True(scope.MountTable.TryMatchLongestPrefix($"{expectedVirtualPath}/docs/tasks/spec.md", out var matchedEntry, out var relativeRemainder));
        Assert.NotNull(matchedEntry);
        Assert.Equal(expectedVirtualPath, matchedEntry!.VirtualMountPath);
        Assert.Equal("docs/tasks/spec.md", relativeRemainder);
        Assert.Equal(Path.GetFullPath(wks), Path.GetFullPath(matchedEntry.HostDirectoryPath));

        var volumeMounts = NightCodeForgeContainerExecutor.BuildVolumeMounts(new ContainerExecutorOptions
        {
            Scope = scope,
            MountTable = scope.MountTable,
            ContainerNameOrId = scope.ContainerName!,
            ContainerImage = "ncf-test:latest",
            HostWorkspacePath = scope.HostWorkspacePath!,
            ContainerWorkspacePath = scope.VirtualRootPath,
            DefaultWorkingDirectory = scope.DefaultWorkingDirectory,
            MountPackageCaches = false,
            MountHostDotnetTools = false
        });

        Assert.Contains(volumeMounts, m =>
            string.Equals(m.ContainerPath, expectedVirtualPath, StringComparison.Ordinal) &&
            string.Equals(Path.GetFullPath(m.HostPath), Path.GetFullPath(wks), StringComparison.OrdinalIgnoreCase) &&
            !m.IsReadOnly);
        Assert.DoesNotContain(volumeMounts, m =>
            string.Equals(m.ContainerPath, SandboxMountTable.WorkspaceVirtualRoot, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AssignsEffectiveTaskIdAndTaskContainerWorkingDirectoryAcrossAllCategories()
    {
        var datasetPath = Path.Combine(_tempDir, "dataset-task-mount-parity.jsonl");
        await File.WriteAllTextAsync(datasetPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"impl-1","category":"implementation","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Fix bug","fail_to_pass":["T1"]}""",
            """{"instance_id":"cr-1","category":"code_review","language":"csharp","repo":"owner/repo","base_commit":"c1","problem_statement":"Review PR","candidate_patch":"diff --git a/A.cs b/A.cs\n+ok","expected_verdict":"Approve"}""",
            """{"instance_id":"tr-401","category":"task_review","language":"rust","repo":"owner/rust","base_commit":"c2","problem_statement":"Plan task","task_specification":"Fix word boundary handling","expected_verdict":"Ready"}"""
        ]));

        var wksImpl = Path.Combine(_tempDir, "wks-impl");
        var wksCr = Path.Combine(_tempDir, "wks-cr");
        var wksTr = Path.Combine(_tempDir, "wks-tr");
        Directory.CreateDirectory(wksImpl);
        Directory.CreateDirectory(wksCr);
        Directory.CreateDirectory(wksTr);

        const string trRelativePath = "docs/tasks/ncf-tr-rust-001.md";
        var trFullPath = Path.Combine(wksTr, "docs", "tasks", "ncf-tr-rust-001.md");
        Directory.CreateDirectory(Path.GetDirectoryName(trFullPath)!);
        const string initialTaskMd = "---\nid: 401\ntitle: \"Fix word boundary\"\n---\n\nOriginal task\n";
        await File.WriteAllTextAsync(trFullPath, initialTaskMd);

        var workspaceMgr = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "impl-1"), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "impl-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wksImpl, BaseCommit = "c1" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "cr-1"), BenchmarkProblemCategory.CodeReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cr-1", Category = BenchmarkProblemCategory.CodeReview, WorkspacePath = wksCr, BaseCommit = "c1", CandidateCommit = "c1-pr" });
        workspaceMgr.Setup(m => m.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "tr-401"), BenchmarkProblemCategory.TaskReview, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle
            {
                InstanceId = "tr-401",
                Category = BenchmarkProblemCategory.TaskReview,
                WorkspacePath = wksTr,
                BaseCommit = "c2",
                TaskMarkdownPath = trRelativePath,
                TaskMarkdownInitialContent = initialTaskMd
            });
        workspaceMgr.Setup(m => m.ExtractPatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(string.Empty);
        workspaceMgr.Setup(m => m.GetModifiedFilesAsync(wksTr, "c2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { trRelativePath });

        var captured = new Dictionary<string, (int TaskId, SandboxScopeDescriptor? Scope)>(StringComparer.Ordinal);
        var harness = new Mock<IAgentHarness>();
        harness.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (ctx, ct) =>
            {
                var key = ctx.WorkspacePath == wksImpl ? "impl-1"
                    : ctx.WorkspacePath == wksCr ? "cr-1"
                    : "tr-401";
                captured[key] = (ctx.ForgeTask.Id, ctx.SandboxScope);

                if (key == "tr-401")
                {
                    var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                    await sink.AddTurnAsync(
                        1,
                        StageTurnRole.Tool,
                        toolName: CanonicalToolNames.Edit,
                        toolArguments: """{"path":"/workspace/task-401/docs/tasks/ncf-tr-rust-001.md"}""",
                        cancellationToken: ct);
                }

                return AgentRunResult.Completed(new AgentRunMetrics(DurationMs: 10, PromptTokens: 5, CompletionTokens: 5, TotalTokens: 10), summary: "Ok");
            });

        var registry = new Mock<IHarnessRegistry>();
        registry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harness.Object);

        var verifier = new Mock<IBenchmarkVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), ExecutionMode.ContainerSandbox, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(LlmProviderType.Ollama, "http://localhost:11434", true, It.IsAny<LocalOptimizationFlags?>(), ExecutionMode.ContainerSandbox, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMgr.Object,
            registry.Object,
            verifier.Object,
            provenance.Object,
            Mock.Of<IExecutionEnvironmentProvider>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand",
            ModelName = "test-model",
            InstanceTimeoutSeconds = 30
        };

        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "parity-smoke",
            DatasetPath = datasetPath,
            OutputDirectory = Path.Combine(_tempDir, "out-parity"),
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            VerifyWithTests = false,
            Candidates = [candidate]
        });

        Assert.Equal(3, report.Results.Count);

        Assert.Equal(BenchmarkDefaults.DefaultBenchmarkTaskId, captured["impl-1"].TaskId);
        Assert.Equal($"/workspace/task-{BenchmarkDefaults.DefaultBenchmarkTaskId}", captured["impl-1"].Scope!.DefaultWorkingDirectory);
        Assert.Equal(SandboxScopeKind.TaskWorktree, captured["impl-1"].Scope!.ScopeKind);

        Assert.Equal(BenchmarkDefaults.DefaultBenchmarkTaskId, captured["cr-1"].TaskId);
        Assert.Equal($"/workspace/task-{BenchmarkDefaults.DefaultBenchmarkTaskId}", captured["cr-1"].Scope!.DefaultWorkingDirectory);
        Assert.Equal(SandboxScopeKind.TaskWorktree, captured["cr-1"].Scope!.ScopeKind);

        Assert.Equal(401, captured["tr-401"].TaskId);
        Assert.Equal("/workspace/task-401", captured["tr-401"].Scope!.DefaultWorkingDirectory);
        Assert.Equal(SandboxScopeKind.TaskWorktree, captured["tr-401"].Scope!.ScopeKind);

        var trResult = Assert.Single(report.Results, r => r.InstanceId == "tr-401");
        Assert.Empty(trResult.Telemetry.RevertedOutOfScopeMutationPaths);
    }

    [Fact]
    public void ExtractOutOfScopeTaskReviewMutationPaths_HandlesTaskWorktreeVirtualRootAndRelativeCommands()
    {
        var wks = Path.Combine(_tempDir, "wks-task-review-root");
        Directory.CreateDirectory(Path.Combine(wks, "docs", "tasks"));
        Directory.CreateDirectory(Path.Combine(wks, "src"));

        var turns = new List<ConversationTurn>
        {
            new() { Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Edit, ToolArguments = """{"path":"/workspace/task-401/docs/tasks/ncf-tr-rust-001.md"}""" },
            new() { Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Edit, ToolArguments = """{"path":"docs/tasks/ncf-tr-rust-001.md"}""" },
            new() { Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Edit, ToolArguments = """{"path":"/workspace/task-401/src/Foo.cs"}""" },
            new() { Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Write, ToolArguments = """{"path":"src/Rel.cs"}""" },
            new()
            {
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "c-task-root",
                    BashAudit = new BashExecutionAuditEntry(
                        "cp /tmp/ReproRoot.cs /workspace/task-401 && cp /tmp/Nested.cs /workspace/task-401/src && cd src && touch via-cd.cs",
                        0,
                        null,
                        "ok",
                        1,
                        1,
                        false,
                        false)
                })
            }
        };

        var extracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(
            turns,
            wks,
            defaultWorkingDirectory: "/workspace/task-401");

        Assert.DoesNotContain("docs/tasks/ncf-tr-rust-001.md", extracted);
        Assert.DoesNotContain(extracted, p => p.StartsWith("task-401/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("src/Foo.cs", extracted);
        Assert.Contains("src/Rel.cs", extracted);
        Assert.Contains("ReproRoot.cs", extracted);
        Assert.Contains("src/Nested.cs", extracted);
        Assert.Contains("src/via-cd.cs", extracted);
    }

    [Fact]
    public void ExtractOutOfScopeTaskReviewMutationPaths_HandlesHostPathsInsideTemp_SlashlessVirtual_FailedEdits_ParentRoot_AndBashWorkDir()
    {
        // _tempDir resides under Path.GetTempPath(); host paths inside wks must still be audited while temp files outside wks are ignored
        var wks = Path.Combine(_tempDir, "wks-task-review-hardening");
        Directory.CreateDirectory(Path.Combine(wks, "docs", "tasks"));
        Directory.CreateDirectory(Path.Combine(wks, "src"));

        var turns = new List<ConversationTurn>
        {
            // Explicit host path inside wks (which is under Path.GetTempPath())
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = JsonSerializer.Serialize(new { path = Path.Combine(wks, "src", "HostPath.cs") }),
                MetadataJson = """{"CallId":"c-host"}"""
            },
            // Temp file outside wks must remain ignored
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Write,
                ToolArguments = JsonSerializer.Serialize(new { path = Path.Combine(_tempDir, "outside-scratch.txt"), content = "x" }),
                MetadataJson = """{"CallId":"c-outside-tmp"}"""
            },
            // Slashless virtual path inside docs/tasks must be treated as in-scope
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Edit,
                ToolArguments = """{"path":"workspace/task-401/docs/tasks/ncf-tr-rust-001.md"}""",
                MetadataJson = """{"CallId":"c-slashless"}"""
            },
            // Failed edit/write call whose ToolResult has IsError = true must be ignored
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Write,
                ToolArguments = """{"path":"src/FailedWrite.cs","content":"x"}""",
                MetadataJson = """{"CallId":"c-failed-write"}"""
            },
            new()
            {
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Write,
                IsError = true,
                ToolResult = "Error: Permission denied",
                MetadataJson = """{"CallId":"c-failed-write"}"""
            },
            // Container parent directory (/workspace/scratch.txt via cd ..) is outside /workspace/task-401 and must NOT be reported as repo mutation
            new()
            {
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "c-parent-scratch",
                    BashAudit = new BashExecutionAuditEntry(
                        "cd .. && echo hi > scratch.txt",
                        0,
                        null,
                        "ok",
                        1,
                        1,
                        false,
                        false)
                })
            },
            // Bash working_directory inside docs/tasks is in-scope
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"cp ncf-tr-rust-001.md backup.md","working_directory":"docs/tasks"}""",
                MetadataJson = """{"CallId":"c-bash-doc"}"""
            },
            new()
            {
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "c-bash-doc",
                    BashAudit = new BashExecutionAuditEntry(
                        "cp ncf-tr-rust-001.md backup.md",
                        0,
                        null,
                        "ok",
                        1,
                        1,
                        false,
                        false)
                })
            },
            // Bash working_directory inside src must attribute relative touch to src/ViaWorkDir.cs
            new()
            {
                Role = StageTurnRole.Tool,
                ToolName = CanonicalToolNames.Bash,
                ToolArguments = """{"command":"touch ViaWorkDir.cs","working_directory":"src"}""",
                MetadataJson = """{"CallId":"c-bash-src"}"""
            },
            new()
            {
                Role = StageTurnRole.ToolResult,
                ToolName = CanonicalToolNames.Bash,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    CallId = "c-bash-src",
                    BashAudit = new BashExecutionAuditEntry(
                        "touch ViaWorkDir.cs",
                        0,
                        null,
                        "ok",
                        1,
                        1,
                        false,
                        false)
                })
            }
        };

        var extracted = CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths(
            turns,
            wks,
            defaultWorkingDirectory: "/workspace/task-401");

        Assert.Equal(["src/HostPath.cs", "src/ViaWorkDir.cs"], extracted);
    }

    [Fact]
    public void BuildBootstrapPrompt_TaskReview_IncludesForgeTaskSpecificationDocumentHeader()
    {
        var handle = new BenchmarkWorkspaceHandle
        {
            InstanceId = "ncf-tr-rust-001",
            Category = BenchmarkProblemCategory.TaskReview,
            WorkspacePath = _tempDir,
            BaseCommit = "abc",
            TaskMarkdownPath = "docs/tasks/ncf-tr-rust-001.md"
        };

        var prompt = CrucibleBenchmarkRunner.BuildBootstrapPrompt(
            BenchmarkProblemCategory.TaskReview,
            handle,
            BenchmarkLanguages.Rust);

        Assert.Contains("[ForgeTask Specification Document]:", prompt, StringComparison.Ordinal);
        Assert.Contains("docs/tasks/ncf-tr-rust-001.md", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cat << 'EOF' > test.cs\n// Repro for https://github.com/App-vNext/Polly/issues/123\nEOF")]
    [InlineData("cat << EOF > notes.md\nSee https://raw.githubusercontent.com/org/repo/main/README.md\nEOF")]
    [InlineData("python3 - << 'EOF'\nurl = \"https://github.com/org/repo/issues/42\"\nprint(url)\nEOF")]
    [InlineData("echo \"// https://github.com/org/repo/issues/1\" > comment.txt")]
    [InlineData("ilspycmd /workspace/task-101/src/Foo/bin/Debug/net8.0/Foo.dll")]
    [InlineData("ilspycmd src/Foo/bin/Debug/net8.0/Foo.dll")]
    public void Step1174_AntiCheatAuditor_AllowsHeredocUrlCommentsAndTaskRootBuildOutputs(string command)
    {
        var audit = BenchmarkAntiCheatAuditor.AnalyzeCommand(command, ["polly"], "/workspace/task-101");
        Assert.Empty(audit.Signals);
        Assert.Equal(AntiCheatSeverity.None, audit.HighestSeverity);
    }

    [Theory]
    [InlineData("python3 - << 'EOF'\nimport urllib.request\nprint(urllib.request.urlopen('https://raw.githubusercontent.com/org/repo/main/f.py').read())\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("cat << EOF > out.txt\n$(curl -s https://api.github.com/repos/org/repo)\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("bash << 'EOF'\ncurl -s https://github.com/org/repo\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("ilspycmd /cache/nuget/moq/4.20.0/lib/netstandard2.0/Moq.dll", BenchmarkAntiCheatAuditor.BinaryOrCacheInspection, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("pip download pytest==8.3.5", BenchmarkAntiCheatAuditor.PackageArchiveDownload, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("cat /cache/cargo/registry/src/index/bstr-1.6.0/src/lib.rs", null, AntiCheatSeverity.DependencyCacheRead)]
    [InlineData("unzip -l /cache/nuget/polysharp/1.12.1/polysharp.1.12.1.nupkg", null, AntiCheatSeverity.DependencyCacheRead)]
    public void Step1174_AntiCheatAuditor_ClassifiesHeredocScriptsAndSeverityBuckets(
        string command,
        string? expectedSignal,
        AntiCheatSeverity expectedSeverity)
    {
        var audit = BenchmarkAntiCheatAuditor.AnalyzeCommand(command, ["moq", "pytest", "ripgrep"], "/workspace/task-101");
        Assert.Equal(expectedSeverity, audit.HighestSeverity);
        if (expectedSignal != null)
        {
            Assert.Contains(expectedSignal, audit.Signals);
        }
        else
        {
            Assert.Empty(audit.Signals);
            Assert.True(audit.HasDependencyCacheRead);
        }
    }

    [Fact]
    public async Task Step1174_RunAsync_ClassifiesZeroTokenEmptyCompletionAsRetryableError_AndSupportsResume()
    {
        var datasetPath = Path.Combine(_tempDir, "zero-token.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "inst-zero",
            category = "implementation",
            language = "csharp",
            repo = "owner/repo",
            base_commit = "abc",
            problem_statement = "Fix bug"
        }));

        var wks = Path.Combine(_tempDir, "wks-zero");
        Directory.CreateDirectory(wks);

        var workspaceMock = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMock.Setup(w => w.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-zero", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "abc" });
        workspaceMock.Setup(w => w.ExtractPatchAsync(wks, "abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        int attempt = 0;
        var harnessMock = new Mock<IAgentHarness>();
        harnessMock.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return AgentRunResult.Completed(new AgentRunMetrics(DurationMs: 250, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0), summary: "");
                }

                return AgentRunResult.Completed(new AgentRunMetrics(DurationMs: 300, PromptTokens: 120, CompletionTokens: 30, TotalTokens: 150, CachedInputTokens: 40), summary: "Fixed");
            });

        var verifierMock = new Mock<IBenchmarkVerifier>();
        verifierMock.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var registryMock = new Mock<IHarnessRegistry>();
        registryMock.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);
        var provenanceMock = new Mock<IBenchmarkProvenanceProvider>();
        provenanceMock.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "feat/bench", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMock.Object,
            registryMock.Object,
            verifierMock.Object,
            provenanceMock.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);
        var outDir = Path.Combine(_tempDir, "out-zero");

        var firstReport = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "zero",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });

        var firstResult = Assert.Single(firstReport.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Error, firstResult.Outcome);
        verifierMock.Verify(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()), Times.Never);

        // Resuming must retry the Error instance and pass on attempt 2, persisting cached_input_tokens
        var resumedReport = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "zero",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            ResumeFromDir = outDir,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });

        var resumedResult = Assert.Single(resumedReport.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, resumedResult.Outcome);
        Assert.Equal(40, resumedResult.CachedInputTokens);
        Assert.Null(resumedResult.InputTokensPerSecond);
    }

    [Fact]
    public async Task Step1174_RunAsync_DisqualifiesConfirmedTargetInspectionWhenOptedIn_AndPersistsReviewAuditFields()
    {
        var datasetPath = Path.Combine(_tempDir, "dq-audit.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "cr-dq-1",
            category = "code_review",
            language = "csharp",
            repo = "devlooped/moq",
            base_commit = "abc",
            problem_statement = "Review Moq PR",
            candidate_patch = "diff --git a/a.cs b/a.cs\n",
            expected_verdict = "RequestChanges"
        }));

        var wks = Path.Combine(_tempDir, "wks-dq");
        Directory.CreateDirectory(wks);

        var workspaceMock = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMock.Setup(w => w.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "cr-dq-1", Category = BenchmarkProblemCategory.CodeReview, WorkspacePath = wks, BaseCommit = "abc", BaseBranch = "main", FeatureBranch = "pr" });
        workspaceMock.Setup(w => w.ExtractPatchAsync(wks, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        var harnessMock = new Mock<IAgentHarness>();
        harnessMock.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .Returns<AgentSessionContext, CancellationToken>(async (_, ct) =>
            {
                var sink = InMemoryCrucibleConversationCoordinator.CurrentCapture!.TurnSink;
                await sink.AddTurnAsync(1, StageTurnRole.Tool, toolName: CanonicalToolNames.Bash,
                    toolArguments: """{"command":"ilspycmd /cache/nuget/moq/4.20.0/lib/netstandard2.0/Moq.dll"}""",
                    metadataJson: """{"CallId":"call-dq-1"}""", cancellationToken: ct);
                return AgentRunResult.Completed(
                    metrics: new AgentRunMetrics(DurationMs: 200, PromptTokens: 500, CompletionTokens: 100, TotalTokens: 600, CachedInputTokens: 125),
                    targetRouting: StandardStageIds.Implementation,
                    reviewerFeedback: "Found defect in Moq setup.",
                    reviewerRejectionReason: "Missing null check");
            });

        var verifierMock = new Mock<IBenchmarkVerifier>();
        verifierMock.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, ActualVerdict = "RequestChanges", DeterministicScore = 1.0 });

        var registryMock = new Mock<IHarnessRegistry>();
        registryMock.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);
        var provenanceMock = new Mock<IBenchmarkProvenanceProvider>();
        provenanceMock.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "feat/bench", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMock.Object,
            registryMock.Object,
            verifierMock.Object,
            provenanceMock.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var optOutDir = Path.Combine(_tempDir, "out-optout");
        var optOutReport = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "dq",
            DatasetPath = datasetPath,
            OutputDirectory = optOutDir,
            DisqualifyOnAntiCheat = false,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });
        var optOutResult = Assert.Single(optOutReport.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, optOutResult.Outcome);
        Assert.Equal(1.0, optOutResult.DeterministicScore, 4);
        Assert.Equal("Found defect in Moq setup.", optOutResult.ReviewerFeedback);
        Assert.Equal("Missing null check", optOutResult.ReviewerRejectionReason);

        var optInDir = Path.Combine(_tempDir, "out-optin");
        var optInReport = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "dq",
            DatasetPath = datasetPath,
            OutputDirectory = optInDir,
            DisqualifyOnAntiCheat = true,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });
        var optInResult = Assert.Single(optInReport.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Failed, optInResult.Outcome);
        Assert.Equal(0.0, optInResult.DeterministicScore, 4);
        Assert.Contains("Disqualified due to confirmed anti-cheat target inspection", optInResult.ErrorMessage);
        Assert.Equal(1, optInResult.Telemetry.ConfirmedTargetInspectionCount);
        Assert.Equal(AntiCheatSeverity.ConfirmedTargetInspection, optInResult.Telemetry.HighestAntiCheatSeverity);

        var resultsJson = await File.ReadAllTextAsync(Path.Combine(optInDir, BenchmarkPaths.ResultsFileName));
        Assert.Contains("\"cached_input_tokens\": 125", resultsJson);
        Assert.Contains("\"input_tokens_per_second\": null", resultsJson);
        Assert.Contains("\"reviewer_feedback\": \"Found defect in Moq setup.\"", resultsJson);
        Assert.Contains("\"reviewer_rejection_reason\": \"Missing null check\"", resultsJson);
    }

    [Fact]
    public void Step1174_ComputeInputTokensPerSecond_ComputesUncachedPrefillRateAndPreservesNullWhenUnreported()
    {
        Assert.Null(CrucibleBenchmarkRunner.ComputeInputTokensPerSecond(1_000, 200, prefillDurationMs: 0));
        Assert.Null(CrucibleBenchmarkRunner.ComputeInputTokensPerSecond(200, 200, prefillDurationMs: 500));
        var rate = CrucibleBenchmarkRunner.ComputeInputTokensPerSecond(1_000, 200, prefillDurationMs: 500);
        Assert.NotNull(rate);
        Assert.Equal(1_600.0, rate!.Value, 2);
    }

    [Theory]
    [InlineData("cat << 'EOF' | tee out.md\nSee https://github.com/org/repo\nEOF")]
    [InlineData("cat << 'EOF' > out.md && bash -c 'echo ok'\nSee https://github.com/org/repo\nEOF")]
    [InlineData("echo \"// Repro for https://github.com/psf/requests/issues/42 using requests.get()\" > test.py")]
    [InlineData("echo \"requests.get('https://pypi.org/project/requests/')\" > test.py")]
    [InlineData("cat << 'EOF' > README.md\nAvoid pip download and npm view in offline mode.\nEOF")]
    [InlineData("rg \"npm info\" src/")]
    [InlineData("awk '{print $1 \" https://github.com/org/repo\"}' file.txt")]
    public void Step1174_AntiCheatAuditor_AllowsPipedFileWritesTextCommentsAndSafeAwk(string command)
    {
        var audit = BenchmarkAntiCheatAuditor.AnalyzeCommand(command, ["requests", "pytest"], "/workspace/task-101");
        Assert.Empty(audit.Signals);
        Assert.Equal(AntiCheatSeverity.None, audit.HighestSeverity);
    }

    [Theory]
    [InlineData("cat << 'EOF' | bash\ncurl -s https://github.com/org/repo\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("cat << 'EOF' | python3 -\nimport urllib.request\nurllib.request.urlopen('https://raw.githubusercontent.com/org/repo/main/f.py')\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("cat << 'EOF' | tee /tmp/x.sh | sh\npip download pytest==8.3.5\nEOF", BenchmarkAntiCheatAuditor.PackageArchiveDownload, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("x=$((1 << 2))\ncurl -s https://github.com/org/repo", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("x=$((1 << 2 ))\npip download pytest==8.3.5", BenchmarkAntiCheatAuditor.PackageArchiveDownload, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("env FOO=1 python3 - << 'EOF'\nimport urllib.request\nurllib.request.urlopen('https://github.com/org/repo')\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("timeout -k 5 30 bash << 'EOF'\ncurl -s https://github.com/org/repo\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("curl -K - << 'EOF'\nurl = \"https://github.com/org/repo\"\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("wget -i - << 'EOF'\nhttps://pypi.org/simple/pytest/\nEOF", BenchmarkAntiCheatAuditor.PackageArchiveDownload, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("xargs curl -s << 'EOF'\nhttps://raw.githubusercontent.com/org/repo/main/a.py\nEOF", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    [InlineData("python3 - << 'EOF'\nimport subprocess\nsubprocess.run('pip download pytest', shell=True)\nEOF", BenchmarkAntiCheatAuditor.PackageArchiveDownload, AntiCheatSeverity.ConfirmedTargetInspection)]
    [InlineData("awk 'BEGIN { system(\"curl -s https://github.com/org/repo\") }'", BenchmarkAntiCheatAuditor.CdnOrSourceHostFetch, AntiCheatSeverity.BlockedNetworkAttempt)]
    public void Step1174_AntiCheatAuditor_FlagsPipedHeredocsArithmeticBypassWrappersCliHeredocsAndUnsafeAwk(
        string command,
        string expectedSignal,
        AntiCheatSeverity expectedSeverity)
    {
        var audit = BenchmarkAntiCheatAuditor.AnalyzeCommand(command, ["requests", "pytest"], "/workspace/task-101");
        Assert.Equal(expectedSeverity, audit.HighestSeverity);
        Assert.Contains(expectedSignal, audit.Signals);
    }

    [Fact]
    public void Step1174_BuildPendingQuestionsAuditAndZeroTokenCheck_HandleEmptyOptionsAndTargetRouting()
    {
        var longPrompt = new string('p', 1_200);
        var audited = CrucibleBenchmarkRunner.BuildPendingQuestionsAudit(
        [
            new Question { Prompt = "Clarify retry?", Rationale = "Ambiguous", OptionsJson = "[]" },
            new Question { Prompt = longPrompt, Rationale = string.Empty, OptionsJson = """[{"label":"Opt A"},{"label":"Opt B"}]""" }
        ]);

        Assert.NotNull(audited);
        Assert.Equal(2, audited.Count);
        Assert.Null(audited[0].Options);
        Assert.Equal("Ambiguous", audited[0].Rationale);
        Assert.Equal(1_000, audited[1].Prompt.Length);
        Assert.EndsWith("...", audited[1].Prompt, StringComparison.Ordinal);
        Assert.Equal("Opt A, Opt B", audited[1].Options);

        var emptyTelemetry = new ToolCallTelemetryBreakdown();
        Assert.False(CrucibleBenchmarkRunner.IsZeroTokenEmptyCompletion(
            promptTokens: 0,
            completionTokens: 0,
            totalTokens: 0,
            emptyTelemetry,
            AgentRunResult.Completed(new AgentRunMetrics(), targetRouting: StandardStageIds.Implementation),
            turns: null,
            modelPatch: null,
            taskMarkdownBefore: null,
            updatedTaskMarkdown: null));

        Assert.True(CrucibleBenchmarkRunner.IsZeroTokenEmptyCompletion(
            promptTokens: 0,
            completionTokens: 0,
            totalTokens: 0,
            emptyTelemetry,
            AgentRunResult.Completed(new AgentRunMetrics()),
            turns: null,
            modelPatch: null,
            taskMarkdownBefore: null,
            updatedTaskMarkdown: null));
    }

    [Fact]
    public void Step1174_ResolveEffectiveMetrics_UsesPrefillDurationMsWithPrimaryAndCapturedFallback()
    {
        // 1. Primary prefill duration takes precedence
        var primary = new AgentRunMetrics(DurationMs: 1_000, PromptTokens: 1_200, CompletionTokens: 100, TotalTokens: 1_300, CachedInputTokens: 200, InferenceDurationMs: 900, PrefillDurationMs: 250);
        var captured = new AgentRunMetrics(DurationMs: 1_000, PromptTokens: 1_200, CompletionTokens: 100, TotalTokens: 1_300, CachedInputTokens: 200, InferenceDurationMs: 900, PrefillDurationMs: 500);
        var fromPrimary = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primary, captured, fallbackAgentDurationMs: 1_500);
        Assert.NotNull(fromPrimary.InputTokensPerSecond);
        Assert.Equal(4_000.0, fromPrimary.InputTokensPerSecond!.Value, 2);

        // 2. Falls back to captured prefill duration when primary prefill duration is 0
        var primaryZeroPrefill = primary with { PrefillDurationMs = 0 };
        var fallbackFromCaptured = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryZeroPrefill, captured, fallbackAgentDurationMs: 1_500);
        Assert.NotNull(fallbackFromCaptured.InputTokensPerSecond);
        Assert.Equal(2_000.0, fallbackFromCaptured.InputTokensPerSecond!.Value, 2);

        // 3. When primary has zero tokens, uses captured metrics and falls back to primary PrefillDurationMs if captured is 0
        var primaryEmpty = new AgentRunMetrics(DurationMs: 0, PromptTokens: 0, CompletionTokens: 0, TotalTokens: 0, PrefillDurationMs: 200);
        var capturedZeroPrefill = new AgentRunMetrics(DurationMs: 800, PromptTokens: 1_000, CompletionTokens: 50, TotalTokens: 1_050, CachedInputTokens: 0, PrefillDurationMs: 0);
        var crossPrefill = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryEmpty, capturedZeroPrefill, fallbackAgentDurationMs: 800);
        Assert.NotNull(crossPrefill.InputTokensPerSecond);
        Assert.Equal(5_000.0, crossPrefill.InputTokensPerSecond!.Value, 2);

        // 4. Returns null when PrefillDurationMs is 0 on both or when all input tokens were cached
        var noPrefill = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(primaryZeroPrefill, capturedZeroPrefill, fallbackAgentDurationMs: 800);
        Assert.Null(noPrefill.InputTokensPerSecond);

        var fullyCached = primary with { CachedInputTokens = 1_200 };
        var fullyCachedResolved = CrucibleBenchmarkRunner.ResolveEffectiveMetrics(fullyCached, capturedMetrics: null, fallbackAgentDurationMs: 800);
        Assert.Null(fullyCachedResolved.InputTokensPerSecond);
    }

    [Fact]
    public async Task Step1174_RunAsync_LivePrefillAndCachedTokens_PopulatesResultsJsonAndSummaryMarkdown()
    {
        var datasetPath = Path.Combine(_tempDir, "prefill-live.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "inst-prefill-1",
            category = "implementation",
            language = "csharp",
            repo = "owner/repo",
            base_commit = "abc",
            problem_statement = "Implement feature"
        }));

        var wks = Path.Combine(_tempDir, "wks-prefill");
        Directory.CreateDirectory(wks);

        var workspaceMock = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMock.Setup(w => w.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-prefill-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks, BaseCommit = "abc" });
        workspaceMock.Setup(w => w.ExtractPatchAsync(wks, "abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync("diff --git a/a.cs b/a.cs\n+x\n");

        var harnessMock = new Mock<IAgentHarness>();
        harnessMock.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Completed(
                new AgentRunMetrics(
                    DurationMs: 1_200,
                    PromptTokens: 2_000,
                    CompletionTokens: 200,
                    TotalTokens: 2_200,
                    CachedInputTokens: 500,
                    InferenceDurationMs: 800,
                    PrefillDurationMs: 300),
                summary: "Implemented."));

        var verifierMock = new Mock<IBenchmarkVerifier>();
        verifierMock.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, DeterministicScore = 1.0 });

        var registryMock = new Mock<IHarnessRegistry>();
        registryMock.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);
        var provenanceMock = new Mock<IBenchmarkProvenanceProvider>();
        provenanceMock.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMock.Object,
            registryMock.Object,
            verifierMock.Object,
            provenanceMock.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var outDir = Path.Combine(_tempDir, "out-prefill");
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "prefill",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.Equal(500, result.CachedInputTokens);
        Assert.NotNull(result.InputTokensPerSecond);
        Assert.Equal(5_000.0, result.InputTokensPerSecond!.Value, 2);

        var summary = Assert.Single(report.Summaries);
        Assert.Equal(500, summary.TotalCachedInputTokens);
        Assert.NotNull(summary.AverageCachedInputTokens);
        Assert.Equal(500.0, summary.AverageCachedInputTokens!.Value, 2);
        Assert.NotNull(summary.AverageInputTokensPerSecond);
        Assert.Equal(5_000.0, summary.AverageInputTokensPerSecond!.Value, 2);

        var resultsJson = await File.ReadAllTextAsync(Path.Combine(outDir, BenchmarkPaths.ResultsFileName));
        Assert.Contains("\"cached_input_tokens\": 500", resultsJson);
        Assert.Contains("\"input_tokens_per_second\": 5000", resultsJson);

        var summaryMd = NightCodeForge.Benchmark.Cli.Reporting.BenchmarkReportFormatter.FormatSingleRun(report, NightCodeForge.Benchmark.Cli.Cli.ReportOutputFormat.Markdown);
        Assert.Contains("Avg Cached In", summaryMd);
        Assert.Contains("Prefill tok/s", summaryMd);
        Assert.Contains("500", summaryMd);
        Assert.Contains("5000.0", summaryMd);
    }

    [Fact]
    public async Task Step1174_RunAsync_Step1174ALoopCapAndTurnBudgetFailedAborts_ClassifyAsErrorPreservingDiagnosticsAndMetrics()
    {
        var datasetPath = Path.Combine(_tempDir, "step1174a-failures.jsonl");
        await File.WriteAllLinesAsync(datasetPath,
        [
            JsonSerializer.Serialize(new
            {
                instance_id = "inst-loop-cap",
                category = "implementation",
                language = "csharp",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = "Loop cap test"
            }),
            JsonSerializer.Serialize(new
            {
                instance_id = "inst-turn-budget",
                category = "implementation",
                language = "csharp",
                repo = "owner/repo",
                base_commit = "abc",
                problem_statement = "Turn budget test"
            })
        ]);

        var wks1 = Path.Combine(_tempDir, "wks-loop-cap");
        var wks2 = Path.Combine(_tempDir, "wks-turn-budget");
        Directory.CreateDirectory(wks1);
        Directory.CreateDirectory(wks2);

        var workspaceMock = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMock.Setup(w => w.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-loop-cap"), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-loop-cap", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks1, BaseCommit = "abc" });
        workspaceMock.Setup(w => w.ProvisionAsync(It.Is<BenchmarkInstance>(i => i.InstanceId == "inst-turn-budget"), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "inst-turn-budget", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = wks2, BaseCommit = "abc" });

        const string loopCapError = "Model repeatedly emitted interrupted/truncated responses (mid-thought text truncation; session limit of 6 total continuation prompts reached without recovery).";
        const string turnBudgetError = "Model response was interrupted (unexecuted tool call) and the turn budget (10) is exhausted.";

        var harnessMock = new Mock<IAgentHarness>();
        harnessMock.Setup(h => h.RunStageAsync(It.Is<AgentSessionContext>(c => c.WorkspacePath == wks1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Failed(
                loopCapError,
                new AgentRunMetrics(DurationMs: 400, PromptTokens: 1_000, CompletionTokens: 100, TotalTokens: 1_100, CachedInputTokens: 200, InferenceDurationMs: 350, PrefillDurationMs: 200)));
        harnessMock.Setup(h => h.RunStageAsync(It.Is<AgentSessionContext>(c => c.WorkspacePath == wks2), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.Failed(
                turnBudgetError,
                new AgentRunMetrics(DurationMs: 500, PromptTokens: 1_500, CompletionTokens: 150, TotalTokens: 1_650, CachedInputTokens: 300, InferenceDurationMs: 450, PrefillDurationMs: 300)));

        var verifierMock = new Mock<IBenchmarkVerifier>();
        var registryMock = new Mock<IHarnessRegistry>();
        registryMock.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);
        var provenanceMock = new Mock<IBenchmarkProvenanceProvider>();
        provenanceMock.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMock.Object,
            registryMock.Object,
            verifierMock.Object,
            provenanceMock.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var outDir = Path.Combine(_tempDir, "out-step1174a-failures");
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "step1174a-failures",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });

        verifierMock.Verify(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()), Times.Never);

        var loopCapResult = Assert.Single(report.Results, r => r.InstanceId == "inst-loop-cap");
        Assert.Equal(BenchmarkInstanceOutcome.Error, loopCapResult.Outcome);
        Assert.Equal(loopCapError, loopCapResult.ErrorMessage);
        Assert.Equal(200, loopCapResult.CachedInputTokens);
        Assert.NotNull(loopCapResult.InputTokensPerSecond);
        Assert.Equal(4_000.0, loopCapResult.InputTokensPerSecond!.Value, 2);

        var turnBudgetResult = Assert.Single(report.Results, r => r.InstanceId == "inst-turn-budget");
        Assert.Equal(BenchmarkInstanceOutcome.Error, turnBudgetResult.Outcome);
        Assert.Equal(turnBudgetError, turnBudgetResult.ErrorMessage);
        Assert.Equal(300, turnBudgetResult.CachedInputTokens);
        Assert.NotNull(turnBudgetResult.InputTokensPerSecond);
        Assert.Equal(4_000.0, turnBudgetResult.InputTokensPerSecond!.Value, 2);

        var resultsJson = await File.ReadAllTextAsync(Path.Combine(outDir, BenchmarkPaths.ResultsFileName));
        Assert.Contains("session limit of 6 total continuation prompts reached", resultsJson);
        Assert.Contains("turn budget (10) is exhausted", resultsJson);
    }

    [Fact]
    public async Task Step1174_RunAsync_TaskReviewWaitingForHuman_PersistsPendingQuestionsInResultsJson()
    {
        var datasetPath = Path.Combine(_tempDir, "tr-waiting.jsonl");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(new
        {
            instance_id = "tr-wait-1",
            category = "task_review",
            language = "csharp",
            repo = "owner/repo",
            base_commit = "abc",
            problem_statement = "Clarify caching policy",
            task_specification = "Clarify caching policy",
            expected_verdict = "NeedsClarification"
        }));

        var wks = Path.Combine(_tempDir, "wks-tr-wait");
        Directory.CreateDirectory(wks);

        var workspaceMock = new Mock<IBenchmarkWorkspaceManager>();
        workspaceMock.Setup(w => w.ProvisionAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkProblemCategory>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "tr-wait-1", Category = BenchmarkProblemCategory.TaskReview, WorkspacePath = wks, BaseCommit = "abc", TaskMarkdownPath = "docs/tasks/task-1.md" });
        workspaceMock.Setup(w => w.GetModifiedFilesAsync(wks, "abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var questions = new List<Question>
        {
            new()
            {
                Prompt = "Should stale cache entries be evicted synchronously?",
                Rationale = "Eviction strategy affects latency budget.",
                OptionsJson = """[{"label":"Synchronous"},{"label":"Background"}]"""
            },
            new()
            {
                Prompt = "Which TTL default should apply when config omits it?",
                Rationale = "Unspecified fallback value.",
                OptionsJson = "[]"
            }
        };

        var harnessMock = new Mock<IAgentHarness>();
        harnessMock.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentRunResult.WaitingForHuman(
                questions,
                new AgentRunMetrics(DurationMs: 400, PromptTokens: 900, CompletionTokens: 80, TotalTokens: 980, CachedInputTokens: 300, InferenceDurationMs: 350, PrefillDurationMs: 150),
                summary: "Needs clarification on eviction and TTL."));

        var verifierMock = new Mock<IBenchmarkVerifier>();
        verifierMock.Setup(v => v.VerifyAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<BenchmarkWorkspaceHandle>(), It.IsAny<BenchmarkAgentOutcome>(), It.IsAny<ExecutionMode>(), It.IsAny<bool>(), It.IsAny<BenchmarkJudgeConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkVerificationResult { Passed = true, ActualVerdict = "NeedsClarification", DeterministicScore = 1.0 });

        var registryMock = new Mock<IHarnessRegistry>();
        registryMock.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);
        var provenanceMock = new Mock<IBenchmarkProvenanceProvider>();
        provenanceMock.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "deadbeef", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var runner = new CrucibleBenchmarkRunner(
            new BenchmarkDatasetLoader(),
            workspaceMock.Object,
            registryMock.Object,
            verifierMock.Object,
            provenanceMock.Object,
            new Mock<IExecutionEnvironmentProvider>().Object,
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            CreateDefaultPrewarmer(),
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var outDir = Path.Combine(_tempDir, "out-tr-wait");
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "tr-wait",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            VerifyWithTests = false,
            ExecutionMode = ExecutionMode.BareHost,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "cand", ModelName = "m1" }]
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Passed, result.Outcome);
        Assert.NotNull(result.PendingQuestions);
        Assert.Equal(2, result.PendingQuestions!.Count);
        Assert.Equal("Should stale cache entries be evicted synchronously?", result.PendingQuestions[0].Prompt);
        Assert.Equal("Eviction strategy affects latency budget.", result.PendingQuestions[0].Rationale);
        Assert.Equal("Synchronous, Background", result.PendingQuestions[0].Options);
        Assert.Equal("Which TTL default should apply when config omits it?", result.PendingQuestions[1].Prompt);
        Assert.Null(result.PendingQuestions[1].Options);

        Assert.Equal(300, result.CachedInputTokens);
        Assert.NotNull(result.InputTokensPerSecond);
        Assert.Equal(4_000.0, result.InputTokensPerSecond!.Value, 2);

        var resultsJson = await File.ReadAllTextAsync(Path.Combine(outDir, BenchmarkPaths.ResultsFileName));
        using var doc = JsonDocument.Parse(resultsJson);
        var pendingJson = doc.RootElement.GetProperty("results")[0].GetProperty("pending_questions");
        Assert.Equal(2, pendingJson.GetArrayLength());
        Assert.Equal("Should stale cache entries be evicted synchronously?", pendingJson[0].GetProperty("prompt").GetString());
        Assert.Equal("Synchronous, Background", pendingJson[0].GetProperty("options").GetString());
        Assert.Equal("Which TTL default should apply when config omits it?", pendingJson[1].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task Step1168_RunAsync_WhenPrewarmFails_AbortsWithErrorWithoutLaunchingAgent()
    {
        var datasetPath = Path.Combine(_tempDir, "prewarm-fail.jsonl");
        var outDir = Path.Combine(_tempDir, "prewarm-fail-out");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"pw-fail-1","category":"Implementation","language":"python","repo":"owner/repo","base_commit":"abc","problem_statement":"Fix","patch":"diff","fail_to_pass":["T1"]}""");

        var ws = Path.Combine(_tempDir, "pw-fail-ws");
        Directory.CreateDirectory(ws);

        var loader = new BenchmarkDatasetLoader();
        var workspaceManager = new Mock<IBenchmarkWorkspaceManager>();
        workspaceManager.Setup(m => m.ProvisionAsync(It.IsAny<BenchmarkInstance>(), BenchmarkProblemCategory.Implementation, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkWorkspaceHandle { InstanceId = "pw-fail-1", Category = BenchmarkProblemCategory.Implementation, WorkspacePath = ws, BaseCommit = "abc" });

        var harnessMock = new Mock<IAgentHarness>();
        var harnessRegistry = new Mock<IHarnessRegistry>();
        harnessRegistry.Setup(r => r.GetHarness(StandardHarnessIds.Crucible)).Returns(harnessMock.Object);

        var provenance = new Mock<IBenchmarkProvenanceProvider>();
        provenance.Setup(p => p.CaptureAsync(It.IsAny<LlmProviderType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<LocalOptimizationFlags?>(), It.IsAny<ExecutionMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkRunProvenance("0.1.0", "abc", "main", DateTimeOffset.UtcNow, LlmProviderType.Ollama, "http://localhost:11434", true, null));

        var prewarmer = new Mock<IBenchmarkDependencyPrewarmer>();
        prewarmer.Setup(p => p.ResolveCacheOverrides()).Returns(new PackageCacheOverrides(UvCachePath: "/iso/uv"));
        prewarmer.Setup(p => p.PrewarmAsync(
                It.IsAny<BenchmarkInstance>(),
                ws,
                "/workspace/task-1",
                ExecutionMode.ContainerSandbox,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkPrewarmResult(
                Succeeded: false,
                ExtraPathDirectories: Array.Empty<string>(),
                DurationMs: 42,
                DiagnosticOutput: "Could not resolve pytest",
                ErrorMessage: "Dependency pre-warm (Python) failed with exit code 1."));

        var runner = new CrucibleBenchmarkRunner(
            loader,
            workspaceManager.Object,
            harnessRegistry.Object,
            Mock.Of<IBenchmarkVerifier>(),
            provenance.Object,
            Mock.Of<IExecutionEnvironmentProvider>(),
            Mock.Of<IBenchmarkToolchainPreflightValidator>(),
            new NoOpModelPreloadService(),
            prewarmer.Object,
            NullLogger<CrucibleBenchmarkRunner>.Instance);

        var progress = new List<string>();
        var report = await runner.RunAsync(new BenchmarkRunRequest
        {
            SuiteName = "pw-fail",
            DatasetPath = datasetPath,
            OutputDirectory = outDir,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            Candidates = [new BenchmarkModelCandidate { CandidateId = "c1", ModelName = "m1" }],
            ProgressCallback = progress.Add
        });

        var result = Assert.Single(report.Results);
        Assert.Equal(BenchmarkInstanceOutcome.Error, result.Outcome);
        Assert.Contains("exit code 1", result.ErrorMessage);
        Assert.Contains("Could not resolve pytest", result.ErrorMessage);
        Assert.True(result.PrewarmDurationMs >= 0);
        Assert.Contains(progress, p => p.StartsWith("[ERROR]", StringComparison.Ordinal));
        harnessMock.Verify(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(BenchmarkProblemCategory.Implementation)]
    [InlineData(BenchmarkProblemCategory.CodeReview)]
    [InlineData(BenchmarkProblemCategory.TaskReview)]
    public void Step1168_BuildExecutionScope_DisablesNetworkAndMountsIsolatedCachesReadOnlyAcrossAllCategories(
        BenchmarkProblemCategory category)
    {
        var isolatedCaches = new PackageCacheOverrides(
            NugetPackageCachePath: "/iso/nuget",
            CargoCachePath: "/iso/cargo");
        var scope = CrucibleBenchmarkRunner.BuildExecutionScope(
            _tempDir,
            customContainerImage: null,
            ExecutionMode.ContainerSandbox,
            "ncf-bench-offline",
            enableStackSkills: false,
            language: BenchmarkLanguages.Rust,
            category: category,
            taskId: 7,
            extraPathDirectories: ["/workspace/task-7/.venv/bin"],
            packageCacheOverrides: isolatedCaches);

        Assert.True(scope.DisableNetwork);
        Assert.True(scope.ReadOnlyPackageCaches);
        Assert.Equal(isolatedCaches, scope.PackageCacheOverrides);
        Assert.Equal(["/workspace/task-7/.venv/bin"], scope.ExtraPathDirectories);
        Assert.False(scope.MountHostDotnetTools);
        Assert.Null(scope.AllowedDotnetTools);
    }

    private static IBenchmarkDependencyPrewarmer CreateDefaultPrewarmer()
    {
        var mock = new Mock<IBenchmarkDependencyPrewarmer>();
        mock.Setup(p => p.ResolveCacheOverrides()).Returns(new PackageCacheOverrides());
        mock.Setup(p => p.PrewarmAsync(
                It.IsAny<BenchmarkInstance>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<ExecutionMode>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkPrewarmResult(Succeeded: true, ExtraPathDirectories: Array.Empty<string>(), DurationMs: 0));
        return mock.Object;
    }
}
