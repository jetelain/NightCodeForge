using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Execution environment directly executing on the host system or WSL via IProcessRunner.
/// </summary>
public class BareHostExecutionEnvironment : IExecutionEnvironment
{
    private readonly ExecutionTier _tier;
    private readonly string? _defaultWorkingDirectory;
    private readonly string? _distribution;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly IReadOnlyDictionary<string, string>? _baseEnvironmentVariables;
    private readonly SandboxScopeDescriptor? _scope;

    public ExecutionTier Tier => _tier;
    public SandboxScopeDescriptor? Scope => _scope;

    /// <summary>
    /// Creates an isolated per-scope instance carrying <paramref name="baseEnvironmentVariables"/>
    /// without mutating this singleton instance or the host process environment.
    /// </summary>
    internal BareHostExecutionEnvironment CreateScopedEnvironment(
        IReadOnlyDictionary<string, string>? baseEnvironmentVariables,
        SandboxScopeDescriptor scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new BareHostExecutionEnvironment(
            _processRunner,
            _tier,
            _defaultWorkingDirectory,
            _distribution,
            _pathResolver,
            baseEnvironmentVariables,
            scope)
        {
            IsWindowsOverride = IsWindowsOverride
        };
    }

    [ActivatorUtilitiesConstructor]
    public BareHostExecutionEnvironment(
        IProcessRunner processRunner,
        IWorkspacePathResolver pathResolver)
        : this(processRunner, ExecutionTier.BareHost, null, null, pathResolver, baseEnvironmentVariables: null, scope: null)
    {
    }

    public BareHostExecutionEnvironment(
        IProcessRunner processRunner,
        ExecutionTier tier,
        string? defaultWorkingDirectory,
        string? distribution,
        IWorkspacePathResolver pathResolver)
        : this(processRunner, tier, defaultWorkingDirectory, distribution, pathResolver, baseEnvironmentVariables: null, scope: null)
    {
    }

    public BareHostExecutionEnvironment(
        IProcessRunner processRunner,
        ExecutionTier tier,
        string? defaultWorkingDirectory,
        string? distribution,
        IWorkspacePathResolver pathResolver,
        IReadOnlyDictionary<string, string>? baseEnvironmentVariables,
        SandboxScopeDescriptor? scope)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _tier = tier;
        _defaultWorkingDirectory = defaultWorkingDirectory;
        _distribution = distribution;
        _baseEnvironmentVariables = baseEnvironmentVariables is { Count: > 0 }
            ? new Dictionary<string, string>(baseEnvironmentVariables, StringComparer.Ordinal)
            : null;
        _scope = scope;
    }

    internal bool? IsWindowsOverride { get; set; }

    internal static ProcessStartSpec BuildProcessStartSpec(
        string command,
        string targetDir,
        int timeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables,
        bool isWindows)
    {
        var effectiveEnv = DotNetCliEnvironmentConstants.CreateHygieneEnvironment(
            environmentVariables,
            includeRollForward: false,
            comparer: isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (isWindows)
        {
            var effectiveDir = WslPathConverter.IsWslMountPath(targetDir)
                ? WslPathConverter.ToWindowsPath(targetDir)
                : targetDir;
            var trimmedCommand = command.Trim();

            return new ProcessStartSpec
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"{trimmedCommand}\"",
                WorkingDirectory = effectiveDir,
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = effectiveEnv
            };
        }

        var normalizedCommand = command.Replace("\r\n", "\n").Replace("\r", "\n");
        var unixCmd = $"cd {ShellQuoting.QuotePosix(targetDir)} || exit $?\n{normalizedCommand}";
        return new ProcessStartSpec
        {
            FileName = "/bin/bash",
            ArgumentList = ["-c", unixCmd],
            WorkingDirectory = targetDir,
            TimeoutSeconds = timeoutSeconds,
            EnvironmentVariables = effectiveEnv
        };
    }

    public async Task<NightCodeForge.Core.Interfaces.CommandResult> ExecuteAsync(
        string command,
        string? workingDirectory = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = workingDirectory ?? _defaultWorkingDirectory ?? Directory.GetCurrentDirectory();
        var timeout = TimeSpan.FromSeconds(timeoutSeconds ?? 300);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var mergedEnv = WslEnvHelper.MergeEnvironmentVariables(
            _baseEnvironmentVariables,
            environmentVariables,
            isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var spec = BuildProcessStartSpec(
            command,
            targetDir,
            (int)timeout.TotalSeconds,
            mergedEnv,
            isWindows);

        var sw = Stopwatch.StartNew();
        try
        {
            var res = await _processRunner.RunAsync(spec, cts.Token).ConfigureAwait(false);
            sw.Stop();

            if (res.ExitCode == 124 && res.StandardError.Contains("Process timed out"))
            {
                throw new TimeoutException($"Command timed out after {timeout.TotalSeconds} seconds: {command}");
            }

            var headTailOut = new HeadTailBuffer();
            headTailOut.Append(res.StandardOutput);

            var headTailErr = new HeadTailBuffer();
            headTailErr.Append(res.StandardError);

            return new NightCodeForge.Core.Interfaces.CommandResult(
                res.ExitCode,
                headTailOut.GetFormattedString(),
                headTailErr.GetFormattedString(),
                sw.Elapsed,
                headTailOut.IsTruncated || headTailErr.IsTruncated
            );
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            throw new TimeoutException($"Command timed out after {timeout.TotalSeconds} seconds: {command}");
        }
    }
}
