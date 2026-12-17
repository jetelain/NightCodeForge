using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Cohesive identity and command configuration for <see cref="DeterministicBuildStage"/>.
/// </summary>
public sealed record DeterministicBuildStageOptions(string BuildCommand, string StageId, string DisplayName)
{
    public static readonly DeterministicBuildStageOptions Default = new(
        DeterministicBuildStage.DefaultBuildCommand,
        DeterministicBuildStage.DefaultStageId,
        DeterministicBuildStage.DefaultDisplayName);
}

/// <summary>
/// Deterministic workflow stage executing project build (e.g. dotnet build) purely on CPU with 0 GPU tokens.
/// Validates compilation cleanliness, records warning counts into PipelineDataBag, and triggers JIT model preloading.
/// </summary>
public partial class DeterministicBuildStage : IWorkflowStage
{
    public const string DefaultStageId = StageImplementationTypes.DeterministicBuild;
    public const string DefaultBuildCommand = DeterministicStageConstants.DefaultBuildCommand;
    public const string DefaultDisplayName = "Deterministic Build & Compilation Gate";
    public const string FallbackLoopBackStageId = StandardStageIds.Implementation;

    private const string BuildSucceededSummaryMarker = "Build succeeded.";
    private const string BuildFailedSummaryMarker = "Build FAILED.";
    private const string TimeElapsedSummaryMarker = "Time Elapsed";

    [GeneratedRegex(@"(?:\(\d+(?:,\d+(?:,\d+,\d+)?)?\):\s*warning\s+([A-Za-z0-9_-]+):\s*(.+)|\bwarning\s+((?=[A-Za-z0-9_-]*\d)[A-Za-z0-9_-]+):\s*(.+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WarningRegex();

    [GeneratedRegex(@"(?:\(\d+(?:,\d+(?:,\d+,\d+)?)?\):\s*error\s+([A-Za-z0-9_-]+):\s*(.+)|\berror\s+((?=[A-Za-z0-9_-]*\d)[A-Za-z0-9_-]+):\s*(.+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorRegex();

    private readonly IExecutionEnvironmentProvider _envProvider;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ILlmModelPreloadService? _preloadService;
    private readonly IBackgroundTaskRunner _backgroundTaskRunner;
    private readonly ILogger<DeterministicBuildStage> _logger;
    private readonly string _buildCommand;
    private readonly IWorkspaceRepository? _workspaceRepository;
    private readonly IGlobalOptimizationSettingsService? _globalOptimizationSettings;
    private readonly IMachineRoutingOverrideProvider _routingOverrideProvider;
    private readonly ILlmPreloadContextIntentResolver? _contextIntentResolver;

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
    public string LoopBackStageId { get; set; } = FallbackLoopBackStageId;

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, DeterministicBuildStageOptions.Default, null, null, NoOpMachineRoutingOverrideProvider.Instance)
    {
    }

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        IWorkspaceRepository? workspaceRepository,
        IGlobalOptimizationSettingsService? globalOptimizationSettings)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, DeterministicBuildStageOptions.Default, workspaceRepository, globalOptimizationSettings, NoOpMachineRoutingOverrideProvider.Instance)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        IWorkspaceRepository? workspaceRepository,
        IGlobalOptimizationSettingsService? globalOptimizationSettings,
        IMachineRoutingOverrideProvider routingOverrideProvider)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, DeterministicBuildStageOptions.Default, workspaceRepository, globalOptimizationSettings, routingOverrideProvider)
    {
    }

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        DeterministicBuildStageOptions options)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, options, null, null, NoOpMachineRoutingOverrideProvider.Instance)
    {
    }

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        DeterministicBuildStageOptions options,
        IWorkspaceRepository? workspaceRepository,
        IGlobalOptimizationSettingsService? globalOptimizationSettings)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, options, workspaceRepository, globalOptimizationSettings, NoOpMachineRoutingOverrideProvider.Instance)
    {
    }

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        DeterministicBuildStageOptions options,
        IWorkspaceRepository? workspaceRepository,
        IGlobalOptimizationSettingsService? globalOptimizationSettings,
        IMachineRoutingOverrideProvider routingOverrideProvider)
        : this(envProvider, pathResolver, preloadService, backgroundTaskRunner, logger, options, workspaceRepository, globalOptimizationSettings, routingOverrideProvider, null)
    {
    }

    public DeterministicBuildStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILlmModelPreloadService? preloadService,
        IBackgroundTaskRunner backgroundTaskRunner,
        ILogger<DeterministicBuildStage> logger,
        DeterministicBuildStageOptions options,
        IWorkspaceRepository? workspaceRepository,
        IGlobalOptimizationSettingsService? globalOptimizationSettings,
        IMachineRoutingOverrideProvider routingOverrideProvider,
        ILlmPreloadContextIntentResolver? contextIntentResolver)
    {
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _preloadService = preloadService;
        _backgroundTaskRunner = backgroundTaskRunner ?? throw new ArgumentNullException(nameof(backgroundTaskRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(options);
        _buildCommand = !string.IsNullOrWhiteSpace(options.BuildCommand) ? options.BuildCommand : DefaultBuildCommand;
        StageId = !string.IsNullOrWhiteSpace(options.StageId) ? options.StageId : DefaultStageId;
        DisplayName = !string.IsNullOrWhiteSpace(options.DisplayName) ? options.DisplayName : DefaultDisplayName;
        _workspaceRepository = workspaceRepository;
        _globalOptimizationSettings = globalOptimizationSettings;
        _routingOverrideProvider = routingOverrideProvider ?? throw new ArgumentNullException(nameof(routingOverrideProvider));
        _contextIntentResolver = contextIntentResolver;
    }

    public async Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to resolve execution environment.");

        var bag = context.DataBag;

        // Reset previous build failure metrics so stale errors do not carry over
        bag.Remove(PipelineDataBagKeys.CompilerErrors);
        bag.Remove(PipelineDataBagKeys.BuildFailureReason);
        bag.Remove(PipelineDataBagKeys.WarningsCurrentTotal);
        bag.Remove(PipelineDataBagKeys.WarningsNew);

        var repoPath = workspace.RepositoryPath;
        var workDir = DeterministicStagePathHelper.ResolveExecutionWorkDir(context);
        var hostWorkDir = DeterministicStagePathHelper.ResolveHostPath(workDir, workspace, _pathResolver);
        var hostRepoPath = DeterministicStagePathHelper.ResolveHostPath(repoPath, workspace, _pathResolver);
        var configRoot = DeterministicStagePathHelper.ResolveConfigRoot(hostWorkDir, hostRepoPath);

        var config = CodeStackPresets.ResolveConfig(configRoot, bag, _logger);
        var command = config.BuildCommand ?? _buildCommand;

        // Trigger JIT model preloading asynchronously for the next agentic stage's model
        if (_preloadService != null)
        {
            AgentProfile? nextProfile = null;
            if (context.Pipeline != null)
            {
                // Find matching pipeline stage: exact match or prefix of composite sub-stage
                var currentPipelineStage = context.Pipeline.Stages.FirstOrDefault(s =>
                    string.Equals(s.StageId, StageId, StringComparison.OrdinalIgnoreCase) ||
                    StageId.StartsWith($"{s.StageId}-", StringComparison.OrdinalIgnoreCase));

                var nextStage = currentPipelineStage != null ? context.Pipeline.GetNextStage(currentPipelineStage.StageId) : null;
                while (nextStage != null && nextStage.Kind != WorkflowStageKind.Agentic)
                {
                    nextStage = context.Pipeline.GetNextStage(nextStage.StageId);
                }

                if (nextStage != null)
                {
                    nextProfile = context.Workspace?.AgentProfiles?.FirstOrDefault(p =>
                        p.MatchesStage(nextStage.StageId, context.Workspace?.Id) ||
                        string.Equals(p.Name, nextStage.StageId, StringComparison.OrdinalIgnoreCase));

                    if (nextProfile == null && _workspaceRepository != null && context.Workspace != null)
                    {
                        try
                        {
                            nextProfile = await _workspaceRepository.GetEffectiveAgentProfileAsync(context.Workspace.Id, nextStage.StageId, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Failed resolving effective agent profile for next stage '{StageId}' via workspace repository.", nextStage.StageId);
                        }
                    }

                    if (nextProfile == null)
                    {
                        _logger.LogInformation("No matching agent profile found for next stage '{StageId}'. Skipping JIT model preload.", nextStage.StageId);
                    }
                }
                else
                {
                    _logger.LogInformation("No subsequent agentic stage found after '{StageId}'. Skipping JIT model preload.", StageId);
                }
            }

            var baseEffectiveProfile = nextProfile ?? context.CurrentProfile;
            var taskDifficulty = context.ForgeTask?.Difficulty ?? TaskDifficulty.Standard;
            var effectiveProfile = baseEffectiveProfile != null && taskDifficulty != TaskDifficulty.Standard
                ? baseEffectiveProfile.ResolveForDifficulty(taskDifficulty)
                : baseEffectiveProfile;

            var effectiveOptimizationFlags = effectiveProfile?.OptimizationFlags
                ?? bag.Get<LocalOptimizationFlags>(PipelineDataBagKeys.OptimizationFlags)
                ?? _globalOptimizationSettings?.GetFlags();
            var isPreloadEnabled = effectiveOptimizationFlags?.JitModelPreload ?? true;
            var isCrucibleHarness = effectiveProfile != null &&
                (string.IsNullOrWhiteSpace(effectiveProfile.HarnessId) ||
                 string.Equals(effectiveProfile.HarnessId, StandardHarnessIds.Crucible, StringComparison.OrdinalIgnoreCase));

            if (isPreloadEnabled && isCrucibleHarness && effectiveProfile != null && !string.IsNullOrWhiteSpace(effectiveProfile.ModelName))
            {
                var modelToPreload = effectiveProfile.ModelName;
                int? contextIntent = effectiveProfile.ContextWindowTokens is > 0 ? effectiveProfile.ContextWindowTokens : null;
                var effectiveRoutingTarget = MachineRoutingOverrideResolver.Apply(effectiveProfile.RoutingTarget, _routingOverrideProvider.CurrentOverride);
                string? target = effectiveRoutingTarget != OllamaRoutingTarget.Auto ? effectiveRoutingTarget.ToString() : null;

                var preloadOptions = new ModelPreloadOptions(
                    KeepAliveSeconds: null,
                    ContextIntentTokens: contextIntent,
                    Target: target,
                    TaskId: context.ForgeTask?.Id,
                    StageId: StageId);

                _backgroundTaskRunner.RunTracked(
                    async ct =>
                    {
                        var effectiveContextIntent = _contextIntentResolver != null
                            ? await _contextIntentResolver.ResolveContextIntentTokensAsync(
                                modelToPreload,
                                contextIntent,
                                defaultFallbackTokens: null,
                                ct).ConfigureAwait(false)
                            : contextIntent;
                        var effectivePreloadOptions = effectiveContextIntent == preloadOptions.ContextIntentTokens
                            ? preloadOptions
                            : preloadOptions with { ContextIntentTokens = effectiveContextIntent };
                        await _preloadService.PreloadModelAsync(modelToPreload, effectivePreloadOptions, ct).ConfigureAwait(false);
                    },
                    $"PreloadModel.{modelToPreload}",
                    cancellationToken);
            }
        }

        var effectiveEnv = await _envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, context.ForgeTask?.Id, cancellationToken)
            ?? throw new InvalidOperationException($"No execution environment could be resolved for workspace #{workspace.Id}.");

        var timeout = workspace.BuildTimeoutSeconds ?? config.BuildTimeoutSeconds ?? WorkflowDefaults.DefaultBuildTimeoutSeconds;
        bag.Set(PipelineDataBagKeys.BuildTimeoutSeconds, timeout);

        var res = await effectiveEnv.ExecuteAsync(command, workDir, timeoutSeconds: timeout, cancellationToken: cancellationToken);

        var fullOutput = string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardOutput
            : $"{res.StandardOutput}\n{res.StandardError}";

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), command);
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(fullOutput));

        // Count warnings (excluding MSBuild trailing summary duplicates)
        var warnings = ParseBuildWarnings(fullOutput);
        var warningCount = warnings.Count;
        bag.Set(PipelineDataBagKeys.WarningsCurrentTotal, warningCount);

        var warningLines = warnings.Distinct(StringComparer.Ordinal).Take(20).ToList();
        bag.Set(PipelineDataBagKeys.WarningsNew, warningLines);

        if (res.Success && !bag.TryGet<int>(PipelineDataBagKeys.WarningsBaselineTotal, out _))
        {
            bag.Set(PipelineDataBagKeys.WarningsBaselineTotal, warningCount);
        }

        if (!res.Success)
        {
            bool isTimeout = res.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode ||
                             res.Truncated && (res.StandardError.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                                               res.StandardOutput.Contains("timed out", StringComparison.OrdinalIgnoreCase));

            if (isTimeout)
            {
                var timeoutMsg = $"Deterministic build timed out after {timeout} seconds. Build failed to terminate within the configured limit.";
                bag.Set(PipelineDataBagKeys.CompilerErrors, new List<string> { timeoutMsg });
                bag.Set(PipelineDataBagKeys.BuildFailureReason, timeoutMsg);
                var target = bag.Get<string>(PipelineDataBagKeys.LoopBackId) ?? LoopBackStageId;
                return StageExecutionResult.Failure(timeoutMsg, target);
            }

            var errorList = ParseBuildErrors(fullOutput).Take(10).ToList();
            bag.Set(PipelineDataBagKeys.CompilerErrors, errorList);

            var errorMsg = errorList.Count > 0
                ? $"Deterministic build failed with exit code {res.ExitCode}. {errorList.Count} compiler error(s) detected."
                : $"Deterministic build failed with exit code {res.ExitCode}. Output: {fullOutput.Trim()}";
            bag.Set(PipelineDataBagKeys.BuildFailureReason, errorMsg);
            var targetStage = bag.Get<string>(PipelineDataBagKeys.LoopBackId) ?? LoopBackStageId;
            return StageExecutionResult.Failure(errorMsg, targetStage);
        }

        bag.Remove(PipelineDataBagKeys.CompilerErrors);
        bag.Remove(PipelineDataBagKeys.BuildFailureReason);
        return StageExecutionResult.Success();
    }

    public static IReadOnlyList<string> ParseBuildWarnings(string output) =>
        ExtractDiagnostics(output, WarningRegex(), deduplicate: false);

    public static IReadOnlyList<string> ParseBuildErrors(string output) =>
        ExtractDiagnostics(output, ErrorRegex(), deduplicate: true);

    private static IReadOnlyList<string> ExtractDiagnostics(string output, Regex pattern, bool deduplicate)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var collected = new List<string>();
        var blockPreSummary = new List<string>();
        var blockPostSummary = new List<string>();
        bool inTrailingSummary = false;

        void FlushCurrentBlock()
        {
            collected.AddRange(blockPreSummary.Count > 0 ? blockPreSummary : blockPostSummary);
            blockPreSummary.Clear();
            blockPostSummary.Clear();
        }

        foreach (var rawLine in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith(BuildSucceededSummaryMarker, StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(BuildFailedSummaryMarker, StringComparison.OrdinalIgnoreCase))
            {
                inTrailingSummary = true;
                continue;
            }

            if (inTrailingSummary && trimmed.StartsWith(TimeElapsedSummaryMarker, StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrentBlock();
                inTrailingSummary = false;
                continue;
            }

            var match = pattern.Match(rawLine);
            if (!match.Success)
            {
                continue;
            }

            var value = match.Value.Trim();
            if (inTrailingSummary)
            {
                blockPostSummary.Add(value);
            }
            else
            {
                blockPreSummary.Add(value);
            }
        }

        FlushCurrentBlock();
        return deduplicate
            ? collected.Distinct(StringComparer.Ordinal).ToList()
            : collected;
    }
}
