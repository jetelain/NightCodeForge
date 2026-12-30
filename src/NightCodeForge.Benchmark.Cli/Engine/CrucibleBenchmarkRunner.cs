using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using Pmad.AI.Tools;

namespace NightCodeForge.Benchmark.Cli.Engine;

/// <summary>
/// Stateless, single-shot Crucible benchmark runner executing model candidates across Implementation,
/// Code Review, and ForgeTask Review datasets using leak-free workspaces, in-memory conversation state,
/// live tool telemetry, and deterministic/judge verification.
/// </summary>
public sealed partial class CrucibleBenchmarkRunner : ICrucibleBenchmarkRunner
{
    private const int MaxInlineReviewDiffChars = 32_000;
    private const int MaxTaskTitleLength = 80;
    private const string PreloadStageId = "benchmark-preload";
    private const int OllamaIndefiniteKeepAliveSeconds = -1;
    private const int MaxPersistedAuditTextChars = 4_000;
    private const int MaxPersistedPendingQuestions = 20;
    private const int MaxPersistedQuestionFieldChars = 1_000;

    internal sealed record EffectiveRunMetrics(
        long PromptTokens,
        long CompletionTokens,
        long TotalTokens,
        double TokensPerSecond,
        long? CachedInputTokens,
        double? InputTokensPerSecond);

    [GeneratedRegex(@"\bcsnav\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CsNavInvocationRegex();

    [GeneratedRegex(@"\bcodecondenser\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeCondenserInvocationRegex();

    [GeneratedRegex(@"^/workspace/task-\d+(?:/(?<rel>.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskWorktreeVirtualPathRegex();

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: true) }
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly IBenchmarkDatasetLoader _datasetLoader;
    private readonly IBenchmarkWorkspaceManager _workspaceManager;
    private readonly IHarnessRegistry _harnessRegistry;
    private readonly IBenchmarkVerifier _verifier;
    private readonly IBenchmarkProvenanceProvider _provenanceProvider;
    private readonly IExecutionEnvironmentProvider _envProvider;
    private readonly IBenchmarkToolchainPreflightValidator _toolchainPreflightValidator;
    private readonly ILlmModelPreloadService _modelPreloadService;
    private readonly IBenchmarkDependencyPrewarmer _dependencyPrewarmer;
    private readonly ILogger<CrucibleBenchmarkRunner> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _predictionFileLocks = new(StringComparer.OrdinalIgnoreCase);

    public CrucibleBenchmarkRunner(
        IBenchmarkDatasetLoader datasetLoader,
        IBenchmarkWorkspaceManager workspaceManager,
        IHarnessRegistry harnessRegistry,
        IBenchmarkVerifier verifier,
        IBenchmarkProvenanceProvider provenanceProvider,
        IExecutionEnvironmentProvider envProvider,
        IBenchmarkToolchainPreflightValidator toolchainPreflightValidator,
        ILlmModelPreloadService modelPreloadService,
        IBenchmarkDependencyPrewarmer dependencyPrewarmer,
        ILogger<CrucibleBenchmarkRunner> logger)
    {
        _datasetLoader = datasetLoader ?? throw new ArgumentNullException(nameof(datasetLoader));
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _harnessRegistry = harnessRegistry ?? throw new ArgumentNullException(nameof(harnessRegistry));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _provenanceProvider = provenanceProvider ?? throw new ArgumentNullException(nameof(provenanceProvider));
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
        _toolchainPreflightValidator = toolchainPreflightValidator ?? throw new ArgumentNullException(nameof(toolchainPreflightValidator));
        _modelPreloadService = modelPreloadService ?? throw new ArgumentNullException(nameof(modelPreloadService));
        _dependencyPrewarmer = dependencyPrewarmer ?? throw new ArgumentNullException(nameof(dependencyPrewarmer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<BenchmarkRunReport> RunAsync(
        BenchmarkRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SuiteName))
        {
            throw new BenchmarkException("BenchmarkRunRequest.SuiteName cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new BenchmarkException("BenchmarkRunRequest.OutputDirectory cannot be empty.");
        }
        if (request.Candidates == null || request.Candidates.Count == 0)
        {
            throw new BenchmarkException("BenchmarkRunRequest.Candidates must contain at least one model candidate.");
        }
        if (request.MaxInstances is <= 0)
        {
            throw new BenchmarkException("BenchmarkRunRequest.MaxInstances must be greater than zero when specified.");
        }
        if (request.Concurrency <= 0)
        {
            throw new BenchmarkException("BenchmarkRunRequest.Concurrency must be greater than zero.");
        }

        var candidateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in request.Candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.CandidateId))
            {
                throw new BenchmarkException("BenchmarkModelCandidate.CandidateId cannot be empty.");
            }
            if (string.IsNullOrWhiteSpace(candidate.ModelName))
            {
                throw new BenchmarkException($"BenchmarkModelCandidate '{candidate.CandidateId}' must specify a non-empty ModelName.");
            }
            if (!candidateIds.Add(candidate.CandidateId.Trim()))
            {
                throw new BenchmarkException($"Duplicate CandidateId '{candidate.CandidateId}' in BenchmarkRunRequest.Candidates.");
            }
        }

        var allInstances = await _datasetLoader.LoadAsync(
            request.DatasetPath,
            request.CategoryOverride,
            request.ManifestPath,
            msg =>
            {
                _logger.LogInformation("{Diagnostic}", msg);
                request.ProgressCallback?.Invoke(msg);
            },
            cancellationToken).ConfigureAwait(false);

        IEnumerable<BenchmarkInstance> filtered = allInstances;
        if (request.InstanceIdFilter is { Count: > 0 })
        {
            var idSet = request.InstanceIdFilter
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            filtered = filtered.Where(i => idSet.Contains(i.InstanceId));
        }

        if (request.MaxInstances is > 0)
        {
            filtered = filtered.Take(request.MaxInstances.Value);
        }

        var selectedInstances = filtered.ToList();
        if (selectedInstances.Count == 0)
        {
            throw new BenchmarkDatasetException("No dataset instances matched the requested filters.", request.DatasetPath);
        }

        Directory.CreateDirectory(request.OutputDirectory);

        var existingResults = await LoadResumedResultsAsync(request.ResumeFromDir, cancellationToken).ConfigureAwait(false);
        var resumedByKey = new Dictionary<(string CandidateId, string InstanceId), BenchmarkInstanceResult>(CandidateInstanceKeyComparer.Instance);
        foreach (var existing in existingResults)
        {
            if (existing.Outcome is BenchmarkInstanceOutcome.Passed or BenchmarkInstanceOutcome.Failed)
            {
                resumedByKey[(existing.CandidateId, existing.InstanceId)] = existing;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ResumeFromDir) &&
            !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.ResumeFromDir)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.OutputDirectory)),
                StringComparison.OrdinalIgnoreCase))
        {
            foreach (var resumed in resumedByKey.Values)
            {
                if (resumed.Category == BenchmarkProblemCategory.Implementation ||
                    (resumed.Category == BenchmarkProblemCategory.CodeReview && !string.IsNullOrWhiteSpace(resumed.ModelPatch)))
                {
                    await AppendPredictionAsync(
                        request.OutputDirectory,
                        BenchmarkWorkspaceManager.SanitizePathSegment(resumed.CandidateId),
                        resumed.InstanceId,
                        resumed.ModelName,
                        resumed.ModelPatch ?? string.Empty,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var primaryCandidate = request.Candidates[0];
        var provenance = await _provenanceProvider.CaptureAsync(
            request.ProviderType,
            request.Endpoint,
            primaryCandidate.EnableStackSkills,
            primaryCandidate.OptimizationFlags?.Clone() ?? new LocalOptimizationFlags(),
            request.ExecutionMode,
            cancellationToken).ConfigureAwait(false);

        var crucibleHarness = _harnessRegistry.GetHarness(StandardHarnessIds.Crucible);

        var collectedResults = new ConcurrentBag<BenchmarkInstanceResult>(resumedByKey.Values);

        var reportPath = Path.Combine(request.OutputDirectory, BenchmarkPaths.ResultsFileName);
        using var reportWriteLock = new SemaphoreSlim(1, 1);

        int maxConcurrency = Math.Max(1, request.Concurrency);
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        foreach (var candidate in request.Candidates)
        {
            var candidateInstances = new List<BenchmarkInstance>();
            foreach (var instance in selectedInstances)
            {
                if (resumedByKey.ContainsKey((candidate.CandidateId, instance.InstanceId)))
                {
                    request.ProgressCallback?.Invoke($"[SKIP] {candidate.CandidateId} | {instance.InstanceId} (already completed in resume set)");
                    continue;
                }

                candidateInstances.Add(instance);
            }

            if (candidateInstances.Count == 0)
            {
                continue;
            }

            await PreloadCandidateModelAsync(candidate, request, cancellationToken).ConfigureAwait(false);

            var tasks = candidateInstances.Select(async instance =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var result = await RunSingleEvaluationAsync(
                        crucibleHarness,
                        candidate,
                        instance,
                        request,
                        cancellationToken).ConfigureAwait(false);
                    collectedResults.Add(result);
                    await PersistReportSnapshotAsync(
                        reportPath,
                        request,
                        provenance,
                        collectedResults,
                        reportWriteLock,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        return await PersistReportSnapshotAsync(
            reportPath,
            request,
            provenance,
            collectedResults,
            reportWriteLock,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task PreloadCandidateModelAsync(
        BenchmarkModelCandidate candidate,
        BenchmarkRunRequest request,
        CancellationToken cancellationToken)
    {
        if (candidate.OptimizationFlags is { JitModelPreload: false })
        {
            return;
        }

        var preloadOptions = new ModelPreloadOptions(
            KeepAliveSeconds: request.ProviderType == LlmProviderType.Ollama ? OllamaIndefiniteKeepAliveSeconds : null,
            ContextIntentTokens: candidate.ContextWindowTokens is > 0 ? candidate.ContextWindowTokens : null,
            Target: candidate.RoutingTarget != OllamaRoutingTarget.Auto ? candidate.RoutingTarget.ToString() : null,
            StageId: PreloadStageId);

        request.ProgressCallback?.Invoke($"[PRELOAD] {candidate.EffectiveDisplayName} ({candidate.ModelName})...");

        ModelPreloadResult preloadResult;
        try
        {
            preloadResult = await _modelPreloadService
                .PreloadModelAsync(candidate.ModelName, preloadOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationsPausedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model preload threw an unexpected exception for '{ModelName}'; continuing with lazy load.", candidate.ModelName);
            request.ProgressCallback?.Invoke($"[PRELOAD] Warning: {candidate.ModelName} preload failed ({ex.Message}); continuing with lazy load.");
            return;
        }

        if (preloadResult.Success)
        {
            var targetText = string.IsNullOrWhiteSpace(preloadResult.SelectedTarget) ? "default" : preloadResult.SelectedTarget;
            var detailText = preloadResult.PreloadDurationMs.HasValue
                ? $"{targetText}, {preloadResult.PreloadDurationMs.Value.ToString("N0", CultureInfo.InvariantCulture)} ms"
                : targetText;
            request.ProgressCallback?.Invoke($"[PRELOAD] Ready: {candidate.ModelName} ({detailText})");
        }
        else
        {
            var reasonText = string.IsNullOrWhiteSpace(preloadResult.Reason) ? "unknown" : preloadResult.Reason;
            _logger.LogWarning("Model preload did not succeed for '{ModelName}': {Reason}", candidate.ModelName, reasonText);
            request.ProgressCallback?.Invoke($"[PRELOAD] Warning: {candidate.ModelName} preload did not succeed ({reasonText}); continuing with lazy load.");
        }
    }

    private static async Task<BenchmarkRunReport> PersistReportSnapshotAsync(
        string reportPath,
        BenchmarkRunRequest request,
        BenchmarkRunProvenance provenance,
        IEnumerable<BenchmarkInstanceResult> collectedResults,
        SemaphoreSlim writeLock,
        CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var orderedResults = collectedResults
                .OrderBy(r => r.CandidateId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.InstanceId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var report = BenchmarkSummaryAggregator.BuildReport(
                request.SuiteName,
                request.DatasetPath,
                provenance,
                request.Candidates,
                orderedResults);

            var reportJson = JsonSerializer.Serialize(report, ReportJsonOptions);
            var directory = Path.GetDirectoryName(reportPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{reportPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(tempPath, reportJson, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, reportPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException)
                {
                    // Justification: best-effort cleanup of failed temp report snapshot before rethrowing primary write error.
                }
                throw;
            }

            return report;
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task<BenchmarkInstanceResult> RunSingleEvaluationAsync(
        IAgentHarness crucibleHarness,
        BenchmarkModelCandidate candidate,
        BenchmarkInstance instance,
        BenchmarkRunRequest request,
        CancellationToken cancellationToken)
    {
        var category = instance.ResolveEffectiveCategory(request.CategoryOverride);
        var policy = BenchmarkStagePolicyResolver.Resolve(category, candidate.EnableStackSkills);
        var candidateSlug = BenchmarkWorkspaceManager.SanitizePathSegment(candidate.CandidateId);
        var instanceSlug = BenchmarkWorkspaceManager.SanitizePathSegment(instance.InstanceId);
        var containerName = $"ncf-bench-{Guid.NewGuid():N}"[..28];

        request.ProgressCallback?.Invoke($"[START] {candidate.EffectiveDisplayName} | {instance.InstanceId} ({category}/{instance.Language})");

        BenchmarkWorkspaceHandle? workspace = null;
        SandboxScopeDescriptor? scope = null;
        var dispatchTelemetry = new LenientDispatchTelemetry();
        var transcriptPath = Path.Combine(
            request.OutputDirectory,
            BenchmarkPaths.TranscriptsSubdir,
            candidateSlug,
            $"{instanceSlug}.md");
        var capture = new InMemoryConversationCapture(transcriptPath);
        AgentRunResult? runResult = null;
        string? modelPatch = null;
        IReadOnlyList<string> revertedOutOfScopeEdits = Array.Empty<string>();
        IReadOnlyCollection<string> targetPackages = BenchmarkAntiCheatAuditor.ResolveTargetPackages(instance.Repo, workspacePath: null);
        var stopwatch = Stopwatch.StartNew();
        var prewarmStopwatch = new Stopwatch();
        var agentStopwatch = new Stopwatch();
        var verificationStopwatch = new Stopwatch();

        try
        {
            var preflightError = await _toolchainPreflightValidator
                .ValidateAsync(instance, category, request.ExecutionMode, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(preflightError))
            {
                stopwatch.Stop();
                var preflightResult = BuildAbnormalResult(
                    instance,
                    candidate,
                    category,
                    BenchmarkInstanceOutcome.Error,
                    stopwatch.ElapsedMilliseconds,
                    prewarmStopwatch.ElapsedMilliseconds,
                    agentStopwatch.ElapsedMilliseconds,
                    verificationStopwatch.ElapsedMilliseconds,
                    capture,
                    new AgentRunMetrics(),
                    new ToolCallTelemetryBreakdown(),
                    preflightError,
                    modelPatch: null);
                request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {preflightResult.ErrorMessage}");
                return preflightResult;
            }

            workspace = await _workspaceManager.ProvisionAsync(instance, category, cancellationToken: cancellationToken).ConfigureAwait(false);
            workspace = workspace with { ContainerName = containerName };
            targetPackages = BenchmarkAntiCheatAuditor.ResolveTargetPackages(instance.Repo, workspace.WorkspacePath);

            var ephemeralWorkspace = new Workspace
            {
                Id = 0,
                Name = instance.Repo,
                RepositoryPath = workspace.WorkspacePath,
                DefaultBaseBranch = workspace.BaseBranch,
                ExecutionMode = request.ExecutionMode,
                ContainerImage = instance.CustomContainerImage,
                ContainerName = containerName
            };
            BenchmarkStagePolicyResolver.ConfigureWorkspaceSkills(ephemeralWorkspace, candidate.EnableStackSkills, instance.Language);

            var (resolvedTaskId, taskTitle) = ResolveEphemeralTaskMetadata(instance, category, workspace, _logger);
            int effectiveTaskId = ResolveEffectiveBenchmarkTaskId(resolvedTaskId);
            string taskVirtualRoot = BuildTaskContainerWorkingDirectory(effectiveTaskId);

            BenchmarkPrewarmResult prewarmResult;
            prewarmStopwatch.Start();
            try
            {
                prewarmResult = await _dependencyPrewarmer
                    .PrewarmAsync(instance, workspace.WorkspacePath, taskVirtualRoot, request.ExecutionMode, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                prewarmStopwatch.Stop();
            }

            if (!prewarmResult.Succeeded)
            {
                stopwatch.Stop();
                var prewarmError = string.IsNullOrWhiteSpace(prewarmResult.ErrorMessage)
                    ? $"Dependency pre-warm failed for '{instance.InstanceId}'."
                    : prewarmResult.ErrorMessage;
                if (!string.IsNullOrWhiteSpace(prewarmResult.DiagnosticOutput))
                {
                    prewarmError = $"{prewarmError}\n{prewarmResult.DiagnosticOutput}";
                }

                var prewarmFailureResult = BuildAbnormalResult(
                    instance,
                    candidate,
                    category,
                    BenchmarkInstanceOutcome.Error,
                    stopwatch.ElapsedMilliseconds,
                    prewarmStopwatch.ElapsedMilliseconds,
                    agentStopwatch.ElapsedMilliseconds,
                    verificationStopwatch.ElapsedMilliseconds,
                    capture,
                    new AgentRunMetrics(),
                    new ToolCallTelemetryBreakdown(),
                    prewarmError,
                    modelPatch: null);
                request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {prewarmFailureResult.ErrorMessage}");
                return prewarmFailureResult;
            }

            var ephemeralTask = new ForgeTask
            {
                Id = effectiveTaskId,
                WorkspaceId = 0,
                Title = taskTitle,
                Description = BuildTaskDescription(instance, category, request.IncludeHints, workspace),
                Status = TaskOverallStatus.Open,
                CurrentStageId = policy.StageId,
                BaseBranch = workspace.BaseBranch,
                FeatureBranch = workspace.FeatureBranch ?? string.Empty
            };

            var profile = new AgentProfile
            {
                Id = $"bench-{candidateSlug}-{policy.StageId}",
                Name = $"Benchmark ({candidate.EffectiveDisplayName})",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = candidate.ModelName,
                ThinkingEffort = candidate.ThinkingEffort,
                ContextWindowTokens = candidate.ContextWindowTokens,
                Temperature = candidate.Temperature,
                MaxTurns = candidate.MaxTurns,
                OptimizationFlags = candidate.OptimizationFlags?.Clone(),
                PermittedTools = policy.PermittedTools,
                Mode = policy.RequiredMode,
                SecurityTier = SandboxSecurityTier.Standard,
                RoutingTarget = candidate.RoutingTarget
            };

            scope = BuildExecutionScope(
                workspace.WorkspacePath,
                instance.CustomContainerImage,
                request.ExecutionMode,
                containerName,
                candidate.EnableStackSkills,
                instance.Language,
                category,
                effectiveTaskId,
                prewarmResult.ExtraPathDirectories,
                _dependencyPrewarmer.ResolveCacheOverrides());

            var projectConfig = BenchmarkStagePolicyResolver.BuildProjectConfig(instance, workspace.WorkspacePath, request.ExecutionMode);

            var sessionContext = new AgentSessionContext
            {
                ForgeTask = ephemeralTask,
                Workspace = ephemeralWorkspace,
                SandboxScope = scope,
                Profile = profile,
                OptimizationFlags = candidate.OptimizationFlags?.Clone(),
                StageId = policy.StageId,
                StageDirective = policy.StageDirective,
                RequiredMode = policy.RequiredMode,
                BootstrapPrompt = BuildBootstrapPrompt(category, workspace, instance.Language, instance.PipConstraints),
                WorkspacePath = workspace.WorkspacePath,
                ProjectConfig = projectConfig,
                TaskMarkdownPath = workspace.TaskMarkdownPath,
                ReviewDiffStat = workspace.ReviewDiffStat
            };

            bool timedOut = false;

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, candidate.InstanceTimeoutSeconds)));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            agentStopwatch.Start();
            try
            {
                using var _ = CrucibleDispatchTelemetryScope.Begin(dispatchTelemetry);
                using var __ = InMemoryCrucibleConversationCoordinator.BeginCapture(capture);
                using var ___ = Verification.DotNetGlobalJsonResilienceScope.Apply(workspace.WorkspacePath, instance.Language, _logger);
                runResult = await crucibleHarness.RunStageAsync(sessionContext, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                runResult = AgentRunResult.Cancelled(
                    $"Benchmark instance timed out after {candidate.InstanceTimeoutSeconds}s.",
                    new AgentRunMetrics());
            }
            finally
            {
                agentStopwatch.Stop();
            }

            if (capture.ConversationState != null)
            {
                await capture.ConversationState.DrainAsync().ConfigureAwait(false);
            }

            if (!timedOut && runResult.Status is AgentRunStatus.Cancelled or AgentRunStatus.Interrupted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (timeoutCts.IsCancellationRequested)
                {
                    timedOut = true;
                }
                else
                {
                    stopwatch.Stop();
                    var abnormalBreakdown = BuildTelemetryBreakdown(capture.TurnSink.Turns, dispatchTelemetry.CreateSnapshot(), targetPackages, workspaceVirtualRoot: scope.DefaultWorkingDirectory);
                    var abnormalResult = BuildAbnormalResult(
                        instance,
                        candidate,
                        category,
                        BenchmarkInstanceOutcome.Error,
                        stopwatch.ElapsedMilliseconds,
                        prewarmStopwatch.ElapsedMilliseconds,
                        agentStopwatch.ElapsedMilliseconds,
                        verificationStopwatch.ElapsedMilliseconds,
                        capture,
                        runResult,
                        abnormalBreakdown,
                        runResult.Error ?? $"Agent execution ended unexpectedly with status '{runResult.Status}'.");
                    request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {abnormalResult.ErrorMessage}");
                    return abnormalResult;
                }
            }

            if (timedOut)
            {
                stopwatch.Stop();
                var timeoutBreakdown = BuildTelemetryBreakdown(capture.TurnSink.Turns, dispatchTelemetry.CreateSnapshot(), targetPackages, workspaceVirtualRoot: scope.DefaultWorkingDirectory);
                var timeoutResult = BuildAbnormalResult(
                    instance,
                    candidate,
                    category,
                    BenchmarkInstanceOutcome.Timeout,
                    stopwatch.ElapsedMilliseconds,
                    prewarmStopwatch.ElapsedMilliseconds,
                    agentStopwatch.ElapsedMilliseconds,
                    verificationStopwatch.ElapsedMilliseconds,
                    capture,
                    runResult,
                    timeoutBreakdown,
                    runResult.Error ?? $"Benchmark instance timed out after {candidate.InstanceTimeoutSeconds}s.");
                request.ProgressCallback?.Invoke($"[TIMEOUT] {candidate.CandidateId} | {instance.InstanceId}");
                return timeoutResult;
            }

            if (runResult.Status == AgentRunStatus.Failed)
            {
                stopwatch.Stop();
                var failedBreakdown = BuildTelemetryBreakdown(capture.TurnSink.Turns, dispatchTelemetry.CreateSnapshot(), targetPackages, workspaceVirtualRoot: scope.DefaultWorkingDirectory);
                var errorResult = BuildAbnormalResult(
                    instance,
                    candidate,
                    category,
                    BenchmarkInstanceOutcome.Error,
                    stopwatch.ElapsedMilliseconds,
                    prewarmStopwatch.ElapsedMilliseconds,
                    agentStopwatch.ElapsedMilliseconds,
                    verificationStopwatch.ElapsedMilliseconds,
                    capture,
                    runResult,
                    failedBreakdown,
                    runResult.Error ?? "Agent execution failed.");
                request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {errorResult.ErrorMessage}");
                return errorResult;
            }

            string? updatedTaskMarkdown = null;
            IReadOnlyList<string> modifiedOutsideDocsTasks = Array.Empty<string>();

            if (category == BenchmarkProblemCategory.Implementation)
            {
                modelPatch = await _workspaceManager.ExtractPatchAsync(workspace.WorkspacePath, workspace.BaseCommit, cancellationToken).ConfigureAwait(false);
            }
            else if (category == BenchmarkProblemCategory.CodeReview)
            {
                modelPatch = await _workspaceManager.ExtractPatchAsync(workspace.WorkspacePath, workspace.CandidateCommit ?? "HEAD", cancellationToken).ConfigureAwait(false);
            }
            else if (category == BenchmarkProblemCategory.TaskReview)
            {
                if (!string.IsNullOrWhiteSpace(workspace.TaskMarkdownPath))
                {
                    var fullTaskPath = Path.Combine(
                        workspace.WorkspacePath,
                        workspace.TaskMarkdownPath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(fullTaskPath))
                    {
                        updatedTaskMarkdown = await File.ReadAllTextAsync(fullTaskPath, cancellationToken).ConfigureAwait(false);
                    }
                }

                var modified = await _workspaceManager.GetModifiedFilesAsync(workspace.WorkspacePath, workspace.BaseCommit, cancellationToken).ConfigureAwait(false);
                modifiedOutsideDocsTasks = modified
                    .Where(path => !path.Replace('\\', '/').StartsWith(BenchmarkPaths.DocsTasksPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var candidateMutationPaths = ExtractOutOfScopeTaskReviewMutationPaths(
                    capture.TurnSink.Turns,
                    workspace.WorkspacePath,
                    scope.DefaultWorkingDirectory);
                revertedOutOfScopeEdits = FilterRevertedOutOfScopeMutationPaths(candidateMutationPaths, modifiedOutsideDocsTasks);
                if (revertedOutOfScopeEdits.Count > 0)
                {
                    _logger.LogWarning(
                        "TaskReview evaluation '{InstanceId}' had mid-run edit/write/bash mutation(s) outside docs/tasks/ that were reverted before completion: {Paths}",
                        instance.InstanceId,
                        string.Join(", ", revertedOutOfScopeEdits));
                }
            }

            var preVerifyMetrics = ResolveEffectiveMetrics(
                runResult.Metrics,
                capture.CapturedMetrics,
                agentStopwatch.ElapsedMilliseconds);
            var telemetry = BuildTelemetryBreakdown(
                capture.TurnSink.Turns,
                dispatchTelemetry.CreateSnapshot(),
                targetPackages,
                revertedOutOfScopeEdits,
                scope.DefaultWorkingDirectory);

            if (IsZeroTokenEmptyCompletion(
                    preVerifyMetrics.PromptTokens,
                    preVerifyMetrics.CompletionTokens,
                    preVerifyMetrics.TotalTokens,
                    telemetry,
                    runResult,
                    capture.TurnSink.Turns,
                    modelPatch,
                    workspace.TaskMarkdownInitialContent,
                    updatedTaskMarkdown))
            {
                stopwatch.Stop();
                _logger.LogWarning(
                    "Stage completed with zero model token usage and no substantive tool calls or assistant output for '{CandidateId}' on '{InstanceId}'; classifying as Error for --resume retryability.",
                    candidate.CandidateId,
                    instance.InstanceId);
                var zeroTokenResult = BuildAbnormalResult(
                    instance,
                    candidate,
                    category,
                    BenchmarkInstanceOutcome.Error,
                    stopwatch.ElapsedMilliseconds,
                    prewarmStopwatch.ElapsedMilliseconds,
                    agentStopwatch.ElapsedMilliseconds,
                    verificationStopwatch.ElapsedMilliseconds,
                    capture,
                    runResult.Metrics,
                    telemetry,
                    "Provider/transport failure: stage completed with zero token usage and no substantive tool calls or assistant output.",
                    modelPatch,
                    runResult);
                request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {zeroTokenResult.ErrorMessage}");
                return zeroTokenResult;
            }

            if (category == BenchmarkProblemCategory.Implementation ||
                (category == BenchmarkProblemCategory.CodeReview && !string.IsNullOrWhiteSpace(modelPatch)))
            {
                await AppendPredictionAsync(
                    request.OutputDirectory,
                    candidateSlug,
                    instance.InstanceId,
                    candidate.ModelName,
                    modelPatch ?? string.Empty,
                    cancellationToken).ConfigureAwait(false);
            }

            var agentOutcome = new BenchmarkAgentOutcome
            {
                RunStatus = runResult.Status,
                ModelPatch = modelPatch,
                Summary = runResult.Summary,
                ReviewerFeedback = runResult.ReviewerFeedback,
                ReviewerRejectionReason = runResult.ReviewerRejectionReason,
                TargetRouting = runResult.TargetRouting,
                PendingQuestions = runResult.PendingQuestions ?? Array.Empty<Question>(),
                UpdatedTaskMarkdown = updatedTaskMarkdown,
                TaskMarkdownBefore = workspace.TaskMarkdownInitialContent,
                ModifiedFilesOutsideDocsTasks = modifiedOutsideDocsTasks,
                RevertedOutOfScopeEditPaths = revertedOutOfScopeEdits
            };

            BenchmarkVerificationResult verification;
            verificationStopwatch.Start();
            try
            {
                verification = await _verifier.VerifyAsync(
                    instance,
                    workspace,
                    agentOutcome,
                    request.ExecutionMode,
                    request.VerifyWithTests,
                    request.JudgeConfig,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                verificationStopwatch.Stop();
            }

            var verificationLogPath = await PersistVerificationLogAsync(
                request.OutputDirectory,
                candidateSlug,
                instanceSlug,
                verification.VerificationLog,
                cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();

            long durationMs = Math.Max(1, stopwatch.ElapsedMilliseconds);
            var finalOutcome = verification.IsInfrastructureError
                ? BenchmarkInstanceOutcome.Error
                : (verification.Passed ? BenchmarkInstanceOutcome.Passed : BenchmarkInstanceOutcome.Failed);
            int turns = ResolveTurnCount(capture);
            var deterministicScore = verification.DeterministicScore;
            var errorMessage = ResolveFinalErrorMessage(runResult, verification, turns, candidate.MaxTurns);

            if (request.DisqualifyOnAntiCheat &&
                finalOutcome == BenchmarkInstanceOutcome.Passed &&
                telemetry.ConfirmedTargetInspectionCount > 0)
            {
                _logger.LogWarning(
                    "Disqualifying passing evaluation for '{CandidateId}' on '{InstanceId}' due to {AlertCount} confirmed target-package anti-cheat alert(s): {Signals}",
                    candidate.CandidateId,
                    instance.InstanceId,
                    telemetry.ConfirmedTargetInspectionCount,
                    string.Join(", ", telemetry.AntiCheatSignals));
                finalOutcome = BenchmarkInstanceOutcome.Failed;
                deterministicScore = 0.0;
                errorMessage = $"Disqualified due to confirmed anti-cheat target inspection ({telemetry.ConfirmedTargetInspectionCount} alert(s): {string.Join(", ", telemetry.AntiCheatSignals)}).";
            }

            var instanceResult = new BenchmarkInstanceResult
            {
                InstanceId = instance.InstanceId,
                CandidateId = candidate.CandidateId,
                ModelName = candidate.ModelName,
                Category = category,
                Language = instance.Language,
                Outcome = finalOutcome,
                DurationMs = durationMs,
                PrewarmDurationMs = prewarmStopwatch.ElapsedMilliseconds,
                AgentDurationMs = agentStopwatch.ElapsedMilliseconds,
                VerificationDurationMs = verificationStopwatch.ElapsedMilliseconds,
                Turns = turns,
                PromptTokens = preVerifyMetrics.PromptTokens,
                CompletionTokens = preVerifyMetrics.CompletionTokens,
                TotalTokens = preVerifyMetrics.TotalTokens,
                CachedInputTokens = preVerifyMetrics.CachedInputTokens,
                TokensPerSecond = preVerifyMetrics.TokensPerSecond,
                InputTokensPerSecond = preVerifyMetrics.InputTokensPerSecond,
                ModelPatch = modelPatch,
                TranscriptPath = capture.SavedTranscriptPath,
                VerificationLogPath = verificationLogPath,
                ActualVerdict = verification.ActualVerdict,
                ReviewerFeedback = BoundAuditText(runResult.ReviewerFeedback),
                ReviewerRejectionReason = BoundAuditText(runResult.ReviewerRejectionReason),
                PendingQuestions = BuildPendingQuestionsAudit(runResult.PendingQuestions),
                DeterministicScore = deterministicScore,
                JudgeScore = verification.JudgeScore,
                JudgeRationale = verification.JudgeRationale,
                TaskDifficultyResult = verification.TaskDifficultyResult,
                FailToPassPassed = verification.FailToPassPassed,
                FailToPassTotal = verification.FailToPassTotal,
                PassToPassPassed = verification.PassToPassPassed,
                PassToPassTotal = verification.PassToPassTotal,
                Telemetry = telemetry,
                ErrorMessage = errorMessage,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };

            request.ProgressCallback?.Invoke($"[{finalOutcome.ToString().ToUpperInvariant()}] {candidate.CandidateId} | {instance.InstanceId} ({durationMs}ms, score={deterministicScore:F2})");
            return instanceResult;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "Benchmark evaluation failed with unhandled exception for candidate '{CandidateId}' on instance '{InstanceId}'.",
                candidate.CandidateId, instance.InstanceId);

            if (capture.ConversationState != null)
            {
                await capture.ConversationState.DrainAsync().ConfigureAwait(false);
            }

            var telemetry = BuildTelemetryBreakdown(
                capture.TurnSink.Turns,
                dispatchTelemetry.CreateSnapshot(),
                targetPackages,
                revertedOutOfScopeEdits,
                scope?.DefaultWorkingDirectory);
            var metrics = runResult?.Metrics ?? new AgentRunMetrics();
            var errorResult = BuildAbnormalResult(
                instance,
                candidate,
                category,
                BenchmarkInstanceOutcome.Error,
                stopwatch.ElapsedMilliseconds,
                prewarmStopwatch.ElapsedMilliseconds,
                agentStopwatch.ElapsedMilliseconds,
                verificationStopwatch.ElapsedMilliseconds,
                capture,
                metrics,
                telemetry,
                ex.Message,
                modelPatch,
                runResult);
            request.ProgressCallback?.Invoke($"[ERROR] {candidate.CandidateId} | {instance.InstanceId}: {errorResult.ErrorMessage}");
            return errorResult;
        }
        finally
        {
            if (scope != null && request.ExecutionMode != ExecutionMode.BareHost)
            {
                try
                {
                    await _envProvider.CleanupScopeEnvironmentAsync(scope, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up benchmark execution environment '{ContainerName}'.", containerName);
                }
            }

            if (workspace != null)
            {
                try
                {
                    await _workspaceManager.CleanupAsync(workspace, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up benchmark workspace '{WorkspacePath}'.", workspace.WorkspacePath);
                }
            }
        }
    }

    private static async Task<string?> PersistVerificationLogAsync(
        string outputDirectory,
        string candidateSlug,
        string instanceSlug,
        string? verificationLog,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(verificationLog))
        {
            return null;
        }

        var logDir = Path.Combine(outputDirectory, BenchmarkPaths.VerificationLogsSubdir, candidateSlug);
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"{instanceSlug}.log");
        await File.WriteAllTextAsync(logPath, verificationLog, cancellationToken).ConfigureAwait(false);
        return logPath;
    }

    private async Task AppendPredictionAsync(
        string outputDirectory,
        string candidateSlug,
        string instanceId,
        string modelName,
        string modelPatch,
        CancellationToken cancellationToken)
    {
        var candidateDir = Path.Combine(outputDirectory, candidateSlug);
        Directory.CreateDirectory(candidateDir);
        var predictionsPath = Path.Combine(candidateDir, BenchmarkPaths.PredictionsFileName);

        var lineObj = new Dictionary<string, string>
        {
            ["instance_id"] = instanceId,
            ["model_name_or_path"] = modelName,
            ["model_patch"] = modelPatch
        };
        var lineJson = JsonSerializer.Serialize(lineObj, CompactJsonOptions) + Environment.NewLine;

        var fileLock = _predictionFileLocks.GetOrAdd(predictionsPath, _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(predictionsPath, lineJson, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            fileLock.Release();
        }
    }

    private static async Task<IReadOnlyList<BenchmarkInstanceResult>> LoadResumedResultsAsync(
        string? resumeFromDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resumeFromDir))
        {
            return Array.Empty<BenchmarkInstanceResult>();
        }

        var resultsFile = Path.Combine(resumeFromDir, BenchmarkPaths.ResultsFileName);
        if (!File.Exists(resultsFile))
        {
            throw new BenchmarkException($"Resume directory '{resumeFromDir}' does not contain '{BenchmarkPaths.ResultsFileName}'.");
        }

        var json = await File.ReadAllTextAsync(resultsFile, cancellationToken).ConfigureAwait(false);
        BenchmarkRunReport? priorReport;
        try
        {
            priorReport = JsonSerializer.Deserialize<BenchmarkRunReport>(json, ReportJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new BenchmarkException($"Failed to parse prior benchmark report at '{resultsFile}': {ex.Message}", ex);
        }

        if (priorReport == null)
        {
            throw new BenchmarkException($"Failed to deserialize prior benchmark report at '{resultsFile}'.");
        }

        return priorReport.Results;
    }

    internal static int ResolveEffectiveBenchmarkTaskId(int resolvedTaskId) =>
        resolvedTaskId > 0 ? resolvedTaskId : BenchmarkDefaults.DefaultBenchmarkTaskId;

    internal static string BuildTaskContainerWorkingDirectory(int taskId)
    {
        int effectiveTaskId = ResolveEffectiveBenchmarkTaskId(taskId);
        return $"{SandboxMountTable.WorkspaceVirtualRoot}/task-{effectiveTaskId}";
    }

    internal static SandboxScopeDescriptor BuildExecutionScope(
        string workspacePath,
        string? customContainerImage,
        ExecutionMode executionMode,
        string containerName,
        bool enableStackSkills,
        string? language,
        BenchmarkProblemCategory category = BenchmarkProblemCategory.Implementation,
        int taskId = BenchmarkDefaults.DefaultBenchmarkTaskId,
        IReadOnlyList<string>? extraPathDirectories = null,
        PackageCacheOverrides? packageCacheOverrides = null)
    {
        int effectiveTaskId = ResolveEffectiveBenchmarkTaskId(taskId);
        string taskVirtualPath = BuildTaskContainerWorkingDirectory(effectiveTaskId);
        bool isWslUnc = WslPathConverter.TryExtractWslUnc(workspacePath, out var wslDistro, out var wslLinuxPath);
        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: workspacePath,
            wslWorkingDirectory: isWslUnc ? wslLinuxPath : null,
            isReadOnly: false,
            taskId: effectiveTaskId);

        bool allowDotnetTools = enableStackSkills && BenchmarkLanguages.IsCSharp(language);

        return new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.TaskWorktree,
            executionMode: executionMode,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: mountTable,
            workspaceId: null,
            taskId: effectiveTaskId,
            wslDistribution: isWslUnc && !string.IsNullOrWhiteSpace(wslDistro) ? wslDistro : null,
            containerImage: customContainerImage,
            containerName: containerName,
            repositoryPath: workspacePath,
            ext4MirrorPath: isWslUnc ? wslLinuxPath : null,
            virtualRootPath: taskVirtualPath,
            defaultWorkingDirectory: taskVirtualPath,
            scopeCacheKey: $"bench-run:{containerName}",
            hostWorkspacePath: workspacePath,
            canonicalClonePath: null,
            mountHostDotnetTools: allowDotnetTools,
            protectCloneWorkingTree: false,
            disableNetwork: true,
            blockedHosts: BenchmarkDefaults.BlockedAntiCheatHosts,
            mountAcpHostPaths: false,
            allowedDotnetTools: allowDotnetTools ? BenchmarkDefaults.BenchmarkAllowedDotnetTools : null,
            packageCacheOverrides: packageCacheOverrides,
            readOnlyPackageCaches: true,
            extraPathDirectories: extraPathDirectories,
            extraEnvironmentVariables: BenchmarkDefaults.CreateOfflineEnvironmentVariables());
    }

    internal static (int TaskId, string TaskTitle) ResolveEphemeralTaskMetadata(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        BenchmarkWorkspaceHandle workspace,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(workspace);

        if (category == BenchmarkProblemCategory.TaskReview)
        {
            var (frontmatter, _) = Verification.BenchmarkVerifier.ParseTaskMarkdown(workspace.TaskMarkdownInitialContent, logger);
            int taskId = frontmatter?.Id is > 0 ? frontmatter.Id.Value : 0;
            string taskTitle = !string.IsNullOrWhiteSpace(frontmatter?.Title)
                ? frontmatter.Title.Trim()
                : TruncateTitle(instance.ProblemStatement);
            return (taskId, taskTitle);
        }

        return (0, TruncateTitle(instance.ProblemStatement));
    }

    internal static IReadOnlyList<string> FilterRevertedOutOfScopeMutationPaths(
        IReadOnlyList<string> mutationPaths,
        IReadOnlyList<string> modifiedOutsideDocsTasks)
    {
        if (mutationPaths == null || mutationPaths.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (modifiedOutsideDocsTasks == null || modifiedOutsideDocsTasks.Count == 0)
        {
            return mutationPaths;
        }

        var normalizedModified = modifiedOutsideDocsTasks
            .Select(p => p.Replace('\\', '/').Trim('/'))
            .ToList();
        var modifiedOutsideSet = normalizedModified.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return mutationPaths
            .Where(path =>
            {
                var normalized = path.Replace('\\', '/').Trim('/');
                if (modifiedOutsideSet.Contains(normalized))
                {
                    return false;
                }

                var dirPrefix = normalized + "/";
                return !normalizedModified.Any(m => m.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
    }

    internal static IReadOnlyList<string> ExtractOutOfScopeTaskReviewMutationPaths(
        IReadOnlyList<ConversationTurn>? turns,
        string? workspacePath,
        string? defaultWorkingDirectory = null)
    {
        if (turns == null || turns.Count == 0)
        {
            return Array.Empty<string>();
        }

        var effectiveWorkingDir = string.IsNullOrWhiteSpace(defaultWorkingDirectory)
            ? SandboxMountTable.WorkspaceVirtualRoot
            : defaultWorkingDirectory.TrimEnd('/');

        var normalizedWorkspace = string.IsNullOrWhiteSpace(workspacePath)
            ? null
            : workspacePath.Replace('\\', '/').TrimEnd('/');
        string? wslLinuxWorkspace = null;
        if (!string.IsNullOrWhiteSpace(workspacePath) &&
            WslPathConverter.TryExtractWslUnc(workspacePath, out _, out var extractedWslLinux) &&
            !string.IsNullOrWhiteSpace(extractedWslLinux))
        {
            wslLinuxWorkspace = extractedWslLinux.Replace('\\', '/').TrimEnd('/');
        }

        var normalizedTempRoot = CanonicalizePosixPath(Path.GetTempPath().Replace('\\', '/')).TrimEnd('/');
        var outOfScopePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            if (turn.Role == StageTurnRole.ToolResult && turn.IsError)
            {
                var callId = CrucibleConversationCoordinator.ExtractCallId(turn);
                if (!string.IsNullOrWhiteSpace(callId))
                {
                    failedToolCallIds.Add(callId);
                }
            }
        }

        void TryAddCandidatePath(string? rawPath, string? workingDirForRelative, bool requireWorkspacePrefixForAbsolute)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return;
            }

            var trimmedRaw = rawPath.Trim();
            if (trimmedRaw.Contains('$') || trimmedRaw.StartsWith('~'))
            {
                return;
            }

            string normalizedPath;
            bool isAbsoluteLike;
            if (WslPathConverter.TryExtractWslUnc(trimmedRaw, out _, out var rawWslLinux) &&
                !string.IsNullOrWhiteSpace(rawWslLinux))
            {
                normalizedPath = CanonicalizePosixPath(rawWslLinux.Replace('\\', '/'));
                isAbsoluteLike = true;
            }
            else if (!string.IsNullOrWhiteSpace(normalizedWorkspace) &&
                     normalizedWorkspace.StartsWith("//", StringComparison.Ordinal) &&
                     trimmedRaw.Replace('\\', '/').StartsWith(normalizedWorkspace + "/", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = CanonicalizePosixPath(trimmedRaw.Replace('\\', '/')[(normalizedWorkspace.Length + 1)..]);
                isAbsoluteLike = false;
            }
            else
            {
                var slashed = trimmedRaw.Replace('\\', '/');
                if (!requireWorkspacePrefixForAbsolute)
                {
                    while (slashed.StartsWith("./", StringComparison.Ordinal))
                    {
                        slashed = slashed[2..].TrimStart('/');
                    }

                    if (string.Equals(slashed, "workspace", StringComparison.OrdinalIgnoreCase) ||
                        slashed.StartsWith("workspace/", StringComparison.OrdinalIgnoreCase))
                    {
                        slashed = "/" + slashed;
                    }
                }

                isAbsoluteLike = slashed.StartsWith('/') ||
                                 (slashed.Length >= 2 && char.IsLetter(slashed[0]) && slashed[1] == ':');
                if (!isAbsoluteLike && !string.IsNullOrEmpty(workingDirForRelative))
                {
                    slashed = $"{workingDirForRelative.TrimEnd('/')}/{slashed}";
                    isAbsoluteLike = workingDirForRelative.StartsWith('/');
                }

                normalizedPath = CanonicalizePosixPath(slashed);
            }

            bool matchedWorkspaceRoot = false;
            if (TryStripWorkspaceVirtualPrefix(
                    normalizedPath,
                    effectiveWorkingDir,
                    allowLegacyWorkspaceRoot: !requireWorkspacePrefixForAbsolute,
                    out var strippedVirtualRel,
                    out var isExactVirtualRoot))
            {
                if (isExactVirtualRoot)
                {
                    return;
                }

                normalizedPath = strippedVirtualRel;
                matchedWorkspaceRoot = true;
            }
            else if (!string.IsNullOrWhiteSpace(wslLinuxWorkspace) &&
                     normalizedPath.StartsWith(wslLinuxWorkspace + "/", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = normalizedPath[(wslLinuxWorkspace.Length + 1)..];
                matchedWorkspaceRoot = true;
            }
            else if (!string.IsNullOrWhiteSpace(wslLinuxWorkspace) &&
                     string.Equals(normalizedPath, wslLinuxWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            else if (!string.IsNullOrWhiteSpace(normalizedWorkspace) &&
                     normalizedPath.StartsWith(normalizedWorkspace + "/", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = normalizedPath[(normalizedWorkspace.Length + 1)..];
                matchedWorkspaceRoot = true;
            }
            else if (!string.IsNullOrWhiteSpace(normalizedWorkspace) &&
                     string.Equals(normalizedPath, normalizedWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!matchedWorkspaceRoot &&
                (normalizedPath.StartsWith("/tmp/", StringComparison.Ordinal) ||
                 string.Equals(normalizedPath, "/tmp", StringComparison.Ordinal) ||
                 normalizedPath.StartsWith("/dev/", StringComparison.Ordinal) ||
                 string.Equals(normalizedPath, "/dev", StringComparison.Ordinal) ||
                 (!string.IsNullOrWhiteSpace(normalizedTempRoot) &&
                  (normalizedPath.StartsWith(normalizedTempRoot + "/", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalizedPath, normalizedTempRoot, StringComparison.OrdinalIgnoreCase)))))
            {
                return;
            }

            if (requireWorkspacePrefixForAbsolute && isAbsoluteLike && !matchedWorkspaceRoot)
            {
                return;
            }

            normalizedPath = CanonicalizePosixPath(normalizedPath).TrimStart('/');
            if (string.IsNullOrWhiteSpace(normalizedPath) ||
                normalizedPath.StartsWith(BenchmarkPaths.DocsTasksPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            outOfScopePaths.Add(normalizedPath);
        }

        foreach (var turn in turns)
        {
            if (turn.Role != StageTurnRole.Tool ||
                (!string.Equals(turn.ToolName, CanonicalToolNames.Edit, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(turn.ToolName, CanonicalToolNames.Write, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var callId = CrucibleConversationCoordinator.ExtractCallId(turn);
            if (!string.IsNullOrEmpty(callId) && failedToolCallIds.Contains(callId))
            {
                continue;
            }

            var rawPath = ExtractMutationTargetPathFromArguments(turn.ToolArguments);
            TryAddCandidatePath(rawPath, workingDirForRelative: effectiveWorkingDir, requireWorkspacePrefixForAbsolute: false);
        }

        foreach (var (command, rawWorkingDir) in EnumerateExecutedBashInvocations(turns))
        {
            var initialBashDir = ResolveInitialBashWorkingDirectory(rawWorkingDir, effectiveWorkingDir, normalizedWorkspace, wslLinuxWorkspace);
            foreach (var (targetPath, workingDir) in ExtractBashMutationTargets(command, workspacePath, initialBashDir, effectiveWorkingDir))
            {
                TryAddCandidatePath(targetPath, workingDirForRelative: workingDir, requireWorkspacePrefixForAbsolute: true);
            }
        }

        return outOfScopePaths.Count == 0
            ? Array.Empty<string>()
            : outOfScopePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IReadOnlyList<(string TargetPath, string WorkingDir)> ExtractBashMutationTargets(
        string command,
        string? workspacePath,
        string initialWorkingDirectory,
        string effectiveWorkspaceVirtualRoot)
    {
        var results = new List<(string TargetPath, string WorkingDir)>();
        var dirStack = new Stack<(string CurrentDir, string PreviousDir)>();
        var currentDir = initialWorkingDirectory;
        var previousDir = initialWorkingDirectory;

        foreach (var ev in SplitShellCommandEvents(command))
        {
            switch (ev.Kind)
            {
                case ShellEventKind.PushSubshell:
                    dirStack.Push((currentDir, previousDir));
                    continue;
                case ShellEventKind.PopSubshell:
                    if (dirStack.Count > 0)
                    {
                        (currentDir, previousDir) = dirStack.Pop();
                    }
                    continue;
            }

            var tokens = TokenizeBashSegment(ev.Text);
            if (tokens.Count == 0)
            {
                continue;
            }

            var nonRedirTokens = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Kind == BashTokenKind.FdRedirection)
                {
                    continue;
                }

                if (tok.Kind == BashTokenKind.InputRedirection)
                {
                    if (i + 1 < tokens.Count && tokens[i + 1].Kind == BashTokenKind.Word)
                    {
                        i++;
                    }
                    continue;
                }

                if (tok.Kind == BashTokenKind.OutputRedirection)
                {
                    if (i + 1 < tokens.Count && tokens[i + 1].Kind == BashTokenKind.Word)
                    {
                        results.Add((tokens[i + 1].Value, currentDir));
                        i++;
                    }
                    continue;
                }

                nonRedirTokens.Add(tok.Value);
            }

            int cmdIndex = 0;
            while (cmdIndex < nonRedirTokens.Count && IsEnvAssignmentToken(nonRedirTokens[cmdIndex]))
            {
                cmdIndex++;
            }

            if (cmdIndex >= nonRedirTokens.Count)
            {
                continue;
            }

            var cmdName = GetPosixFileName(nonRedirTokens[cmdIndex]);
            var args = nonRedirTokens.Skip(cmdIndex + 1).ToList();

            if (string.Equals(cmdName, "cd", StringComparison.Ordinal))
            {
                string? targetDir = null;
                bool endOfFlags = false;
                foreach (var arg in args)
                {
                    if (!endOfFlags && arg == "--")
                    {
                        endOfFlags = true;
                        continue;
                    }

                    if (!endOfFlags && arg.StartsWith('-') && arg.Length > 1)
                    {
                        continue;
                    }

                    targetDir = arg;
                    break;
                }

                var oldCurrent = currentDir;
                currentDir = targetDir == "-"
                    ? previousDir
                    : ResolveBashWorkingDirectory(currentDir, targetDir);
                previousDir = oldCurrent;
                continue;
            }

            if (string.Equals(cmdName, "tee", StringComparison.Ordinal))
            {
                foreach (var operand in ExtractPositionalOperands(args, TeeValueFlags))
                {
                    if (operand != "-")
                    {
                        results.Add((operand, currentDir));
                    }
                }
                continue;
            }

            if (string.Equals(cmdName, "touch", StringComparison.Ordinal))
            {
                foreach (var operand in ExtractPositionalOperands(args, TouchValueFlags))
                {
                    results.Add((operand, currentDir));
                }
                continue;
            }

            if (string.Equals(cmdName, "cp", StringComparison.Ordinal) ||
                string.Equals(cmdName, "mv", StringComparison.Ordinal))
            {
                bool isMv = string.Equals(cmdName, "mv", StringComparison.Ordinal);
                var valueFlags = isMv ? MvValueFlags : CpValueFlags;
                var explicitTargetDir = ExtractTargetDirectoryFlag(args);
                var operands = ExtractPositionalOperands(args, valueFlags);

                if (!string.IsNullOrWhiteSpace(explicitTargetDir))
                {
                    foreach (var src in operands)
                    {
                        if (isMv)
                        {
                            results.Add((src, currentDir));
                        }

                        var fileName = GetPosixFileName(src);
                        if (!string.IsNullOrWhiteSpace(fileName))
                        {
                            results.Add(($"{explicitTargetDir.TrimEnd('/')}/{fileName}", currentDir));
                        }
                    }
                }
                else if (operands.Count >= 2)
                {
                    var dest = operands[^1];
                    var sources = operands.Take(operands.Count - 1).ToList();
                    if (isMv)
                    {
                        foreach (var src in sources)
                        {
                            results.Add((src, currentDir));
                        }
                    }

                    bool isDirDest = dest.EndsWith('/') ||
                                     sources.Count > 1 ||
                                     IsExistingWorkspaceDirectory(dest, currentDir, workspacePath, effectiveWorkspaceVirtualRoot);

                    if (isDirDest)
                    {
                        foreach (var src in sources)
                        {
                            var fileName = GetPosixFileName(src);
                            if (!string.IsNullOrWhiteSpace(fileName))
                            {
                                results.Add(($"{dest.TrimEnd('/')}/{fileName}", currentDir));
                            }
                        }
                    }
                    else
                    {
                        results.Add((dest, currentDir));
                    }
                }
            }
        }

        return results;
    }

    private enum ShellEventKind
    {
        Segment,
        PushSubshell,
        PopSubshell
    }

    private readonly record struct ShellEvent(ShellEventKind Kind, string Text);

    private enum BashTokenKind
    {
        Word,
        OutputRedirection,
        InputRedirection,
        FdRedirection
    }

    private readonly record struct BashToken(BashTokenKind Kind, string Value);

    private static readonly HashSet<string> TeeValueFlags = new(StringComparer.Ordinal)
    {
        "--output-error"
    };

    private static readonly HashSet<string> TouchValueFlags = new(StringComparer.Ordinal)
    {
        "-d",
        "--date",
        "-r",
        "--reference",
        "-t",
        "--time"
    };

    private static readonly HashSet<string> CpValueFlags = new(StringComparer.Ordinal)
    {
        "-t",
        "--target-directory",
        "-S",
        "--suffix",
        "--backup",
        "--preserve",
        "--no-preserve",
        "--reflink",
        "--sparse"
    };

    private static readonly HashSet<string> MvValueFlags = new(StringComparer.Ordinal)
    {
        "-t",
        "--target-directory",
        "-S",
        "--suffix",
        "--backup"
    };

    [GeneratedRegex(@"^\s*[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentPrefixRegex();

    [GeneratedRegex(@"<<-?\s*(?:""(?<dq>[^""]+)""|'(?<sq>[^']+)'|\\?(?<bare>[A-Za-z0-9_.-]+))", RegexOptions.CultureInvariant)]
    private static partial Regex HeredocDelimiterRegex();

    private static List<ShellEvent> SplitShellCommandEvents(string command)
    {
        var events = new List<ShellEvent>();
        var current = new StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;
        string? pendingHeredocDelimiter = null;
        bool skippingHeredocLine = false;
        int? unquotedHeredocOffset = null;
        var currentLine = new StringBuilder();

        void FlushSegment()
        {
            if (current.Length > 0)
            {
                events.Add(new ShellEvent(ShellEventKind.Segment, current.ToString()));
                current.Clear();
            }
        }

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];

            if (skippingHeredocLine)
            {
                if (c is '\r' or '\n')
                {
                    if (string.Equals(currentLine.ToString().Trim(), pendingHeredocDelimiter, StringComparison.Ordinal))
                    {
                        pendingHeredocDelimiter = null;
                        skippingHeredocLine = false;
                    }
                    currentLine.Clear();
                    unquotedHeredocOffset = null;
                }
                else
                {
                    currentLine.Append(c);
                }
                continue;
            }

            if (escaped)
            {
                current.Append(c);
                currentLine.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                current.Append(c);
                currentLine.Append(c);
                escaped = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(c);
                currentLine.Append(c);
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                current.Append(c);
                currentLine.Append(c);
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (c is '\r' or '\n')
                {
                    if (unquotedHeredocOffset.HasValue)
                    {
                        var lineStr = currentLine.ToString();
                        var heredocMatch = HeredocDelimiterRegex().Match(lineStr, unquotedHeredocOffset.Value);
                        if (heredocMatch.Success && heredocMatch.Index == unquotedHeredocOffset.Value)
                        {
                            pendingHeredocDelimiter = heredocMatch.Groups["dq"].Success ? heredocMatch.Groups["dq"].Value
                                : heredocMatch.Groups["sq"].Success ? heredocMatch.Groups["sq"].Value
                                : heredocMatch.Groups["bare"].Value;
                            skippingHeredocLine = true;
                        }
                    }
                    currentLine.Clear();
                    unquotedHeredocOffset = null;
                    FlushSegment();
                    continue;
                }

                if (c == '<' &&
                    i + 1 < command.Length &&
                    command[i + 1] == '<' &&
                    (i == 0 || command[i - 1] != '<') &&
                    (i + 2 >= command.Length || command[i + 2] != '<'))
                {
                    unquotedHeredocOffset ??= currentLine.Length;
                }

                if (c == '(')
                {
                    FlushSegment();
                    events.Add(new ShellEvent(ShellEventKind.PushSubshell, "("));
                    currentLine.Append(c);
                    continue;
                }

                if (c == ')')
                {
                    FlushSegment();
                    events.Add(new ShellEvent(ShellEventKind.PopSubshell, ")"));
                    currentLine.Append(c);
                    continue;
                }

                if (c == ';')
                {
                    FlushSegment();
                    currentLine.Append(c);
                    continue;
                }

                if (c == '&' && i + 1 < command.Length && command[i + 1] == '&')
                {
                    FlushSegment();
                    currentLine.Append("&&");
                    i++;
                    continue;
                }

                if (c == '|')
                {
                    FlushSegment();
                    currentLine.Append(c);
                    if (i + 1 < command.Length && command[i + 1] == '|')
                    {
                        currentLine.Append('|');
                        i++;
                    }
                    continue;
                }
            }

            current.Append(c);
            currentLine.Append(c);
        }

        FlushSegment();
        return events;
    }

    private static List<BashToken> TokenizeBashSegment(string segment)
    {
        var tokens = new List<BashToken>();
        var current = new StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;
        bool hasToken = false;

        void FlushWord()
        {
            if (hasToken)
            {
                tokens.Add(new BashToken(BashTokenKind.Word, current.ToString()));
                current.Clear();
                hasToken = false;
            }
        }

        bool CurrentIsAllDigits()
        {
            if (current.Length == 0)
            {
                return true;
            }

            for (int k = 0; k < current.Length; k++)
            {
                if (!char.IsDigit(current[k]))
                {
                    return false;
                }
            }

            return true;
        }

        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];

            if (escaped)
            {
                current.Append(c);
                escaped = false;
                hasToken = true;
                continue;
            }

            if (c == '\\' && !inSingle)
            {
                escaped = true;
                hasToken = true;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                hasToken = true;
                continue;
            }

            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                hasToken = true;
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (char.IsWhiteSpace(c))
                {
                    FlushWord();
                    continue;
                }

                if (c == '&' && i + 1 < segment.Length && segment[i + 1] == '>')
                {
                    FlushWord();
                    if (i + 2 < segment.Length && segment[i + 2] == '>')
                    {
                        tokens.Add(new BashToken(BashTokenKind.OutputRedirection, "&>>"));
                        i += 2;
                    }
                    else
                    {
                        tokens.Add(new BashToken(BashTokenKind.OutputRedirection, "&>"));
                        i++;
                    }
                    continue;
                }

                if (c == '>' || c == '<')
                {
                    if (!CurrentIsAllDigits())
                    {
                        FlushWord();
                    }
                    else
                    {
                        current.Clear();
                        hasToken = false;
                    }

                    if (c == '>')
                    {
                        if (i + 1 < segment.Length && segment[i + 1] == '&')
                        {
                            int j = i + 2;
                            while (j < segment.Length && char.IsWhiteSpace(segment[j]))
                            {
                                j++;
                            }

                            if (j < segment.Length && (segment[j] == '-' || char.IsDigit(segment[j])))
                            {
                                int k = j;
                                while (k < segment.Length && !char.IsWhiteSpace(segment[k]))
                                {
                                    k++;
                                }

                                var fdTarget = segment[j..k];
                                if (fdTarget == "-" || fdTarget.All(char.IsDigit))
                                {
                                    tokens.Add(new BashToken(BashTokenKind.FdRedirection, segment[i..k]));
                                    i = k - 1;
                                    continue;
                                }
                            }

                            tokens.Add(new BashToken(BashTokenKind.OutputRedirection, ">&"));
                            i++;
                            continue;
                        }

                        if (i + 1 < segment.Length && (segment[i + 1] == '>' || segment[i + 1] == '|'))
                        {
                            tokens.Add(new BashToken(BashTokenKind.OutputRedirection, segment.Substring(i, 2)));
                            i++;
                            continue;
                        }

                        tokens.Add(new BashToken(BashTokenKind.OutputRedirection, ">"));
                        continue;
                    }

                    if (i + 2 < segment.Length && segment[i + 1] == '<' && (segment[i + 2] == '<' || segment[i + 2] == '-'))
                    {
                        tokens.Add(new BashToken(BashTokenKind.InputRedirection, segment.Substring(i, 3)));
                        i += 2;
                        continue;
                    }

                    if (i + 1 < segment.Length && segment[i + 1] == '<')
                    {
                        tokens.Add(new BashToken(BashTokenKind.InputRedirection, "<<"));
                        i++;
                        continue;
                    }

                    if (i + 1 < segment.Length && segment[i + 1] == '>')
                    {
                        tokens.Add(new BashToken(BashTokenKind.OutputRedirection, "<>"));
                        i++;
                        continue;
                    }

                    tokens.Add(new BashToken(BashTokenKind.InputRedirection, "<"));
                    continue;
                }
            }

            current.Append(c);
            hasToken = true;
        }

        FlushWord();
        return tokens;
    }

    private static bool IsEnvAssignmentToken(string token) =>
        EnvAssignmentPrefixRegex().IsMatch(token);

    private static string GetPosixFileName(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var idx = normalized.LastIndexOf('/');
        return idx >= 0 ? normalized[(idx + 1)..] : normalized;
    }

    private static string ResolveBashWorkingDirectory(string currentDir, string? targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir) || targetDir.StartsWith('~'))
        {
            return "/root";
        }

        if (targetDir.Contains('$'))
        {
            return "/__unknown__";
        }

        var slashed = targetDir.Replace('\\', '/').Trim();
        var combined = slashed.StartsWith('/')
            ? slashed
            : $"{currentDir.TrimEnd('/')}/{slashed}";
        return CanonicalizePosixPath(combined);
    }

    private static List<string> ExtractPositionalOperands(IReadOnlyList<string> args, IReadOnlySet<string> valueFlags)
    {
        var operands = new List<string>();
        bool endOfFlags = false;
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!endOfFlags && arg == "--")
            {
                endOfFlags = true;
                continue;
            }

            if (!endOfFlags && arg.StartsWith('-') && arg.Length > 1)
            {
                if (!arg.Contains('=') && valueFlags.Contains(arg) && i + 1 < args.Count)
                {
                    i++;
                }
                continue;
            }

            operands.Add(arg);
        }

        return operands;
    }

    private static string? ExtractTargetDirectoryFlag(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                break;
            }

            if (arg.StartsWith("--target-directory=", StringComparison.Ordinal))
            {
                return arg["--target-directory=".Length..];
            }

            if ((arg == "-t" || arg == "--target-directory") && i + 1 < args.Count)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static string ResolveInitialBashWorkingDirectory(
        string? rawWorkingDir,
        string effectiveWorkingDir,
        string? normalizedWorkspace,
        string? wslLinuxWorkspace)
    {
        if (string.IsNullOrWhiteSpace(rawWorkingDir))
        {
            return effectiveWorkingDir;
        }

        var trimmed = rawWorkingDir.Trim();
        if (trimmed.Contains('$') || trimmed.StartsWith('~'))
        {
            return "/__unknown__";
        }

        if (WslPathConverter.TryExtractWslUnc(trimmed, out _, out var wslPath) &&
            !string.IsNullOrWhiteSpace(wslPath))
        {
            trimmed = wslPath;
        }

        var slashed = trimmed.Replace('\\', '/').TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(wslLinuxWorkspace))
        {
            if (string.Equals(slashed, wslLinuxWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                return effectiveWorkingDir;
            }
            if (slashed.StartsWith(wslLinuxWorkspace + "/", StringComparison.OrdinalIgnoreCase))
            {
                var rel = slashed[(wslLinuxWorkspace.Length + 1)..];
                return CanonicalizePosixPath($"{effectiveWorkingDir}/{rel}");
            }
        }

        if (!string.IsNullOrWhiteSpace(normalizedWorkspace))
        {
            if (string.Equals(slashed, normalizedWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                return effectiveWorkingDir;
            }
            if (slashed.StartsWith(normalizedWorkspace + "/", StringComparison.OrdinalIgnoreCase))
            {
                var rel = slashed[(normalizedWorkspace.Length + 1)..];
                return CanonicalizePosixPath($"{effectiveWorkingDir}/{rel}");
            }
        }

        return ResolveBashWorkingDirectory(effectiveWorkingDir, slashed);
    }

    private static bool TryStripWorkspaceVirtualPrefix(
        string canonicalPath,
        string effectiveWorkingDir,
        bool allowLegacyWorkspaceRoot,
        out string relativePath,
        out bool isExactRoot)
    {
        if (TaskWorktreeVirtualPathRegex().IsMatch(effectiveWorkingDir))
        {
            if (string.Equals(canonicalPath, effectiveWorkingDir, StringComparison.OrdinalIgnoreCase))
            {
                relativePath = string.Empty;
                isExactRoot = true;
                return true;
            }

            var effectivePrefix = effectiveWorkingDir + "/";
            if (canonicalPath.StartsWith(effectivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                relativePath = canonicalPath[effectivePrefix.Length..];
                isExactRoot = string.IsNullOrEmpty(relativePath);
                return true;
            }

            if (!allowLegacyWorkspaceRoot)
            {
                relativePath = string.Empty;
                isExactRoot = false;
                return false;
            }
        }

        if (allowLegacyWorkspaceRoot || !TaskWorktreeVirtualPathRegex().IsMatch(effectiveWorkingDir))
        {
            var taskMatch = TaskWorktreeVirtualPathRegex().Match(canonicalPath);
            if (taskMatch.Success)
            {
                var relGroup = taskMatch.Groups["rel"];
                if (relGroup.Success && !string.IsNullOrEmpty(relGroup.Value))
                {
                    relativePath = relGroup.Value;
                    isExactRoot = false;
                }
                else
                {
                    relativePath = string.Empty;
                    isExactRoot = true;
                }

                return true;
            }
        }

        if (string.Equals(canonicalPath, SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase))
        {
            relativePath = string.Empty;
            isExactRoot = true;
            return true;
        }

        var virtualRootPrefix = SandboxMountTable.WorkspaceVirtualRoot + "/";
        if (canonicalPath.StartsWith(virtualRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            relativePath = canonicalPath[virtualRootPrefix.Length..];
            isExactRoot = string.IsNullOrEmpty(relativePath);
            return true;
        }

        relativePath = string.Empty;
        isExactRoot = false;
        return false;
    }

    private static bool IsExistingWorkspaceDirectory(
        string rawDest,
        string currentDir,
        string? workspacePath,
        string effectiveWorkingDir)
    {
        var slashed = rawDest.Replace('\\', '/').Trim();
        if (slashed is "." or "..")
        {
            return true;
        }

        var combined = slashed.StartsWith('/')
            ? slashed
            : $"{currentDir.TrimEnd('/')}/{slashed}";
        var canonical = CanonicalizePosixPath(combined);
        if (!TryStripWorkspaceVirtualPrefix(canonical, effectiveWorkingDir, allowLegacyWorkspaceRoot: false, out var rel, out var isExactRoot))
        {
            return false;
        }

        if (isExactRoot)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return false;
        }

        var hostCandidate = Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar));
        return Directory.Exists(hostCandidate);
    }

    private static string CanonicalizePosixPath(string path) => BenchmarkPosixPathHelper.Canonicalize(path);

    private static string BuildTaskDescription(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        bool includeHints,
        BenchmarkWorkspaceHandle workspace)
    {
        var sb = new StringBuilder();
        sb.AppendLine(instance.ProblemStatement.Trim());

        if (includeHints && !string.IsNullOrWhiteSpace(instance.HintsText))
        {
            sb.AppendLine();
            sb.AppendLine("## Hints");
            sb.AppendLine(instance.HintsText.Trim());
        }

        if (category == BenchmarkProblemCategory.CodeReview && !string.IsNullOrWhiteSpace(instance.TaskSpecification))
        {
            sb.AppendLine();
            sb.AppendLine("## Task Specification");
            sb.AppendLine(instance.TaskSpecification.Trim());
        }
        else if (category == BenchmarkProblemCategory.TaskReview && !string.IsNullOrWhiteSpace(workspace.TaskMarkdownPath))
        {
            sb.AppendLine();
            sb.AppendLine($"Task specification file on disk: {workspace.TaskMarkdownPath}");
        }

        return sb.ToString();
    }

    internal static string BuildBootstrapPrompt(
        BenchmarkProblemCategory category,
        BenchmarkWorkspaceHandle workspace,
        string? language = null,
        IReadOnlyList<string>? pipConstraints = null)
    {
        var sandboxGuidance = BenchmarkStagePolicyResolver.GetSandboxEnvironmentGuidance(language, pipConstraints);
        return category switch
        {
            BenchmarkProblemCategory.Implementation =>
                "Execute stage 'Implementation'.\n" +
                "Inspect the repository and solve the problem described in <task>. Verify your fix with build/test commands using 'bash'." +
                (sandboxGuidance != null ? $"\n\n{sandboxGuidance}" : string.Empty),

            BenchmarkProblemCategory.CodeReview =>
                BuildCodeReviewBootstrapPrompt(workspace, sandboxGuidance),

            BenchmarkProblemCategory.TaskReview =>
                "Execute stage 'ForgeTask Review'.\n" +
                (!string.IsNullOrWhiteSpace(workspace.TaskMarkdownPath)
                    ? $"[ForgeTask Specification Document]:\n{workspace.TaskMarkdownPath}\n"
                    : string.Empty) +
                $"Please inspect the repository and enrich '{workspace.TaskMarkdownPath}' on disk with your technical architecture, affected files, step-by-step implementation plan, and acceptance criteria. " +
                "If critical requirements are ambiguous or contradictory, call 'ask' instead of guessing." +
                (sandboxGuidance != null ? $"\n\n{sandboxGuidance}" : string.Empty),

            _ => CrucibleConversationCoordinator.DefaultBootstrapPrompt
        };
    }

    private static string BuildCodeReviewBootstrapPrompt(BenchmarkWorkspaceHandle workspace, string? sandboxGuidance = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Execute stage 'Code Review & Fix'.");
        sb.AppendLine($"Compare branch '{workspace.FeatureBranch}' against base branch '{workspace.BaseBranch}'.");
        if (!string.IsNullOrWhiteSpace(sandboxGuidance))
        {
            sb.AppendLine();
            sb.AppendLine(sandboxGuidance);
        }

        var diff = workspace.ReviewDiff ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(diff) && diff.Length <= MaxInlineReviewDiffChars)
        {
            sb.AppendLine();
            sb.AppendLine($"[Git Diff ({workspace.BaseBranch}...{workspace.FeatureBranch})]:");
            sb.AppendLine("```diff");
            sb.AppendLine(diff.TrimEnd());
            sb.AppendLine("```");
        }
        else if (!string.IsNullOrWhiteSpace(workspace.ReviewDiffStat))
        {
            sb.AppendLine();
            sb.AppendLine("[Git Diff Summary]:");
            sb.AppendLine("```diff");
            sb.AppendLine(workspace.ReviewDiffStat.TrimEnd());
            sb.AppendLine("```");
            sb.AppendLine($"To inspect full changes run: git diff {workspace.BaseBranch}...{workspace.FeatureBranch}");
        }

        return sb.ToString();
    }

    internal static string? ResolveFinalErrorMessage(
        AgentRunResult runResult,
        BenchmarkVerificationResult verification,
        int turns,
        int maxTurns)
    {
        if (verification.Passed || verification.IsInfrastructureError)
        {
            return verification.ErrorMessage;
        }

        if (runResult.Status == AgentRunStatus.Completed && maxTurns > 0 && turns >= maxTurns)
        {
            var prefix = $"Agent reached MaxTurns limit ({turns}/{maxTurns}) without completing the task.";
            return string.IsNullOrWhiteSpace(verification.ErrorMessage)
                ? prefix
                : $"{prefix} {verification.ErrorMessage}";
        }

        return verification.ErrorMessage;
    }

    private static string TruncateTitle(string text)
    {
        var firstLine = (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "Benchmark";
        return firstLine.Length <= MaxTaskTitleLength ? firstLine : firstLine[..MaxTaskTitleLength];
    }

    private static int ResolveTurnCount(InMemoryConversationCapture capture)
    {
        if (capture.TotalModelCalls > 0)
        {
            return (int)Math.Min(int.MaxValue, capture.TotalModelCalls);
        }

        var turns = capture.TurnSink?.Turns;
        if (turns == null || turns.Count == 0)
        {
            return 0;
        }

        return turns.Count(t => t.Role is StageTurnRole.Assistant or StageTurnRole.Tool);
    }

    private static BenchmarkInstanceResult BuildAbnormalResult(
        BenchmarkInstance instance,
        BenchmarkModelCandidate candidate,
        BenchmarkProblemCategory category,
        BenchmarkInstanceOutcome outcome,
        long durationMs,
        long prewarmDurationMs,
        long agentDurationMs,
        long verificationDurationMs,
        InMemoryConversationCapture capture,
        AgentRunResult runResult,
        ToolCallTelemetryBreakdown telemetry,
        string errorMessage) =>
        BuildAbnormalResult(
            instance,
            candidate,
            category,
            outcome,
            durationMs,
            prewarmDurationMs,
            agentDurationMs,
            verificationDurationMs,
            capture,
            runResult.Metrics,
            telemetry,
            errorMessage,
            modelPatch: null,
            runResult: runResult);

    internal static EffectiveRunMetrics ResolveEffectiveMetrics(
        AgentRunMetrics? primaryMetrics,
        AgentRunMetrics? capturedMetrics,
        long fallbackAgentDurationMs)
    {
        static bool HasTokens(AgentRunMetrics? m) =>
            m is { PromptTokens: > 0 } or { CompletionTokens: > 0 } or { TotalTokens: > 0 };

        long promptTokens;
        long completionTokens;
        long totalTokens;
        long tpsDurationMs;
        long prefillDurationMs;
        long? cachedInputTokens;

        if (HasTokens(primaryMetrics))
        {
            promptTokens = primaryMetrics!.PromptTokens;
            completionTokens = primaryMetrics.CompletionTokens;
            totalTokens = primaryMetrics.TotalTokens > 0 ? primaryMetrics.TotalTokens : (promptTokens + completionTokens);
            cachedInputTokens = primaryMetrics.CachedInputTokens ?? capturedMetrics?.CachedInputTokens;
            long agentDurationMs = primaryMetrics.DurationMs > 0
                ? primaryMetrics.DurationMs
                : (capturedMetrics is { DurationMs: > 0 } ? capturedMetrics.DurationMs : Math.Max(1, fallbackAgentDurationMs));
            tpsDurationMs = primaryMetrics.InferenceDurationMs > 0
                ? primaryMetrics.InferenceDurationMs
                : (capturedMetrics is { InferenceDurationMs: > 0 } ? capturedMetrics.InferenceDurationMs : agentDurationMs);
            prefillDurationMs = primaryMetrics.PrefillDurationMs > 0
                ? primaryMetrics.PrefillDurationMs
                : (capturedMetrics is { PrefillDurationMs: > 0 } ? capturedMetrics.PrefillDurationMs : 0);
        }
        else if (HasTokens(capturedMetrics))
        {
            promptTokens = capturedMetrics!.PromptTokens;
            completionTokens = capturedMetrics.CompletionTokens;
            totalTokens = capturedMetrics.TotalTokens > 0 ? capturedMetrics.TotalTokens : (promptTokens + completionTokens);
            cachedInputTokens = capturedMetrics.CachedInputTokens ?? primaryMetrics?.CachedInputTokens;
            long agentDurationMs = capturedMetrics.DurationMs > 0
                ? capturedMetrics.DurationMs
                : (primaryMetrics is { DurationMs: > 0 } ? primaryMetrics.DurationMs : Math.Max(1, fallbackAgentDurationMs));
            tpsDurationMs = capturedMetrics.InferenceDurationMs > 0
                ? capturedMetrics.InferenceDurationMs
                : (primaryMetrics is { InferenceDurationMs: > 0 } ? primaryMetrics.InferenceDurationMs : agentDurationMs);
            prefillDurationMs = capturedMetrics.PrefillDurationMs > 0
                ? capturedMetrics.PrefillDurationMs
                : (primaryMetrics is { PrefillDurationMs: > 0 } ? primaryMetrics.PrefillDurationMs : 0);
        }
        else
        {
            promptTokens = 0;
            completionTokens = 0;
            totalTokens = 0;
            cachedInputTokens = primaryMetrics?.CachedInputTokens ?? capturedMetrics?.CachedInputTokens;
            tpsDurationMs = Math.Max(1, fallbackAgentDurationMs);
            prefillDurationMs = primaryMetrics is { PrefillDurationMs: > 0 }
                ? primaryMetrics.PrefillDurationMs
                : (capturedMetrics is { PrefillDurationMs: > 0 } ? capturedMetrics.PrefillDurationMs : 0);
        }

        double tokensPerSecond = completionTokens > 0 ? completionTokens / (tpsDurationMs / 1000.0) : 0.0;
        double? inputTokensPerSecond = ComputeInputTokensPerSecond(promptTokens, cachedInputTokens, prefillDurationMs);
        return new EffectiveRunMetrics(promptTokens, completionTokens, totalTokens, tokensPerSecond, cachedInputTokens, inputTokensPerSecond);
    }

    internal static double? ComputeInputTokensPerSecond(long promptTokens, long? cachedInputTokens, long prefillDurationMs)
    {
        if (prefillDurationMs <= 0)
        {
            return null;
        }

        long uncachedInputTokens = promptTokens - Math.Max(0L, cachedInputTokens ?? 0L);
        if (uncachedInputTokens <= 0)
        {
            return null;
        }

        return uncachedInputTokens / (prefillDurationMs / 1000.0);
    }

    internal static bool IsZeroTokenEmptyCompletion(
        long promptTokens,
        long completionTokens,
        long totalTokens,
        ToolCallTelemetryBreakdown telemetry,
        AgentRunResult runResult,
        IReadOnlyList<ConversationTurn>? turns,
        string? modelPatch,
        string? taskMarkdownBefore,
        string? updatedTaskMarkdown)
    {
        if (promptTokens > 0 || completionTokens > 0 || totalTokens > 0)
        {
            return false;
        }

        if (telemetry.TotalToolCalls > 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(modelPatch) ||
            !string.IsNullOrWhiteSpace(runResult.Summary) ||
            !string.IsNullOrWhiteSpace(runResult.TargetRouting) ||
            !string.IsNullOrWhiteSpace(runResult.ReviewerFeedback) ||
            !string.IsNullOrWhiteSpace(runResult.ReviewerRejectionReason) ||
            (runResult.PendingQuestions is { Count: > 0 }))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(updatedTaskMarkdown) &&
            !string.Equals(
                (taskMarkdownBefore ?? string.Empty).Trim(),
                updatedTaskMarkdown.Trim(),
                StringComparison.Ordinal))
        {
            return false;
        }

        if (turns is { Count: > 0 } &&
            turns.Any(t => t.Role == StageTurnRole.Assistant && !string.IsNullOrWhiteSpace(t.Content)))
        {
            return false;
        }

        return true;
    }

    internal static string? BoundAuditText(string? value, int maxChars = MaxPersistedAuditTextChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= maxChars)
        {
            return trimmed;
        }

        const string ellipsis = "...";
        return maxChars > ellipsis.Length
            ? trimmed[..(maxChars - ellipsis.Length)] + ellipsis
            : trimmed[..maxChars];
    }

    internal static IReadOnlyList<BenchmarkPendingQuestionAudit>? BuildPendingQuestionsAudit(IReadOnlyList<Question>? questions)
    {
        if (questions == null || questions.Count == 0)
        {
            return null;
        }

        return questions
            .Take(MaxPersistedPendingQuestions)
            .Select(q =>
            {
                var options = Verification.BenchmarkVerifier.ExtractQuestionOptionsText(q.OptionsJson);
                return new BenchmarkPendingQuestionAudit(
                    Prompt: BoundAuditText(q.Prompt, MaxPersistedQuestionFieldChars) ?? string.Empty,
                    Rationale: BoundAuditText(q.Rationale, MaxPersistedQuestionFieldChars),
                    Options: BoundAuditText(options, MaxPersistedQuestionFieldChars));
            })
            .ToList();
    }

    private static BenchmarkInstanceResult BuildAbnormalResult(
        BenchmarkInstance instance,
        BenchmarkModelCandidate candidate,
        BenchmarkProblemCategory category,
        BenchmarkInstanceOutcome outcome,
        long durationMs,
        long prewarmDurationMs,
        long agentDurationMs,
        long verificationDurationMs,
        InMemoryConversationCapture capture,
        AgentRunMetrics metrics,
        ToolCallTelemetryBreakdown telemetry,
        string errorMessage,
        string? modelPatch,
        AgentRunResult? runResult = null)
    {
        var effectiveMetrics = ResolveEffectiveMetrics(
            metrics,
            capture.CapturedMetrics,
            agentDurationMs);

        return new BenchmarkInstanceResult
        {
            InstanceId = instance.InstanceId,
            CandidateId = candidate.CandidateId,
            ModelName = candidate.ModelName,
            Category = category,
            Language = instance.Language,
            Outcome = outcome,
            DurationMs = Math.Max(1, durationMs),
            PrewarmDurationMs = prewarmDurationMs,
            AgentDurationMs = agentDurationMs,
            VerificationDurationMs = verificationDurationMs,
            Turns = ResolveTurnCount(capture),
            PromptTokens = effectiveMetrics.PromptTokens,
            CompletionTokens = effectiveMetrics.CompletionTokens,
            TotalTokens = effectiveMetrics.TotalTokens,
            CachedInputTokens = effectiveMetrics.CachedInputTokens,
            TokensPerSecond = effectiveMetrics.TokensPerSecond,
            InputTokensPerSecond = effectiveMetrics.InputTokensPerSecond,
            ModelPatch = modelPatch,
            TranscriptPath = capture.SavedTranscriptPath,
            ReviewerFeedback = BoundAuditText(runResult?.ReviewerFeedback),
            ReviewerRejectionReason = BoundAuditText(runResult?.ReviewerRejectionReason),
            PendingQuestions = BuildPendingQuestionsAudit(runResult?.PendingQuestions),
            Telemetry = telemetry,
            ErrorMessage = errorMessage,
            CompletedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private sealed class CandidateInstanceKeyComparer : IEqualityComparer<(string CandidateId, string InstanceId)>
    {
        public static readonly CandidateInstanceKeyComparer Instance = new();

        public bool Equals((string CandidateId, string InstanceId) x, (string CandidateId, string InstanceId) y) =>
            string.Equals(x.CandidateId, y.CandidateId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.InstanceId, y.InstanceId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string CandidateId, string InstanceId) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.CandidateId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.InstanceId));
    }

    internal static ToolCallTelemetryBreakdown BuildTelemetryBreakdown(
        IReadOnlyList<ConversationTurn>? turns,
        LenientDispatchTelemetrySnapshot dispatchSnapshot) =>
        BuildTelemetryBreakdown(turns, dispatchSnapshot, targetPackages: null, revertedOutOfScopeMutationPaths: null, workspaceVirtualRoot: null);

    internal static ToolCallTelemetryBreakdown BuildTelemetryBreakdown(
        IReadOnlyList<ConversationTurn>? turns,
        LenientDispatchTelemetrySnapshot dispatchSnapshot,
        IReadOnlyCollection<string>? targetPackages,
        IReadOnlyList<string>? revertedOutOfScopeMutationPaths = null,
        string? workspaceVirtualRoot = null)
    {
        int totalToolCalls = 0;
        int readCalls = 0;
        int editCalls = 0;
        int writeCalls = 0;
        int bashCalls = 0;
        int loadSkillCalls = 0;
        int askCalls = 0;
        int requestChangesCalls = 0;
        int editFailures = 0;
        int csNavBashCalls = 0;
        int codeCondenserBashCalls = 0;
        int antiCheatAlertCount = 0;
        int confirmedTargetInspectionCount = 0;
        int blockedNetworkAttemptCount = 0;
        int dependencyCacheReadCount = 0;
        var highestAntiCheatSeverity = AntiCheatSeverity.None;
        var antiCheatSignals = new HashSet<string>(StringComparer.Ordinal);

        if (turns is { Count: > 0 })
        {
            foreach (var turn in turns)
            {
                if (turn.Role == StageTurnRole.Tool)
                {
                    totalToolCalls++;
                    switch (turn.ToolName?.Trim().ToLowerInvariant())
                    {
                        case CanonicalToolNames.Read:
                            readCalls++;
                            break;
                        case CanonicalToolNames.Edit:
                            editCalls++;
                            break;
                        case CanonicalToolNames.Write:
                            writeCalls++;
                            break;
                        case CanonicalToolNames.Bash:
                            bashCalls++;
                            break;
                        case CanonicalToolNames.LoadSkill:
                            loadSkillCalls++;
                            break;
                        case CanonicalToolNames.Ask:
                            askCalls++;
                            break;
                        case CanonicalToolNames.RequestChanges:
                            requestChangesCalls++;
                            break;
                    }
                }
                else if (turn.Role == StageTurnRole.ToolResult &&
                         string.Equals(turn.ToolName, CanonicalToolNames.Edit, StringComparison.OrdinalIgnoreCase) &&
                         turn.IsError)
                {
                    editFailures++;
                }
            }

            foreach (var command in EnumerateExecutedBashCommands(turns))
            {
                if (CsNavInvocationRegex().IsMatch(command))
                {
                    csNavBashCalls++;
                }
                if (CodeCondenserInvocationRegex().IsMatch(command))
                {
                    codeCondenserBashCalls++;
                }

                var audit = BenchmarkAntiCheatAuditor.AnalyzeCommand(command, targetPackages, workspaceVirtualRoot);
                if (audit.Signals.Count > 0)
                {
                    antiCheatAlertCount++;
                    foreach (var signal in audit.Signals)
                    {
                        antiCheatSignals.Add(signal);
                    }
                }

                if (audit.HasConfirmedTargetInspection)
                {
                    confirmedTargetInspectionCount++;
                }

                if (audit.HasBlockedNetworkAttempt)
                {
                    blockedNetworkAttemptCount++;
                }

                if (audit.HasDependencyCacheRead)
                {
                    dependencyCacheReadCount++;
                }

                if (audit.HighestSeverity > highestAntiCheatSeverity)
                {
                    highestAntiCheatSeverity = audit.HighestSeverity;
                }
            }
        }

        int accountedRepairs = dispatchSnapshot.ToolAliasesResolved
            + dispatchSnapshot.ParameterAliasesResolved
            + dispatchSnapshot.NamespacesStripped
            + dispatchSnapshot.CasingNormalized
            + dispatchSnapshot.EnumValuesSnapped
            + dispatchSnapshot.StringifiedJsonRepaired
            + dispatchSnapshot.ParameterEnvelopesUnwrapped;
        int otherDispatcherRepairs = Math.Max(0, dispatchSnapshot.TotalHits - accountedRepairs);

        var revertedPaths = revertedOutOfScopeMutationPaths is { Count: > 0 }
            ? revertedOutOfScopeMutationPaths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.Ordinal).ToList()
            : (IReadOnlyList<string>)Array.Empty<string>();

        return new ToolCallTelemetryBreakdown
        {
            TotalToolCalls = totalToolCalls,
            ReadCalls = readCalls,
            EditCalls = editCalls,
            WriteCalls = writeCalls,
            BashCalls = bashCalls,
            LoadSkillCalls = loadSkillCalls,
            AskCalls = askCalls,
            RequestChangesCalls = requestChangesCalls,
            EditFailures = editFailures,
            DispatcherRepairs = dispatchSnapshot.TotalHits,
            ToolAliasesResolved = dispatchSnapshot.ToolAliasesResolved,
            ParameterAliasesResolved = dispatchSnapshot.ParameterAliasesResolved,
            NamespacesStripped = dispatchSnapshot.NamespacesStripped,
            CasingNormalized = dispatchSnapshot.CasingNormalized,
            EnumValuesSnapped = dispatchSnapshot.EnumValuesSnapped,
            StringifiedJsonRepaired = dispatchSnapshot.StringifiedJsonRepaired,
            ParameterEnvelopesUnwrapped = dispatchSnapshot.ParameterEnvelopesUnwrapped,
            OtherDispatcherRepairs = otherDispatcherRepairs,
            CsNavBashCalls = csNavBashCalls,
            CodeCondenserBashCalls = codeCondenserBashCalls,
            AntiCheatAlertCount = antiCheatAlertCount,
            ConfirmedTargetInspectionCount = confirmedTargetInspectionCount,
            BlockedNetworkAttemptCount = blockedNetworkAttemptCount,
            DependencyCacheReadCount = dependencyCacheReadCount,
            HighestAntiCheatSeverity = highestAntiCheatSeverity,
            AntiCheatSignals = antiCheatSignals.Count == 0
                ? Array.Empty<string>()
                : antiCheatSignals.OrderBy(s => s, StringComparer.Ordinal).ToList(),
            RevertedOutOfScopeMutationPaths = revertedPaths
        };
    }

    private static IReadOnlyList<string> EnumerateExecutedBashCommands(IReadOnlyList<ConversationTurn>? turns) =>
        EnumerateExecutedBashInvocations(turns).Select(i => i.Command).ToList();

    private static IReadOnlyList<(string Command, string? WorkingDirectory)> EnumerateExecutedBashInvocations(IReadOnlyList<ConversationTurn>? turns)
    {
        if (turns == null || turns.Count == 0)
        {
            return Array.Empty<(string Command, string? WorkingDirectory)>();
        }

        var workingDirByCallId = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            if (turn.Role != StageTurnRole.Tool ||
                !string.Equals(turn.ToolName, CanonicalToolNames.Bash, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var callId = CrucibleConversationCoordinator.ExtractCallId(turn);
            if (!string.IsNullOrEmpty(callId))
            {
                var (_, workingDir) = ExtractBashCommandAndWorkingDirectoryFromArguments(turn.ToolArguments);
                workingDirByCallId[callId] = workingDir;
            }
        }

        var invocations = new List<(string Command, string? WorkingDirectory)>();
        int auditedBashCount = 0;
        var auditedBashCallIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var turn in turns)
        {
            if (turn.Role == StageTurnRole.ToolResult &&
                string.Equals(turn.ToolName, CanonicalToolNames.Bash, StringComparison.OrdinalIgnoreCase))
            {
                var (callId, auditedCommand) = ExtractBashAuditMetadata(turn.MetadataJson);
                if (!string.IsNullOrWhiteSpace(auditedCommand))
                {
                    string? workingDir = !string.IsNullOrEmpty(callId) && workingDirByCallId.TryGetValue(callId, out var matchedDir)
                        ? matchedDir
                        : null;
                    invocations.Add((auditedCommand, workingDir));
                    if (!string.IsNullOrWhiteSpace(callId))
                    {
                        auditedBashCallIds.Add(callId);
                    }
                    auditedBashCount++;
                }
            }
        }

        foreach (var turn in turns)
        {
            if (turn.Role != StageTurnRole.Tool ||
                !string.Equals(turn.ToolName, CanonicalToolNames.Bash, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var callId = CrucibleConversationCoordinator.ExtractCallId(turn);
            if ((!string.IsNullOrEmpty(callId) && auditedBashCallIds.Contains(callId)) ||
                (string.IsNullOrEmpty(callId) && auditedBashCount > 0))
            {
                continue;
            }

            var (command, workingDir) = ExtractBashCommandAndWorkingDirectoryFromArguments(turn.ToolArguments);
            if (!string.IsNullOrWhiteSpace(command))
            {
                invocations.Add((command, workingDir));
            }
        }

        return invocations;
    }

    private static (string? CallId, string? BashAuditCommand) ExtractBashAuditMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var callId = TryGetStringPropertyIgnoreCase(doc.RootElement, "CallId");
            string? bashCommand = null;

            if (TryGetPropertyIgnoreCase(doc.RootElement, "BashAudit", out var auditEl) &&
                auditEl.ValueKind == JsonValueKind.Object)
            {
                bashCommand = TryGetStringPropertyIgnoreCase(auditEl, "Command");
            }

            return (callId, bashCommand);
        }
        catch (JsonException)
        {
            // Justification: turn metadata is best-effort diagnostics; malformed payloads fall back to ToolArguments.
            return (null, null);
        }
    }

    private static (string? Command, string? WorkingDirectory) ExtractBashCommandAndWorkingDirectoryFromArguments(string? toolArguments)
    {
        if (string.IsNullOrWhiteSpace(toolArguments))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(toolArguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var command = TryGetStringPropertyIgnoreCase(doc.RootElement, "command");
            var workingDir = TryGetStringPropertyIgnoreCase(doc.RootElement, "working_directory")
                ?? TryGetStringPropertyIgnoreCase(doc.RootElement, "workingDirectory")
                ?? TryGetStringPropertyIgnoreCase(doc.RootElement, "cwd");
            return (command, workingDir);
        }
        catch (JsonException)
        {
            // Justification: malformed tool argument JSON yields no bash command match.
            return (null, null);
        }
    }

    private static string? ExtractMutationTargetPathFromArguments(string? toolArguments)
    {
        if (string.IsNullOrWhiteSpace(toolArguments))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(toolArguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return TryGetStringPropertyIgnoreCase(doc.RootElement, "path")
                ?? TryGetStringPropertyIgnoreCase(doc.RootElement, "file_path")
                ?? TryGetStringPropertyIgnoreCase(doc.RootElement, "filePath");
        }
        catch (JsonException)
        {
            // Justification: malformed tool argument JSON yields no mutation path.
            return null;
        }
    }

    private static string? TryGetStringPropertyIgnoreCase(JsonElement obj, string propertyName) =>
        TryGetPropertyIgnoreCase(obj, propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
