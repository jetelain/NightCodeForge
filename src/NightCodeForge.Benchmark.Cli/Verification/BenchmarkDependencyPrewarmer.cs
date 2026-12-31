using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Benchmark.Cli.Verification;

/// <summary>
/// Performs deterministic, harness-controlled online dependency pre-warming in a short-lived container
/// (with <see cref="BenchmarkDefaults.BlockedAntiCheatHosts"/> active) before launching offline
/// (<c>--network none</c>) benchmark agent sessions.
/// </summary>
public sealed partial class BenchmarkDependencyPrewarmer : IBenchmarkDependencyPrewarmer
{
    private const string DefaultSetuptoolsScmPretendVersion = "9.9.9";
    private const string CargoPackageCacheSentinelFile = "/cache/cargo/.package-cache";
    private const string DotNetStackLabel = ".NET";
    private const string DefaultNuGetCacheLockKey = "__default_nuget_cache__";
    private const int MaxDiagnosticOutputChars = 4_000;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DotNetCacheLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly HashSet<string> SkippedManifestScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        ".venv",
        "bin",
        "obj",
        "target",
        "__pycache__",
        "TestResults",
        BenchmarkPaths.BenchmarkResultDirRelative
    };

    [GeneratedRegex(@"^/workspace/task-(?<taskId>\d+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskVirtualRootRegex();

    private readonly IContainerEnvironmentFactory _containerFactory;
    private readonly IBenchmarkCacheIsolationService _cacheIsolationService;
    private readonly ILogger<BenchmarkDependencyPrewarmer> _logger;

    public BenchmarkDependencyPrewarmer(
        IContainerEnvironmentFactory containerFactory,
        IBenchmarkCacheIsolationService cacheIsolationService,
        ILogger<BenchmarkDependencyPrewarmer> logger)
    {
        _containerFactory = containerFactory ?? throw new ArgumentNullException(nameof(containerFactory));
        _cacheIsolationService = cacheIsolationService ?? throw new ArgumentNullException(nameof(cacheIsolationService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PackageCacheOverrides ResolveCacheOverrides() =>
        _cacheIsolationService.ResolvePackageCacheOverrides();

    public async Task<BenchmarkPrewarmResult> PrewarmAsync(
        BenchmarkInstance instance,
        string workspacePath,
        string virtualRootPath,
        ExecutionMode executionMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (executionMode != ExecutionMode.ContainerSandbox)
        {
            return new BenchmarkPrewarmResult(
                Succeeded: true,
                ExtraPathDirectories: Array.Empty<string>(),
                DurationMs: 0);
        }

        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return new BenchmarkPrewarmResult(
                Succeeded: false,
                ExtraPathDirectories: Array.Empty<string>(),
                DurationMs: 0,
                ErrorMessage: $"Dependency pre-warm failed: workspace path '{workspacePath}' does not exist.");
        }

        var normalizedVirtualRoot = VirtualMountEntry.NormalizeVirtualPath(virtualRootPath);
        var detectedStacks = DetectWorkspaceDependencyStacks(workspacePath);
        if (!detectedStacks.HasAny)
        {
            return new BenchmarkPrewarmResult(
                Succeeded: true,
                ExtraPathDirectories: Array.Empty<string>(),
                DurationMs: 0);
        }

        var sw = Stopwatch.StartNew();
        var containerName = $"ncf-bench-prewarm-{Guid.NewGuid():N}"[..32];
        var isolatedCaches = _cacheIsolationService.ResolvePackageCacheOverrides();
        var scope = BuildPrewarmScope(
            workspacePath,
            instance.CustomContainerImage,
            executionMode,
            containerName,
            normalizedVirtualRoot,
            isolatedCaches);

        var extraPathDirs = new List<string>();
        var diagnosticBuilder = new StringBuilder();

        try
        {
            using var globalJsonScope = DotNetGlobalJsonResilienceScope.Apply(workspacePath, instance.Language, _logger);
            IExecutionEnvironment env;
            try
            {
                env = await _containerFactory.CreateContainerEnvironmentAsync(scope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new BenchmarkPrewarmResult(
                    Succeeded: false,
                    ExtraPathDirectories: Array.Empty<string>(),
                    DurationMs: sw.ElapsedMilliseconds,
                    DiagnosticOutput: BoundDiagnosticOutput(ex.ToString()),
                    ErrorMessage: $"Dependency pre-warm failed to initialize container (image '{instance.CustomContainerImage ?? "default"}'): {ex.Message}");
            }

            try
            {
                var steps = BuildPrewarmSteps(instance, workspacePath, normalizedVirtualRoot, detectedStacks, extraPathDirs, _logger);
                foreach (var step in steps)
                {
                    _logger.LogInformation(
                        "Pre-warming {Stack} dependencies for '{InstanceId}' inside '{ContainerName}'.",
                        step.StackLabel,
                        instance.InstanceId,
                        containerName);

                    CommandResult result;
                    try
                    {
                        // NuGet coordinates package extraction locks under per-container /tmp rather than
                        // inside the shared /cache/nuget volume, so concurrent containers restoring the same
                        // package version can delete each other's temp files.
                        var nugetCacheLock = string.Equals(step.StackLabel, DotNetStackLabel, StringComparison.Ordinal)
                            ? GetDotNetCacheLock(isolatedCaches.NugetPackageCachePath)
                            : null;

                        if (nugetCacheLock is not null)
                        {
                            await nugetCacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }

                        try
                        {
                            result = await env.ExecuteAsync(
                                step.Command,
                                workingDirectory: normalizedVirtualRoot,
                                timeoutSeconds: BenchmarkDefaults.DefaultPrewarmTimeoutSeconds,
                                environmentVariables: step.EnvironmentVariables,
                                cancellationToken: cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            nugetCacheLock?.Release();
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        AppendStepDiagnostics(diagnosticBuilder, step.StackLabel, ex.Message);
                        return new BenchmarkPrewarmResult(
                            Succeeded: false,
                            ExtraPathDirectories: Array.Empty<string>(),
                            DurationMs: sw.ElapsedMilliseconds,
                            DiagnosticOutput: BoundDiagnosticOutput(diagnosticBuilder.ToString()),
                            ErrorMessage: $"Dependency pre-warm ({step.StackLabel}) threw an exception for '{instance.InstanceId}': {ex.Message}");
                    }

                    AppendStepOutput(diagnosticBuilder, step.StackLabel, result);
                    if (result.ExitCode != 0)
                    {
                        sw.Stop();
                        return new BenchmarkPrewarmResult(
                            Succeeded: false,
                            ExtraPathDirectories: Array.Empty<string>(),
                            DurationMs: sw.ElapsedMilliseconds,
                            DiagnosticOutput: BoundDiagnosticOutput(diagnosticBuilder.ToString()),
                            ErrorMessage: $"Dependency pre-warm ({step.StackLabel}) failed for '{instance.InstanceId}' with exit code {result.ExitCode}.");
                    }
                }
            }
            finally
            {
                if (env is IDisposable disposableEnv)
                {
                    disposableEnv.Dispose();
                }
            }
        }
        finally
        {
            try
            {
                await _containerFactory.RemoveContainerAsync(scope, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to remove pre-warm container '{ContainerName}' for '{InstanceId}'.",
                    containerName,
                    instance.InstanceId);
            }
        }

        await _cacheIsolationService.ScrubTargetPackagesAsync(instance, workspacePath, cancellationToken).ConfigureAwait(false);
        sw.Stop();

        return new BenchmarkPrewarmResult(
            Succeeded: true,
            ExtraPathDirectories: extraPathDirs,
            DurationMs: sw.ElapsedMilliseconds,
            DiagnosticOutput: diagnosticBuilder.Length > 0 ? BoundDiagnosticOutput(diagnosticBuilder.ToString()) : null);
    }

    internal static SandboxScopeDescriptor BuildPrewarmScope(
        string workspacePath,
        string? customContainerImage,
        ExecutionMode executionMode,
        string containerName,
        string virtualRootPath,
        PackageCacheOverrides isolatedCaches)
    {
        var normalizedVirtualRoot = VirtualMountEntry.NormalizeVirtualPath(virtualRootPath);
        int? taskId = null;
        var taskMatch = TaskVirtualRootRegex().Match(normalizedVirtualRoot);
        if (taskMatch.Success && int.TryParse(taskMatch.Groups["taskId"].Value, out var parsedTaskId) && parsedTaskId > 0)
        {
            taskId = parsedTaskId;
        }

        bool isWslUnc = WslPathConverter.TryExtractWslUnc(workspacePath, out var wslDistro, out var wslLinuxPath);
        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: workspacePath,
            wslWorkingDirectory: isWslUnc ? wslLinuxPath : null,
            isReadOnly: false,
            taskId: taskId);

        return new SandboxScopeDescriptor(
            scopeKind: taskId.HasValue ? SandboxScopeKind.TaskWorktree : SandboxScopeKind.WorkspaceClone,
            executionMode: executionMode,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: mountTable,
            workspaceId: null,
            taskId: taskId,
            wslDistribution: isWslUnc && !string.IsNullOrWhiteSpace(wslDistro) ? wslDistro : null,
            containerImage: customContainerImage,
            containerName: containerName,
            repositoryPath: workspacePath,
            ext4MirrorPath: isWslUnc ? wslLinuxPath : null,
            virtualRootPath: normalizedVirtualRoot,
            defaultWorkingDirectory: normalizedVirtualRoot,
            scopeCacheKey: $"bench-prewarm:{containerName}",
            hostWorkspacePath: workspacePath,
            canonicalClonePath: null,
            mountHostDotnetTools: false,
            protectCloneWorkingTree: false,
            disableNetwork: false,
            blockedHosts: BenchmarkDefaults.BlockedAntiCheatHosts,
            mountAcpHostPaths: false,
            packageCacheOverrides: isolatedCaches,
            readOnlyPackageCaches: false);
    }

    internal readonly record struct WorkspaceDependencyStacks(
        bool HasDotNet,
        bool HasPython,
        bool HasNode,
        bool HasRust)
    {
        public bool HasAny => HasDotNet || HasPython || HasNode || HasRust;
    }

    internal readonly record struct PrewarmCommandStep(
        string StackLabel,
        string Command,
        IReadOnlyDictionary<string, string>? EnvironmentVariables);

    internal static WorkspaceDependencyStacks DetectWorkspaceDependencyStacks(string workspacePath)
    {
        bool hasDotNet = false;
        bool hasPython = false;
        bool hasNode = false;
        bool hasRust = false;

        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((workspacePath, 0));

        while (pending.Count > 0 && !(hasDotNet && hasPython && hasNode && hasRust))
        {
            var (currentDir, depth) = pending.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    hasDotNet = true;
                }
                else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    hasNode = true;
                }
                else if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase))
                {
                    hasRust = true;
                }
                else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("setup.py", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("setup.cfg", StringComparison.OrdinalIgnoreCase) ||
                         (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) &&
                          ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)))
                {
                    hasPython = true;
                }
            }

            if (depth >= 4)
            {
                continue;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (!SkippedManifestScanDirs.Contains(dirName))
                {
                    pending.Push((subDir, depth + 1));
                }
            }
        }

        return new WorkspaceDependencyStacks(hasDotNet, hasPython, hasNode, hasRust);
    }

    internal static IReadOnlyList<PrewarmCommandStep> BuildPrewarmSteps(
        BenchmarkInstance instance,
        string workspacePath,
        string virtualRootPath,
        WorkspaceDependencyStacks stacks,
        List<string> extraPathDirs,
        ILogger? logger)
    {
        var steps = new List<PrewarmCommandStep>();
        var normalizedRoot = VirtualMountEntry.NormalizeVirtualPath(virtualRootPath);

        if (stacks.HasPython)
        {
            var venvDir = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspacePythonVenvSubdir}";
            extraPathDirs.Add($"{venvDir}/bin");
            steps.Add(new PrewarmCommandStep(
                "Python",
                BuildPythonPrewarmCommand(normalizedRoot, instance.PipConstraints),
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [BenchmarkDefaults.RequestsCaBundleEnvVar] = BenchmarkDefaults.SystemCaBundlePath
                }));
        }

        if (stacks.HasNode && File.Exists(Path.Combine(workspacePath, "package.json")))
        {
            var pmBinDir = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspaceNodePmPrefixRelative}/bin";
            var localBinDir = $"{normalizedRoot}/node_modules/.bin";
            extraPathDirs.Add(pmBinDir);
            extraPathDirs.Add(localBinDir);
            steps.Add(new PrewarmCommandStep(
                "Node",
                BuildNodePrewarmCommand(workspacePath, normalizedRoot, instance.CustomTestCommand, logger),
                EnvironmentVariables: null));
        }

        if (stacks.HasDotNet)
        {
            var targets = BenchmarkTestCommandResolver.DiscoverDotNetRestoreTargets(workspacePath, instance.CustomTestCommand);
            var restoreCmd = BuildDotNetPrewarmCommand(targets);
            steps.Add(new PrewarmCommandStep(
                DotNetStackLabel,
                restoreCmd,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [BenchmarkDefaults.DotNetRollForwardEnvVar] = BenchmarkDefaults.DotNetRollForwardLatestMajor,
                    [BenchmarkDefaults.NuGetAuditEnvVar] = BenchmarkDefaults.NuGetAuditFalseValue
                }));
        }

        if (stacks.HasRust)
        {
            steps.Add(new PrewarmCommandStep(
                "Rust",
                BuildRustPrewarmCommand(),
                EnvironmentVariables: null));
        }

        return steps;
    }

    internal static string BuildPythonPrewarmCommand(string virtualRootPath, IReadOnlyList<string>? pipConstraints)
    {
        var normalizedRoot = VirtualMountEntry.NormalizeVirtualPath(virtualRootPath);
        var venvDir = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspacePythonVenvSubdir}";
        var constraintsPath = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspacePythonPipConstraintsMarker}";
        var readyMarker = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspacePythonDepsReadyMarker}";
        var qVenvDir = ShellQuoting.QuotePosix(venvDir);
        var qConstraintsPath = ShellQuoting.QuotePosix(constraintsPath);
        var qReadyMarker = ShellQuoting.QuotePosix(readyMarker);

        var caBundleExport =
            $"if [ -z \"${{{BenchmarkDefaults.RequestsCaBundleEnvVar}:-}}\" ] && [ -f {BenchmarkDefaults.SystemCaBundlePath} ]; then export {BenchmarkDefaults.RequestsCaBundleEnvVar}={BenchmarkDefaults.SystemCaBundlePath}; fi";
        var scmVersionGuard =
            $"if [ -z \"${{SETUPTOOLS_SCM_PRETEND_VERSION:-}}\" ] && grep -qE \"setuptools[-_]scm\" pyproject.toml setup.cfg setup.py 2>/dev/null && ! git describe --tags --abbrev=0 >/dev/null 2>&1; then export SETUPTOOLS_SCM_PRETEND_VERSION={DefaultSetuptoolsScmPretendVersion}; fi";

        var sanitizedConstraints = pipConstraints?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToList() ?? [];

        var constraintSetup = string.Empty;
        var constraintArg = string.Empty;
        if (sanitizedConstraints.Count > 0)
        {
            var quotedLines = string.Join(" ", sanitizedConstraints.Select(ShellQuoting.QuotePosix));
            constraintSetup =
                $"printf '%s\\n' {quotedLines} > {qConstraintsPath} && export PIP_CONSTRAINT={qConstraintsPath} && ";
            constraintArg = $"-c {qConstraintsPath} ";
        }

        return $"{caBundleExport} && {scmVersionGuard} && " +
               $"if [ ! -d {qVenvDir}/bin ]; then python3 -m venv {qVenvDir}; fi && " +
               constraintSetup +
               BenchmarkTestCommandResolver.PythonRequirementsInstallLoop +
               $"[ -f \"$req\" ] && {qVenvDir}/bin/pip install -q {constraintArg}-r \"$req\" || true; done) && " +
               "(if [ -f pyproject.toml ] || [ -f setup.py ] || [ -f setup.cfg ]; then " +
               $"{qVenvDir}/bin/pip install -q {constraintArg}-e . || {qVenvDir}/bin/pip install -q {constraintArg}--no-build-isolation -e . || true; fi) && " +
               $"if [ ! -x {qVenvDir}/bin/pytest ]; then {qVenvDir}/bin/pip install -q {constraintArg}pytest; fi && " +
               $"{qVenvDir}/bin/python -m pytest --version >/dev/null && " +
               $"touch {qReadyMarker}";
    }

    internal static string BuildNodePrewarmCommand(
        string workspacePath,
        string virtualRootPath,
        string? customTestCommand,
        ILogger? logger)
    {
        var normalizedRoot = VirtualMountEntry.NormalizeVirtualPath(virtualRootPath);
        var pmPrefix = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspaceNodePmPrefixRelative}";
        var reportersRoot = $"{normalizedRoot}/{BenchmarkTestCommandResolver.WorkspaceNodeReportersPrefixRelative}";
        var qPmPrefix = ShellQuoting.QuotePosix(pmPrefix);

        var pkgContent = string.Empty;
        var pkgJsonPath = Path.Combine(workspacePath, "package.json");
        if (File.Exists(pkgJsonPath))
        {
            try
            {
                pkgContent = File.ReadAllText(pkgJsonPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(
                    ex,
                    "Failed to read '{PackageJsonPath}' while building Node pre-warm command; continuing without package metadata.",
                    pkgJsonPath);
                pkgContent = string.Empty;
            }
        }

        var combinedMeta = $"{pkgContent}\n{customTestCommand ?? string.Empty}";
        var needsYarn = File.Exists(Path.Combine(workspacePath, "yarn.lock")) ||
                        Regex.IsMatch(customTestCommand ?? string.Empty, @"\byarn\b", RegexOptions.IgnoreCase);
        var needsPnpm = File.Exists(Path.Combine(workspacePath, "pnpm-lock.yaml")) ||
                        Regex.IsMatch(customTestCommand ?? string.Empty, @"\bpnpm\b", RegexOptions.IgnoreCase);

        var sb = new StringBuilder();
        sb.Append($"if [ -z \"${{npm_config_cache:-}}\" ] || [ ! -w \"${{npm_config_cache}}\" ]; then mkdir -p {BenchmarkTestCommandResolver.NpmCacheDir} && export npm_config_cache=\"{BenchmarkTestCommandResolver.NpmCacheDir}\"; fi");
        sb.Append($" && if [ -z \"${{npm_config_store_dir:-}}\" ] || [ ! -w \"${{npm_config_store_dir}}\" ]; then mkdir -p {BenchmarkTestCommandResolver.PnpmStoreDir} && export npm_config_store_dir=\"{BenchmarkTestCommandResolver.PnpmStoreDir}\"; fi");
        sb.Append($" && mkdir -p {qPmPrefix}/bin");

        if (needsPnpm)
        {
            sb.Append($" && (if [ ! -x {qPmPrefix}/bin/pnpm ]; then npm install -g --prefix {qPmPrefix} --ignore-scripts --no-audit --no-fund pnpm; fi) && export PATH={qPmPrefix}/bin:\"$PATH\"");
        }

        if (needsYarn)
        {
            sb.Append($" && (if [ ! -x {qPmPrefix}/bin/yarn ]; then npm install -g --prefix {qPmPrefix} --ignore-scripts --no-audit --no-fund yarn; fi) && export PATH={qPmPrefix}/bin:\"$PATH\"");
        }

        sb.Append(" && if [ -f pnpm-lock.yaml ]; then (pnpm install --frozen-lockfile || pnpm install --frozen-lockfile --ignore-scripts || pnpm install --ignore-scripts); ");
        sb.Append("elif [ -f yarn.lock ]; then (yarn install --frozen-lockfile || yarn install --frozen-lockfile --ignore-scripts || yarn install --ignore-scripts); ");
        sb.Append(BenchmarkTestCommandResolver.NodePackageLockInstallBranch);
        sb.Append("else (npm install || npm install --ignore-scripts); fi");
        sb.Append($" && if [ -d node_modules ]; then touch {BenchmarkTestCommandResolver.NodeDepsReadyMarker}; fi");

        if (combinedMeta.Contains("jest", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(BuildNodeReporterStageSnippet(reportersRoot, "jest-junit", "jest"));
        }

        if (combinedMeta.Contains("mocha", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(BuildNodeReporterStageSnippet(reportersRoot, "mocha-junit-reporter", "mocha"));
        }

        return sb.ToString();
    }

    private static string BuildNodeReporterStageSnippet(string reportersRoot, string reporterPackage, string peerRunner)
    {
        var prefix = $"{reportersRoot}/{reporterPackage}";
        var qPrefix = ShellQuoting.QuotePosix(prefix);
        return $" && if [ ! -d node_modules/{reporterPackage} ] && [ ! -d {qPrefix}/node_modules/{reporterPackage} ]; then " +
               $"mkdir -p {qPrefix} && (npm install --prefix {qPrefix} --legacy-peer-deps --omit=peer --ignore-scripts --no-audit --no-fund --no-save {reporterPackage} || true) && " +
               $"rm -rf {qPrefix}/node_modules/{peerRunner}; fi";
    }

    internal static string BuildDotNetPrewarmCommand(IReadOnlyList<string> restoreTargets)
    {
        if (restoreTargets.Count == 0)
        {
            return $"dotnet restore -p:{BenchmarkDefaults.NuGetAuditEnvVar}={BenchmarkDefaults.NuGetAuditFalseValue}";
        }

        return string.Join(
            " && ",
            restoreTargets.Select(t =>
                $"dotnet restore {BenchmarkTestCommandResolver.QuotePathArgument(t)} -p:{BenchmarkDefaults.NuGetAuditEnvVar}={BenchmarkDefaults.NuGetAuditFalseValue}"));
    }

    internal static string BuildRustPrewarmCommand() =>
        $"mkdir -p /cache/cargo && touch {ShellQuoting.QuotePosix(CargoPackageCacheSentinelFile)} && cargo fetch";

    private static void AppendStepOutput(StringBuilder sb, string stackLabel, CommandResult result)
    {
        sb.AppendLine($"[PREWARM {stackLabel} (exit {result.ExitCode})]");
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            sb.AppendLine(result.StandardOutput.Trim());
        }
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            sb.AppendLine("[STDERR]");
            sb.AppendLine(result.StandardError.Trim());
        }
    }

    private static void AppendStepDiagnostics(StringBuilder sb, string stackLabel, string message)
    {
        sb.AppendLine($"[PREWARM {stackLabel} EXCEPTION]");
        sb.AppendLine(message);
    }

    internal static string NormalizeNuGetCacheLockKey(string? nugetPackageCachePath)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string raw;
        if (string.IsNullOrWhiteSpace(nugetPackageCachePath))
        {
            raw = string.IsNullOrWhiteSpace(userProfile)
                ? DefaultNuGetCacheLockKey
                : Path.Combine(userProfile, ".nuget", "packages");
        }
        else
        {
            var trimmed = nugetPackageCachePath.Trim();
            if ((trimmed.StartsWith("~/", StringComparison.Ordinal) ||
                 trimmed.StartsWith("~\\", StringComparison.Ordinal)) &&
                !string.IsNullOrWhiteSpace(userProfile))
            {
                raw = Path.Combine(userProfile, trimmed[2..].TrimStart('/', '\\'));
            }
            else if (string.Equals(trimmed, "~", StringComparison.Ordinal) &&
                     !string.IsNullOrWhiteSpace(userProfile))
            {
                raw = userProfile;
            }
            else
            {
                raw = trimmed;
            }
        }

        var normalized = raw.Replace('\\', '/').TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    internal static SemaphoreSlim GetDotNetCacheLock(string? nugetPackageCachePath) =>
        DotNetCacheLocks.GetOrAdd(NormalizeNuGetCacheLockKey(nugetPackageCachePath), static _ => new SemaphoreSlim(1, 1));

    internal static string BoundDiagnosticOutput(string? output)
    {
        if (string.IsNullOrEmpty(output) || output.Length <= MaxDiagnosticOutputChars)
        {
            return output ?? string.Empty;
        }

        var headLen = MaxDiagnosticOutputChars / 2;
        var tailLen = MaxDiagnosticOutputChars - headLen - 32;
        return $"{output[..headLen]}\n...[truncated {output.Length - headLen - tailLen} chars]...\n{output[^tailLen..]}";
    }
}
