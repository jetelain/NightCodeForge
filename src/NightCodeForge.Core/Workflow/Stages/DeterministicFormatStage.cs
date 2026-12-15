namespace NightCodeForge.Core.Workflow.Stages;

using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

/// <summary>
/// Deterministic workflow stage applying code formatting (e.g. dotnet format, ruff format, cargo fmt).
/// Directly fixes code style and formatting so that the agent and reviewer do not need to perform mechanical reformatting.
/// </summary>
public class DeterministicFormatStage : IWorkflowStage
{
    public const string DefaultStageId = StageImplementationTypes.DeterministicFormat;
    public const string FallbackLoopBackStageId = StandardStageIds.Implementation;

    private const int GitProbeTimeoutSeconds = 15;
    private static readonly string[] ScopedDotNetFormatExtensions = [".cs", ".vb"];

    private readonly IExecutionEnvironmentProvider _envProvider;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ILogger<DeterministicFormatStage> _logger;
    private readonly string? _formatCommand;
    private readonly bool? _ignoreFormatFailures;

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
    public string LoopBackStageId { get; set; } = FallbackLoopBackStageId;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public DeterministicFormatStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILogger<DeterministicFormatStage> logger)
        : this(envProvider, pathResolver, logger, null, DefaultStageId, "Deterministic Code Formatting")
    {
    }

    public DeterministicFormatStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver)
        : this(envProvider, pathResolver, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicFormatStage>.Instance, null, DefaultStageId, "Deterministic Code Formatting")
    {
    }

    public DeterministicFormatStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        string? formatCommand,
        string stageId,
        string displayName)
        : this(envProvider, pathResolver, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeterministicFormatStage>.Instance, formatCommand, stageId, displayName)
    {
    }

    public DeterministicFormatStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILogger<DeterministicFormatStage> logger,
        string? formatCommand,
        string stageId,
        string displayName)
        : this(envProvider, pathResolver, logger, formatCommand, stageId, displayName, null)
    {
    }

    public DeterministicFormatStage(
        IExecutionEnvironmentProvider envProvider,
        IWorkspacePathResolver pathResolver,
        ILogger<DeterministicFormatStage> logger,
        string? formatCommand,
        string stageId,
        string displayName,
        bool? ignoreFormatFailures)
    {
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _formatCommand = formatCommand;
        StageId = !string.IsNullOrWhiteSpace(stageId) ? stageId : DefaultStageId;
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : "Deterministic Code Formatting";
        _ignoreFormatFailures = ignoreFormatFailures;
    }

    public async Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to resolve execution environment.");

        var bag = context.DataBag;
        bag.Remove(PipelineDataBagKeys.FormatFailureReason);

        var repoPath = workspace.RepositoryPath;
        var workDir = DeterministicStagePathHelper.ResolveExecutionWorkDir(context);
        var hostWorkDir = DeterministicStagePathHelper.ResolveHostPath(workDir, workspace, _pathResolver);
        var hostRepoPath = DeterministicStagePathHelper.ResolveHostPath(repoPath, workspace, _pathResolver);
        var configRoot = DeterministicStagePathHelper.ResolveConfigRoot(hostWorkDir, hostRepoPath);

        var config = CodeStackPresets.ResolveConfig(configRoot, bag, _logger);
        var command = _formatCommand ?? config.FormatCommand;
        var ignoreFailures = _ignoreFormatFailures ?? config.IgnoreFormatFailures ?? true;

        if (string.IsNullOrWhiteSpace(command))
        {
            var skipMsg = "Deterministic code formatting step skipped: no format command configured for workspace stack.";
            _logger.LogInformation("{Message}", skipMsg);
            bag.Set(PipelineDataBagKeys.StageCommand(StageId), $"{DeterministicStageConstants.FormatSubStage}{DeterministicStageConstants.SkippedCommandSuffix}");
            bag.Set(PipelineDataBagKeys.StageOutput(StageId), skipMsg);
            return StageExecutionResult.Success();
        }

        var effectiveEnv = await _envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, context.ForgeTask?.Id, cancellationToken)
            ?? throw new InvalidOperationException($"No execution environment could be resolved for workspace #{workspace.Id}.");

        var baseBranch = !string.IsNullOrWhiteSpace(context.ForgeTask?.BaseBranch)
            ? context.ForgeTask.BaseBranch
            : config.BaseBranch;
        var (shouldSkip, scopedCommand) = await TryScopeDotNetFormatCommandAsync(
            command,
            effectiveEnv,
            workDir,
            hostWorkDir,
            baseBranch,
            cancellationToken);

        if (shouldSkip)
        {
            var skipMsg = "Deterministic code formatting skipped: no changed .cs/.vb files in task diff.";
            _logger.LogInformation("{Message}", skipMsg);
            bag.Set(PipelineDataBagKeys.StageCommand(StageId), $"{command}{DeterministicStageConstants.SkippedCommandSuffix}");
            bag.Set(PipelineDataBagKeys.StageOutput(StageId), skipMsg);
            return StageExecutionResult.Success();
        }

        command = scopedCommand;

        var configuredTimeout = workspace.BuildTimeoutSeconds ?? config.BuildTimeoutSeconds ?? WorkflowDefaults.DefaultFormatTimeoutSeconds;
        var timeout = Math.Max(WorkflowDefaults.DefaultFormatTimeoutSeconds, configuredTimeout);
        var res = await effectiveEnv.ExecuteAsync(command, workDir, timeoutSeconds: timeout, cancellationToken: cancellationToken);
        var fullOutput = string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardOutput
            : $"{res.StandardOutput}\n{res.StandardError}";

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), command);
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(fullOutput));

        if (!res.Success)
        {
            var errorDetail = !string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardError : res.StandardOutput;

            // If the formatting command fails due to missing runner tool or script, treat as non-blocking warning
            if (errorDetail.Contains("Missing script", StringComparison.OrdinalIgnoreCase) ||
                errorDetail.Contains("command not found", StringComparison.OrdinalIgnoreCase) ||
                errorDetail.Contains("not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase))
            {
                var skipMsg = $"Deterministic code formatting command '{command}' is not available in workspace environment; skipped: {errorDetail}".Trim();
                _logger.LogWarning("{Message}", skipMsg);
                bag.Set(PipelineDataBagKeys.StageCommand(StageId), $"{command}{DeterministicStageConstants.UnavailableCommandSuffix}");
                bag.Set(PipelineDataBagKeys.StageOutput(StageId), skipMsg);
                return StageExecutionResult.Success();
            }

            if (ignoreFailures)
            {
                var warnMsg = $"Deterministic code formatting command '{command}' failed with exit code {res.ExitCode} (ignored): {errorDetail}".Trim();
                _logger.LogWarning("{Message}", warnMsg);
                bag.Set(PipelineDataBagKeys.StageCommand(StageId), $"{command}{DeterministicStageConstants.FailedIgnoredCommandSuffix}");
                bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(warnMsg));
                bag.Remove(PipelineDataBagKeys.FormatFailureReason);
                return StageExecutionResult.Success();
            }

            var errorMsg = $"Code formatter failed with exit code {res.ExitCode}: {errorDetail}".Trim();
            bag.Set(PipelineDataBagKeys.FormatFailureReason, errorMsg);
            var targetStage = bag.Get<string>(PipelineDataBagKeys.LoopBackId) ?? LoopBackStageId;
            return StageExecutionResult.Failure(errorMsg, targetStage);
        }

        bag.Remove(PipelineDataBagKeys.FormatFailureReason);
        return StageExecutionResult.Success();
    }

    private async Task<(bool ShouldSkip, string EffectiveCommand)> TryScopeDotNetFormatCommandAsync(
        string command,
        IExecutionEnvironment env,
        string workDir,
        string? hostWorkDir,
        string? baseBranch,
        CancellationToken cancellationToken)
    {
        if (!DotNetCliCommandHelper.IsSingleDotNetSubcommand(command, "format") ||
            DotNetCliCommandHelper.ContainsOptionBeforeSeparator(command, "--include") ||
            DotNetCliCommandHelper.ContainsOptionBeforeSeparator(command, "--no-restore"))
        {
            return (false, command);
        }

        var workTreeProbe = await env.ExecuteAsync(
            "git rev-parse --is-inside-work-tree",
            workDir,
            timeoutSeconds: GitProbeTimeoutSeconds,
            cancellationToken: cancellationToken);

        if (!workTreeProbe.Success ||
            !string.Equals(workTreeProbe.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return (false, command);
        }

        var candidateFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool branchDiffFailed = false;

        if (!string.IsNullOrWhiteSpace(baseBranch) && IsSafeGitRef(baseBranch))
        {
            var trimmedBase = baseBranch.Trim();
            var branchDiff = await env.ExecuteAsync(
                $"git -c core.quotepath=false diff --name-only --diff-filter=ACMR {trimmedBase}...HEAD",
                workDir,
                timeoutSeconds: GitProbeTimeoutSeconds,
                cancellationToken: cancellationToken);
            if (!branchDiff.Success && !trimmedBase.Contains('/', StringComparison.Ordinal))
            {
                branchDiff = await env.ExecuteAsync(
                    $"git -c core.quotepath=false diff --name-only --diff-filter=ACMR origin/{trimmedBase}...HEAD",
                    workDir,
                    timeoutSeconds: GitProbeTimeoutSeconds,
                    cancellationToken: cancellationToken);
            }

            if (branchDiff.Success)
            {
                CollectMatchingFormatFiles(branchDiff.StandardOutput, candidateFiles);
            }
            else
            {
                branchDiffFailed = true;
            }
        }

        var workingDiff = await env.ExecuteAsync(
            "git -c core.quotepath=false diff --name-only --diff-filter=ACMR HEAD",
            workDir,
            timeoutSeconds: GitProbeTimeoutSeconds,
            cancellationToken: cancellationToken);
        bool workingDiffSucceeded = workingDiff.Success;
        if (workingDiff.Success)
        {
            CollectMatchingFormatFiles(workingDiff.StandardOutput, candidateFiles);
        }
        else
        {
            var stagedDiff = await env.ExecuteAsync(
                "git -c core.quotepath=false diff --cached --name-only --diff-filter=ACMR",
                workDir,
                timeoutSeconds: GitProbeTimeoutSeconds,
                cancellationToken: cancellationToken);
            var unstagedDiff = await env.ExecuteAsync(
                "git -c core.quotepath=false diff --name-only --diff-filter=ACMR",
                workDir,
                timeoutSeconds: GitProbeTimeoutSeconds,
                cancellationToken: cancellationToken);

            if (stagedDiff.Success)
            {
                CollectMatchingFormatFiles(stagedDiff.StandardOutput, candidateFiles);
            }

            if (unstagedDiff.Success)
            {
                CollectMatchingFormatFiles(unstagedDiff.StandardOutput, candidateFiles);
            }

            workingDiffSucceeded = stagedDiff.Success && unstagedDiff.Success;
        }

        var untracked = await env.ExecuteAsync(
            "git -c core.quotepath=false ls-files --others --exclude-standard",
            workDir,
            timeoutSeconds: GitProbeTimeoutSeconds,
            cancellationToken: cancellationToken);
        if (untracked.Success)
        {
            CollectMatchingFormatFiles(untracked.StandardOutput, candidateFiles);
        }

        var checkHostExistence = !string.IsNullOrWhiteSpace(hostWorkDir) && Directory.Exists(hostWorkDir);
        var existingFiles = candidateFiles
            .Where(relPath => !checkHostExistence || File.Exists(Path.Combine(hostWorkDir!, relPath.Replace('/', Path.DirectorySeparatorChar))))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (existingFiles.Count == 0)
        {
            if (!branchDiffFailed && workingDiffSucceeded && untracked.Success)
            {
                return (true, command);
            }

            _logger.LogWarning(
                "Git diff scoping for dotnet format was incomplete (branchDiffFailed={BranchDiffFailed}, workingDiffSucceeded={WorkingDiffSucceeded}, untrackedSucceeded={UntrackedSucceeded}); falling back to unscoped formatting.",
                branchDiffFailed,
                workingDiffSucceeded,
                untracked.Success);
            return (false, command);
        }

        var options = new List<string>(existingFiles.Count + 2)
        {
            "--no-restore",
            "--include"
        };
        foreach (var file in existingFiles)
        {
            options.Add(DotNetCliCommandHelper.FormatPathArgument(file));
        }

        var scopedCommand = DotNetCliCommandHelper.InsertOptionsBeforeSeparator(command, options);
        return (false, scopedCommand);
    }

    private static void CollectMatchingFormatFiles(string stdout, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return;
        }

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = rawLine.Trim('"').Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            var ext = Path.GetExtension(normalized);
            if (ScopedDotNetFormatExtensions.Any(allowed => string.Equals(ext, allowed, StringComparison.OrdinalIgnoreCase)))
            {
                target.Add(normalized);
            }
        }
    }

    private static bool IsSafeGitRef(string gitRef)
    {
        var trimmed = gitRef.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('-'))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '/' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
