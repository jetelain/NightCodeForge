using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using NightCodeForge.Core.Workflow.Filtering;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Agents.Tools;

/// <summary>
/// Structured outcome of executing a command through <see cref="SandboxBashToolModule"/>.
/// </summary>
public sealed record BashToolExecutionResult(
    string FormattedOutput,
    string EffectiveWorkingDirectory,
    int ExitCode,
    string Error,
    TimeSpan Duration,
    bool IsTruncated);

/// <summary>
/// Composable tool module encapsulating sandbox command execution (<c>bash</c>),
/// virtual path translation via <see cref="ISandboxPathResolver"/>, <see cref="ReadOnlyCommandValidator"/>,
/// default suite timeout resolution with explicit per-call timeout overrides, /tmp raw output offloading, and semantic CLI output filtering.
/// </summary>
public sealed class SandboxBashToolModule : IAgentToolModule
{
    public const string MissingModuleInstanceMessage = IAgentToolModule.MissingBoundModuleInstanceMessage;
    private const string BinaryOutputDetectedLogTemplate =
        "CanonicalTools.bash: Binary output detected for '{Command}' (exit code {ExitCode}, {RawChars} chars, signal: {Reason}). Omitted from inline context.";

    private readonly IExecutionEnvironment _executionEnv;
    private readonly ICliOutputFilterRegistry _cliFilterRegistry;
    private readonly int? _buildTimeoutSeconds;
    private readonly int? _testTimeoutSeconds;
    private readonly bool _isReadOnly;
    private readonly bool _allowVerificationCommands;
    private readonly string _workspaceRoot;
    private readonly LocalOptimizationFlags _optimizationFlags;
    private readonly Action<BashExecutionAuditEntry>? _onBashExecutionAudited;
    private readonly ConcurrentQueue<(BashExecutionAuditEntry Audit, string RenderedOutput)> _auditEntries = new();
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger _logger;

    public ISandboxPathResolver SandboxPathResolver { get; set; }

    private bool IsEffectiveReadOnly => _isReadOnly || SandboxPathResolver?.Scope?.IsReadOnly == true;

    public SandboxBashToolModule(
        CanonicalToolScope scope,
        ISandboxPathResolver sandboxPathResolver,
        IExecutionEnvironment executionEnv,
        ICliOutputFilterRegistry cliFilterRegistry,
        ISecretRedactor secretRedactor,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(scope);
        SandboxPathResolver = sandboxPathResolver ?? throw new ArgumentNullException(nameof(sandboxPathResolver));
        _executionEnv = executionEnv ?? throw new ArgumentNullException(nameof(executionEnv));
        _cliFilterRegistry = cliFilterRegistry ?? throw new ArgumentNullException(nameof(cliFilterRegistry));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _buildTimeoutSeconds = scope.BuildTimeoutSeconds;
        _testTimeoutSeconds = scope.TestTimeoutSeconds;
        _isReadOnly = scope.IsReadOnly;
        _allowVerificationCommands = scope.AllowVerificationCommandsInReadOnlyScope;
        _workspaceRoot = scope.WorkspaceRoot ?? string.Empty;
        _optimizationFlags = scope.OptimizationFlags ?? new LocalOptimizationFlags();
        _onBashExecutionAudited = scope.OnBashExecutionAudited;
    }

    /// <summary>
    /// Attempts to claim the <see cref="BashExecutionAuditEntry"/> corresponding to a rendered <c>bash</c> tool result.
    /// </summary>
    public bool TryTakeAuditEntry(string renderedResult, out BashExecutionAuditEntry? auditEntry)
    {
        var remaining = new List<(BashExecutionAuditEntry Audit, string RenderedOutput)>();
        BashExecutionAuditEntry? matched = null;

        while (_auditEntries.TryDequeue(out var item))
        {
            if (matched is null && string.Equals(item.RenderedOutput, renderedResult, StringComparison.Ordinal))
            {
                matched = item.Audit;
            }
            else
            {
                remaining.Add(item);
            }
        }

        foreach (var item in remaining)
        {
            _auditEntries.Enqueue(item);
        }

        if (matched is null && remaining.Count > 0 && _auditEntries.TryDequeue(out var fallback))
        {
            auditEntry = fallback.Audit;
            return true;
        }

        auditEntry = matched;
        return matched is not null;
    }

    public IReadOnlyList<AIFunction> CreateFunctions() => CreateFunctions(this);

    public static IReadOnlyList<AIFunction> CreateFunctions(SandboxBashToolModule? module) =>
    [
        AIFunctionFactory.Create(
            async ([Description("Shell command line to execute")] string command,
             [Description("Optional timeout override in seconds. Omit to use the default workspace suite timeout.")] int? timeout = null,
             [Description("Working directory relative to repo root")] string? working_directory = null,
             [Description("Optional. Set to true to bypass smart output filtering and receive raw, uncompressed CLI output")] bool? disable_filter = null,
             CancellationToken ct = default) =>
            {
                if (module == null)
                {
                    throw new InvalidOperationException(MissingModuleInstanceMessage);
                }

                try
                {
                    return await module.BashAsync(command, timeout, working_directory, disable_filter, ct);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return $"Error: {ex.Message}";
                }
            },
            CanonicalToolNames.Bash,
            "Executes a bash or shell command within the workspace sandbox.")
    ];

    public Task<string> BashAsync(
        string command,
        int? timeout = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        BashAsync(command, timeout, workingDirectory, disableFilter: null, cancellationToken);

    public async Task<string> BashAsync(
        string command,
        int? timeout,
        string? workingDirectory,
        bool? disableFilter,
        CancellationToken cancellationToken = default) =>
        (await ExecuteStructuredAsync(command, timeout, workingDirectory, disableFilter, cancellationToken)).FormattedOutput;

    /// <summary>
    /// Executes a command through the full <c>bash</c> tool pipeline (path resolution, read-only validation,
    /// default suite timeout resolution with explicit per-call timeout overrides, /tmp offloading, and CLI output filtering) and returns structured metadata alongside the rendered output.
    /// </summary>
    public async Task<BashToolExecutionResult> ExecuteStructuredAsync(
        string command,
        int? timeout = null,
        string? workingDirectory = null,
        bool? disableFilter = null,
        CancellationToken cancellationToken = default)
    {
        var fallbackWorkDir = SandboxPathResolver?.Scope?.DefaultWorkingDirectory ?? string.Empty;

        if (string.IsNullOrWhiteSpace(command))
        {
            return new BashToolExecutionResult("[Empty bash command]", fallbackWorkDir, 0, string.Empty, TimeSpan.Zero, false);
        }

        var originalCommand = command;

        try
        {
            ReadOnlyCommandValidator.EnsureMountAccessAllowed(
                command,
                SandboxPathResolver?.MountTable,
                SandboxPathResolver?.Scope?.ScopeCacheKey,
                workingDirectory,
                SandboxPathResolver?.Scope?.DefaultWorkingDirectory);
        }
        catch (UnauthorizedAccessException ex) when (
            !Core.Interfaces.SandboxPathResolver.IsAttachmentsPathOrReference(
                workingDirectory,
                SandboxPathResolver?.MountTable,
                SandboxPathResolver?.Scope?.DefaultWorkingDirectory) &&
            !Core.Interfaces.SandboxPathResolver.ContainsAttachmentsReference(command, SandboxPathResolver?.MountTable))
        {
            return new BashToolExecutionResult($"Error: {ex.Message}", workingDirectory ?? fallbackWorkDir, 1, ex.Message, TimeSpan.Zero, false);
        }

        if (IsEffectiveReadOnly)
        {
            var (isAllowed, errorMsg) = _allowVerificationCommands
                ? ReadOnlyCommandValidator.ValidateVerificationCommand(command)
                : ReadOnlyCommandValidator.ValidateCommand(command);
            if (!isAllowed)
            {
                _logger.LogWarning("CanonicalTools.bash: Read-only command violation: '{Command}'. Reason: {Error}", _secretRedactor.Redact(command), errorMsg);
                return new BashToolExecutionResult($"[READ-ONLY VIOLATION]: {errorMsg}", workingDirectory ?? fallbackWorkDir, 1, errorMsg ?? string.Empty, TimeSpan.Zero, false);
            }
        }

        string? workDir;
        try
        {
            var resolvedWorkDir = SandboxPathResolver!.ResolveBashWorkingDirectory(workingDirectory, _executionEnv.Tier);
            workDir = string.IsNullOrEmpty(resolvedWorkDir) ? null : resolvedWorkDir;
            command = SandboxPathResolver.TranslateBashCommand(command, _executionEnv.Tier);
        }
        catch (UnauthorizedAccessException ex) when (
            !Core.Interfaces.SandboxPathResolver.IsAttachmentsPathOrReference(
                workingDirectory,
                SandboxPathResolver?.MountTable,
                SandboxPathResolver?.Scope?.DefaultWorkingDirectory) &&
            !Core.Interfaces.SandboxPathResolver.ContainsAttachmentsReference(command, SandboxPathResolver?.MountTable))
        {
            return new BashToolExecutionResult($"Error: {ex.Message}", workingDirectory ?? fallbackWorkDir, 1, ex.Message, TimeSpan.Zero, false);
        }

        var effectiveWorkDir = workDir ?? fallbackWorkDir;

        int configuredBuildTimeout = _buildTimeoutSeconds ?? WorkflowDefaults.DefaultBuildTimeoutSeconds;
        int configuredTestTimeout = _testTimeoutSeconds ?? WorkflowDefaults.DefaultTestTimeoutSeconds;
        int combinedSuiteTimeout = Math.Max(WorkflowDefaults.MinimumBashToolTimeoutSeconds, configuredBuildTimeout + configuredTestTimeout);

        int effectiveTimeout = timeout is > 0
            ? Math.Max(timeout.Value, WorkflowDefaults.MinimumExplicitBashToolTimeoutSeconds)
            : combinedSuiteTimeout;

        CommandResult res;
        try
        {
            res = await _executionEnv.ExecuteAsync(command, workDir, effectiveTimeout, null, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("CanonicalTools.bash: Command timed out after {Timeout}s: '{Command}' in '{WorkDir}'", effectiveTimeout, _secretRedactor.Redact(command), workDir);
            var timeoutOutput = $"Exit Code: {WorkflowDefaults.ProcessTimeoutExitCode}\n[TIMEOUT]: Command execution timed out after {effectiveTimeout}s. Execution was aborted to prevent resource lockup. Check for hanging tests, infinite loops, or deadlocks.";
            return new BashToolExecutionResult(timeoutOutput, effectiveWorkDir, WorkflowDefaults.ProcessTimeoutExitCode, $"Command execution timed out after {effectiveTimeout}s.", TimeSpan.FromSeconds(effectiveTimeout), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var redactedError = _secretRedactor.Redact(ex.Message) ?? string.Empty;
            _logger.LogError(ex, "CanonicalTools.bash: Execution failed for '{Command}' in '{WorkDir}': {Error}", _secretRedactor.Redact(command), workDir, redactedError);
            return new BashToolExecutionResult($"Error: Command execution failed: {redactedError}", effectiveWorkDir, -1, redactedError, TimeSpan.Zero, false);
        }

        var stdoutInspection = BinaryContentDetector.InspectTextWindow(res.StandardOutput, WorkflowDefaults.MaxToolInlineChars);
        var stderrInspection = BinaryContentDetector.InspectTextWindow(res.StandardError, WorkflowDefaults.MaxToolInlineChars);
        var sanitizedError = stderrInspection.IsBinary
            ? BinaryContentDetector.FormatBinaryStderrNotice(res.StandardError.Length, stderrInspection.Reason)
            : res.StandardError;

        bool hasStdout = !string.IsNullOrWhiteSpace(res.StandardOutput) || stdoutInspection.IsBinary;
        bool hasStderr = !string.IsNullOrWhiteSpace(res.StandardError) || stderrInspection.IsBinary;

        string rawOutput;
        if (hasStdout && hasStderr)
        {
            rawOutput = res.StandardOutput + "\n[STDERR]\n" + res.StandardError;
        }
        else if (hasStdout)
        {
            rawOutput = res.StandardOutput;
        }
        else if (hasStderr)
        {
            rawOutput = res.StandardError;
        }
        else
        {
            rawOutput = string.IsNullOrWhiteSpace(res.StandardOutput) ? res.StandardError : res.StandardOutput;
        }

        bool isTimeout = res.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode ||
                         (res.Truncated && (res.StandardError.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                                            res.StandardOutput.Contains("timed out", StringComparison.OrdinalIgnoreCase)));

        if (isTimeout)
        {
            _logger.LogWarning("CanonicalTools.bash: Command timed out (detected exit code {ExitCode} or buffer): '{Command}'", WorkflowDefaults.ProcessTimeoutExitCode, _secretRedactor.Redact(command));
            var timeoutOutput = $"Exit Code: {WorkflowDefaults.ProcessTimeoutExitCode}\n[TIMEOUT]: Command execution timed out after {effectiveTimeout}s. Execution was aborted to prevent resource lockup. Check for hanging tests, infinite loops, or deadlocks.";
            return new BashToolExecutionResult(timeoutOutput, effectiveWorkDir, WorkflowDefaults.ProcessTimeoutExitCode, sanitizedError, res.Duration, res.Truncated || stderrInspection.IsBinary);
        }

        var combinedInspection = BinaryContentDetector.InspectTextWindow(rawOutput, WorkflowDefaults.MaxToolInlineChars);
        var effectiveBinaryInspection = stdoutInspection.IsBinary
            ? stdoutInspection
            : (stderrInspection.IsBinary ? stderrInspection : combinedInspection);

        if (effectiveBinaryInspection.IsBinary)
        {
            _logger.LogWarning(
                BinaryOutputDetectedLogTemplate,
                _secretRedactor.Redact(command), res.ExitCode, rawOutput.Length, effectiveBinaryInspection.Reason);

            var binaryTmpPath = TrySaveRawOutputToTmp(rawOutput);
            var binaryPrefix = $"Exit Code: {res.ExitCode}\n";
            var binaryNotice = BinaryContentDetector.FormatBinaryOutputNotice(rawOutput.Length, effectiveBinaryInspection.Reason, binaryTmpPath);
            var binaryFinalOutput = CliOutputFilterHelpers.FormatBinaryCommandOutput(binaryPrefix, binaryNotice, WorkflowDefaults.MaxToolInlineChars);

            var binaryAudit = new BashExecutionAuditEntry(
                _secretRedactor.Redact(originalCommand),
                res.ExitCode,
                binaryTmpPath,
                BinaryContentDetector.FormatBinaryAuditPlaceholder(rawOutput.Length, effectiveBinaryInspection.Reason, binaryTmpPath),
                rawOutput.Length,
                binaryFinalOutput.Length,
                WasSmartFiltered: false,
                WasTruncated: true);

            _auditEntries.Enqueue((binaryAudit, binaryFinalOutput));
            _onBashExecutionAudited?.Invoke(binaryAudit);

            return new BashToolExecutionResult(
                binaryFinalOutput,
                effectiveWorkDir,
                res.ExitCode,
                sanitizedError,
                res.Duration,
                IsTruncated: true);
        }

        var redactedRawOutput = _secretRedactor.Redact(rawOutput);

        if (res.ExitCode != 0)
        {
            var redactedSummary = redactedRawOutput.Length > WorkflowDefaults.DefaultOutputSummaryTruncationLength
                ? redactedRawOutput[..WorkflowDefaults.DefaultOutputSummaryTruncationLength] + "..."
                : redactedRawOutput;
            _logger.LogWarning("CanonicalTools.bash: Command returned exit code {ExitCode}: '{Command}'. Output summary: {Output}",
                res.ExitCode, _secretRedactor.Redact(command), redactedSummary);
        }

        var virtualTmpPath = TrySaveRawOutputToTmp(redactedRawOutput, alreadyRedacted: true);
        var formatted = FormatBashOutput(originalCommand, command, res.ExitCode, rawOutput, virtualTmpPath, disableFilter == true);

        bool postFilterBinaryDetected = formatted.BinaryReason != BinaryDetectionReason.None;
        if (postFilterBinaryDetected)
        {
            _logger.LogWarning(
                BinaryOutputDetectedLogTemplate,
                _secretRedactor.Redact(command), res.ExitCode, rawOutput.Length, formatted.BinaryReason);
        }

        var auditRawOutput = postFilterBinaryDetected
            ? BinaryContentDetector.FormatBinaryAuditPlaceholder(rawOutput.Length, formatted.BinaryReason, virtualTmpPath)
            : redactedRawOutput;

        var audit = new BashExecutionAuditEntry(
            _secretRedactor.Redact(originalCommand),
            res.ExitCode,
            virtualTmpPath,
            auditRawOutput,
            rawOutput.Length,
            formatted.FinalOutput.Length,
            formatted.WasSmartFiltered,
            formatted.WasTruncated);

        _auditEntries.Enqueue((audit, formatted.FinalOutput));
        _onBashExecutionAudited?.Invoke(audit);

        return new BashToolExecutionResult(
            formatted.FinalOutput,
            effectiveWorkDir,
            res.ExitCode,
            res.StandardError,
            res.Duration,
            res.Truncated || formatted.WasTruncated || postFilterBinaryDetected);
    }

    private (string FinalOutput, bool WasSmartFiltered, bool WasTruncated, BinaryDetectionReason BinaryReason) FormatBashOutput(
        string originalCommand,
        string translatedCommand,
        int exitCode,
        string rawOutput,
        string? virtualTmpPath,
        bool disableFilter)
    {
        var prefix = $"Exit Code: {exitCode}\n";
        var footer = virtualTmpPath != null
            ? $"\n{CliOutputFilterConstants.FormatFullOutputFooter(virtualTmpPath, rawOutput.Length)}"
            : string.Empty;

        return CliOutputFilterHelpers.FormatCommandOutputWithBinaryGuard(
            _cliFilterRegistry,
            originalCommand,
            translatedCommand,
            isSuccess: exitCode == 0,
            prefix,
            rawOutput,
            footer,
            _workspaceRoot,
            enableSmartFilter: _optimizationFlags.SmartCliOutputFiltering && !disableFilter,
            virtualTmpPath,
            WorkflowDefaults.MaxToolInlineChars);
    }

    internal static string TruncateWithHeadAndFooter(
        string prefix,
        string bodyText,
        string footer,
        int maxTotalChars) =>
        CliOutputFilterHelpers.TruncateWithHeadAndFooter(prefix, bodyText, footer, maxTotalChars);

    private string? TrySaveRawOutputToTmp(string rawOutput, bool alreadyRedacted = false)
    {
        if (SandboxPathResolver is null)
        {
            return null;
        }

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var shortId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8];
        var virtualTmpPath = $"/tmp/bash-{timestamp}-{shortId}.txt";

        try
        {
            // ResolveHostPath denies forWrite: true in read-only scopes; offloading uses the writable host backing directory
            // for /tmp (which is mounted :ro inside RestrictedReadOnly sandboxes).
            var hostTmpFile = SandboxPathResolver.ResolveHostPath(virtualTmpPath, forWrite: false);
            if (string.IsNullOrWhiteSpace(hostTmpFile))
            {
                return null;
            }

            var directory = Path.GetDirectoryName(hostTmpFile);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var persistedRawOutput = alreadyRedacted ? rawOutput : _secretRedactor.Redact(rawOutput);
            File.WriteAllText(hostTmpFile, persistedRawOutput);
            return virtualTmpPath;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "CanonicalTools.bash: /tmp mount unavailable for raw bash offload ({TmpPath}).", virtualTmpPath);
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "CanonicalTools.bash: Failed to write raw bash output to {TmpPath}.", virtualTmpPath);
            return null;
        }
    }
}
