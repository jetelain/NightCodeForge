using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Benchmark.Cli.Models;

/// <summary>
/// Parses and validates benchmark datasets across Implementation, Code Review, and ForgeTask Review formats.
/// </summary>
public interface IBenchmarkDatasetLoader
{
    Task<IReadOnlyList<BenchmarkInstance>> LoadAsync(
        string datasetPath,
        BenchmarkProblemCategory? categoryOverride = null,
        string? manifestPath = null,
        Action<string>? diagnosticCallback = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BenchmarkInstance>> LoadRawAsync(
        string datasetPath,
        BenchmarkProblemCategory? categoryOverride = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provisions leak-free ephemeral git workspaces from a local repository cache and handles patch extraction/application.
/// </summary>
public interface IBenchmarkWorkspaceManager
{
    Task<string> EnsureRepositoryCachedAsync(
        string repo,
        string baseCommit,
        CancellationToken cancellationToken = default);

    Task<BenchmarkWorkspaceHandle> ProvisionAsync(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        string? instanceWorkspacePath = null,
        CancellationToken cancellationToken = default);

    Task<string> ExtractPatchAsync(
        string workspacePath,
        string baseCommitOrRef,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetModifiedFilesAsync(
        string workspacePath,
        string? baseCommitOrRef = null,
        CancellationToken cancellationToken = default);

    Task ResetToBaseAsync(
        string workspacePath,
        string baseCommitOrRef,
        CancellationToken cancellationToken = default);

    Task ResetPathsToBaseAsync(
        string workspacePath,
        string baseCommitOrRef,
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken = default);

    Task ApplyPatchAsync(
        string workspacePath,
        string patchContent,
        CancellationToken cancellationToken = default);

    Task CleanupAsync(
        BenchmarkWorkspaceHandle handle,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Verifies agent benchmark outcomes deterministically (and via optional LLM-as-judge for review categories).
/// </summary>
public interface IBenchmarkVerifier
{
    Task<BenchmarkVerificationResult> VerifyAsync(
        BenchmarkInstance instance,
        BenchmarkWorkspaceHandle workspace,
        BenchmarkAgentOutcome outcome,
        ExecutionMode executionMode,
        bool verifyWithTests,
        BenchmarkJudgeConfig? judgeConfig,
        CancellationToken cancellationToken = default);

    Task<BenchmarkVerificationResult> RunImplementationTestsAsync(
        BenchmarkInstance instance,
        BenchmarkWorkspaceHandle workspace,
        string? patchToApply,
        ExecutionMode executionMode,
        bool failToPassOnly = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional qualitative LLM-as-judge evaluator for Code Review and ForgeTask Review benchmark categories.
/// </summary>
public interface IBenchmarkLlmJudge
{
    Task<BenchmarkJudgeResult> EvaluateCodeReviewAsync(
        BenchmarkInstance instance,
        BenchmarkAgentOutcome outcome,
        BenchmarkJudgeConfig judgeConfig,
        CancellationToken cancellationToken = default);

    Task<BenchmarkJudgeResult> EvaluateTaskReviewAsync(
        BenchmarkInstance instance,
        BenchmarkAgentOutcome outcome,
        BenchmarkJudgeConfig judgeConfig,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Collects provenance metadata (NCF version, git commit/branch, installed companion tool versions).
/// </summary>
public interface IBenchmarkProvenanceProvider
{
    Task<BenchmarkRunProvenance> CaptureAsync(
        LlmProviderType providerType,
        string endpoint,
        bool enableStackSkills,
        LocalOptimizationFlags? optimizationFlags,
        ExecutionMode executionMode,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Builds and ensures benchmark-scoped custom container images on demand.
/// </summary>
public interface IBenchmarkCustomImageBuilder
{
    bool IsManagedBenchmarkImage(string? containerImage);

    Task EnsureImageAsync(string containerImage, CancellationToken cancellationToken = default);
}

/// <summary>
/// Validates host-mounted toolchain availability for sandboxed benchmark runs before provisioning workspaces.
/// </summary>
public interface IBenchmarkToolchainPreflightValidator
{
    Task<string?> ValidateAsync(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        ExecutionMode executionMode,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Summary of target-repository package directories and archives removed during benchmark cache scrubbing.
/// </summary>
public sealed record BenchmarkCacheScrubResult(
    int RemovedEntryCount,
    int PreservedRequiredCount,
    IReadOnlyList<string> RemovedEntries);

/// <summary>
/// Manages isolated benchmark package cache roots and removes target-repository packages not required
/// as transitive dependencies at <c>BaseCommit</c> to prevent local cache source/assembly leaks.
/// </summary>
public interface IBenchmarkCacheIsolationService
{
    PackageCacheOverrides ResolvePackageCacheOverrides();

    bool HasPrewarmedCargoCache();

    Task<BenchmarkCacheScrubResult> ScrubTargetPackagesAsync(
        BenchmarkInstance instance,
        string workspacePath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Outcome of the harness-controlled online dependency pre-warm phase run before offline agent execution.
/// </summary>
public sealed record BenchmarkPrewarmResult(
    bool Succeeded,
    IReadOnlyList<string> ExtraPathDirectories,
    long DurationMs,
    string? DiagnosticOutput = null,
    string? ErrorMessage = null);

/// <summary>
/// Pre-warms workspace dependencies online inside a short-lived container (with <see cref="BenchmarkDefaults.BlockedAntiCheatHosts"/>)
/// and scrubs target-repository packages from isolated benchmark caches before offline agent execution.
/// </summary>
public interface IBenchmarkDependencyPrewarmer
{
    PackageCacheOverrides ResolveCacheOverrides();

    Task<BenchmarkPrewarmResult> PrewarmAsync(
        BenchmarkInstance instance,
        string workspacePath,
        string virtualRootPath,
        ExecutionMode executionMode,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Standalone stateless Crucible benchmark runner sweeping model candidates over dataset instances.
/// </summary>
public interface ICrucibleBenchmarkRunner
{
    Task<BenchmarkRunReport> RunAsync(
        BenchmarkRunRequest request,
        CancellationToken cancellationToken = default);
}
