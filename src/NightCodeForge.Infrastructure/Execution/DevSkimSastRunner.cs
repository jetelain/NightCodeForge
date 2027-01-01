using System.Diagnostics;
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
/// Executes diff-scoped Microsoft DevSkim CLI static analysis against the task's on-disk worktree
/// (natively on Windows <c>BareHost</c> or Linux/macOS, or via WSL2 on Windows sandbox modes), using a host-accessible temporary SARIF file outside the worktree.
/// </summary>
public class DevSkimSastRunner : IDevSkimSastRunner
{
    private const string TempSarifSubdirectory = "ncf-devskim";
    private const string AnalyzeSubcommand = "analyze";
    private const string SarifFormat = "sarif";
    private const string DisplaySourcePath = ".";
    private const string SarifOutputPlaceholder = "<sarif-output>";
    private const string TempDirPlaceholder = "<temp-dir>";
    private const string PathPreambleCommand =
        $"if [ \"$1\" = \"analyze\" ] && [ \"$2\" = \"-I\" ]; then src=\"$3\"; case \"$src\" in '~') src=\"$HOME\";; '~/'*) src=\"$HOME/${{src#'~/'}}\";; esac; shift 3; set -- analyze -I \"$src\" \"$@\"; fi; {WslDotnetShellBootstrap.BootstrapSnippet} && exec devskim \"$@\"";

    private readonly IProcessRunner _processRunner;
    private readonly IGitCliRunner _gitCliRunner;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ICompanionToolInstaller _companionToolInstaller;
    private readonly IOptions<SecurityOptions> _securityOptions;
    private readonly bool? _isWindowsOverride;
    private readonly ILogger<DevSkimSastRunner> _logger;

    [ActivatorUtilitiesConstructor]
    public DevSkimSastRunner(
        IProcessRunner processRunner,
        IGitCliRunner gitCliRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IWorkspacePathResolver pathResolver,
        ICompanionToolInstaller companionToolInstaller,
        IOptions<SecurityOptions> securityOptions,
        ILogger<DevSkimSastRunner> logger)
        : this(
            processRunner,
            gitCliRunner,
            gitWorkspaceManager,
            pathResolver,
            companionToolInstaller,
            securityOptions,
            isWindowsOverride: null,
            logger)
    {
    }

    public DevSkimSastRunner(
        IProcessRunner processRunner,
        IGitCliRunner gitCliRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IWorkspacePathResolver pathResolver,
        ICompanionToolInstaller companionToolInstaller,
        IOptions<SecurityOptions> securityOptions,
        bool? isWindowsOverride,
        ILogger<DevSkimSastRunner> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _companionToolInstaller = companionToolInstaller ?? throw new ArgumentNullException(nameof(companionToolInstaller));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _isWindowsOverride = isWindowsOverride;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DevSkimScanResult> RunAsync(DevSkimScanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Workspace);
        ArgumentNullException.ThrowIfNull(request.Task);
        ArgumentNullException.ThrowIfNull(request.Options);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkingDirectory);

        var sw = Stopwatch.StartNew();

        var isWindowsHost = _isWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var useWsl = isWindowsHost && request.Workspace.ExecutionMode != ExecutionMode.BareHost;
        var wslDistro = ResolveWslDistribution(request.Workspace, useWsl);
        var hostWorkingDirectory = ResolveHostWorkingDirectory(request.WorkingDirectory, useWsl, wslDistro);
        var gitWorkingDirectory = ResolveGitWorkingDirectory(request.WorkingDirectory, hostWorkingDirectory, useWsl);
        var isCaseInsensitiveFs = IsCaseInsensitiveWorkingDirectory(
            request.WorkingDirectory,
            hostWorkingDirectory,
            isWindowsHost);

        var effectiveBaseBranch = await ResolveEffectiveBaseBranchAsync(request, gitWorkingDirectory, cancellationToken).ConfigureAwait(false);

        var ignoreGlobs = SecurityConstants.DefaultDevSkimIgnoreGlobs
            .Concat(request.Options.IgnoreGlobs ?? Enumerable.Empty<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var diffFiles = await ResolveDiffScopedFilesAsync(
            gitWorkingDirectory,
            hostWorkingDirectory,
            effectiveBaseBranch,
            ignoreGlobs,
            isCaseInsensitiveFs,
            cancellationToken).ConfigureAwait(false);

        if (diffFiles.Count == 0)
        {
            sw.Stop();
            const string noFilesNotice = "No added or modified scannable files in task diff.";
            _logger.LogInformation("DevSkim SAST fast-path for task #{TaskId}: {Notice}", request.Task.Id, noFilesNotice);
            return new DevSkimScanResult(
                SecurityScanStatus.Passed,
                $"{DeterministicStageConstants.SastSubStage} (no changed files)",
                ScannedFilesCount: 0,
                sw.Elapsed.TotalMilliseconds,
                Array.Empty<SecurityFinding>(),
                TotalBlockingCount: 0,
                TotalAdvisoryCount: 0,
                RawOutput: noFilesNotice,
                Notice: noFilesNotice);
        }

        var isAvailable = await EnsureDevSkimAvailableAsync(useWsl, wslDistro, cancellationToken).ConfigureAwait(false);
        if (!isAvailable)
        {
            sw.Stop();
            var unavailableMessage = BuildUnavailableMessage(useWsl, wslDistro, _securityOptions.Value.AirGappedMode);
            if (request.Options.AllowMissingTool)
            {
                _logger.LogWarning("DevSkim CLI unavailable for task #{TaskId}; skipping because AllowMissingTool=true. {Reason}",
                    request.Task.Id, unavailableMessage);
                return new DevSkimScanResult(
                    SecurityScanStatus.Skipped,
                    $"{DeterministicStageConstants.SastSubStage}{DeterministicStageConstants.UnavailableCommandSuffix}",
                    ScannedFilesCount: 0,
                    sw.Elapsed.TotalMilliseconds,
                    Array.Empty<SecurityFinding>(),
                    TotalBlockingCount: 0,
                    TotalAdvisoryCount: 0,
                    RawOutput: unavailableMessage,
                    Notice: unavailableMessage);
            }

            throw new SecurityToolUnavailableException(unavailableMessage, SecurityConstants.DevSkimToolCommand);
        }

        var hostTempDir = Path.Combine(Path.GetTempPath(), TempSarifSubdirectory);
        Directory.CreateDirectory(hostTempDir);
        var hostSarifPath = Path.Combine(hostTempDir, $"devskim-{request.Task.Id}-{Guid.NewGuid():N}.sarif");

        var cliSourcePath = useWsl
            ? WslPathConverter.ToWslPath(request.WorkingDirectory)
            : (isWindowsHost ? hostWorkingDirectory : request.WorkingDirectory);
        var cliSarifPath = useWsl ? WslPathConverter.ToWslPath(hostSarifPath) : hostSarifPath;

        var ignoreRules = (request.Options.IgnoreRules ?? Enumerable.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var devSkimArgs = BuildDevSkimArgs(cliSourcePath, cliSarifPath, ignoreGlobs, ignoreRules);
        var displayArgs = BuildDevSkimDisplayArgs(ignoreGlobs, ignoreRules);
        var displayCommand = $"{SecurityConstants.DevSkimToolCommand} {string.Join(' ', displayArgs)}";
        var spec = BuildProcessStartSpec(
            devSkimArgs,
            useWsl,
            wslDistro,
            request.Options.TimeoutSeconds,
            isWindowsHost,
            hostWorkingDirectory);

        try
        {
            var processResult = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (processResult.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode)
            {
                throw new SecurityScanExecutionException(
                    $"DevSkim SAST scan timed out after {request.Options.TimeoutSeconds}s.",
                    processResult.ExitCode);
            }

            if (processResult.ExitCode != 0)
            {
                var err = !string.IsNullOrWhiteSpace(processResult.StandardError)
                    ? processResult.StandardError
                    : processResult.StandardOutput;
                var scrubbedErr = ScrubHostAndTempPaths(
                    err,
                    cliSourcePath,
                    hostWorkingDirectory,
                    request.WorkingDirectory,
                    hostSarifPath,
                    cliSarifPath,
                    hostTempDir,
                    isWindowsHost);
                throw new SecurityScanExecutionException(
                    $"DevSkim CLI exited with code {processResult.ExitCode}: {scrubbedErr}".Trim(),
                    processResult.ExitCode);
            }

            var rootPrefixes = BuildWorkspaceRootPrefixes(request.WorkingDirectory, hostWorkingDirectory);
            var sarifDoc = Sarif210Parser.ParseFile(hostSarifPath, rootPrefixes);

            var allFindings = DevSkimSarifMapper.Map(
                sarifDoc,
                request.Options.FailSeverity,
                ignoreRules,
                diffFiles,
                caseInsensitivePaths: isCaseInsensitiveFs);

            var blockingCount = allFindings.Count(f => f.Disposition == SecurityFindingDisposition.AgentLoopback);
            var advisoryCount = allFindings.Count(f => f.Disposition == SecurityFindingDisposition.Advisory);
            var persistedFindings = SecurityFindingOrdering.OrderAndCap(allFindings);

            var status = blockingCount > 0
                ? SecurityScanStatus.Failed
                : (advisoryCount > 0 ? SecurityScanStatus.Warning : SecurityScanStatus.Passed);

            var rawOutput = string.IsNullOrWhiteSpace(processResult.StandardError)
                ? processResult.StandardOutput
                : $"{processResult.StandardOutput}\n{processResult.StandardError}".Trim();
            var scrubbedOutput = ScrubHostAndTempPaths(
                rawOutput,
                cliSourcePath,
                hostWorkingDirectory,
                request.WorkingDirectory,
                hostSarifPath,
                cliSarifPath,
                hostTempDir,
                isWindowsHost);

            return new DevSkimScanResult(
                status,
                displayCommand,
                diffFiles.Count,
                sw.Elapsed.TotalMilliseconds,
                persistedFindings,
                blockingCount,
                advisoryCount,
                scrubbedOutput);
        }
        finally
        {
            TryDeleteTempFile(hostSarifPath);
        }
    }

    private Task<string> ResolveEffectiveBaseBranchAsync(
        DevSkimScanRequest request,
        string gitWorkingDirectory,
        CancellationToken cancellationToken) =>
        SecurityScannerExecutionHelper.ResolveEffectiveBaseBranchAsync(
            request.Workspace,
            request.Task,
            gitWorkingDirectory,
            _gitWorkspaceManager,
            _gitCliRunner,
            _logger,
            cancellationToken);

    private async Task<HashSet<string>> ResolveDiffScopedFilesAsync(
        string gitWorkingDirectory,
        string hostWorkDir,
        string baseBranch,
        IReadOnlyList<string> ignoreGlobs,
        bool isCaseInsensitiveFs,
        CancellationToken cancellationToken)
    {
        var collected = new HashSet<string>(
            isCaseInsensitiveFs ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var committedResult = await _gitCliRunner.ExecuteRawAsync(
            gitWorkingDirectory,
            ["-c", "core.quotepath=false", "diff", "-z", "--name-only", "--diff-filter=ACMRTUXB", $"{baseBranch}...HEAD", "--"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        CollectNonDeletedNonIgnoredNullSeparatedPaths(committedResult.StandardOutputBytes, hostWorkDir, ignoreGlobs, collected);

        var worktreeDiffResult = await _gitCliRunner.ExecuteRawAsync(
            gitWorkingDirectory,
            ["-c", "core.quotepath=false", "diff", "-z", "--name-only", "--diff-filter=ACMRTUXB", "HEAD", "--"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        CollectNonDeletedNonIgnoredNullSeparatedPaths(worktreeDiffResult.StandardOutputBytes, hostWorkDir, ignoreGlobs, collected);

        var untrackedResult = await _gitCliRunner.ExecuteRawAsync(
            gitWorkingDirectory,
            ["-c", "core.quotepath=false", "ls-files", "-z", "--others", "--exclude-standard"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        CollectNonDeletedNonIgnoredNullSeparatedPaths(untrackedResult.StandardOutputBytes, hostWorkDir, ignoreGlobs, collected);

        return collected;
    }

    internal static bool IsCaseInsensitiveWorkingDirectory(
        string workingDirectory,
        string hostWorkingDirectory,
        bool isWindowsHost) =>
        isWindowsHost &&
        !WslPathConverter.IsWslUncPath(hostWorkingDirectory) &&
        !(WslPathConverter.IsWslPath(workingDirectory) && !WslPathConverter.IsWslMountPath(workingDirectory));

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

    internal string ResolveHostWorkingDirectory(string workingDirectory, bool useWsl, string? wslDistro) =>
        SecurityScannerExecutionHelper.ResolveHostWorkingDirectory(workingDirectory, useWsl, wslDistro, _pathResolver);

    private static void CollectNonDeletedNonIgnoredNullSeparatedPaths(
        byte[] gitOutputBytes,
        string hostWorkDir,
        IReadOnlyList<string> ignoreGlobs,
        ISet<string> target)
    {
        if (gitOutputBytes == null || gitOutputBytes.Length == 0)
        {
            return;
        }

        var decoded = Encoding.UTF8.GetString(gitOutputBytes);
        var entries = decoded.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawEntry in entries)
        {
            var normalized = rawEntry.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized[2..];
            }

            normalized = normalized.TrimStart('/');
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            if (GlobPatternMatcher.MatchesAny(normalized, ignoreGlobs))
            {
                continue;
            }

            var diskPath = Path.Combine(hostWorkDir, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(diskPath))
            {
                continue;
            }

            target.Add(normalized);
        }
    }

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

    private async Task<bool> EnsureDevSkimAvailableAsync(bool useWsl, string? wslDistro, CancellationToken cancellationToken)
    {
        var installed = await _companionToolInstaller
            .IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);

        if (installed)
        {
            return true;
        }

        if (_securityOptions.Value.AirGappedMode)
        {
            return false;
        }

        await _companionToolInstaller
            .EnsureToolInstalledAsync(SecurityConstants.DevSkimToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);

        return await _companionToolInstaller
            .IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, useWsl, wslDistro, cancellationToken)
            .ConfigureAwait(false);
    }

    private static List<string> BuildDevSkimArgs(
        string cliSourcePath,
        string cliSarifPath,
        IReadOnlyList<string> ignoreGlobs,
        IReadOnlyList<string> ignoreRules)
    {
        var args = new List<string>
        {
            AnalyzeSubcommand,
            "-I", cliSourcePath,
            "-O", cliSarifPath
        };
        AppendCommonDevSkimFlags(args, ignoreGlobs, ignoreRules);
        return args;
    }

    internal static List<string> BuildDevSkimDisplayArgs(
        IReadOnlyList<string> ignoreGlobs,
        IReadOnlyList<string> ignoreRules)
    {
        var args = new List<string>
        {
            AnalyzeSubcommand,
            "-I", DisplaySourcePath
        };
        AppendCommonDevSkimFlags(args, ignoreGlobs, ignoreRules);
        return args;
    }

    private static void AppendCommonDevSkimFlags(
        List<string> args,
        IReadOnlyList<string> ignoreGlobs,
        IReadOnlyList<string> ignoreRules)
    {
        args.Add("-f");
        args.Add(SarifFormat);

        if (ignoreGlobs.Count > 0)
        {
            args.Add("-g");
            args.Add(string.Join(',', ignoreGlobs));
        }

        if (ignoreRules.Count > 0)
        {
            args.Add("--ignore-rule-ids");
            args.Add(string.Join(',', ignoreRules));
        }
    }

    internal static string ScrubHostAndTempPaths(
        string text,
        string cliSourcePath,
        string hostWorkingDirectory,
        string requestWorkingDirectory,
        string hostSarifPath,
        string cliSarifPath,
        string hostTempDir,
        bool caseInsensitivePaths)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var comparison = caseInsensitivePaths ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var seen = new HashSet<string>(caseInsensitivePaths ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var replacements = new List<(string Pattern, string Replacement)>();

        void AddPathVariants(string? rawPath, string replacement, bool includeWslVariant)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return;
            }

            AddSinglePathVariants(rawPath, replacement, seen, replacements);
            if (includeWslVariant)
            {
                var wslVariant = WslPathConverter.ToWslPath(rawPath);
                if (!string.IsNullOrWhiteSpace(wslVariant))
                {
                    AddSinglePathVariants(wslVariant, replacement, seen, replacements);
                }
            }
        }

        AddPathVariants(hostSarifPath, SarifOutputPlaceholder, includeWslVariant: true);
        AddPathVariants(cliSarifPath, SarifOutputPlaceholder, includeWslVariant: false);
        AddPathVariants(hostTempDir, TempDirPlaceholder, includeWslVariant: true);
        AddPathVariants(cliSourcePath, DisplaySourcePath, includeWslVariant: false);
        AddPathVariants(hostWorkingDirectory, DisplaySourcePath, includeWslVariant: false);
        AddPathVariants(requestWorkingDirectory, DisplaySourcePath, includeWslVariant: false);

        if (replacements.Count == 0)
        {
            return text;
        }

        replacements.Sort(static (a, b) => b.Pattern.Length.CompareTo(a.Pattern.Length));

        var result = text;
        foreach (var (pattern, replacement) in replacements)
        {
            result = ReplacePathLiteral(result, pattern, replacement, comparison);
        }

        return result;
    }

    private static void AddSinglePathVariants(
        string rawPath,
        string replacement,
        ISet<string> seen,
        ICollection<(string Pattern, string Replacement)> replacements)
    {
        var trimmed = rawPath.Trim().TrimEnd('/', '\\');
        if (IsRootOrTrivialPath(trimmed))
        {
            return;
        }

        if (seen.Add(trimmed))
        {
            replacements.Add((trimmed, replacement));
        }

        var forward = trimmed.Replace('\\', '/');
        if (!IsRootOrTrivialPath(forward) && seen.Add(forward))
        {
            replacements.Add((forward, replacement));
        }

        var backward = trimmed.Replace('/', '\\');
        if (!IsRootOrTrivialPath(backward) && seen.Add(backward))
        {
            replacements.Add((backward, replacement));
        }
    }

    private static bool IsRootOrTrivialPath(string path) =>
        string.IsNullOrWhiteSpace(path) ||
        path is "/" or "\\" or "." or ".." ||
        (path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':');

    private static string ReplacePathLiteral(
        string input,
        string pattern,
        string replacement,
        StringComparison comparison)
    {
        var searchStart = 0;
        var index = input.IndexOf(pattern, searchStart, comparison);
        if (index < 0)
        {
            return input;
        }

        StringBuilder? sb = null;
        var copyStart = 0;

        while (index >= 0)
        {
            var hasValidStart = index == 0 || !IsPathTokenChar(input[index - 1]);
            var endIndex = index + pattern.Length;
            var hasValidEnd = endIndex >= input.Length || !IsPathTokenChar(input[endIndex]);

            if (hasValidStart && hasValidEnd)
            {
                sb ??= new StringBuilder(input.Length);
                sb.Append(input, copyStart, index - copyStart);
                sb.Append(replacement);
                copyStart = endIndex;
                searchStart = endIndex;
            }
            else
            {
                searchStart = index + 1;
            }

            index = searchStart < input.Length
                ? input.IndexOf(pattern, searchStart, comparison)
                : -1;
        }

        if (sb == null)
        {
            return input;
        }

        sb.Append(input, copyStart, input.Length - copyStart);
        return sb.ToString();
    }

    private static bool IsPathTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';

    internal static ProcessStartSpec BuildProcessStartSpec(
        IReadOnlyList<string> devSkimArgs,
        bool useWsl,
        string? wslDistro,
        int timeoutSeconds,
        bool isWindowsHost = false,
        string? hostWorkingDirectory = null,
        string? userProfileOverride = null,
        string? existingPathOverride = null,
        Func<string, bool>? fileExists = null)
    {
        if (useWsl)
        {
            var argsList = new List<string>();
            if (!string.IsNullOrWhiteSpace(wslDistro))
            {
                argsList.Add("-d");
                argsList.Add(wslDistro);
            }

            argsList.Add("--exec");
            argsList.Add("bash");
            argsList.Add("-c");
            argsList.Add(PathPreambleCommand);
            argsList.Add("_");
            argsList.AddRange(devSkimArgs);

            return new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = argsList,
                TimeoutSeconds = timeoutSeconds
            };
        }

        if (isWindowsHost)
        {
            return new ProcessStartSpec
            {
                FileName = WindowsDotnetToolLauncher.ResolveToolExecutable(
                    SecurityConstants.DevSkimToolCommand,
                    userProfileOverride,
                    fileExists),
                ArgumentList = devSkimArgs.ToList(),
                WorkingDirectory = WindowsDotnetToolLauncher.ExpandTildePath(hostWorkingDirectory, userProfileOverride),
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = WindowsDotnetToolLauncher.BuildWindowsEnvironmentVariables(
                    userProfileOverride,
                    existingPathOverride)
            };
        }

        var hostArgsList = new List<string>
        {
            "-c",
            PathPreambleCommand,
            "_"
        };
        hostArgsList.AddRange(devSkimArgs);

        return new ProcessStartSpec
        {
            FileName = "bash",
            ArgumentList = hostArgsList,
            TimeoutSeconds = timeoutSeconds
        };
    }

    private static IReadOnlyList<string> BuildWorkspaceRootPrefixes(string workingDirectory, string hostWorkingDirectory) =>
        SecurityScannerExecutionHelper.BuildWorkspaceRootPrefixes(workingDirectory, hostWorkingDirectory);

    private static string BuildUnavailableMessage(bool useWsl, string? wslDistro, bool airGappedMode)
    {
        var installHint = useWsl
            ? (string.IsNullOrWhiteSpace(wslDistro)
                ? $"wsl -- dotnet tool install -g {SecurityConstants.DevSkimPackageId}"
                : $"wsl -d {wslDistro} -- dotnet tool install -g {SecurityConstants.DevSkimPackageId}")
            : $"dotnet tool install -g {SecurityConstants.DevSkimPackageId}";

        var airGappedNote = airGappedMode
            ? " Automatic installation was skipped because Security:AirGappedMode is enabled."
            : string.Empty;

        return $"Microsoft DevSkim CLI ('{SecurityConstants.DevSkimToolCommand}') is not installed in the target environment.{airGappedNote} Install it with: `{installHint}` (or set SAST AllowMissingTool=true to skip when unavailable).";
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
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete temporary DevSkim SARIF file '{SarifPath}'.", path);
        }
    }
}
