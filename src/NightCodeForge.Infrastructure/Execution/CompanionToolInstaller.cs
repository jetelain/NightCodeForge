using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Probes and auto-installs companion CLI tools (csnav, mdfetch, codecondenser, devskim) on the host or inside WSL2.
/// Guarantees that tool binaries exist before execution or container volume mounts, avoiding empty root-owned mounts.
/// </summary>
public class CompanionToolInstaller : ICompanionToolInstaller
{
    private const int ToolProbeTimeoutSeconds = 30;
    private const int ToolsDirectorySetupTimeoutSeconds = 20;
    // codecondenser:ignore-string
    private const string AlreadyInstalledMarker = "is already installed";

    private static readonly IReadOnlyList<CompanionToolSpec> DefaultKnownTools = new List<CompanionToolSpec>
    {
        new(
            ToolCommand: "csnav",
            PackageId: "Pmad.CSharpNav",
            ApplicableStacks: new[] { CodeStack.DotNet }),
        new(
            ToolCommand: "mdfetch",
            PackageId: "Pmad.MarkdownFetch",
            ApplicableStacks: new[] { CodeStack.Universal }),
        new(
            ToolCommand: "codecondenser",
            PackageId: "Pmad.CodeCondenser",
            ApplicableStacks: new[] { CodeStack.DotNet }),
        new(
            ToolCommand: SecurityConstants.DevSkimToolCommand,
            PackageId: SecurityConstants.DevSkimPackageId,
            ApplicableStacks: new[] { CodeStack.Universal }),
        new(
            ToolCommand: SecurityConstants.DiffGuardToolCommand,
            PackageId: SecurityConstants.DiffGuardPackageId,
            ApplicableStacks: new[] { CodeStack.Universal })
    };

    private readonly IProcessRunner _processRunner;
    private readonly IOptions<SecurityOptions> _securityOptions;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly ILogger<CompanionToolInstaller> _logger;
    private readonly ConcurrentDictionary<string, bool> _ensuredEnvironments = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CompanionToolSpec> KnownTools => DefaultKnownTools;

    public void ClearCache()
    {
        _ensuredEnvironments.Clear();
    }

    public CompanionToolInstaller(
        IProcessRunner processRunner,
        IOptions<SecurityOptions> securityOptions,
        IWslMetadataService wslMetadataService,
        ILogger<CompanionToolInstaller> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> IsToolInstalledAsync(
        string command,
        bool useWsl = false,
        string? wslDistribution = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var normalizedDistro = useWsl ? ResolveEffectiveWslDistribution(wslDistribution) : null;

        ProcessStartSpec spec;
        if (useWsl)
        {
            var argsList = new List<string>();
            if (normalizedDistro != null)
            {
                argsList.Add("-d");
                argsList.Add(normalizedDistro);
            }

            argsList.Add("--exec");
            argsList.Add("bash");
            argsList.Add("-c");
            argsList.Add($"{WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\"");
            argsList.Add("_");
            argsList.Add("tool");
            argsList.Add("list");
            argsList.Add("-g");

            spec = new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = argsList,
                TimeoutSeconds = ToolProbeTimeoutSeconds
            };
        }
        else
        {
            spec = new ProcessStartSpec
            {
                FileName = "dotnet",
                ArgumentList = ["tool", "list", "-g"],
                TimeoutSeconds = ToolProbeTimeoutSeconds
            };
        }

        try
        {
            var result = await _processRunner.RunAsync(spec, ct).ConfigureAwait(false);
            if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                var known = DefaultKnownTools.FirstOrDefault(k => string.Equals(k.ToolCommand, command, StringComparison.OrdinalIgnoreCase));
                var lines = result.StandardOutput.Split('\n');
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("Package Id", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("---"))
                    {
                        continue;
                    }

                    var tokens = trimmed.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Any(t => string.Equals(t, command, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }

                    if (known != null && tokens.Any(t => string.Equals(t, known.PackageId, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to probe tool '{Command}' via 'dotnet tool list -g' (useWsl={UseWsl})", command, useWsl);
        }

        var normalizedCommand = command.Trim();
        _ensuredEnvironments.TryRemove(BuildSingleToolCacheKey(normalizedCommand, useWsl, normalizedDistro), out _);
        var envSuffix = $":{useWsl}:{normalizedDistro ?? "default"}";
        foreach (var key in _ensuredEnvironments.Keys)
        {
            if (!key.StartsWith("tool:", StringComparison.OrdinalIgnoreCase) &&
                key.EndsWith(envSuffix, StringComparison.OrdinalIgnoreCase))
            {
                _ensuredEnvironments.TryRemove(key, out _);
            }
        }

        return false;
    }

    public async Task EnsureToolsInstalledAsync(
        string stack,
        bool useWsl = false,
        string? wslDistribution = null,
        CancellationToken ct = default)
    {
        var normalizedDistro = useWsl ? ResolveEffectiveWslDistribution(wslDistribution) : null;
        var normalizedStack = CodeStack.NormalizeStack(stack);
        var cacheKey = $"{normalizedStack}:{useWsl}:{normalizedDistro ?? "default"}";
        if (_ensuredEnvironments.ContainsKey(cacheKey))
        {
            return;
        }

        await EnsureToolsDirectoryExistsAsync(useWsl, normalizedDistro, ct).ConfigureAwait(false);

        if (_securityOptions.Value.AirGappedMode)
        {
            _logger.LogWarning(
                "Air-gapped mode enabled (Security:AirGappedMode): skipping automatic 'dotnet tool install' downloads for stack '{Stack}'.",
                normalizedStack);
            return;
        }

        var applicableTools = DefaultKnownTools
            .Where(t => t.ApplicableStacks.Any(s =>
                CodeStack.NormalizeStack(s) == CodeStack.Universal ||
                CodeStack.NormalizeStack(s) == normalizedStack))
            .ToList();

        var allEnsured = true;
        foreach (var tool in applicableTools)
        {
            ct.ThrowIfCancellationRequested();
            allEnsured &= await EnsureSingleToolCoreAsync(tool, useWsl, normalizedDistro, ct).ConfigureAwait(false);
        }

        if (allEnsured)
        {
            _ensuredEnvironments[cacheKey] = true;
        }
    }

    public async Task EnsureToolInstalledAsync(
        string command,
        bool useWsl = false,
        string? wslDistribution = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var normalizedDistro = useWsl ? ResolveEffectiveWslDistribution(wslDistribution) : null;

        var tool = DefaultKnownTools.FirstOrDefault(t =>
            string.Equals(t.ToolCommand, command.Trim(), StringComparison.OrdinalIgnoreCase));
        if (tool == null)
        {
            throw new ArgumentException($"Unknown companion tool '{command}'.", nameof(command));
        }

        var cacheKey = BuildSingleToolCacheKey(tool.ToolCommand, useWsl, normalizedDistro);
        if (_ensuredEnvironments.ContainsKey(cacheKey))
        {
            return;
        }

        await EnsureToolsDirectoryExistsAsync(useWsl, normalizedDistro, ct).ConfigureAwait(false);

        if (_securityOptions.Value.AirGappedMode)
        {
            _logger.LogWarning(
                "Air-gapped mode enabled (Security:AirGappedMode): skipping automatic 'dotnet tool install' for '{ToolCommand}' ({PackageId}).",
                tool.ToolCommand,
                tool.PackageId);
            return;
        }

        var ensured = await EnsureSingleToolCoreAsync(tool, useWsl, normalizedDistro, ct).ConfigureAwait(false);
        if (ensured)
        {
            _ensuredEnvironments[cacheKey] = true;
        }
    }

    private async Task EnsureToolsDirectoryExistsAsync(bool useWsl, string? wslDistribution, CancellationToken ct)
    {
        if (useWsl)
        {
            var argsList = new List<string>();
            if (!string.IsNullOrWhiteSpace(wslDistribution))
            {
                argsList.Add("-d");
                argsList.Add(wslDistribution);
            }

            argsList.Add("--");
            argsList.Add("bash");
            argsList.Add("-c");
            argsList.Add("mkdir -p ~/.dotnet/tools");

            try
            {
                await _processRunner.RunAsync(new ProcessStartSpec
                {
                    FileName = "wsl.exe",
                    ArgumentList = argsList,
                    TimeoutSeconds = ToolsDirectorySetupTimeoutSeconds
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to ensure ~/.dotnet/tools directory exists in WSL (distro={Distro})", wslDistribution ?? "default");
            }
        }
        else
        {
            var hostToolsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");
            if (!Directory.Exists(hostToolsDir))
            {
                try
                {
                    Directory.CreateDirectory(hostToolsDir);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to create host dotnet tools directory at {Path}", hostToolsDir);
                }
            }
        }
    }

    private async Task<bool> EnsureSingleToolCoreAsync(
        CompanionToolSpec tool,
        bool useWsl,
        string? wslDistribution,
        CancellationToken ct)
    {
        var isInstalled = await IsToolInstalledAsync(tool.ToolCommand, useWsl, wslDistribution, ct).ConfigureAwait(false);
        if (isInstalled)
        {
            _logger.LogDebug("Companion tool '{ToolCommand}' is already installed (useWsl={UseWsl}).", tool.ToolCommand, useWsl);
            return true;
        }

        _logger.LogInformation("Auto-installing companion tool '{ToolCommand}' ({PackageId}) [useWsl={UseWsl}, distro={Distro}]...",
            tool.ToolCommand, tool.PackageId, useWsl, wslDistribution ?? "default");

        ProcessStartSpec installSpec;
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
            argsList.Add($"{WslDotnetShellBootstrap.BootstrapSnippet} && exec dotnet \"$@\"");
            argsList.Add("_");
            argsList.Add("tool");
            argsList.Add("install");
            argsList.Add("-g");
            argsList.Add(tool.PackageId);

            installSpec = new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = argsList,
                TimeoutSeconds = 120
            };
        }
        else
        {
            installSpec = new ProcessStartSpec
            {
                FileName = "dotnet",
                ArgumentList = ["tool", "install", "-g", tool.PackageId],
                TimeoutSeconds = 120
            };
        }

        try
        {
            var installResult = await _processRunner.RunAsync(installSpec, ct).ConfigureAwait(false);
            if (installResult.ExitCode != 0)
            {
                var combinedOutput = $"{installResult.StandardOutput}\n{installResult.StandardError}";
                if (!combinedOutput.Contains(AlreadyInstalledMarker, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Failed to install companion tool '{ToolCommand}': ExitCode={ExitCode}, Error={Error}",
                        tool.ToolCommand, installResult.ExitCode, installResult.StandardError);
                    return false;
                }

                _logger.LogInformation("Companion tool '{ToolCommand}' was already installed.", tool.ToolCommand);
                return true;
            }

            _logger.LogInformation("Successfully installed companion tool '{ToolCommand}'.", tool.ToolCommand);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Exception occurred while installing companion tool '{ToolCommand}'", tool.ToolCommand);
            return false;
        }
    }

    private static string BuildSingleToolCacheKey(string command, bool useWsl, string? normalizedDistro) =>
        $"tool:{command}:{useWsl}:{normalizedDistro ?? "default"}";

    private string? ResolveEffectiveWslDistribution(string? wslDistribution)
    {
        if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            return ValidateWslDistribution(wslDistribution);
        }

        var defaultDistro = _wslMetadataService.GetDefaultDistributionName();
        return string.IsNullOrWhiteSpace(defaultDistro) ? null : ValidateWslDistribution(defaultDistro);
    }

    private static string? ValidateWslDistribution(string? wslDistribution)
    {
        if (string.IsNullOrWhiteSpace(wslDistribution))
        {
            return null;
        }

        var trimmed = wslDistribution.Trim();
        if (trimmed.StartsWith('-') ||
            trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\''))
        {
            throw new ArgumentException(
                $"Invalid WSL distribution name '{wslDistribution}'. Distribution names must not start with '-' or contain whitespace, quotes, or control characters.",
                nameof(wslDistribution));
        }

        return trimmed;
    }
}
