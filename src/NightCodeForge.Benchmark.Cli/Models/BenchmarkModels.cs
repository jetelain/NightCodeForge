using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Benchmark.Cli.Models;

/// <summary>
/// Structured defect or specification finding anchor used in Code Review and ForgeTask Review benchmarks.
/// </summary>
public sealed record BenchmarkExpectedFinding(
    string? FilePath = null,
    string? SymbolOrLineHint = null,
    string? Severity = null,
    string? Summary = null,
    IReadOnlyList<string>? Keywords = null)
{
    public IReadOnlyList<string> Keywords { get; init; } = Keywords ?? Array.Empty<string>();
}

/// <summary>
/// Provenance metadata captured on every benchmark run so cross-commit and cross-branch regression comparisons remain reproducible.
/// </summary>
public sealed record BenchmarkRunProvenance(
    string NcfVersion,
    string GitCommit,
    string GitBranch,
    DateTimeOffset RunTimestampUtc,
    LlmProviderType ProviderType,
    string Endpoint,
    bool EnableStackSkills,
    LocalOptimizationFlags? OptimizationFlags,
    IReadOnlyDictionary<string, string>? DetectedToolVersions = null)
{
    public IReadOnlyDictionary<string, string> DetectedToolVersions { get; init; } =
        DetectedToolVersions ?? new Dictionary<string, string>();
}

/// <summary>
/// Canonical benchmark instance loaded from a dataset file across Implementation, CodeReview, or TaskReview categories.
/// </summary>
public sealed record BenchmarkInstance
{
    public required string InstanceId { get; init; }
    public BenchmarkProblemCategory? Category { get; init; }
    public string Language { get; init; } = BenchmarkLanguages.CSharp;
    public required string Repo { get; init; }
    public required string BaseCommit { get; init; }
    public required string ProblemStatement { get; init; }
    public string? HintsText { get; init; }
    public string? CustomContainerImage { get; init; }
    public string? CustomTestCommand { get; init; }
    public TestResultFormat? TestResultFormat { get; init; }
    public IReadOnlyList<string> PipConstraints { get; init; } = Array.Empty<string>();

    // Implementation fields
    public string? GoldPatch { get; init; }
    public string? TestPatch { get; init; }
    public IReadOnlyList<string> FailToPass { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PassToPass { get; init; } = Array.Empty<string>();

    // Code Review fields
    public string? CandidatePatch { get; init; }

    // Shared Code Review & Task Review fields
    public string? TaskSpecification { get; init; }
    public string? ExpectedVerdict { get; init; }
    public string? ExpectedDifficulty { get; init; }
    public IReadOnlyList<BenchmarkExpectedFinding> ExpectedFindings { get; init; } = Array.Empty<BenchmarkExpectedFinding>();

    public BenchmarkProblemCategory ResolveEffectiveCategory(BenchmarkProblemCategory? categoryOverride) =>
        categoryOverride ?? Category ?? BenchmarkProblemCategory.Implementation;

    public TestResultFormat ResolveEffectiveTestResultFormat() =>
        TestResultFormat ?? BenchmarkLanguages.GetDefaultTestResultFormat(Language);
}

/// <summary>
/// Model candidate and inference configuration evaluated across benchmark instances.
/// </summary>
public sealed record BenchmarkModelCandidate
{
    public required string CandidateId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public required string ModelName { get; init; }
    public ThinkingEffort ThinkingEffort { get; init; } = ThinkingEffort.Medium;
    public int? ThinkingTokenBudget { get; init; }
    public int? ContextWindowTokens { get; init; }
    public double? Temperature { get; init; }
    public int MaxTurns { get; init; } = BenchmarkDefaults.DefaultMaxTurns;
    public int InstanceTimeoutSeconds { get; init; } = BenchmarkDefaults.DefaultInstanceTimeoutSeconds;
    public LocalOptimizationFlags? OptimizationFlags { get; init; }
    public bool EnableStackSkills { get; init; } = true;
    public OllamaRoutingTarget RoutingTarget { get; init; } = OllamaRoutingTarget.Auto;

    public string EffectiveDisplayName => string.IsNullOrWhiteSpace(DisplayName) ? ModelName : DisplayName;
}

/// <summary>
/// Optional LLM-as-judge configuration for qualitative scoring of Code Review and ForgeTask Review outputs.
/// </summary>
public sealed record BenchmarkJudgeConfig
{
    public required string ModelName { get; init; }
    public LlmProviderType ProviderType { get; init; } = LlmProviderType.Ollama;
    public string? Endpoint { get; init; }
    public string? ApiKey { get; init; }
    public double Temperature { get; init; } = BenchmarkDefaults.DefaultJudgeTemperature;
    public int TimeoutSeconds { get; init; } = BenchmarkDefaults.DefaultJudgeTimeoutSeconds;
}

/// <summary>
/// Request specifying the dataset, model candidates, execution options, and verification policies for a benchmark run.
/// </summary>
public sealed record BenchmarkRunRequest
{
    public required string SuiteName { get; init; }
    public required string DatasetPath { get; init; }
    public string? ManifestPath { get; init; }
    public required string OutputDirectory { get; init; }
    public BenchmarkProblemCategory? CategoryOverride { get; init; }
    public IReadOnlyList<string>? InstanceIdFilter { get; init; }
    public int? MaxInstances { get; init; }
    public IReadOnlyList<BenchmarkModelCandidate> Candidates { get; init; } = Array.Empty<BenchmarkModelCandidate>();
    public bool IncludeHints { get; init; }
    public bool VerifyWithTests { get; init; } = true;
    public ExecutionMode ExecutionMode { get; init; } = ExecutionMode.ContainerSandbox;
    public int Concurrency { get; init; } = 1;
    public BenchmarkJudgeConfig? JudgeConfig { get; init; }
    public string? ResumeFromDir { get; init; }
    public LlmProviderType ProviderType { get; init; } = LlmProviderType.Ollama;
    public string Endpoint { get; init; } = string.Empty;
    public bool DisqualifyOnAntiCheat { get; init; }
    public Action<string>? ProgressCallback { get; init; }
}

/// <summary>
/// Per-instance tool execution, repair, and companion tool telemetry captured directly from tool dispatch and bash audits.
/// </summary>
public sealed record ToolCallTelemetryBreakdown
{
    public int TotalToolCalls { get; init; }
    public int ReadCalls { get; init; }
    public int EditCalls { get; init; }
    public int WriteCalls { get; init; }
    public int BashCalls { get; init; }
    public int LoadSkillCalls { get; init; }
    public int AskCalls { get; init; }
    public int RequestChangesCalls { get; init; }
    public int EditFailures { get; init; }
    public int DispatcherRepairs { get; init; }
    public int ToolAliasesResolved { get; init; }
    public int ParameterAliasesResolved { get; init; }
    public int NamespacesStripped { get; init; }
    public int CasingNormalized { get; init; }
    public int EnumValuesSnapped { get; init; }
    public int StringifiedJsonRepaired { get; init; }
    public int ParameterEnvelopesUnwrapped { get; init; }
    public int OtherDispatcherRepairs { get; init; }
    public int CsNavBashCalls { get; init; }
    public int CodeCondenserBashCalls { get; init; }
    public int AntiCheatAlertCount { get; init; }
    public int ConfirmedTargetInspectionCount { get; init; }
    public int BlockedNetworkAttemptCount { get; init; }
    public int DependencyCacheReadCount { get; init; }
    public AntiCheatSeverity HighestAntiCheatSeverity { get; init; } = AntiCheatSeverity.None;
    public IReadOnlyList<string> AntiCheatSignals { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RevertedOutOfScopeMutationPaths { get; init; } = Array.Empty<string>();

    [JsonIgnore]
    public double EditFailureRate => EditCalls > 0 ? (double)EditFailures / EditCalls : 0.0;

    public bool Equals(ToolCallTelemetryBreakdown? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return TotalToolCalls == other.TotalToolCalls &&
               ReadCalls == other.ReadCalls &&
               EditCalls == other.EditCalls &&
               WriteCalls == other.WriteCalls &&
               BashCalls == other.BashCalls &&
               LoadSkillCalls == other.LoadSkillCalls &&
               AskCalls == other.AskCalls &&
               RequestChangesCalls == other.RequestChangesCalls &&
               EditFailures == other.EditFailures &&
               DispatcherRepairs == other.DispatcherRepairs &&
               ToolAliasesResolved == other.ToolAliasesResolved &&
               ParameterAliasesResolved == other.ParameterAliasesResolved &&
               NamespacesStripped == other.NamespacesStripped &&
               CasingNormalized == other.CasingNormalized &&
               EnumValuesSnapped == other.EnumValuesSnapped &&
               StringifiedJsonRepaired == other.StringifiedJsonRepaired &&
               ParameterEnvelopesUnwrapped == other.ParameterEnvelopesUnwrapped &&
               OtherDispatcherRepairs == other.OtherDispatcherRepairs &&
               CsNavBashCalls == other.CsNavBashCalls &&
               CodeCondenserBashCalls == other.CodeCondenserBashCalls &&
               AntiCheatAlertCount == other.AntiCheatAlertCount &&
               ConfirmedTargetInspectionCount == other.ConfirmedTargetInspectionCount &&
               BlockedNetworkAttemptCount == other.BlockedNetworkAttemptCount &&
               DependencyCacheReadCount == other.DependencyCacheReadCount &&
               HighestAntiCheatSeverity == other.HighestAntiCheatSeverity &&
               (AntiCheatSignals ?? Array.Empty<string>()).SequenceEqual(other.AntiCheatSignals ?? Array.Empty<string>(), StringComparer.Ordinal) &&
               (RevertedOutOfScopeMutationPaths ?? Array.Empty<string>()).SequenceEqual(other.RevertedOutOfScopeMutationPaths ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(TotalToolCalls);
        hc.Add(ReadCalls);
        hc.Add(EditCalls);
        hc.Add(WriteCalls);
        hc.Add(BashCalls);
        hc.Add(LoadSkillCalls);
        hc.Add(AskCalls);
        hc.Add(RequestChangesCalls);
        hc.Add(EditFailures);
        hc.Add(DispatcherRepairs);
        hc.Add(ToolAliasesResolved);
        hc.Add(ParameterAliasesResolved);
        hc.Add(NamespacesStripped);
        hc.Add(CasingNormalized);
        hc.Add(EnumValuesSnapped);
        hc.Add(StringifiedJsonRepaired);
        hc.Add(ParameterEnvelopesUnwrapped);
        hc.Add(OtherDispatcherRepairs);
        hc.Add(CsNavBashCalls);
        hc.Add(CodeCondenserBashCalls);
        hc.Add(AntiCheatAlertCount);
        hc.Add(ConfirmedTargetInspectionCount);
        hc.Add(BlockedNetworkAttemptCount);
        hc.Add(DependencyCacheReadCount);
        hc.Add(HighestAntiCheatSeverity);
        foreach (var signal in AntiCheatSignals ?? Array.Empty<string>())
        {
            hc.Add(signal, StringComparer.Ordinal);
        }
        foreach (var path in RevertedOutOfScopeMutationPaths ?? Array.Empty<string>())
        {
            hc.Add(path, StringComparer.Ordinal);
        }

        return hc.ToHashCode();
    }
}

/// <summary>
/// Qualitative score and rationale produced by <see cref="IBenchmarkLlmJudge"/>.
/// </summary>
public sealed record BenchmarkJudgeResult(double Score, string Rationale);

/// <summary>
/// Verification outcome produced by <see cref="IBenchmarkVerifier"/>.
/// </summary>
public sealed record BenchmarkVerificationResult
{
    public bool Passed { get; init; }
    public bool IsInfrastructureError { get; init; }
    public bool IsPatchApplicationError { get; init; }
    public string? ActualVerdict { get; init; }
    public double DeterministicScore { get; init; }
    public int FailToPassPassed { get; init; }
    public int FailToPassTotal { get; init; }
    public int PassToPassPassed { get; init; }
    public int PassToPassTotal { get; init; }
    public int ParsedOutcomeCount { get; init; }
    public IReadOnlyList<string> FailedTests { get; init; } = Array.Empty<string>();
    public string? TaskDifficultyResult { get; init; }
    public double? JudgeScore { get; init; }
    public string? JudgeRationale { get; init; }
    public string? VerificationLog { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Bounded clarification question snapshot persisted on <see cref="BenchmarkInstanceResult"/> for post-run review audits.
/// </summary>
public sealed record BenchmarkPendingQuestionAudit(
    string Prompt,
    string? Rationale = null,
    string? Options = null);

/// <summary>
/// Detailed execution and verification result for one (candidate, instance) evaluation.
/// </summary>
public sealed record BenchmarkInstanceResult
{
    public required string InstanceId { get; init; }
    public required string CandidateId { get; init; }
    public required string ModelName { get; init; }
    public BenchmarkProblemCategory Category { get; init; }
    public string Language { get; init; } = BenchmarkLanguages.CSharp;
    public BenchmarkInstanceOutcome Outcome { get; init; }
    public long DurationMs { get; init; }
    public long PrewarmDurationMs { get; init; }
    public long AgentDurationMs { get; init; }
    public long VerificationDurationMs { get; init; }
    public int Turns { get; init; }
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public long TotalTokens { get; init; }
    public long? CachedInputTokens { get; init; }
    public double TokensPerSecond { get; init; }
    public double? InputTokensPerSecond { get; init; }
    public string? ModelPatch { get; init; }
    public string? TranscriptPath { get; init; }
    public string? VerificationLogPath { get; init; }
    public string? ActualVerdict { get; init; }
    public string? ReviewerFeedback { get; init; }
    public string? ReviewerRejectionReason { get; init; }
    public IReadOnlyList<BenchmarkPendingQuestionAudit>? PendingQuestions { get; init; }
    public double DeterministicScore { get; init; }
    public double? JudgeScore { get; init; }
    public string? JudgeRationale { get; init; }
    public string? TaskDifficultyResult { get; init; }
    public int FailToPassPassed { get; init; }
    public int FailToPassTotal { get; init; }
    public int PassToPassPassed { get; init; }
    public int PassToPassTotal { get; init; }
    public ToolCallTelemetryBreakdown Telemetry { get; init; } = new();
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Per-language aggregated scorecard metrics for a candidate.
/// </summary>
public sealed record BenchmarkLanguageBreakdown
{
    public required string Language { get; init; }
    public int TotalInstances { get; init; }
    public int PassedInstances { get; init; }
    public double PassRate { get; init; }
    public double AverageDeterministicScore { get; init; }
    public double? AverageJudgeScore { get; init; }
    public double AverageDurationMs { get; init; }
}

/// <summary>
/// Per-category aggregated scorecard metrics for a candidate.
/// </summary>
public sealed record BenchmarkCategoryBreakdown
{
    public BenchmarkProblemCategory Category { get; init; }
    public int TotalInstances { get; init; }
    public int PassedInstances { get; init; }
    public double PassRate { get; init; }
    public double AverageDeterministicScore { get; init; }
    public double? AverageJudgeScore { get; init; }
    public double AverageDurationMs { get; init; }
}

/// <summary>
/// Snapshot of effective per-candidate inference and optimization configuration persisted on summaries.
/// </summary>
public sealed record BenchmarkCandidateConfigSnapshot
{
    public ThinkingEffort ThinkingEffort { get; init; }
    public int? ThinkingTokenBudget { get; init; }
    public double? Temperature { get; init; }
    public int MaxTurns { get; init; }
    public int InstanceTimeoutSeconds { get; init; }
    public int? ContextWindowTokens { get; init; }
    public OllamaRoutingTarget RoutingTarget { get; init; }
    public bool EnableStackSkills { get; init; }
    public LocalOptimizationFlags? OptimizationFlags { get; init; }

    public static BenchmarkCandidateConfigSnapshot FromCandidate(BenchmarkModelCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        return new BenchmarkCandidateConfigSnapshot
        {
            ThinkingEffort = candidate.ThinkingEffort,
            ThinkingTokenBudget = candidate.ThinkingTokenBudget,
            Temperature = candidate.Temperature,
            MaxTurns = candidate.MaxTurns,
            InstanceTimeoutSeconds = candidate.InstanceTimeoutSeconds,
            ContextWindowTokens = candidate.ContextWindowTokens,
            RoutingTarget = candidate.RoutingTarget,
            EnableStackSkills = candidate.EnableStackSkills,
            OptimizationFlags = candidate.OptimizationFlags?.Clone() ?? new LocalOptimizationFlags()
        };
    }
}

/// <summary>
/// Aggregated scorecard metrics for one model candidate across all evaluated instances.
/// </summary>
public sealed record BenchmarkCandidateSummary
{
    public required string CandidateId { get; init; }
    public required string DisplayName { get; init; }
    public required string ModelName { get; init; }
    public BenchmarkCandidateConfigSnapshot? Config { get; init; }
    public int TotalInstances { get; init; }
    public int PassedInstances { get; init; }
    public int FailedInstances { get; init; }
    public int ErrorInstances { get; init; }
    public int TimeoutInstances { get; init; }
    public double PassRate { get; init; }
    public int? CleanPassedInstances { get; init; }
    public double? CleanPassRate { get; init; }
    public double PatchOrVerdictRate { get; init; }
    public double AverageDeterministicScore { get; init; }
    public double? AverageJudgeScore { get; init; }
    public double AverageDurationMs { get; init; }
    public double AverageTurns { get; init; }
    public double AverageTokens { get; init; }
    public long? TotalCachedInputTokens { get; init; }
    public double? AverageCachedInputTokens { get; init; }
    public double AverageTokensPerSecond { get; init; }
    public double? AverageInputTokensPerSecond { get; init; }
    public double EditFailureRate { get; init; }
    public int TotalCsNavBashCalls { get; init; }
    public int TotalCodeCondenserBashCalls { get; init; }
    public int TotalDispatcherRepairs { get; init; }
    public int TotalAntiCheatAlerts { get; init; }
    public int TotalConfirmedTargetInspections { get; init; }
    public int TotalBlockedNetworkAttempts { get; init; }
    public int TotalDependencyCacheReads { get; init; }
    public IReadOnlyList<BenchmarkLanguageBreakdown> ByLanguage { get; init; } = Array.Empty<BenchmarkLanguageBreakdown>();
    public IReadOnlyList<BenchmarkCategoryBreakdown> ByCategory { get; init; } = Array.Empty<BenchmarkCategoryBreakdown>();
}

/// <summary>
/// Complete persisted benchmark run report aggregating provenance, candidate summaries, and per-instance results.
/// </summary>
public sealed record BenchmarkRunReport
{
    public required string SuiteName { get; init; }
    public required string DatasetPath { get; init; }
    public required BenchmarkRunProvenance Provenance { get; init; }
    public IReadOnlyList<BenchmarkCandidateSummary> Summaries { get; init; } = Array.Empty<BenchmarkCandidateSummary>();
    public IReadOnlyList<BenchmarkInstanceResult> Results { get; init; } = Array.Empty<BenchmarkInstanceResult>();
}

/// <summary>
/// Ephemeral workspace handle created by <see cref="IBenchmarkWorkspaceManager"/> for a single benchmark evaluation.
/// </summary>
public sealed record BenchmarkWorkspaceHandle
{
    public required string InstanceId { get; init; }
    public BenchmarkProblemCategory Category { get; init; }
    public required string WorkspacePath { get; init; }
    public required string BaseCommit { get; init; }
    public string BaseBranch { get; init; } = BenchmarkBranchNames.BaseBranch;
    public string? FeatureBranch { get; init; }
    public string? CandidateCommit { get; init; }
    public string? TaskMarkdownPath { get; init; }
    public string? TaskMarkdownInitialContent { get; init; }
    public string? ReviewDiff { get; init; }
    public string? ReviewDiffStat { get; init; }
    public string? ContainerName { get; init; }
}

/// <summary>
/// Captured agent outputs passed into <see cref="IBenchmarkVerifier"/>.
/// </summary>
public sealed record BenchmarkAgentOutcome
{
    public AgentRunStatus RunStatus { get; init; }
    public string? ModelPatch { get; init; }
    public string? Summary { get; init; }
    public string? ReviewerFeedback { get; init; }
    public string? ReviewerRejectionReason { get; init; }
    public string? TargetRouting { get; init; }
    public IReadOnlyList<Question> PendingQuestions { get; init; } = Array.Empty<Question>();
    public string? UpdatedTaskMarkdown { get; init; }
    public string? TaskMarkdownBefore { get; init; }
    public IReadOnlyList<string> ModifiedFilesOutsideDocsTasks { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RevertedOutOfScopeEditPaths { get; init; } = Array.Empty<string>();
}
