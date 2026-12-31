using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Deterministic path-scope guardrail verifying that all changed, added, renamed, deleted, and untracked files
/// satisfy configured glob allowlists and do not match denylists. Violations fail and loop back to the configured
/// remediation stage with exact violating paths and remediation instructions.
/// </summary>
public sealed class DeterministicPathScopeStage : IWorkflowStage
{
    public const string DefaultStageId = StageImplementationTypes.DeterministicPathScope;
    public const string DefaultDisplayName = "Deterministic Path-Scope Guardrail";
    public const string GateName = DeterministicStageConstants.PathScopeSubStage;
    public const string AllowPatternsParam = "AllowPatterns";
    public const string DenyPatternsParam = "DenyPatterns";
    public const string DefaultDiffCommandLabel = DeterministicStageConstants.DefaultPathScopeCommand;

    private static readonly char[] PatternSeparators = [',', ';', '\r', '\n'];
    private static readonly JsonSerializerOptions MetadataJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IExecutionEnvironmentProvider _envProvider;
    private readonly IAgentActivityStreamer _activityStreamer;
    private readonly ILogger<DeterministicPathScopeStage> _logger;
    private readonly DeterministicStageConfig _stageConfig;

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
    public string? LoopBackStageId => _stageConfig.LoopBackStageId;

    public DeterministicPathScopeStage(
        IExecutionEnvironmentProvider envProvider,
        IAgentActivityStreamer activityStreamer,
        ILogger<DeterministicPathScopeStage> logger,
        DeterministicStageConfig stageConfig,
        string stageId,
        string displayName)
    {
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stageConfig = stageConfig ?? throw new ArgumentNullException(nameof(stageConfig));
        StageId = !string.IsNullOrWhiteSpace(stageId) ? stageId : DefaultStageId;
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : DefaultDisplayName;
    }

    public async Task<StageExecutionResult> ExecuteAsync(
        PipelineContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to run path-scope guardrail.");
        var task = context.ForgeTask ?? throw new InvalidOperationException("ForgeTask is required to run path-scope guardrail.");

        var allowPatterns = ParsePatterns(_stageConfig.ExtraParameters, AllowPatternsParam);
        if (allowPatterns.Count == 0)
        {
            throw new WorkflowValidationException(
                $"Path-scope stage '{StageId}' requires a non-empty '{AllowPatternsParam}' parameter in ConfigurationJson.ExtraParameters.");
        }

        var denyPatterns = ParsePatterns(_stageConfig.ExtraParameters, DenyPatternsParam);
        var baseBranch = !string.IsNullOrWhiteSpace(task.BaseBranch)
            ? task.BaseBranch.Trim()
            : WorkflowDefaults.DefaultBaseBranch;
        var workDir = DeterministicStagePathHelper.ResolveExecutionWorkDir(context);
        var securityTier = task.Status == TaskOverallStatus.Triage
            ? SandboxSecurityTier.RestrictedReadOnly
            : SandboxSecurityTier.Standard;

        var env = await _envProvider
            .GetEnvironmentAsync(workspace, securityTier, task.Id, cancellationToken)
            .ConfigureAwait(false);

        var diffCommand = BuildDiffCommand(baseBranch);
        var statusCommand = "git -c core.quotepath=false status --porcelain=v1 -uall";
        var combinedCommand = $"{diffCommand}{DeterministicStageConstants.CommandChainSeparator}{statusCommand}";
        var timeoutSeconds = _stageConfig.TimeoutSeconds > 0 ? _stageConfig.TimeoutSeconds : 120;

        var diffResult = await env
            .ExecuteAsync(diffCommand, workDir, timeoutSeconds, environmentVariables: null, cancellationToken)
            .ConfigureAwait(false);

        if (!diffResult.Success)
        {
            var errMsg = $"Path-scope guardrail failed executing '{diffCommand}' (exit {diffResult.ExitCode}): {diffResult.StandardError.Trim()}";
            _logger.LogError("{Error} (Task #{TaskId}, Stage '{StageId}')", errMsg, task.Id, StageId);
            context.DataBag.Set(PipelineDataBagKeys.StageCommand(StageId), combinedCommand);
            context.DataBag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(errMsg));
            await EmitGateResultTelemetryAsync(task.Id, passed: false, errMsg, cancellationToken).ConfigureAwait(false);
            return StageExecutionResult.Failure(errMsg, loopBackStageId: LoopBackStageId);
        }

        var statusResult = await env
            .ExecuteAsync(statusCommand, workDir, timeoutSeconds, environmentVariables: null, cancellationToken)
            .ConfigureAwait(false);

        if (!statusResult.Success)
        {
            var errMsg = $"Path-scope guardrail failed executing '{statusCommand}' (exit {statusResult.ExitCode}): {statusResult.StandardError.Trim()}";
            _logger.LogError("{Error} (Task #{TaskId}, Stage '{StageId}')", errMsg, task.Id, StageId);
            context.DataBag.Set(PipelineDataBagKeys.StageCommand(StageId), combinedCommand);
            context.DataBag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(errMsg));
            await EmitGateResultTelemetryAsync(task.Id, passed: false, errMsg, cancellationToken).ConfigureAwait(false);
            return StageExecutionResult.Failure(errMsg, loopBackStageId: LoopBackStageId);
        }

        var touchedPaths = CollectTouchedPaths(diffResult.StandardOutput, statusResult.StandardOutput);
        var violations = EvaluatePaths(touchedPaths, allowPatterns, denyPatterns);
        var passed = violations.Count == 0;

        string summary;
        string? remediationFeedback = null;
        string stageOutput;

        if (passed)
        {
            summary = $"Path-scope guardrail passed: checked {touchedPaths.Count} touched file(s), 0 violation(s).";
            stageOutput = FormatPassedOutput(summary, touchedPaths, allowPatterns, denyPatterns);
            context.DataBag.Remove(PipelineDataBagKeys.PathScopeViolations);
            context.DataBag.Remove(PipelineDataBagKeys.PathScopeRemediationFeedback);
        }
        else
        {
            summary = $"Path-scope guardrail failed: {violations.Count} of {touchedPaths.Count} touched file(s) violated scope.";
            remediationFeedback = BuildRemediationFeedback(violations, allowPatterns, denyPatterns, baseBranch);
            stageOutput = remediationFeedback;
            context.DataBag.Set(PipelineDataBagKeys.PathScopeViolations, violations.Select(v => v.Path).ToList());
            context.DataBag.Set(PipelineDataBagKeys.PathScopeRemediationFeedback, remediationFeedback);
        }

        var report = new PathScopeReport
        {
            StageId = StageId,
            Passed = passed,
            AutoMergeDowngraded = false,
            AllowPatterns = allowPatterns,
            DenyPatterns = denyPatterns,
            CheckedPaths = touchedPaths,
            Violations = violations,
            Summary = summary,
            RemediationFeedback = remediationFeedback,
            EvaluatedAt = DateTime.UtcNow
        };

        context.DataBag.Set(PipelineDataBagKeys.PathScopeReport, report);
        context.DataBag.Set(PipelineDataBagKeys.StageCommand(StageId), combinedCommand);
        context.DataBag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(stageOutput));
        context.DataBag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), JsonSerializer.Serialize(report, MetadataJsonOptions));

        await EmitGateResultTelemetryAsync(task.Id, passed, summary, cancellationToken).ConfigureAwait(false);

        if (passed)
        {
            return StageExecutionResult.Success();
        }

        return StageExecutionResult.Failure(summary, loopBackStageId: LoopBackStageId);
    }

    public static IReadOnlyList<string> ParsePatterns(IReadOnlyDictionary<string, string>? extraParameters, string key)
    {
        if (extraParameters == null || extraParameters.Count == 0)
        {
            return Array.Empty<string>();
        }

        string? rawValue = null;
        foreach (var kvp in extraParameters)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                rawValue = kvp.Value;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return Array.Empty<string>();
        }

        return rawValue
            .Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizePath)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<string> CollectTouchedPaths(string? diffNameStatusOutput, string? statusPorcelainOutput)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in ParseDiffNameStatusOutput(diffNameStatusOutput))
        {
            paths.Add(path);
        }

        foreach (var path in ParseStatusPorcelainOutput(statusPorcelainOutput))
        {
            paths.Add(path);
        }

        return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> ParseDiffNameStatusOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var status = parts[0].Trim();
            var isRenameOrCopy = status.StartsWith('R') || status.StartsWith('C');
            results.Add(NormalizePath(UnquoteGitPath(parts[1])));
            if (isRenameOrCopy && parts.Length >= 3)
            {
                results.Add(NormalizePath(UnquoteGitPath(parts[2])));
            }
        }

        return results.Where(p => p.Length > 0).ToList();
    }

    public static IReadOnlyList<string> ParseStatusPorcelainOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            if (rawLine.Length < 4)
            {
                continue;
            }

            var statusCode = rawLine[..2];
            var remainder = rawLine[3..].Trim();
            if (remainder.Length == 0)
            {
                continue;
            }

            var isRenameOrCopy = statusCode.Contains('R') || statusCode.Contains('C');
            if (isRenameOrCopy)
            {
                var arrowIndex = remainder.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrowIndex >= 0)
                {
                    var oldPath = remainder[..arrowIndex].Trim();
                    var newPath = remainder[(arrowIndex + 4)..].Trim();
                    results.Add(NormalizePath(UnquoteGitPath(oldPath)));
                    results.Add(NormalizePath(UnquoteGitPath(newPath)));
                    continue;
                }
            }

            results.Add(NormalizePath(UnquoteGitPath(remainder)));
        }

        return results.Where(p => p.Length > 0).ToList();
    }

    public static IReadOnlyList<PathScopeViolation> EvaluatePaths(
        IReadOnlyList<string> touchedPaths,
        IReadOnlyList<string> allowPatterns,
        IReadOnlyList<string> denyPatterns)
    {
        var violations = new List<PathScopeViolation>();
        foreach (var path in touchedPaths)
        {
            var matchedDeny = denyPatterns.FirstOrDefault(pattern => GlobPatternMatcher.IsMatch(path, pattern));
            if (matchedDeny != null)
            {
                violations.Add(new PathScopeViolation(path, $"Matched deny pattern '{matchedDeny}'."));
                continue;
            }

            if (!GlobPatternMatcher.MatchesAny(path, allowPatterns))
            {
                violations.Add(new PathScopeViolation(path, "Did not match any allowed path pattern."));
            }
        }

        return violations;
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    private static string UnquoteGitPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            var inner = trimmed[1..^1];
            return inner
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal)
                .Replace("\\t", "\t", StringComparison.Ordinal);
        }

        return trimmed;
    }

    public static string ValidateGitRef(string? branchRef)
    {
        if (string.IsNullOrWhiteSpace(branchRef))
        {
            throw new WorkflowValidationException("Base branch reference for path-scope diff cannot be empty.");
        }

        var trimmed = branchRef.Trim();
        if (trimmed.StartsWith('-'))
        {
            throw new WorkflowValidationException($"Invalid git branch reference '{trimmed}': cannot start with '-'.");
        }

        if (trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            throw new WorkflowValidationException($"Invalid git branch reference '{trimmed}': contains whitespace or control characters.");
        }

        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            trimmed.StartsWith('/') ||
            trimmed.EndsWith('/') ||
            trimmed.EndsWith('.') ||
            trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) >= 0)
        {
            throw new WorkflowValidationException($"Invalid git branch reference '{trimmed}': violates git ref naming rules.");
        }

        return trimmed;
    }

    internal static string BuildDiffCommand(string baseBranch)
    {
        var validatedRef = ValidateGitRef(baseBranch);
        var quotedRange = ShellQuoting.QuotePosix($"{validatedRef}...HEAD");
        return $"git -c core.quotepath=false diff --name-status {quotedRange}";
    }

    private static string FormatPassedOutput(
        string summary,
        IReadOnlyList<string> checkedPaths,
        IReadOnlyList<string> allowPatterns,
        IReadOnlyList<string> denyPatterns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        sb.AppendLine($"AllowPatterns: {string.Join(", ", allowPatterns)}");
        if (denyPatterns.Count > 0)
        {
            sb.AppendLine($"DenyPatterns: {string.Join(", ", denyPatterns)}");
        }

        if (checkedPaths.Count > 0)
        {
            sb.AppendLine("Checked files:");
            foreach (var path in checkedPaths)
            {
                sb.AppendLine($"  - {path}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildRemediationFeedback(
        IReadOnlyList<PathScopeViolation> violations,
        IReadOnlyList<string> allowPatterns,
        IReadOnlyList<string> denyPatterns,
        string baseBranch)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PATH-SCOPE GUARDRAIL VIOLATION: {violations.Count} out-of-scope file(s) detected.");
        sb.AppendLine("Violating files:");
        foreach (var violation in violations)
        {
            sb.AppendLine($"- {violation.Path} ({violation.Reason})");
        }

        sb.AppendLine();
        sb.AppendLine($"Allowed patterns: {string.Join(", ", allowPatterns)}");
        if (denyPatterns.Count > 0)
        {
            sb.AppendLine($"Denied patterns (take precedence): {string.Join(", ", denyPatterns)}");
        }

        sb.AppendLine();
        sb.AppendLine("Required remediation:");
        sb.AppendLine($"1. Revert every violating file back to '{baseBranch}' (e.g. `git checkout {baseBranch} -- <file>` or remove untracked files) and verify with `git status` and `git diff --name-status {baseBranch}...HEAD`.");
        sb.AppendLine("2. If this task genuinely requires editing source code or files outside the allowed scope, invoke the `ask` tool to request maintainer guidance or switching to a full code workflow.");

        return sb.ToString().TrimEnd();
    }

    private async Task EmitGateResultTelemetryAsync(
        int taskId,
        bool passed,
        string metricsSummary,
        CancellationToken cancellationToken)
    {
        try
        {
            await _activityStreamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                taskId,
                StageId,
                AgentActivityKind.DeterministicGateResult,
                metricsSummary,
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    [AgentActivityMetadataKeys.GateName] = GateName,
                    [AgentActivityMetadataKeys.GatePassed] = passed,
                    [AgentActivityMetadataKeys.MetricsSummary] = metricsSummary
                }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed broadcasting DeterministicGateResult for task #{TaskId}, stage '{StageId}'.", taskId, StageId);
        }
    }
}
