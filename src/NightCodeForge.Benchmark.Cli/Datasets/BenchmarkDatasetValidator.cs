using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Verification;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Performs deterministic pre-flight verification of benchmark datasets across Implementation,
/// Code Review, and ForgeTask Review categories using ephemeral workspaces and containerized execution.
/// </summary>
public sealed class BenchmarkDatasetValidator : IBenchmarkDatasetValidator
{
    private readonly IBenchmarkDatasetLoader _datasetLoader;
    private readonly IBenchmarkWorkspaceManager _workspaceManager;
    private readonly IBenchmarkVerifier _verifier;
    private readonly IBenchmarkToolchainPreflightValidator _toolchainPreflightValidator;
    private readonly IBenchmarkDependencyPrewarmer _dependencyPrewarmer;
    private readonly ILogger<BenchmarkDatasetValidator> _logger;

    public BenchmarkDatasetValidator(
        IBenchmarkDatasetLoader datasetLoader,
        IBenchmarkWorkspaceManager workspaceManager,
        IBenchmarkVerifier verifier,
        IBenchmarkToolchainPreflightValidator toolchainPreflightValidator,
        IBenchmarkDependencyPrewarmer dependencyPrewarmer,
        ILogger<BenchmarkDatasetValidator> logger)
    {
        _datasetLoader = datasetLoader ?? throw new ArgumentNullException(nameof(datasetLoader));
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _toolchainPreflightValidator = toolchainPreflightValidator ?? throw new ArgumentNullException(nameof(toolchainPreflightValidator));
        _dependencyPrewarmer = dependencyPrewarmer ?? throw new ArgumentNullException(nameof(dependencyPrewarmer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<BenchmarkDatasetValidationReport> ValidateAsync(
        string datasetPath,
        BenchmarkProblemCategory? categoryOverride,
        IReadOnlyList<string>? instanceIdFilter,
        int? limit,
        bool verifyWithTests,
        Action<string>? progressCallback,
        string? manifestPath = null,
        int concurrency = 1,
        CancellationToken cancellationToken = default)
    {
        if (limit is <= 0)
        {
            throw new BenchmarkDatasetException("Validation limit must be greater than zero when specified.", datasetPath);
        }

        if (concurrency <= 0)
        {
            throw new BenchmarkDatasetException("Validation concurrency must be greater than zero.", datasetPath);
        }

        object progressLock = new();
        void ReportProgress(string message)
        {
            if (progressCallback == null)
            {
                return;
            }

            lock (progressLock)
            {
                progressCallback(message);
            }
        }

        var allInstances = await _datasetLoader.LoadAsync(
            datasetPath,
            categoryOverride,
            manifestPath,
            msg =>
            {
                _logger.LogInformation("{Diagnostic}", msg);
                ReportProgress(msg);
            },
            cancellationToken).ConfigureAwait(false);
        var selected = FilterInstances(allInstances, datasetPath, instanceIdFilter, limit);

        return await ValidateInstancesAsync(
            datasetPath,
            selected,
            categoryOverride,
            verifyWithTests,
            concurrency,
            stopOnFailure: false,
            progressCallback,
            onInstanceCompleted: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<BenchmarkDatasetValidationReport> ValidateInstancesAsync(
        string datasetPath,
        IReadOnlyList<BenchmarkInstance> instances,
        BenchmarkProblemCategory? categoryOverride,
        bool verifyWithTests,
        int concurrency,
        bool stopOnFailure,
        Action<string>? progressCallback,
        Action<BenchmarkInstanceValidationResult>? onInstanceCompleted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instances);
        if (string.IsNullOrWhiteSpace(datasetPath))
        {
            throw new BenchmarkDatasetException("Dataset path cannot be empty.", datasetPath);
        }

        if (concurrency <= 0)
        {
            throw new BenchmarkDatasetException("Validation concurrency must be greater than zero.", datasetPath);
        }

        if (instances.Count == 0)
        {
            return new BenchmarkDatasetValidationReport
            {
                DatasetPath = Path.GetFullPath(datasetPath),
                Results = Array.Empty<BenchmarkInstanceValidationResult>()
            };
        }

        object progressLock = new();
        void ReportProgress(string message)
        {
            if (progressCallback == null)
            {
                return;
            }

            lock (progressLock)
            {
                progressCallback(message);
            }
        }

        var results = new BenchmarkInstanceValidationResult?[instances.Count];
        int stopRequested = 0;
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        var tasks = instances.Select(async (instance, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopOnFailure && Volatile.Read(ref stopRequested) != 0)
                {
                    return;
                }

                var category = instance.ResolveEffectiveCategory(categoryOverride);
                var result = await ValidateInstanceAsync(instance, category, verifyWithTests, cancellationToken).ConfigureAwait(false);
                results[index] = result;

                if (stopOnFailure && !result.Passed)
                {
                    Interlocked.Exchange(ref stopRequested, 1);
                }

                var statusTag = result.Passed ? BenchmarkDatasetConstants.StatusPass : BenchmarkDatasetConstants.StatusFail;
                var detail = result.Passed ? result.Summary : result.ErrorMessage;
                ReportProgress($"[{statusTag}] {result.InstanceId} ({result.Category}, {result.Language}, {result.DurationMs} ms): {detail}");
                foreach (var warning in result.Warnings)
                {
                    _logger.LogWarning("Dataset hygiene warning for '{InstanceId}': {Warning}", result.InstanceId, warning);
                    ReportProgress($"[{BenchmarkDatasetConstants.StatusWarn}] {result.InstanceId}: {warning}");
                }

                if (onInstanceCompleted != null)
                {
                    lock (progressLock)
                    {
                        onInstanceCompleted(result);
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return new BenchmarkDatasetValidationReport
        {
            DatasetPath = Path.GetFullPath(datasetPath),
            Results = results.Where(r => r != null).Select(r => r!).ToList()
        };
    }

    private static IReadOnlyList<BenchmarkInstance> FilterInstances(
        IReadOnlyList<BenchmarkInstance> allInstances,
        string datasetPath,
        IReadOnlyList<string>? instanceIdFilter,
        int? limit)
    {
        IEnumerable<BenchmarkInstance> query = allInstances;
        if (instanceIdFilter is { Count: > 0 })
        {
            var requestedIds = instanceIdFilter
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var availableIds = allInstances.Select(i => i.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = requestedIds.Where(id => !availableIds.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                throw new BenchmarkDatasetException(
                    $"Requested --filter instance_id(s) not found in '{datasetPath}': {string.Join(", ", missing)}.",
                    datasetPath,
                    missing[0]);
            }

            var requestedSet = requestedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            query = query.Where(i => requestedSet.Contains(i.InstanceId));
        }

        if (limit is > 0)
        {
            query = query.Take(limit.Value);
        }

        var selected = query.ToList();
        if (selected.Count == 0)
        {
            throw new BenchmarkDatasetException("No dataset instances matched the requested filters.", datasetPath);
        }

        return selected;
    }

    private async Task<BenchmarkInstanceValidationResult> ValidateInstanceAsync(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        bool verifyWithTests,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var warnings = CollectHygieneWarnings(instance, category);
        BenchmarkWorkspaceHandle? handle = null;

        try
        {
            var preflightError = await _toolchainPreflightValidator
                .ValidateAsync(instance, category, ExecutionMode.ContainerSandbox, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(preflightError))
            {
                sw.Stop();
                return new BenchmarkInstanceValidationResult
                {
                    InstanceId = instance.InstanceId,
                    Category = category,
                    Language = instance.Language,
                    Repo = instance.Repo,
                    Passed = false,
                    ErrorMessage = preflightError,
                    DurationMs = sw.ElapsedMilliseconds,
                    Warnings = warnings
                };
            }

            handle = await _workspaceManager.ProvisionAsync(instance, category, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (verifyWithTests && category != BenchmarkProblemCategory.TaskReview)
            {
                var prewarmResult = await _dependencyPrewarmer
                    .PrewarmAsync(
                        instance,
                        handle.WorkspacePath,
                        SandboxMountTable.WorkspaceVirtualRoot,
                        ExecutionMode.ContainerSandbox,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!prewarmResult.Succeeded)
                {
                    sw.Stop();
                    var errorMsg = string.IsNullOrWhiteSpace(prewarmResult.ErrorMessage)
                        ? $"Dependency pre-warm failed for '{instance.InstanceId}'."
                        : prewarmResult.ErrorMessage;
                    if (!string.IsNullOrWhiteSpace(prewarmResult.DiagnosticOutput))
                    {
                        errorMsg = $"{errorMsg}\n{prewarmResult.DiagnosticOutput}";
                    }

                    return new BenchmarkInstanceValidationResult
                    {
                        InstanceId = instance.InstanceId,
                        Category = category,
                        Language = instance.Language,
                        Repo = instance.Repo,
                        Passed = false,
                        ErrorMessage = errorMsg,
                        DurationMs = sw.ElapsedMilliseconds,
                        Warnings = warnings
                    };
                }
            }

            var (passed, summary, error) = category switch
            {
                BenchmarkProblemCategory.Implementation => await ValidateImplementationAsync(instance, handle, verifyWithTests, cancellationToken).ConfigureAwait(false),
                BenchmarkProblemCategory.CodeReview => await ValidateCodeReviewAsync(instance, handle, verifyWithTests, cancellationToken).ConfigureAwait(false),
                BenchmarkProblemCategory.TaskReview => await ValidateTaskReviewAsync(instance, handle, cancellationToken).ConfigureAwait(false),
                _ => (false, null, $"Unsupported category '{category}'.")
            };

            sw.Stop();
            return new BenchmarkInstanceValidationResult
            {
                InstanceId = instance.InstanceId,
                Category = category,
                Language = instance.Language,
                Repo = instance.Repo,
                Passed = passed,
                Summary = summary,
                ErrorMessage = error,
                DurationMs = sw.ElapsedMilliseconds,
                Warnings = warnings
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is BenchmarkException)
        {
            sw.Stop();
            _logger.LogWarning(ex, "Pre-flight validation failed for benchmark instance '{InstanceId}'.", instance.InstanceId);
            return new BenchmarkInstanceValidationResult
            {
                InstanceId = instance.InstanceId,
                Category = category,
                Language = instance.Language,
                Repo = instance.Repo,
                Passed = false,
                ErrorMessage = ex.Message,
                DurationMs = sw.ElapsedMilliseconds,
                Warnings = warnings
            };
        }
        finally
        {
            if (handle != null)
            {
                try
                {
                    await _workspaceManager.CleanupAsync(handle, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to clean up ephemeral validation workspace '{WorkspacePath}' for '{InstanceId}'.",
                        handle.WorkspacePath, instance.InstanceId);
                }
            }
        }
    }

    private async Task<(bool Passed, string? Summary, string? Error)> ValidateImplementationAsync(
        BenchmarkInstance instance,
        BenchmarkWorkspaceHandle workspace,
        bool verifyWithTests,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instance.GoldPatch))
        {
            return (false, null, $"Implementation instance '{instance.InstanceId}' is missing required 'patch' (GoldPatch).");
        }

        if (!verifyWithTests)
        {
            if (!string.IsNullOrWhiteSpace(instance.TestPatch))
            {
                var testOnlyCheck = await TryApplyPatchSequenceAsync(
                    workspace.WorkspacePath,
                    workspace.BaseCommit,
                    [instance.TestPatch],
                    $"Implementation TestPatch failed to apply cleanly to BaseCommit for '{instance.InstanceId}'",
                    cancellationToken).ConfigureAwait(false);
                if (!testOnlyCheck.Passed)
                {
                    return (false, null, testOnlyCheck.Error);
                }
            }

            var combinedCheck = await TryApplyPatchSequenceAsync(
                workspace.WorkspacePath,
                workspace.BaseCommit,
                [instance.GoldPatch, instance.TestPatch],
                $"Implementation GoldPatch/TestPatch failed to apply cleanly to BaseCommit for '{instance.InstanceId}'",
                cancellationToken).ConfigureAwait(false);
            if (!combinedCheck.Passed)
            {
                return (false, null, combinedCheck.Error);
            }

            return (true, "GoldPatch and TestPatch applied cleanly to BaseCommit (--no-verify).", null);
        }

        bool verifyPassToPass = instance.PassToPass.Count > 0;
        var baseResult = await _verifier.RunImplementationTestsAsync(
            instance,
            workspace,
            patchToApply: null,
            ExecutionMode.ContainerSandbox,
            failToPassOnly: !verifyPassToPass && instance.FailToPass.Count > 0,
            cancellationToken).ConfigureAwait(false);

        var preFixError = ValidatePreFixFailure(instance, baseResult, "Pre-flight", "BaseCommit");
        if (preFixError != null)
        {
            return (false, null, preFixError);
        }

        if (verifyPassToPass && baseResult.ParsedOutcomeCount > 0)
        {
            var passToPassError = ValidatePreFixPassToPass(instance, baseResult, "Pre-flight", "BaseCommit without GoldPatch");
            if (passToPassError != null)
            {
                return (false, null, passToPassError);
            }
        }

        var goldResult = await _verifier.RunImplementationTestsAsync(
            instance,
            workspace,
            patchToApply: instance.GoldPatch,
            ExecutionMode.ContainerSandbox,
            failToPassOnly: false,
            cancellationToken).ConfigureAwait(false);

        if (!goldResult.Passed)
        {
            return (false, null, $"GoldPatch failed verification on BaseCommit + TestPatch: {FormatFailedTestReason(goldResult)}");
        }

        return (
            true,
            $"Base failed FailToPass; GoldPatch passed {goldResult.FailToPassPassed}/{goldResult.FailToPassTotal} FailToPass and {goldResult.PassToPassPassed}/{goldResult.PassToPassTotal} PassToPass.",
            null);
    }

    private async Task<(bool Passed, string? Summary, string? Error)> ValidateCodeReviewAsync(
        BenchmarkInstance instance,
        BenchmarkWorkspaceHandle workspace,
        bool verifyWithTests,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspace.ReviewDiff))
        {
            return (false, null, $"CodeReview instance '{instance.InstanceId}' produced an empty ReviewDiff after applying CandidatePatch.");
        }

        if (!BenchmarkDatasetLoader.TryParseCodeReviewVerdict(instance.ExpectedVerdict, out var expectedVerdict))
        {
            return (false, null, $"Invalid ExpectedVerdict '{instance.ExpectedVerdict}' for CodeReview instance '{instance.InstanceId}'.");
        }

        bool hasTestPatch = !string.IsNullOrWhiteSpace(instance.TestPatch);
        bool hasTestAssertions = hasTestPatch || instance.FailToPass.Count > 0 || instance.PassToPass.Count > 0;

        if (!verifyWithTests)
        {
            if (hasTestPatch)
            {
                var candidateTestPatchCheck = await TryApplyPatchSequenceAsync(
                    workspace.WorkspacePath,
                    workspace.BaseCommit,
                    [instance.CandidatePatch, instance.TestPatch],
                    $"CodeReview TestPatch failed to apply cleanly on CandidatePatch for '{instance.InstanceId}'",
                    cancellationToken).ConfigureAwait(false);
                if (!candidateTestPatchCheck.Passed)
                {
                    return (false, null, candidateTestPatchCheck.Error);
                }
            }

            if (expectedVerdict == CodeReviewVerdict.MinorFix && !string.IsNullOrWhiteSpace(instance.GoldPatch))
            {
                var goldTestPatchCheck = await TryApplyPatchSequenceAsync(
                    workspace.WorkspacePath,
                    workspace.BaseCommit,
                    [instance.GoldPatch, instance.TestPatch],
                    $"CodeReview MinorFix reference GoldPatch/TestPatch failed to apply cleanly for '{instance.InstanceId}'",
                    cancellationToken).ConfigureAwait(false);
                if (!goldTestPatchCheck.Passed)
                {
                    return (false, null, goldTestPatchCheck.Error);
                }
            }

            return (true, "CandidatePatch applied cleanly to BaseCommit with valid diff.", null);
        }

        if (!hasTestAssertions)
        {
            return (true, "CandidatePatch applied cleanly to BaseCommit with valid diff.", null);
        }

        if (expectedVerdict == CodeReviewVerdict.Approve)
        {
            var candidateTestResult = await _verifier.RunImplementationTestsAsync(
                instance,
                workspace,
                patchToApply: instance.CandidatePatch,
                ExecutionMode.ContainerSandbox,
                failToPassOnly: false,
                cancellationToken).ConfigureAwait(false);

            if (!candidateTestResult.Passed)
            {
                return (false, null, $"CodeReview Approve fixture tests failed: {FormatFailedTestReason(candidateTestResult)}");
            }

            return (true, "CandidatePatch applied cleanly and Approve tests passed.", null);
        }

        if (expectedVerdict is CodeReviewVerdict.MinorFix or CodeReviewVerdict.RequestChanges)
        {
            bool verifyPassToPass = expectedVerdict == CodeReviewVerdict.MinorFix && instance.PassToPass.Count > 0;
            var candidateTestResult = await _verifier.RunImplementationTestsAsync(
                instance,
                workspace,
                patchToApply: instance.CandidatePatch,
                ExecutionMode.ContainerSandbox,
                failToPassOnly: !verifyPassToPass && instance.FailToPass.Count > 0,
                cancellationToken).ConfigureAwait(false);

            var preFixError = ValidatePreFixFailure(instance, candidateTestResult, $"Pre-flight {expectedVerdict}", "CandidatePatch");
            if (preFixError != null)
            {
                return (false, null, preFixError);
            }

            if (verifyPassToPass)
            {
                var passToPassError = ValidatePreFixPassToPass(instance, candidateTestResult, $"Pre-flight {expectedVerdict}", "CandidatePatch");
                if (passToPassError != null)
                {
                    return (false, null, passToPassError);
                }
            }

            if (expectedVerdict == CodeReviewVerdict.MinorFix && !string.IsNullOrWhiteSpace(instance.GoldPatch))
            {
                var goldTestResult = await _verifier.RunImplementationTestsAsync(
                    instance,
                    workspace,
                    patchToApply: instance.GoldPatch,
                    ExecutionMode.ContainerSandbox,
                    failToPassOnly: false,
                    cancellationToken).ConfigureAwait(false);

                if (!goldTestResult.Passed)
                {
                    return (false, null, $"CodeReview MinorFix reference GoldPatch tests failed: {FormatFailedTestReason(goldTestResult)}");
                }

                return (
                    true,
                    $"CandidatePatch failed FailToPass; MinorFix reference GoldPatch passed {goldTestResult.FailToPassPassed}/{goldTestResult.FailToPassTotal} FailToPass and {goldTestResult.PassToPassPassed}/{goldTestResult.PassToPassTotal} PassToPass.",
                    null);
            }

            return (true, $"CandidatePatch failed {expectedVerdict} test assertions as expected.", null);
        }

        return (true, "CandidatePatch applied cleanly to BaseCommit with valid diff.", null);
    }

    private async Task<(bool Passed, string? Error)> TryApplyPatchSequenceAsync(
        string workspacePath,
        string baseCommit,
        IReadOnlyList<string?> patches,
        string failureContext,
        CancellationToken cancellationToken)
    {
        await _workspaceManager.ResetToBaseAsync(workspacePath, baseCommit, cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var patch in patches)
            {
                if (!string.IsNullOrWhiteSpace(patch))
                {
                    await _workspaceManager.ApplyPatchAsync(workspacePath, patch, cancellationToken).ConfigureAwait(false);
                }
            }

            return (true, null);
        }
        catch (BenchmarkWorkspaceException ex)
        {
            return (false, $"{failureContext}: {ex.Message}");
        }
    }

    private static string? ValidatePreFixFailure(
        BenchmarkInstance instance,
        BenchmarkVerificationResult preFixResult,
        string prefix,
        string targetLabel)
    {
        if (preFixResult.IsInfrastructureError)
        {
            return $"{prefix} {targetLabel} verification hit an infrastructure error: {preFixResult.ErrorMessage ?? "MSBuild child-node crash"}";
        }

        if (preFixResult.IsPatchApplicationError)
        {
            return $"{prefix} {targetLabel} patch application failed: {preFixResult.ErrorMessage ?? "Patch failed to apply cleanly."}";
        }

        var withoutGoldSuffix = string.IsNullOrWhiteSpace(instance.GoldPatch) ? string.Empty : " without GoldPatch";
        if (instance.FailToPass.Count > 0)
        {
            if (preFixResult.FailToPassPassed > 0 || preFixResult.Passed)
            {
                var failedSet = preFixResult.FailedTests.ToHashSet(StringComparer.Ordinal);
                var passedBeforeFix = instance.FailToPass
                    .Where(t => !failedSet.Contains(t))
                    .ToList();
                var passedDetail = passedBeforeFix.Count > 0
                    ? $" Passing test(s): {string.Join(", ", passedBeforeFix)}"
                    : string.Empty;
                return $"{prefix} FailToPass invariant violated: {preFixResult.FailToPassPassed}/{preFixResult.FailToPassTotal} FailToPass test(s) already pass on {targetLabel}{withoutGoldSuffix}.{passedDetail}";
            }

            return null;
        }

        return preFixResult.Passed
            ? $"{prefix} invariant violated: test suite already passed on {targetLabel}{withoutGoldSuffix}."
            : null;
    }

    private static string? ValidatePreFixPassToPass(
        BenchmarkInstance instance,
        BenchmarkVerificationResult preFixResult,
        string prefix,
        string targetLabel)
    {
        if (preFixResult.PassToPassPassed >= instance.PassToPass.Count)
        {
            return null;
        }

        var failedSet = preFixResult.FailedTests.ToHashSet(StringComparer.Ordinal);
        var failingPassToPass = instance.PassToPass
            .Where(failedSet.Contains)
            .ToList();
        var failingDetail = failingPassToPass.Count > 0
            ? $" Failing PassToPass test(s): {string.Join(", ", failingPassToPass)}"
            : string.Empty;
        return $"{prefix} PassToPass invariant violated: {preFixResult.PassToPassPassed}/{instance.PassToPass.Count} PassToPass test(s) passed on {targetLabel}.{failingDetail}";
    }

    private static string FormatFailedTestReason(BenchmarkVerificationResult result) =>
        string.IsNullOrWhiteSpace(result.ErrorMessage)
            ? $"Failed tests: {string.Join(", ", result.FailedTests)}"
            : result.ErrorMessage;

    private async Task<(bool Passed, string? Summary, string? Error)> ValidateTaskReviewAsync(
        BenchmarkInstance instance,
        BenchmarkWorkspaceHandle workspace,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspace.TaskMarkdownPath))
        {
            return (false, null, $"TaskReview instance '{instance.InstanceId}' did not materialize TaskMarkdownPath.");
        }

        var normalizedTaskPath = workspace.TaskMarkdownPath.Replace('\\', '/');
        if (!normalizedTaskPath.StartsWith(BenchmarkPaths.DocsTasksPrefix, StringComparison.OrdinalIgnoreCase) ||
            normalizedTaskPath.Split('/').Any(seg => seg == ".."))
        {
            return (false, null, $"TaskReview markdown path '{workspace.TaskMarkdownPath}' must reside under '{BenchmarkPaths.DocsTasksPrefix}'.");
        }

        var fullTaskPath = Path.Combine(
            workspace.WorkspacePath,
            normalizedTaskPath.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(fullTaskPath))
        {
            return (false, null, $"TaskReview markdown file '{workspace.TaskMarkdownPath}' was not created in workspace.");
        }

        var content = await File.ReadAllTextAsync(fullTaskPath, cancellationToken).ConfigureAwait(false);
        var (frontmatter, body) = BenchmarkVerifier.ParseTaskMarkdown(content, _logger);

        if (frontmatter == null)
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' has missing or invalid YAML frontmatter.");
        }

        if (!frontmatter.Id.HasValue || frontmatter.Id.Value <= 0)
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' frontmatter is missing a valid positive 'id'.");
        }

        if (string.IsNullOrWhiteSpace(frontmatter.Title))
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' frontmatter is missing 'title'.");
        }

        if (string.IsNullOrWhiteSpace(frontmatter.Status))
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' frontmatter is missing 'status'.");
        }

        if (!string.IsNullOrWhiteSpace(frontmatter.Difficulty) &&
            !Enum.TryParse<TaskDifficulty>(frontmatter.Difficulty.Trim(), ignoreCase: true, out _))
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' has invalid frontmatter difficulty '{frontmatter.Difficulty}'.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return (false, null, $"TaskReview markdown '{workspace.TaskMarkdownPath}' has an empty specification body.");
        }

        return (true, $"Valid BaseCommit checkout and task markdown frontmatter at '{workspace.TaskMarkdownPath}'.", null);
    }

    private static IReadOnlyList<string> CollectHygieneWarnings(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category)
    {
        var warnings = new List<string>();

        if (ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(instance.ProblemStatement))
        {
            warnings.Add("problem_statement contains verbatim duplicated text.");
        }

        var imageCount = ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(instance.ProblemStatement);
        if (imageCount > 0)
        {
            warnings.Add($"problem_statement references {imageCount} external image URL(s) (unresolvable offline / invisible to non-vision models).");
        }

        if (category == BenchmarkProblemCategory.Implementation && instance.PassToPass.Count == 0)
        {
            warnings.Add("Implementation instance has zero pass_to_pass regression tests.");
        }

        return warnings.Count == 0 ? Array.Empty<string>() : warnings;
    }
}
