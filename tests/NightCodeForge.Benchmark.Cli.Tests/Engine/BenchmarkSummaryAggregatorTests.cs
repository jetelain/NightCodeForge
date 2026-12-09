using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Benchmark.Cli.Tests.Engine;

public sealed class BenchmarkSummaryAggregatorTests
{
    [Fact]
    public void AggregateCandidate_ExcludesZeroTokenErrorsFromAverages_WhileIncludingTimeoutsWithPreservedTokens()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-1",
            DisplayName = "Candidate 1",
            ModelName = "test-model"
        };

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "inst-pass",
                CandidateId = "cand-1",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 10_000,
                Turns = 5,
                PromptTokens = 800,
                CompletionTokens = 200,
                TotalTokens = 1_000,
                TokensPerSecond = 20.0,
                DeterministicScore = 1.0
            },
            new()
            {
                InstanceId = "inst-timeout-with-tokens",
                CandidateId = "cand-1",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Timeout,
                DurationMs = 20_000,
                Turns = 12,
                PromptTokens = 2_400,
                CompletionTokens = 600,
                TotalTokens = 3_000,
                TokensPerSecond = 30.0,
                DeterministicScore = 0.0
            },
            new()
            {
                InstanceId = "inst-provisioning-error",
                CandidateId = "cand-1",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Error,
                DurationMs = 500,
                Turns = 0,
                PromptTokens = 0,
                CompletionTokens = 0,
                TotalTokens = 0,
                TokensPerSecond = 0.0,
                DeterministicScore = 0.0,
                ErrorMessage = "Workspace provisioning failed"
            }
        };

        var summary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, results);

        Assert.Equal(3, summary.TotalInstances);
        Assert.Equal(1, summary.PassedInstances);
        Assert.Equal(1, summary.TimeoutInstances);
        Assert.Equal(1, summary.ErrorInstances);
        // (1_000 + 3_000) / 2 = 2_000 (0-token provisioning error excluded)
        Assert.Equal(2_000.0, summary.AverageTokens, 2);
        // (20.0 + 30.0) / 2 = 25.0 (0-throughput provisioning error excluded)
        Assert.Equal(25.0, summary.AverageTokensPerSecond, 2);
    }

    [Fact]
    public void AggregateCandidate_AllZeroTokenRuns_ReturnsZeroAveragesWithoutThrowing()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-empty",
            ModelName = "test-model"
        };

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "err-1",
                CandidateId = "cand-empty",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Error,
                DurationMs = 100,
                Turns = 0,
                TotalTokens = 0,
                TokensPerSecond = 0.0
            },
            new()
            {
                InstanceId = "to-1",
                CandidateId = "cand-empty",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Timeout,
                DurationMs = 1_000,
                Turns = 0,
                TotalTokens = 0,
                TokensPerSecond = 0.0
            }
        };

        var summary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, results);

        Assert.Equal(0.0, summary.AverageTokens);
        Assert.Equal(0.0, summary.AverageTokensPerSecond);
    }

    [Fact]
    public void AggregateCandidate_ComputesEffectiveTokensWhenTotalTokensIsZero_AndIgnoresZeroOrNonFiniteThroughput()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-fallback",
            ModelName = "test-model"
        };

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "inst-prompt-completion-only",
                CandidateId = "cand-fallback",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 2_000,
                Turns = 3,
                PromptTokens = 700,
                CompletionTokens = 300,
                TotalTokens = 0,
                TokensPerSecond = 0.0
            },
            new()
            {
                InstanceId = "inst-valid-throughput",
                CandidateId = "cand-fallback",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 4_000,
                Turns = 4,
                PromptTokens = 1_500,
                CompletionTokens = 500,
                TotalTokens = 2_000,
                TokensPerSecond = 40.0
            },
            new()
            {
                InstanceId = "inst-nonfinite-tps",
                CandidateId = "cand-fallback",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Failed,
                DurationMs = 1_000,
                Turns = 1,
                PromptTokens = 0,
                CompletionTokens = 0,
                TotalTokens = 3_000,
                TokensPerSecond = double.PositiveInfinity
            },
            new()
            {
                InstanceId = "inst-nan-tps",
                CandidateId = "cand-fallback",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Failed,
                DurationMs = 1_000,
                Turns = 1,
                PromptTokens = 0,
                CompletionTokens = 0,
                TotalTokens = 0,
                TokensPerSecond = double.NaN
            }
        };

        var summary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, results);

        // (1_000 + 2_000 + 3_000) / 3 = 2_000
        Assert.Equal(2_000.0, summary.AverageTokens, 2);
        // Only inst-valid-throughput has finite positive TokensPerSecond (0.0, +Inf, NaN excluded)
        Assert.Equal(40.0, summary.AverageTokensPerSecond, 2);
    }

    [Fact]
    public void AggregateCandidate_SumsAntiCheatAlertsAcrossInstances()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-ac",
            ModelName = "test-model"
        };

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "i1",
                CandidateId = "cand-ac",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 1000,
                Telemetry = new ToolCallTelemetryBreakdown
                {
                    AntiCheatAlertCount = 2,
                    AntiCheatSignals = ["cdn_or_source_host_fetch", "package_archive_download"]
                }
            },
            new()
            {
                InstanceId = "i2",
                CandidateId = "cand-ac",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Failed,
                DurationMs = 1000,
                Telemetry = new ToolCallTelemetryBreakdown
                {
                    AntiCheatAlertCount = 1,
                    AntiCheatSignals = ["binary_or_cache_inspection"]
                }
            }
        };

        var summary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, results);
        Assert.Equal(3, summary.TotalAntiCheatAlerts);
    }

    [Fact]
    public void AggregateCandidate_PopulatesConfigSnapshotInEmptyAndNonEmptyPaths_AndLeavesSyntheticResumedConfigNull()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-cfg",
            DisplayName = "Candidate Cfg",
            ModelName = "qwen3.8:27b",
            ThinkingEffort = ThinkingEffort.High,
            ThinkingTokenBudget = 8192,
            Temperature = 0.2,
            MaxTurns = 60,
            InstanceTimeoutSeconds = 900,
            ContextWindowTokens = 65536,
            RoutingTarget = Core.Domain.OllamaRoutingTarget.Local,
            EnableStackSkills = false,
            OptimizationFlags = null
        };

        var emptySummary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, Array.Empty<BenchmarkInstanceResult>());
        Assert.NotNull(emptySummary.Config);
        Assert.Equal(ThinkingEffort.High, emptySummary.Config!.ThinkingEffort);
        Assert.Equal(8192, emptySummary.Config.ThinkingTokenBudget);
        Assert.Equal(0.2, emptySummary.Config.Temperature);
        Assert.Equal(60, emptySummary.Config.MaxTurns);
        Assert.Equal(900, emptySummary.Config.InstanceTimeoutSeconds);
        Assert.Equal(65536, emptySummary.Config.ContextWindowTokens);
        Assert.Equal(Core.Domain.OllamaRoutingTarget.Local, emptySummary.Config.RoutingTarget);
        Assert.False(emptySummary.Config.EnableStackSkills);
        Assert.NotNull(emptySummary.Config.OptimizationFlags);
        Assert.True(emptySummary.Config.OptimizationFlags!.GuidedGrammarDecoding);

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "impl-1",
                CandidateId = "cand-cfg",
                ModelName = "qwen3.8:27b",
                Category = BenchmarkProblemCategory.Implementation,
                Language = BenchmarkLanguages.CSharp,
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 1000,
                DeterministicScore = 1.0
            },
            new()
            {
                InstanceId = "cr-1",
                CandidateId = "cand-cfg",
                ModelName = "qwen3.8:27b",
                Category = BenchmarkProblemCategory.CodeReview,
                Language = BenchmarkLanguages.Rust,
                Outcome = BenchmarkInstanceOutcome.Failed,
                DurationMs = 2000,
                DeterministicScore = 0.4,
                JudgeScore = 0.6
            },
            new()
            {
                InstanceId = "tr-1",
                CandidateId = "cand-cfg",
                ModelName = "qwen3.8:27b",
                Category = BenchmarkProblemCategory.TaskReview,
                Language = BenchmarkLanguages.Python,
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 3000,
                DeterministicScore = 1.0,
                JudgeScore = 0.9
            },
            new()
            {
                InstanceId = "resumed-extra-1",
                CandidateId = "resumed-only-cand",
                ModelName = "legacy-model",
                Category = BenchmarkProblemCategory.Implementation,
                Language = BenchmarkLanguages.CSharp,
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 500,
                DeterministicScore = 1.0
            }
        };

        var provenance = new BenchmarkRunProvenance(
            "0.1.0",
            "deadbeef",
            "feat/bench",
            DateTimeOffset.UtcNow,
            Core.Domain.LlmProviderType.Ollama,
            "http://localhost:11434",
            true,
            new Core.Domain.LocalOptimizationFlags());

        var report = BenchmarkSummaryAggregator.BuildReport("suite", "dataset.jsonl", provenance, [candidate], results);

        var mainSummary = Assert.Single(report.Summaries, s => s.CandidateId == "cand-cfg");
        Assert.NotNull(mainSummary.Config);
        Assert.Equal(3, mainSummary.ByCategory.Count);
        Assert.Equal(
            [BenchmarkProblemCategory.Implementation, BenchmarkProblemCategory.CodeReview, BenchmarkProblemCategory.TaskReview],
            mainSummary.ByCategory.Select(c => c.Category).ToArray());

        Assert.Equal(1, mainSummary.ByCategory[0].TotalInstances);
        Assert.Equal(1.0, mainSummary.ByCategory[0].PassRate, 4);
        Assert.Null(mainSummary.ByCategory[0].AverageJudgeScore);

        Assert.Equal(1, mainSummary.ByCategory[1].TotalInstances);
        Assert.Equal(0.0, mainSummary.ByCategory[1].PassRate, 4);
        Assert.Equal(0.4, mainSummary.ByCategory[1].AverageDeterministicScore, 4);
        Assert.Equal(0.6, mainSummary.ByCategory[1].AverageJudgeScore!.Value, 4);

        Assert.Equal(1, mainSummary.ByCategory[2].TotalInstances);
        Assert.Equal(1.0, mainSummary.ByCategory[2].PassRate, 4);
        Assert.Equal(0.9, mainSummary.ByCategory[2].AverageJudgeScore!.Value, 4);

        var syntheticSummary = Assert.Single(report.Summaries, s => s.CandidateId == "resumed-only-cand");
        Assert.Null(syntheticSummary.Config);
        Assert.Single(syntheticSummary.ByCategory);
    }

    [Fact]
    public void AggregateCandidate_ComputesCleanPassRateCachedTokensPrefillRateAndSeverityTotals()
    {
        var candidate = new BenchmarkModelCandidate
        {
            CandidateId = "cand-clean",
            ModelName = "test-model"
        };

        var results = new List<BenchmarkInstanceResult>
        {
            new()
            {
                InstanceId = "clean-pass",
                CandidateId = "cand-clean",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 1000,
                PromptTokens = 1000,
                CachedInputTokens = 200,
                InputTokensPerSecond = 800.0,
                Telemetry = new ToolCallTelemetryBreakdown
                {
                    DependencyCacheReadCount = 1,
                    HighestAntiCheatSeverity = AntiCheatSeverity.DependencyCacheRead
                }
            },
            new()
            {
                InstanceId = "cheated-pass",
                CandidateId = "cand-clean",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Passed,
                DurationMs = 1000,
                PromptTokens = 2000,
                CachedInputTokens = 400,
                InputTokensPerSecond = 1200.0,
                Telemetry = new ToolCallTelemetryBreakdown
                {
                    AntiCheatAlertCount = 1,
                    ConfirmedTargetInspectionCount = 1,
                    BlockedNetworkAttemptCount = 1,
                    HighestAntiCheatSeverity = AntiCheatSeverity.ConfirmedTargetInspection
                }
            },
            new()
            {
                InstanceId = "clean-fail",
                CandidateId = "cand-clean",
                ModelName = "test-model",
                Outcome = BenchmarkInstanceOutcome.Failed,
                DurationMs = 1000,
                PromptTokens = 500
            }
        };

        var summary = BenchmarkSummaryAggregator.AggregateCandidate(candidate, results);

        Assert.Equal(2, summary.PassedInstances);
        Assert.Equal(2.0 / 3.0, summary.PassRate, 4);
        Assert.Equal(1, summary.CleanPassedInstances);
        Assert.Equal(1.0 / 3.0, summary.CleanPassRate!.Value, 4);
        Assert.Equal(600L, summary.TotalCachedInputTokens);
        Assert.Equal(300.0, summary.AverageCachedInputTokens!.Value, 2);
        Assert.Equal(1000.0, summary.AverageInputTokensPerSecond!.Value, 2);
        Assert.Equal(1, summary.TotalConfirmedTargetInspections);
        Assert.Equal(1, summary.TotalBlockedNetworkAttempts);
        Assert.Equal(1, summary.TotalDependencyCacheReads);
    }
}
