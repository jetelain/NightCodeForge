using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Probes and caches host or WSL2 container runtime capabilities (CLI executable, flavor, architecture, rootless, SELinux).
/// </summary>
public sealed class ContainerRuntimeDetector : IContainerRuntimeDetector
{
    public const string DefaultDockerCli = "docker";
    public const string DefaultPodmanCli = "podman";
    public const string DefaultWslExecutable = "wsl.exe";
    public const string ArchAmd64 = "amd64";
    public const string ArchArm64 = "arm64";
    private const int ProbeTimeoutSeconds = 10;
    private const string DockerInfoFormat = "{{.Architecture}}|{{.SecurityOptions}}|{{.OperatingSystem}}|{{.Name}}";
    private const string PodmanInfoFormat = "{{.Host.Arch}}|{{.Host.Security.Rootless}}|{{.Host.Security.SELinuxEnabled}}|{{.Host.OS}}";

    private readonly IProcessRunner _processRunner;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly ILogger<ContainerRuntimeDetector> _logger;
    private readonly ConcurrentDictionary<string, ContainerRuntimeCapabilities> _cache = new(StringComparer.OrdinalIgnoreCase);

    internal bool? IsWindowsOverride { get; set; }
    internal bool? IsMacOsOverride { get; set; }
    internal Architecture? OsArchitectureOverride { get; set; }

    public ContainerRuntimeDetector(
        IProcessRunner processRunner,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        ILogger<ContainerRuntimeDetector> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ContainerRuntimeCapabilities Detect(bool useWsl, string? wslDistribution, string? wslExecutable)
    {
        var key = BuildCacheKey(useWsl, wslDistribution, wslExecutable);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var result = DetectAsync(useWsl, wslDistribution, wslExecutable, CancellationToken.None)
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
        return result;
    }

    public async Task<ContainerRuntimeCapabilities> DetectAsync(
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default)
    {
        var key = BuildCacheKey(useWsl, wslDistribution, wslExecutable);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var effectiveWslExe = !string.IsNullOrWhiteSpace(wslExecutable)
            ? wslExecutable.Trim()
            : (!string.IsNullOrWhiteSpace(_options.WslExecutable) ? _options.WslExecutable.Trim() : DefaultWslExecutable);

        var (cli, isPodman) = await ResolveCliExecutableAsync(useWsl, wslDistribution, effectiveWslExe, cancellationToken)
            .ConfigureAwait(false);

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var isMacOs = IsMacOsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        var fallbackArch = NormalizeArchitecture((OsArchitectureOverride ?? RuntimeInformation.OSArchitecture).ToString());

        string arch = fallbackArch;
        bool isRootless = false;
        bool isSelinuxFromInfo = false;
        string operatingSystem = string.Empty;
        string runtimeName = string.Empty;

        if (isPodman)
        {
            var podmanInfo = await TryRunCliAsync(
                cli,
                ["info", "--format", PodmanInfoFormat],
                useWsl,
                wslDistribution,
                effectiveWslExe,
                cancellationToken).ConfigureAwait(false);

            if (podmanInfo is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(podmanInfo.StandardOutput))
            {
                var parts = podmanInfo.StandardOutput.Trim().Split('|');
                if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    arch = NormalizeArchitecture(parts[0]);
                }
                if (parts.Length >= 2 && bool.TryParse(parts[1].Trim(), out var rootlessFlag))
                {
                    isRootless = rootlessFlag;
                }
                if (parts.Length >= 3 && bool.TryParse(parts[2].Trim(), out var selinuxFlag))
                {
                    isSelinuxFromInfo = selinuxFlag;
                }
                if (parts.Length >= 4)
                {
                    operatingSystem = parts[3].Trim();
                }
            }
            else
            {
                var fallbackInfo = await TryRunCliAsync(
                    cli,
                    ["info", "-f", DockerInfoFormat],
                    useWsl,
                    wslDistribution,
                    effectiveWslExe,
                    cancellationToken).ConfigureAwait(false);
                if (fallbackInfo is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(fallbackInfo.StandardOutput))
                {
                    ParseDockerInfo(fallbackInfo.StandardOutput, ref arch, ref isRootless, ref isSelinuxFromInfo, ref operatingSystem, ref runtimeName);
                }
            }
        }
        else
        {
            var dockerInfo = await TryRunCliAsync(
                cli,
                ["info", "-f", DockerInfoFormat],
                useWsl,
                wslDistribution,
                effectiveWslExe,
                cancellationToken).ConfigureAwait(false);

            if (dockerInfo is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(dockerInfo.StandardOutput))
            {
                ParseDockerInfo(dockerInfo.StandardOutput, ref arch, ref isRootless, ref isSelinuxFromInfo, ref operatingSystem, ref runtimeName);
            }
        }

        bool isSelinuxEnforcing = false;
        if (!isWindows && !isMacOs && !useWsl)
        {
            isSelinuxEnforcing = isSelinuxFromInfo || await ProbeSelinuxEnforcingAsync(cancellationToken).ConfigureAwait(false);
        }

        var flavor = DetermineFlavor(useWsl, isMacOs, isPodman, isRootless, operatingSystem, runtimeName);

        var capabilities = new ContainerRuntimeCapabilities(
            RuntimeFlavor: flavor,
            ContainerCliExecutable: cli,
            ContainerArchitecture: arch,
            IsRootless: isRootless,
            IsSelinuxEnforcing: isSelinuxEnforcing);

        _logger.LogInformation(
            "Detected container runtime: Flavor={Flavor}, CLI={Cli}, Arch={Arch}, Rootless={Rootless}, SELinux={Selinux}",
            capabilities.RuntimeFlavor,
            capabilities.ContainerCliExecutable,
            capabilities.ContainerArchitecture,
            capabilities.IsRootless,
            capabilities.IsSelinuxEnforcing);

        _cache[key] = capabilities;
        return capabilities;
    }

    public void ClearCache() => _cache.Clear();

    public static string NormalizeArchitecture(string? rawArchitecture)
    {
        if (string.IsNullOrWhiteSpace(rawArchitecture))
        {
            return ArchAmd64;
        }

        var norm = rawArchitecture.Trim().ToLowerInvariant();
        if (norm is "x86_64" or "amd64" or "x64")
        {
            return ArchAmd64;
        }

        if (norm is "aarch64" or "arm64")
        {
            return ArchArm64;
        }

        return norm;
    }

    private string BuildCacheKey(bool useWsl, string? wslDistribution, string? wslExecutable)
    {
        var configuredCli = _options.ContainerCliExecutable?.Trim() ?? string.Empty;
        var distro = useWsl ? (wslDistribution?.Trim() ?? "default") : "host";
        var wslExe = useWsl ? (wslExecutable?.Trim() ?? _options.WslExecutable?.Trim() ?? DefaultWslExecutable) : string.Empty;
        return $"{useWsl}|{distro}|{wslExe}|{configuredCli}";
    }

    private async Task<(string Cli, bool IsPodman)> ResolveCliExecutableAsync(
        bool useWsl,
        string? wslDistribution,
        string wslExecutable,
        CancellationToken cancellationToken)
    {
        var configuredCli = !string.IsNullOrWhiteSpace(_options.ContainerCliExecutable)
            ? _options.ContainerCliExecutable.Trim()
            : null;

        if (!string.IsNullOrWhiteSpace(configuredCli))
        {
            var versionRes = await TryRunCliAsync(configuredCli, ["--version"], useWsl, wslDistribution, wslExecutable, cancellationToken)
                .ConfigureAwait(false);
            var combined = $"{versionRes?.StandardOutput}\n{versionRes?.StandardError}";
            var isPodman = configuredCli.Contains(DefaultPodmanCli, StringComparison.OrdinalIgnoreCase) ||
                           combined.Contains(DefaultPodmanCli, StringComparison.OrdinalIgnoreCase);
            return (configuredCli, isPodman);
        }

        var dockerVersion = await TryRunCliAsync(DefaultDockerCli, ["--version"], useWsl, wslDistribution, wslExecutable, cancellationToken)
            .ConfigureAwait(false);
        if (dockerVersion is { ExitCode: 0 })
        {
            var combined = $"{dockerVersion.StandardOutput}\n{dockerVersion.StandardError}";
            var isPodmanWrapper = combined.Contains(DefaultPodmanCli, StringComparison.OrdinalIgnoreCase);
            return (DefaultDockerCli, isPodmanWrapper);
        }

        var podmanVersion = await TryRunCliAsync(DefaultPodmanCli, ["--version"], useWsl, wslDistribution, wslExecutable, cancellationToken)
            .ConfigureAwait(false);
        if (podmanVersion is { ExitCode: 0 })
        {
            return (DefaultPodmanCli, true);
        }

        return (DefaultDockerCli, false);
    }

    private async Task<bool> ProbeSelinuxEnforcingAsync(CancellationToken cancellationToken)
    {
        try
        {
            var res = await _processRunner.RunAsync(new ProcessStartSpec
            {
                FileName = "getenforce",
                ArgumentList = [],
                TimeoutSeconds = ProbeTimeoutSeconds
            }, cancellationToken).ConfigureAwait(false);

            return res is { ExitCode: 0 } &&
                   string.Equals(res.StandardOutput?.Trim(), "Enforcing", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SELinux probe (getenforce) unavailable or failed; treating as not enforcing.");
            return false;
        }
    }

    private async Task<ProcessExecutionResult?> TryRunCliAsync(
        string cli,
        IReadOnlyList<string> args,
        bool useWsl,
        string? wslDistribution,
        string wslExecutable,
        CancellationToken cancellationToken)
    {
        try
        {
            ProcessStartSpec spec;
            if (useWsl)
            {
                var wslArgs = new List<string>();
                if (!string.IsNullOrWhiteSpace(wslDistribution))
                {
                    wslArgs.AddRange(["-d", wslDistribution.Trim()]);
                }
                wslArgs.AddRange(["--exec", cli]);
                wslArgs.AddRange(args);

                spec = new ProcessStartSpec
                {
                    FileName = wslExecutable,
                    ArgumentList = wslArgs,
                    TimeoutSeconds = ProbeTimeoutSeconds
                };
            }
            else
            {
                spec = new ProcessStartSpec
                {
                    FileName = cli,
                    ArgumentList = args,
                    TimeoutSeconds = ProbeTimeoutSeconds
                };
            }

            return await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Container runtime probe '{Cli} {Args}' failed.", cli, string.Join(' ', args));
            return null;
        }
    }

    private static void ParseDockerInfo(
        string output,
        ref string arch,
        ref bool isRootless,
        ref bool isSelinux,
        ref string operatingSystem,
        ref string runtimeName)
    {
        var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var parts = line.Split('|');
        if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
        {
            arch = NormalizeArchitecture(parts[0]);
        }
        if (parts.Length >= 2)
        {
            var secOpts = parts[1];
            if (secOpts.Contains("rootless", StringComparison.OrdinalIgnoreCase))
            {
                isRootless = true;
            }
            if (secOpts.Contains("selinux", StringComparison.OrdinalIgnoreCase))
            {
                isSelinux = true;
            }
        }
        if (parts.Length >= 3)
        {
            operatingSystem = parts[2].Trim();
        }
        if (parts.Length >= 4)
        {
            runtimeName = parts[3].Trim();
        }
    }

    private static ContainerRuntimeFlavor DetermineFlavor(
        bool useWsl,
        bool isMacOs,
        bool isPodman,
        bool isRootless,
        string operatingSystem,
        string runtimeName)
    {
        if (useWsl)
        {
            return ContainerRuntimeFlavor.DockerWsl2;
        }

        if (isMacOs)
        {
            var combined = $"{operatingSystem} {runtimeName}";
            if (combined.Contains("orbstack", StringComparison.OrdinalIgnoreCase))
            {
                return ContainerRuntimeFlavor.MacOsOrbStack;
            }
            if (combined.Contains("colima", StringComparison.OrdinalIgnoreCase))
            {
                return ContainerRuntimeFlavor.MacOsColima;
            }
            return ContainerRuntimeFlavor.MacOsDockerDesktop;
        }

        if (isPodman && isRootless)
        {
            return ContainerRuntimeFlavor.PodmanRootless;
        }

        return isRootless
            ? ContainerRuntimeFlavor.DockerRootlessLinux
            : ContainerRuntimeFlavor.DockerRootfulLinux;
    }
}
