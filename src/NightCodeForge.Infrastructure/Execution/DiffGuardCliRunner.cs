using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Executes <c>diffguard</c> (<c>Pmad.DiffGuard</c>) directly against the task's on-disk worktree
/// on the host (native Windows <c>BareHost</c> or Linux/macOS) or inside WSL2 (Windows sandbox modes), using external temporary scratch paths
/// and environment-forwarded credentials.
/// </summary>
public class DiffGuardCliRunner : IDiffRiskScanner
{
    private const string TempSubdirectory = "ncf-diffguard";
    private const string PathAndWorkDirPreambleCommand =
        $"dir=\"$1\"; shift; case \"$dir\" in '~') dir=\"$HOME\";; '~/'*) dir=\"$HOME/${{dir#'~/'}}\";; esac; cd \"$dir\" && {WslDotnetShellBootstrap.BootstrapSnippet} && exec diffguard \"$@\"";

    private const int ExitCodeClean = 0;
    private const int ExitCodeError = 1;
    private const int ExitCodeRisksDetected = 2;
    private const int ExitCodeCanceled = 130;
    private const long MaxImpactFileSizeBytes = 2 * 1024 * 1024;
    private const int LineCountBufferSize = 8192;

    private readonly IProcessRunner _processRunner;
    private readonly IGitCliRunner _gitCliRunner;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ICompanionToolInstaller _companionToolInstaller;
    private readonly IDiffGuardConfigManager _configManager;
    private readonly IDiffGuardEndpointResolver _endpointResolver;
    private readonly IOptions<SecurityOptions> _securityOptions;
    private readonly bool? _isWindowsOverride;
    private readonly ILogger<DiffGuardCliRunner> _logger;

    [ActivatorUtilitiesConstructor]
    public DiffGuardCliRunner(
        IProcessRunner processRunner,
        IGitCliRunner gitCliRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IWorkspacePathResolver pathResolver,
        ICompanionToolInstaller companionToolInstaller,
        IDiffGuardConfigManager configManager,
        IDiffGuardEndpointResolver endpointResolver,
        IOptions<SecurityOptions> securityOptions,
        ILogger<DiffGuardCliRunner> logger)
        : this(
            processRunner,
            gitCliRunner,
            gitWorkspaceManager,
            pathResolver,
            companionToolInstaller,
            configManager,
            endpointResolver,
            securityOptions,
            isWindowsOverride: null,
            logger)
    {
    }

    public DiffGuardCliRunner(
        IProcessRunner processRunner,
        IGitCliRunner gitCliRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IWorkspacePathResolver pathResolver,
        ICompanionToolInstaller companionToolInstaller,
        IDiffGuardConfigManager configManager,
        IDiffGuardEndpointResolver endpointResolver,
        IOptions<SecurityOptions> securityOptions,
        bool? isWindowsOverride,
        ILogger<DiffGuardCliRunner> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _companionToolInstaller = companionToolInstaller ?? throw new ArgumentNullException(nameof(companionToolInstaller));
        _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
        _endpointResolver = endpointResolver ?? throw new ArgumentNullException(nameof(endpointResolver));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _isWindowsOverride = isWindowsOverride;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DiffGuardScanResult> ScanAsync(
        DiffGuardScanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Workspace);
        ArgumentNullException.ThrowIfNull(request.Task);
        ArgumentNullException.ThrowIfNull(request.Options);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StageId);

        var sw = Stopwatch.StartNew();
        var isWindowsHost = _isWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var useWsl = isWindowsHost && request.Workspace.ExecutionMode != ExecutionMode.BareHost;
        var wslDistro = ResolveWslDistribution(request.Workspace, useWsl);

        await EnsureDiffGuardAvailableAsync(useWsl, wslDistro, cancellationToken).ConfigureAwait(false);

        var hostWorkingDirectory = ResolveHostWorkingDirectory(request.WorkingDirectory, useWsl, wslDistro);
        var gitWorkingDirectory = ResolveGitWorkingDirectory(request.WorkingDirectory, hostWorkingDirectory, useWsl);
        var effectiveBaseBranch = await ResolveEffectiveBaseBranchAsync(request, gitWorkingDirectory, cancellationToken).ConfigureAwait(false);

        var hostTempDir = Path.Combine(Path.GetTempPath(), TempSubdirectory);
        Directory.CreateDirectory(hostTempDir);

        string? hostConfigPath = null;
        var hostSarifPath = Path.Combine(hostTempDir, $"diffguard-{request.Task.Id}-{Guid.NewGuid():N}.sarif");
        var hostMarkdownPath = Path.Combine(hostTempDir, $"diffguard-{request.Task.Id}-{Guid.NewGuid():N}.md");

        try
        {
            hostConfigPath = await _configManager
                .WriteScratchConfigAsync(request.Options, request.Task.Id, cancellationToken)
                .ConfigureAwait(false);

            var endpointResolution = await _endpointResolver
                .ResolveAsync(
                    new DiffGuardEndpointResolutionRequest(
                        request.Options,
                        request.Task.Id,
                        useWsl,
                        wslDistro),
                    cancellationToken)
                .ConfigureAwait(false);

            var cliWorkDir = useWsl
                ? WslPathConverter.ToWslPath(request.WorkingDirectory)
                : (isWindowsHost ? hostWorkingDirectory : request.WorkingDirectory);
            var cliConfigPath = useWsl ? WslPathConverter.ToWslPath(hostConfigPath) : hostConfigPath;
            var cliSarifPath = useWsl ? WslPathConverter.ToWslPath(hostSarifPath) : hostSarifPath;
            var cliMarkdownPath = useWsl ? WslPathConverter.ToWslPath(hostMarkdownPath) : hostMarkdownPath;

            var cliArgs = BuildCliArgs(
                effectiveBaseBranch,
                cliConfigPath,
                cliSarifPath,
                cliMarkdownPath,
                request.Options,
                endpointResolution);

            var effectiveApiKey = endpointResolution.UseLlmJudge ? endpointResolution.ApiKey : null;
            var displayCommand = RedactSecret(
                GitCredentialRedactor.Redact($"{SecurityConstants.DiffGuardToolCommand} {string.Join(' ', cliArgs)}"),
                effectiveApiKey);

            Action<string>? redactedOnOutputLine = request.OnOutputLine == null
                ? null
                : line => request.OnOutputLine(RedactSecret(GitCredentialRedactor.Redact(line), effectiveApiKey));

            var spec = BuildProcessStartSpec(
                cliWorkDir,
                hostWorkingDirectory,
                cliArgs,
                useWsl,
                wslDistro,
                request.Options.TimeoutSeconds,
                effectiveApiKey,
                redactedOnOutputLine,
                isWindowsHost: isWindowsHost);

            var processResult = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (processResult.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode)
            {
                throw new SecurityGuardrailExecutionException(
                    $"DiffGuard security guardrail timed out after {request.Options.TimeoutSeconds}s.",
                    processResult.ExitCode);
            }

            if (processResult.ExitCode == ExitCodeCanceled)
            {
                throw new OperationCanceledException("DiffGuard security guardrail execution was canceled (exit code 130).", cancellationToken);
            }

            if (processResult.ExitCode != ExitCodeClean && processResult.ExitCode != ExitCodeRisksDetected)
            {
                var detail = !string.IsNullOrWhiteSpace(processResult.StandardError)
                    ? processResult.StandardError
                    : processResult.StandardOutput;
                detail = RedactSecret(GitCredentialRedactor.Redact(detail), effectiveApiKey);
                throw new SecurityGuardrailExecutionException(
                    $"DiffGuard CLI exited with code {processResult.ExitCode}: {detail}".Trim(),
                    processResult.ExitCode);
            }

            var rootPrefixes = BuildWorkspaceRootPrefixes(request.WorkingDirectory, hostWorkingDirectory);
            SarifDocument sarifDoc;
            try
            {
                sarifDoc = Sarif210Parser.ParseFile(hostSarifPath, rootPrefixes);
            }
            catch (SarifParseException ex)
            {
                throw new SecurityGuardrailExecutionException(
                    $"Failed to parse DiffGuard SARIF output: {ex.Message}",
                    processResult.ExitCode,
                    ex);
            }

            var findings = DiffGuardSarifMapper.Map(sarifDoc, request.Options);

            string? effectiveNotice = endpointResolution.ModelFamilyWarningNotice;
            if (endpointResolution.JudgeModelUnavailable)
            {
                findings.Add(CreateJudgeUnavailableFinding(request.Options.FailClosedOnError));
                findings = SecurityFindingOrdering.Order(findings).ToList();
                effectiveNotice ??= "Cross-model LLM judge was unavailable; ran deterministic static analysis only (--no-llm).";
            }

            if (processResult.ExitCode == ExitCodeRisksDetected &&
                !findings.Any(f => f.Disposition == SecurityFindingDisposition.HumanReviewRequired))
            {
                findings = EnforceFailClosedOnExitCodeRisksDetected(sarifDoc, findings, request.Options.MinimumRiskSeverity);
                effectiveNotice ??= "DiffGuard exited with code 2 (risks detected); escalated findings to require human review.";
            }

            var (scannedFilesCount, addedLinesCount, deletedLinesCount, impactPercent) = await ResolveDiffTelemetryAsync(
                sarifDoc,
                gitWorkingDirectory,
                hostWorkingDirectory,
                effectiveBaseBranch,
                cancellationToken).ConfigureAwait(false);

            var markdownSummary = await ReadMarkdownSummaryAsync(hostMarkdownPath, cancellationToken).ConfigureAwait(false);
            if (endpointResolution.JudgeModelUnavailable &&
                !string.IsNullOrWhiteSpace(markdownSummary) &&
                !markdownSummary.Contains(SecurityConstants.LlmJudgeUnavailableRuleId, StringComparison.OrdinalIgnoreCase))
            {
                var dispositionText = request.Options.FailClosedOnError
                    ? "escalated to human review (FailClosedOnError=true)"
                    : "recorded as advisory (FailClosedOnError=false)";
                markdownSummary = $"{markdownSummary}\n\n> **Warning ({SecurityConstants.LlmJudgeUnavailableRuleId}):** {effectiveNotice} Finding was {dispositionText}.";
            }

            var preliminaryReport = DiffGuardSarifMapper.BuildReport(
                findings,
                request.StageId,
                scannedFilesCount,
                addedLinesCount,
                deletedLinesCount,
                impactPercent,
                sw.Elapsed.TotalMilliseconds,
                endpointResolution.UseLlmJudge ? endpointResolution.LlmModel : null,
                markdownSummary ?? string.Empty,
                effectiveNotice);

            var finalReport = string.IsNullOrWhiteSpace(markdownSummary)
                ? preliminaryReport with { MarkdownSummary = SecurityReportFormatter.FormatDiffGuardMarkdown(preliminaryReport) }
                : preliminaryReport;

            var rawOutput = string.IsNullOrWhiteSpace(processResult.StandardError)
                ? processResult.StandardOutput
                : $"{processResult.StandardOutput}\n{processResult.StandardError}".Trim();
            rawOutput = RedactSecret(GitCredentialRedactor.Redact(rawOutput), effectiveApiKey);

            return new DiffGuardScanResult(finalReport, displayCommand, rawOutput);
        }
        finally
        {
            _configManager.DeleteScratchConfig(hostConfigPath);
            TryDeleteTempFile(hostSarifPath);
            TryDeleteTempFile(hostMarkdownPath);
        }
    }

    internal static List<string> BuildCliArgs(
        string baseBranch,
        string cliConfigPath,
        string cliSarifPath,
        string cliMarkdownPath,
        SecurityGuardrailOptions options,
        DiffGuardEndpointResolution endpointResolution)
    {
        var minSeverityArg = options.MinimumRiskSeverity == SecurityFindingSeverity.Info
            ? SecurityFindingSeverity.Low.ToString().ToLowerInvariant()
            : options.MinimumRiskSeverity.ToString().ToLowerInvariant();

        var args = new List<string>
        {
            "--base", baseBranch,
            "--head", "HEAD",
            "--config", cliConfigPath,
            "--sarif", cliSarifPath,
            "--markdown", cliMarkdownPath,
            "--format", "console",
            "--min-severity", minSeverityArg,
            "--no-prompt-injection"
        };

        if (endpointResolution.UseLlmJudge &&
            !string.IsNullOrWhiteSpace(endpointResolution.LlmProvider) &&
            !string.IsNullOrWhiteSpace(endpointResolution.LlmModel) &&
            !string.IsNullOrWhiteSpace(endpointResolution.LlmEndpoint))
        {
            args.Add("--llm-provider");
            args.Add(endpointResolution.LlmProvider);
            args.Add("--llm-model");
            args.Add(endpointResolution.LlmModel);
            args.Add("--llm-endpoint");
            args.Add(endpointResolution.LlmEndpoint);
            args.Add("--max-chunk-bytes");
            args.Add(options.MaxJudgeChunkBytes.ToString(CultureInfo.InvariantCulture));

            if (options.FilterDeletedLines)
            {
                args.Add("--filter-deleted-lines");
            }

            if (!options.FailClosedOnError)
            {
                args.Add("--fail-open-on-llm-error");
            }
        }
        else
        {
            args.Add("--no-llm");
        }

        return args;
    }

    internal static ProcessStartSpec BuildProcessStartSpec(
        string cliWorkingDirectory,
        string hostWorkingDirectory,
        IReadOnlyList<string> cliArgs,
        bool useWsl,
        string? wslDistribution,
        int timeoutSeconds,
        string? apiKey,
        Action<string>? onOutputLine,
        string? existingWslEnvOverride = null,
        bool isWindowsHost = false,
        string? userProfileOverride = null,
        string? existingPathOverride = null,
        Func<string, bool>? fileExists = null)
    {
        var envVars = BuildEnvironmentVariables(
            useWsl,
            apiKey,
            existingWslEnvOverride,
            isWindowsHost,
            userProfileOverride,
            existingPathOverride);

        if (useWsl)
        {
            var argsList = new List<string>();
            if (!string.IsNullOrWhiteSpace(wslDistribution))
            {
                argsList.Add("-d");
                argsList.Add(wslDistribution);
            }

            argsList.Add("--exec");
            argsList.Add("bash");
            argsList.Add("-c");
            argsList.Add(PathAndWorkDirPreambleCommand);
            argsList.Add("_");
            argsList.Add(cliWorkingDirectory);
            argsList.AddRange(cliArgs);

            return new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = argsList,
                WorkingDirectory = Directory.Exists(hostWorkingDirectory) ? hostWorkingDirectory : null,
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = envVars,
                OnStandardOutput = onOutputLine,
                OnStandardError = onOutputLine
            };
        }

        if (isWindowsHost)
        {
            return new ProcessStartSpec
            {
                FileName = WindowsDotnetToolLauncher.ResolveToolExecutable(
                    SecurityConstants.DiffGuardToolCommand,
                    userProfileOverride,
                    fileExists),
                ArgumentList = cliArgs.ToList(),
                WorkingDirectory = WindowsDotnetToolLauncher.ExpandTildePath(hostWorkingDirectory, userProfileOverride),
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = envVars,
                OnStandardOutput = onOutputLine,
                OnStandardError = onOutputLine
            };
        }

        var hostArgsList = new List<string>
        {
            "-c",
            PathAndWorkDirPreambleCommand,
            "_",
            cliWorkingDirectory
        };
        hostArgsList.AddRange(cliArgs);

        return new ProcessStartSpec
        {
            FileName = "bash",
            ArgumentList = hostArgsList,
            WorkingDirectory = Directory.Exists(hostWorkingDirectory) ? hostWorkingDirectory : null,
            TimeoutSeconds = timeoutSeconds,
            EnvironmentVariables = envVars,
            OnStandardOutput = onOutputLine,
            OnStandardError = onOutputLine
        };
    }

    internal static IReadOnlyDictionary<string, string>? BuildEnvironmentVariables(
        bool useWsl,
        string? apiKey,
        string? existingWslEnvOverride = null,
        bool isWindowsHost = false,
        string? userProfileOverride = null,
        string? existingPathOverride = null)
    {
        if (!useWsl && isWindowsHost)
        {
            var windowsEnv = WindowsDotnetToolLauncher.BuildWindowsEnvironmentVariables(
                userProfileOverride,
                existingPathOverride);

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return windowsEnv;
            }

            windowsEnv ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            windowsEnv[SecurityConstants.DiffGuardApiKeyEnvironmentVariable] = apiKey;
            return windowsEnv;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SecurityConstants.DiffGuardApiKeyEnvironmentVariable] = apiKey
        };

        if (useWsl)
        {
            var existing = existingWslEnvOverride ?? Environment.GetEnvironmentVariable(SecurityConstants.WslEnvEnvironmentVariable);
            env[SecurityConstants.WslEnvEnvironmentVariable] = AppendWslEnvVariable(
                existing,
                $"{SecurityConstants.DiffGuardApiKeyEnvironmentVariable}/u");
        }

        return env;
    }

    private static string AppendWslEnvVariable(string? existingWslEnv, string entry)
    {
        if (string.IsNullOrWhiteSpace(existingWslEnv))
        {
            return entry;
        }

        var parts = existingWslEnv
            .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var keyPrefix = entry.Split('/')[0];
        var matchIndex = parts.FindIndex(p =>
            string.Equals(p.Split('/')[0], keyPrefix, StringComparison.Ordinal));
        if (matchIndex < 0)
        {
            parts.Add(entry);
        }
        else
        {
            parts[matchIndex] = EnsureWin32ToWslForwarding(parts[matchIndex], keyPrefix);
        }

        return string.Join(':', parts);
    }

    private static string EnsureWin32ToWslForwarding(string existingPart, string keyPrefix)
    {
        var slashIndex = existingPart.IndexOf('/');
        if (slashIndex < 0)
        {
            return existingPart;
        }

        var flagsSegment = existingPart[(slashIndex + 1)..];
        var hasWin32ToWsl = flagsSegment.Contains('u', StringComparison.OrdinalIgnoreCase);
        var hasWslToWin32Only = flagsSegment.Contains('w', StringComparison.OrdinalIgnoreCase);
        if (!hasWslToWin32Only || hasWin32ToWsl)
        {
            return existingPart;
        }

        // Removing 'w' (WSL->Win32 only) makes the variable bidirectional while preserving other flags (e.g. /p, /l).
        var cleanedFlags = string.Join(
            '/',
            flagsSegment
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => new string(segment.Where(c => c is not ('w' or 'W')).ToArray()))
                .Where(segment => segment.Length > 0));

        return string.IsNullOrEmpty(cleanedFlags)
            ? keyPrefix
            : $"{keyPrefix}/{cleanedFlags}";
    }

    private async Task EnsureDiffGuardAvailableAsync(
        bool useWsl,
        string? wslDistro,
        CancellationToken cancellationToken)
    {
        var installed = await _companionToolInstaller
            .IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);

        if (installed)
        {
            return;
        }

        if (_securityOptions.Value.AirGappedMode)
        {
            throw new SecurityGuardrailExecutionException(
                BuildUnavailableMessage(useWsl, wslDistro, airGappedMode: true),
                ExitCodeError);
        }

        await _companionToolInstaller
            .EnsureToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);

        var verified = await _companionToolInstaller
            .IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);

        if (!verified)
        {
            throw new SecurityGuardrailExecutionException(
                BuildUnavailableMessage(useWsl, wslDistro, airGappedMode: false),
                ExitCodeError);
        }
    }

    private async Task<string> ResolveEffectiveBaseBranchAsync(
        DiffGuardScanRequest request,
        string gitWorkingDirectory,
        CancellationToken cancellationToken)
    {
        var candidate = !string.IsNullOrWhiteSpace(request.Task.BaseBranch)
            ? request.Task.BaseBranch.Trim()
            : (!string.IsNullOrWhiteSpace(request.Workspace.DefaultBaseBranch)
                ? request.Workspace.DefaultBaseBranch.Trim()
                : WorkflowDefaults.DefaultBaseBranch);

        if (request.Workspace.Id > 0)
        {
            try
            {
                return await _gitWorkspaceManager
                    .ResolveEffectiveBaseBranchAsync(request.Workspace, request.Task.Id, candidate, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DirectoryNotFoundException ex)
            {
                _logger.LogDebug(
                    ex,
                    "Canonical clone path unavailable when resolving base branch for task #{TaskId}; checking working directory '{WorkDir}' directly.",
                    request.Task.Id,
                    gitWorkingDirectory);
            }
        }

        if (await RefExistsAsync(gitWorkingDirectory, candidate, cancellationToken).ConfigureAwait(false))
        {
            return candidate;
        }

        var originCandidate = $"origin/{candidate}";
        if (await RefExistsAsync(gitWorkingDirectory, originCandidate, cancellationToken).ConfigureAwait(false))
        {
            return originCandidate;
        }

        var fallback = !string.IsNullOrWhiteSpace(request.Workspace.DefaultBaseBranch)
            ? request.Workspace.DefaultBaseBranch.Trim()
            : WorkflowDefaults.DefaultBaseBranch;

        if (!string.Equals(fallback, candidate, StringComparison.Ordinal))
        {
            if (await RefExistsAsync(gitWorkingDirectory, fallback, cancellationToken).ConfigureAwait(false))
            {
                return fallback;
            }

            var originFallback = $"origin/{fallback}";
            if (await RefExistsAsync(gitWorkingDirectory, originFallback, cancellationToken).ConfigureAwait(false))
            {
                return originFallback;
            }
        }

        return candidate;
    }

    private async Task<bool> RefExistsAsync(string workingDirectory, string branchName, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gitCliRunner.ExecuteAsync(
                workingDirectory,
                ["rev-parse", "--verify", "--quiet", $"{branchName}^{{commit}}"],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }

    private async Task<(int ScannedFilesCount, int AddedLinesCount, int DeletedLinesCount, double CodebaseImpactPercent)> ResolveDiffTelemetryAsync(
        SarifDocument sarifDoc,
        string workingDirectory,
        string hostWorkingDirectory,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        var runProps = sarifDoc.Runs.FirstOrDefault()?.Properties;
        var sarifFiles = TryGetIntProperty(runProps, "scannedFilesCount", "changedFilesCount");
        var sarifAdded = TryGetIntProperty(runProps, "addedLinesCount", "addedLines");
        var sarifDeleted = TryGetIntProperty(runProps, "deletedLinesCount", "deletedLines");
        var sarifImpact = TryGetDoubleProperty(runProps, "codebaseImpactPercent", "impactPercent");

        if (sarifFiles.HasValue && sarifAdded.HasValue && sarifDeleted.HasValue && sarifImpact.HasValue)
        {
            return (sarifFiles.Value, sarifAdded.Value, sarifDeleted.Value, sarifImpact.Value);
        }

        var filesCount = 0;
        var addedLines = 0;
        var deletedLines = 0;

        try
        {
            var diffResult = await _gitCliRunner.ExecuteAsync(
                workingDirectory,
                ["-c", "core.quotepath=false", "diff", "--numstat", $"{baseBranch}...HEAD"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (diffResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(diffResult.StandardOutput))
            {
                (filesCount, addedLines, deletedLines) = ParseNumstat(diffResult.StandardOutput);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Unable to compute git diff --numstat telemetry for base '{BaseBranch}'.", baseBranch);
        }

        var effectiveFiles = sarifFiles ?? filesCount;
        var effectiveAdded = sarifAdded ?? addedLines;
        var effectiveDeleted = sarifDeleted ?? deletedLines;

        var impact = sarifImpact ?? await EstimateCodebaseImpactPercentAsync(
            workingDirectory,
            hostWorkingDirectory,
            effectiveAdded + effectiveDeleted,
            cancellationToken).ConfigureAwait(false);

        return (effectiveFiles, effectiveAdded, effectiveDeleted, impact);
    }

    private async Task<double> EstimateCodebaseImpactPercentAsync(
        string gitWorkingDirectory,
        string hostWorkingDirectory,
        int changedLines,
        CancellationToken cancellationToken)
    {
        if (changedLines <= 0 || !Directory.Exists(hostWorkingDirectory))
        {
            return 0.0;
        }

        try
        {
            var lsResult = await _gitCliRunner.ExecuteRawAsync(
                gitWorkingDirectory,
                ["-c", "core.quotepath=false", "ls-files", "-z"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (lsResult.ExitCode != 0 || lsResult.StandardOutputBytes.Length == 0)
            {
                return 0.0;
            }

            long totalLines = 0;
            var decoded = Encoding.UTF8.GetString(lsResult.StandardOutputBytes);
            var trackedFiles = decoded.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            foreach (var relPath in trackedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fullPath = Path.Combine(hostWorkingDirectory, relPath.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (!File.Exists(fullPath))
                    {
                        continue;
                    }

                    var info = new FileInfo(fullPath);
                    if (info.Length > MaxImpactFileSizeBytes)
                    {
                        continue;
                    }

                    totalLines += CountLines(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Skipping unreadable file '{FilePath}' while estimating codebase impact.", fullPath);
                }
            }

            if (totalLines <= 0)
            {
                return 0.0;
            }

            return Math.Round(Math.Min(100.0, changedLines * 100.0 / totalLines), 2);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Unable to compute codebase line count for impact percentage.");
            return 0.0;
        }
    }

    private static int CountLines(string filePath)
    {
        var count = 0;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[LineCountBufferSize];
        int bytesRead;
        var sawNonEmpty = false;
        var endsWithNewline = false;
        var checkedBinary = false;

        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (!checkedBinary)
            {
                checkedBinary = true;
                if (Array.IndexOf(buffer, (byte)0, 0, bytesRead) >= 0)
                {
                    return 0;
                }
            }

            sawNonEmpty = true;
            for (var i = 0; i < bytesRead; i++)
            {
                if (buffer[i] == (byte)'\n')
                {
                    count++;
                }
            }
            endsWithNewline = buffer[bytesRead - 1] == (byte)'\n';
        }

        if (sawNonEmpty && !endsWithNewline)
        {
            count++;
        }

        return count;
    }

    private static (int FilesCount, int AddedLines, int DeletedLines) ParseNumstat(string output)
    {
        var files = 0;
        var added = 0;
        var deleted = 0;

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var parts = line.Split('\t', 3, StringSplitOptions.TrimEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            files++;
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a))
            {
                added += a;
            }

            if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
            {
                deleted += d;
            }
        }

        return (files, added, deleted);
    }

    private static int? TryGetIntProperty(IReadOnlyDictionary<string, string>? properties, params string[] keys)
    {
        if (properties == null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (properties.TryGetValue(key, out var raw) &&
                int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static double? TryGetDoubleProperty(IReadOnlyDictionary<string, string>? properties, params string[] keys)
    {
        if (properties == null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (properties.TryGetValue(key, out var raw) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private async Task<string?> ReadMarkdownSummaryAsync(string hostMarkdownPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(hostMarkdownPath))
        {
            return null;
        }

        try
        {
            var content = await File.ReadAllTextAsync(hostMarkdownPath, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(content) ? null : content.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed reading DiffGuard markdown output file '{MarkdownPath}'.", hostMarkdownPath);
            return null;
        }
    }

    private static SecurityFinding CreateJudgeUnavailableFinding(bool failClosedOnError) => new()
    {
        Source = SecurityFindingSource.DiffGuardLlmJudge,
        RuleId = SecurityConstants.LlmJudgeUnavailableRuleId,
        Title = "Cross-Model LLM Judge Unavailable",
        Category = SecurityFindingCategory.BackdoorPattern,
        Severity = SecurityFindingSeverity.Medium,
        Disposition = failClosedOnError
            ? SecurityFindingDisposition.HumanReviewRequired
            : SecurityFindingDisposition.Advisory,
        Message = "DiffGuard could not run cross-model LLM backdoor screening because no configured judge model was available.",
        Recommendation = "Select an available judge model in Settings → Security & Guardrails (or disable LLM-as-a-Judge to run deterministic DiffGuard checks only)."
    };

    private string? ResolveWslDistribution(Workspace workspace, bool useWsl)
    {
        if (!useWsl)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(workspace.WslDistribution))
        {
            return workspace.WslDistribution.Trim();
        }

        var resolved = _pathResolver.GetWslDistributionName();
        return string.IsNullOrWhiteSpace(resolved) ? null : resolved.Trim();
    }

    internal static string ResolveGitWorkingDirectory(string workingDirectory, string hostWorkingDirectory, bool useWsl)
    {
        if (useWsl && WslPathConverter.IsWslUncPath(hostWorkingDirectory))
        {
            return hostWorkingDirectory;
        }

        if (!useWsl &&
            (workingDirectory == "~" ||
             workingDirectory.StartsWith("~/", StringComparison.Ordinal) ||
             workingDirectory.StartsWith("~\\", StringComparison.Ordinal)) &&
            !string.IsNullOrWhiteSpace(hostWorkingDirectory))
        {
            return hostWorkingDirectory;
        }

        return workingDirectory;
    }

    private string ResolveHostWorkingDirectory(string workingDirectory, bool useWsl, string? wslDistro)
    {
        if (useWsl && WslPathConverter.IsWslMountPath(workingDirectory))
        {
            return WslPathConverter.ToWindowsPath(workingDirectory);
        }

        if (useWsl &&
            (workingDirectory.StartsWith('/') || workingDirectory.StartsWith('~')) &&
            !workingDirectory.StartsWith("//", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(wslDistro))
        {
            var user = _pathResolver.GetWslUserName(wslDistro);
            if (!string.IsNullOrWhiteSpace(user))
            {
                return WslPathConverter.ToWslUncPath(workingDirectory, wslDistro, user);
            }
        }

        if (!useWsl &&
            (workingDirectory == "~" ||
             workingDirectory.StartsWith("~/", StringComparison.Ordinal) ||
             workingDirectory.StartsWith("~\\", StringComparison.Ordinal)))
        {
            var expanded = WindowsDotnetToolLauncher.ExpandTildePath(workingDirectory);
            if (!string.IsNullOrWhiteSpace(expanded))
            {
                return expanded;
            }
        }

        return _pathResolver.ToHostPath(workingDirectory, wslDistro);
    }

    private static IReadOnlyList<string> BuildWorkspaceRootPrefixes(string workingDirectory, string hostWorkingDirectory)
    {
        var prefixes = new List<string> { workingDirectory };

        if (!string.IsNullOrWhiteSpace(hostWorkingDirectory))
        {
            prefixes.Add(hostWorkingDirectory);
            if (Directory.Exists(hostWorkingDirectory))
            {
                try
                {
                    var resolvedTarget = new DirectoryInfo(hostWorkingDirectory).ResolveLinkTarget(returnFinalTarget: true);
                    if (resolvedTarget != null && !string.IsNullOrWhiteSpace(resolvedTarget.FullName))
                    {
                        prefixes.Add(resolvedTarget.FullName);
                        var resolvedWsl = WslPathConverter.ToWslPath(resolvedTarget.FullName);
                        if (!string.IsNullOrWhiteSpace(resolvedWsl))
                        {
                            prefixes.Add(resolvedWsl);
                        }
                    }
                }
                catch (IOException)
                {
                    // Ignore symlink resolution errors on inaccessible targets
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore symlink resolution errors on inaccessible targets
                }
            }
        }

        var wslPath = WslPathConverter.ToWslPath(workingDirectory);
        if (!string.IsNullOrWhiteSpace(wslPath))
        {
            prefixes.Add(wslPath);
        }

        var winPath = WslPathConverter.ToWindowsPath(workingDirectory);
        if (!string.IsNullOrWhiteSpace(winPath))
        {
            prefixes.Add(winPath);
        }

        return prefixes
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string BuildUnavailableMessage(bool useWsl, string? wslDistro, bool airGappedMode)
    {
        var installHint = useWsl
            ? (string.IsNullOrWhiteSpace(wslDistro)
                ? $"wsl -- dotnet tool install -g {SecurityConstants.DiffGuardPackageId}"
                : $"wsl -d {wslDistro} -- dotnet tool install -g {SecurityConstants.DiffGuardPackageId}")
            : $"dotnet tool install -g {SecurityConstants.DiffGuardPackageId}";

        var airGappedNote = airGappedMode
            ? " Automatic installation was skipped because Security:AirGappedMode is enabled."
            : string.Empty;

        return $"DiffGuard CLI ('{SecurityConstants.DiffGuardToolCommand}', package '{SecurityConstants.DiffGuardPackageId}') is not installed in the target environment.{airGappedNote} Install it offline or manually with: `{installHint}`.";
    }

    private static List<SecurityFinding> EnforceFailClosedOnExitCodeRisksDetected(
        SarifDocument sarifDoc,
        List<SecurityFinding> findings,
        SecurityFindingSeverity minimumRiskSeverity)
    {
        var effectiveMinSeverity = minimumRiskSeverity == SecurityFindingSeverity.Info
            ? SecurityFindingSeverity.Low
            : minimumRiskSeverity;

        if (findings.Count == 0)
        {
            return
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    RuleId = SecurityConstants.DiffGuardRiskDetectedRuleId,
                    Title = "DiffGuard Flagged Blocking Risks",
                    Category = SecurityFindingCategory.BackdoorPattern,
                    Severity = effectiveMinSeverity,
                    Disposition = SecurityFindingDisposition.HumanReviewRequired,
                    Message = "DiffGuard exited with code 2 (risks detected) without structured SARIF findings; human review is required before merging."
                }
            ];
        }

        var errorRuleIds = new HashSet<string>(
            sarifDoc.Runs
                .SelectMany(r => r.Results)
                .Where(r => string.Equals(r.Level?.Trim(), "error", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(r.RuleId))
                .Select(r => r.RuleId.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var maxSeverity = findings.Max(f => f.Severity);
        var escalated = findings
            .Select(f =>
            {
                var shouldEscalate = errorRuleIds.Contains(f.RuleId) || (errorRuleIds.Count == 0 && f.Severity == maxSeverity);
                if (!shouldEscalate)
                {
                    return f;
                }

                return f with
                {
                    Severity = (SecurityFindingSeverity)Math.Max((int)f.Severity, (int)effectiveMinSeverity),
                    Disposition = SecurityFindingDisposition.HumanReviewRequired
                };
            })
            .ToList();

        if (!escalated.Any(f => f.Disposition == SecurityFindingDisposition.HumanReviewRequired))
        {
            escalated = escalated
                .Select(f => f.Severity == maxSeverity
                    ? f with
                    {
                        Severity = (SecurityFindingSeverity)Math.Max((int)f.Severity, (int)effectiveMinSeverity),
                        Disposition = SecurityFindingDisposition.HumanReviewRequired
                    }
                    : f)
                .ToList();
        }

        return SecurityFindingOrdering.Order(escalated).ToList();
    }

    private static string RedactSecret(string text, string? secret)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(secret))
        {
            return text;
        }

        return text.Replace(secret, GitCredentialRedactor.RedactedPlaceholder, StringComparison.Ordinal);
    }

    private void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete temporary DiffGuard file '{FilePath}'.", path);
        }
    }
}
