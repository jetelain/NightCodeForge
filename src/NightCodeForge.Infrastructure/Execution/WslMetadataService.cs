using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Discovers and caches WSL2 environment metadata (default distribution name and Linux username)
/// by executing native WSL commands (wsl.exe --list --verbose and wsl.exe -d &lt;distro&gt; -- id -un).
/// </summary>
public partial class WslMetadataService : IWslMetadataService
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    private const int WslDiscoveryTimeoutSeconds = 30;
    private const int MaxLinuxUserNameLength = 32;
    private const string DefaultWslExecutable = "wsl.exe";
    private const string DefaultFallbackDistribution = "Ubuntu";
    private const string DefaultFallbackUser = "user";
    private const string RootUserName = "root";
    private const string NobodyUserName = "nobody";
    private const string IdExecutable = "id";
    private const string IdUserNameFlag = "-un";
    private const string EnvWslDistribution = "NCF_WSL_DISTRIBUTION";
    private const string EnvWslUser = "NCF_WSL_USER";
    private const string EnvWslUtf8 = "WSL_UTF8";
    private const string DockerDesktopDistribution = "docker-desktop";
    private const string DockerDesktopDataDistribution = "docker-desktop-data";

    private static readonly HashSet<string> KnownWslStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Running",
        "Stopped",
        "Installing",
        "Converting"
    };

    private readonly IProcessRunner _processRunner;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly bool? _isWindowsOverride;
    private readonly ILogger<WslMetadataService> _logger;

    private readonly object _lock = new();
    private string? _cachedDistributionName;
    private readonly Dictionary<string, string> _cachedUserNames = new(StringComparer.OrdinalIgnoreCase);

    [ActivatorUtilitiesConstructor]
    public WslMetadataService(
        IProcessRunner processRunner,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        ILogger<WslMetadataService> logger)
        : this(processRunner, options, isWindowsOverride: null, logger)
    {
    }

    public WslMetadataService(
        IProcessRunner processRunner,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        bool? isWindowsOverride,
        ILogger<WslMetadataService> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentException("Options value cannot be null.", nameof(options));
        _isWindowsOverride = isWindowsOverride;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private bool IsWindows => _isWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    public WslProbeResult ProbeEnvironment()
    {
        lock (_lock)
        {
            if (!IsWindows)
            {
                return new WslProbeResult(
                    IsAvailable: false,
                    DefaultDistribution: null,
                    AvailableDistributions: Array.Empty<string>(),
                    ErrorMessage: "WSL2 is only available on Windows hosts.");
            }

            var configuredDistro = ResolveConfiguredDistributionOverride();

            try
            {
                var spec = new ProcessStartSpec
                {
                    FileName = ResolveWslExecutable(),
                    ArgumentList = ["--list", "--verbose"],
                    TimeoutSeconds = WslDiscoveryTimeoutSeconds,
                    EnvironmentVariables = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [EnvWslUtf8] = "1"
                    }
                };
                var result = _processRunner.Run(spec);
                if (result.ExitCode != 0)
                {
                    var stdErr = StripBomAndNulls(result.StandardError).Trim();
                    var stdOut = StripBomAndNulls(result.StandardOutput).Trim();
                    var errorDetail = !string.IsNullOrWhiteSpace(stdErr)
                        ? stdErr
                        : (!string.IsNullOrWhiteSpace(stdOut)
                            ? stdOut
                            : $"wsl.exe --list --verbose exited with code {result.ExitCode}.");

                    _logger.LogWarning("WSL2 probe failed with exit code {Code}: {Error}", result.ExitCode, errorDetail);
                    return new WslProbeResult(false, null, Array.Empty<string>(), errorDetail);
                }

                var (defaultDistro, availableDistros) = ParseDistributions(result.StandardOutput);
                if (string.IsNullOrWhiteSpace(defaultDistro) || availableDistros.Count == 0)
                {
                    const string noDistroMessage = "No installed WSL2 Linux distributions were found. Run 'wsl --install' to install a distribution.";
                    _logger.LogWarning(noDistroMessage);
                    return new WslProbeResult(false, null, Array.Empty<string>(), noDistroMessage);
                }

                if (!string.IsNullOrWhiteSpace(configuredDistro))
                {
                    var matchedConfigured = availableDistros.FirstOrDefault(
                        d => string.Equals(d, configuredDistro, StringComparison.OrdinalIgnoreCase));
                    if (matchedConfigured is not null)
                    {
                        _logger.LogInformation("Verified configured WSL distribution '{DistroName}' from wsl.exe --list --verbose", matchedConfigured);
                        _cachedDistributionName = matchedConfigured;
                        return new WslProbeResult(true, matchedConfigured, availableDistros, null);
                    }

                    var missingWarning =
                        $"Configured WSL2 distribution '{configuredDistro}' is not installed. Falling back to default distribution '{defaultDistro}'.";
                    _logger.LogWarning("{Warning}", missingWarning);
                    _cachedDistributionName = defaultDistro;
                    return new WslProbeResult(true, defaultDistro, availableDistros, missingWarning);
                }

                _logger.LogInformation("Discovered default WSL distribution '{DistroName}' from wsl.exe --list --verbose", defaultDistro);
                _cachedDistributionName = defaultDistro;
                return new WslProbeResult(true, defaultDistro, availableDistros, null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query wsl.exe --list --verbose");
                return new WslProbeResult(false, null, Array.Empty<string>(), $"WSL2 discovery failed: {ex.Message}");
            }
        }
    }

    public string GetDefaultDistributionName()
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(_cachedDistributionName))
            {
                return _cachedDistributionName;
            }

            // 1. Environment variable override
            var envDistro = Environment.GetEnvironmentVariable(EnvWslDistribution);
            if (!string.IsNullOrWhiteSpace(envDistro))
            {
                _cachedDistributionName = envDistro.Trim();
                return _cachedDistributionName;
            }

            // 2. Configured ExecutionEnvironment:DefaultWslDistribution
            if (!string.IsNullOrWhiteSpace(_options.DefaultWslDistribution))
            {
                _cachedDistributionName = _options.DefaultWslDistribution.Trim();
                return _cachedDistributionName;
            }

            // 3. Discover via wsl.exe --list --verbose on Windows
            if (IsWindows)
            {
                try
                {
                    var spec = new ProcessStartSpec
                    {
                        FileName = ResolveWslExecutable(),
                        ArgumentList = ["--list", "--verbose"],
                        TimeoutSeconds = WslDiscoveryTimeoutSeconds,
                        EnvironmentVariables = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [EnvWslUtf8] = "1"
                        }
                    };
                    var result = _processRunner.Run(spec);
                    if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
                    {
                        var parsed = ParseDefaultDistribution(result.StandardOutput);
                        if (!string.IsNullOrWhiteSpace(parsed))
                        {
                            _logger.LogInformation("Discovered default WSL distribution '{DistroName}' from wsl.exe --list --verbose", parsed);
                            _cachedDistributionName = parsed;
                            return _cachedDistributionName;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("wsl.exe --list --verbose exited with code {Code}: {Error}", result.ExitCode, result.StandardError);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to query wsl.exe --list --verbose");
                }

                // Do not cache fallback when WSL discovery failed transiently (e.g., cold start timeout)
                return DefaultFallbackDistribution;
            }

            // 4. Fallback to Ubuntu default on non-Windows
            _cachedDistributionName = DefaultFallbackDistribution;
            return _cachedDistributionName;
        }
    }

    public string GetDefaultUserName(string? distribution = null)
    {
        lock (_lock)
        {
            // 1. Environment variable override
            var envUser = Environment.GetEnvironmentVariable(EnvWslUser);
            if (!string.IsNullOrWhiteSpace(envUser))
            {
                return envUser.Trim();
            }

            var effectiveDistro = !string.IsNullOrWhiteSpace(distribution)
                ? distribution.Trim()
                : GetDefaultDistributionName();

            if (_cachedUserNames.TryGetValue(effectiveDistro, out var cachedUser) &&
                !string.IsNullOrWhiteSpace(cachedUser))
            {
                return cachedUser;
            }

            // 2. Discover via wsl.exe -d <distro> -- id -un on Windows
            if (IsWindows)
            {
                try
                {
                    var spec = new ProcessStartSpec
                    {
                        FileName = ResolveWslExecutable(),
                        ArgumentList = ["-d", effectiveDistro, "--", IdExecutable, IdUserNameFlag],
                        TimeoutSeconds = WslDiscoveryTimeoutSeconds,
                        EnvironmentVariables = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [EnvWslUtf8] = "1"
                        }
                    };
                    var result = _processRunner.Run(spec);
                    if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
                    {
                        var cleanedOut = StripBomAndNulls(result.StandardOutput);
                        var username = cleanedOut.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                        if (!string.IsNullOrWhiteSpace(username))
                        {
                            _logger.LogInformation("Discovered WSL username '{UserName}' for distribution '{DistroName}'", username, effectiveDistro);
                            _cachedUserNames[effectiveDistro] = username;
                            return username;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("wsl.exe -d {DistroName} -- id -un exited with code {Code}: {Error}", effectiveDistro, result.ExitCode, result.StandardError);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to query wsl.exe -d {DistroName} -- id -un", effectiveDistro);
                }

                // Do not cache fallback when WSL discovery failed transiently (e.g., cold start timeout)
                return ResolveFallbackUserName();
            }

            // 3. Fallback to host username or "user" on non-Windows
            var fallback = ResolveFallbackUserName();
            _cachedUserNames[effectiveDistro] = fallback;
            return fallback;
        }
    }

    internal static string ResolveFallbackUserName(string? rawName = null)
    {
        var source = rawName ?? Environment.UserName;
        if (string.IsNullOrWhiteSpace(source))
        {
            return DefaultFallbackUser;
        }

        var builder = new System.Text.StringBuilder(Math.Min(source.Length, MaxLinuxUserNameLength));
        foreach (var ch in source.Trim().ToLowerInvariant())
        {
            if ((ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch is '_' or '-')
            {
                if (builder.Length == 0 && ch is not (>= 'a' and <= 'z'))
                {
                    continue;
                }

                builder.Append(ch);
                if (builder.Length == MaxLinuxUserNameLength)
                {
                    break;
                }
            }
        }

        var sanitized = builder.ToString();
        if (string.IsNullOrEmpty(sanitized) ||
            string.Equals(sanitized, RootUserName, StringComparison.Ordinal) ||
            string.Equals(sanitized, NobodyUserName, StringComparison.Ordinal))
        {
            return DefaultFallbackUser;
        }

        return sanitized;
    }

    private string? ResolveConfiguredDistributionOverride()
    {
        var envDistro = Environment.GetEnvironmentVariable(EnvWslDistribution);
        if (!string.IsNullOrWhiteSpace(envDistro))
        {
            return envDistro.Trim();
        }

        return !string.IsNullOrWhiteSpace(_options.DefaultWslDistribution)
            ? _options.DefaultWslDistribution.Trim()
            : null;
    }

    public void ClearCache()
    {
        lock (_lock)
        {
            _cachedDistributionName = null;
            _cachedUserNames.Clear();
        }
    }

    public static string? ParseDefaultDistribution(string output) =>
        ParseDistributions(output).DefaultDistribution;

    public static (string? DefaultDistribution, IReadOnlyList<string> AvailableDistributions) ParseDistributions(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return (null, Array.Empty<string>());
        }

        var cleaned = StripBomAndNulls(output);
        var lines = cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? defaultDistro = null;
        string? firstAvailableDistro = null;
        var distributions = new List<string>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Check if marked with asterisk (*) as default
            var isDefault = trimmed.StartsWith('*');
            var cleanLine = isDefault ? trimmed.TrimStart('*').Trim() : trimmed;

            var tokens = WhitespaceRegex().Split(cleanLine);
            if (tokens.Length < 2 || string.IsNullOrWhiteSpace(tokens[0]))
            {
                continue;
            }

            // Skip header and informational prose rows locale-independently
            // (e.g., "NAME STATE VERSION", "NOM ÉTAT VERSION", "NOM ÉTAT", or multi-line "no installed distributions" messages):
            // WSL distro data rows end with an integer version (e.g., "2") when >= 3 columns,
            // or a known WSL state token (or integer version) when 2 columns.
            if (tokens.Length >= 3 && !int.TryParse(tokens[^1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            if (tokens.Length == 2 &&
                !int.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                !KnownWslStates.Contains(tokens[1]))
            {
                continue;
            }

            var distroName = tokens[0].Trim();
            if (distroName.Contains(':') || distroName.Contains('/') || IsExcludedDistribution(distroName))
            {
                continue;
            }

            if (!distributions.Contains(distroName, StringComparer.OrdinalIgnoreCase))
            {
                distributions.Add(distroName);
            }

            if (isDefault && defaultDistro == null)
            {
                defaultDistro = distroName;
            }

            firstAvailableDistro ??= distroName;
        }

        return (defaultDistro ?? firstAvailableDistro, distributions);
    }

    private string ResolveWslExecutable() =>
        !string.IsNullOrWhiteSpace(_options.WslExecutable) ? _options.WslExecutable : DefaultWslExecutable;

    private static bool IsExcludedDistribution(string distroName) =>
        string.Equals(distroName, DockerDesktopDistribution, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(distroName, DockerDesktopDataDistribution, StringComparison.OrdinalIgnoreCase);

    private static string StripBomAndNulls(string text) =>
        text
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal)
            .Replace("\uFFFD", string.Empty, StringComparison.Ordinal);
}
