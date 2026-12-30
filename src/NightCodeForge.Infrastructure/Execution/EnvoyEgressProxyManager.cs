using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Manages opt-in Envoy egress proxy sidecars supporting both Istio-style transparent <c>iptables</c>
/// redirection (Mode 1) and explicit <c>HTTP_PROXY</c> fallback (Mode 2).
/// </summary>
public sealed class EnvoyEgressProxyManager : IEnvoyEgressProxyManager
{
    private const int DockerCommandTimeoutSeconds = 30;
    private const int RemoveTimeoutSeconds = 10;
    private const int InspectTimeoutSeconds = 5;
    private const int CommandNotFoundExitCode = 127;
    private const int SidecarInspectFieldCount = 3;
    private const int MaxDnsLabelLength = 63;
    private const int DnsHashSuffixLength = 8;
    private const string RootUserId = "0";
    private const string NoSuchContainerMessage = "No such container";
    private const string NoSuchObjectMessage = "No such object";
    private const string AlreadyExistsMessage = "already exists";
    private const string YamlExtension = ".yaml";
    private const string NetAdminCapFlag = "--cap-add=NET_ADMIN";
    private const string ContainerNetworkModePrefix = "container:";
    private const string NoneNetworkMode = "none";
    private const string GoTemplateNoValueMarker = "<no value>";
    private const string SidecarReuseInspectFormat =
        "{{.State.Running}}|{{if .Config.Labels}}{{index .Config.Labels \"" +
        ContainerEgressConstants.EgressConfigHashLabelKey +
        "\"}}{{end}}|{{.HostConfig.NetworkMode}}";
    private const int TcpHttpPort = 80;
    private const int TcpHttpsPort = 443;
    private const UnixFileMode ConfigFileUnixMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static readonly string[] CapabilityErrorMarkers =
    [
        "operation not permitted",
        "cap_net_admin",
        "net_admin",
        "permission denied",
        "cap-add",
        "not permitted",
        "insufficient privilege",
        "can't initialize iptables"
    ];

    private static readonly string[] MissingIptablesMarkers =
    [
        "iptables: not found",
        "iptables: command not found",
        "command not found"
    ];

    private readonly IProcessRunner _processRunner;
    private readonly IEnvoyConfigGenerator _configGenerator;
    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly ILogger<EnvoyEgressProxyManager> _logger;
    private readonly ConcurrentDictionary<string, string> _activeSidecarConfigPaths = new(StringComparer.OrdinalIgnoreCase);

    internal string? TempDirectoryOverride { get; set; }

    public EnvoyEgressProxyManager(
        IProcessRunner processRunner,
        IEnvoyConfigGenerator configGenerator,
        IContainerRuntimeDetector runtimeDetector,
        ILogger<EnvoyEgressProxyManager> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _configGenerator = configGenerator ?? throw new ArgumentNullException(nameof(configGenerator));
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ResolveSidecarContainerName(string workerContainerName, int? taskId)
    {
        var trimmed = (workerContainerName ?? string.Empty).Trim().TrimStart('/');
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            if (trimmed.StartsWith(ContainerEgressConstants.SidecarContainerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            var sanitized = SanitizeContainerNameSegment(trimmed);
            return $"{ContainerEgressConstants.SidecarContainerPrefix}{sanitized}";
        }

        if (taskId is > 0)
        {
            return $"{ContainerEgressConstants.SidecarContainerPrefix}task{taskId.Value}";
        }

        throw new ContainerEgressConfigurationException(
            "Cannot resolve Envoy sidecar container name: worker container name and task ID are both empty.");
    }

    public bool HasActiveSidecar(string workerContainerName, int? taskId)
    {
        if (taskId is <= 0 && string.IsNullOrWhiteSpace(workerContainerName))
        {
            return false;
        }

        var sidecarName = ResolveSidecarContainerName(workerContainerName, taskId);
        return _activeSidecarConfigPaths.ContainsKey(sidecarName);
    }

    public bool HasPersistedSidecarConfig(string workerContainerName, int? taskId)
    {
        if (taskId is <= 0 && string.IsNullOrWhiteSpace(workerContainerName))
        {
            return false;
        }

        var sidecarName = ResolveSidecarContainerName(workerContainerName, taskId);
        return File.Exists(ResolveConfigFilePath(sidecarName));
    }

    public async Task<NetAdminCapabilityResult> ProbeNetAdminSupportAsync(
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default)
    {
        var runtime = await _runtimeDetector
            .DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken)
            .ConfigureAwait(false);

        return EvaluateNetAdminCapability(runtime);
    }

    public async Task<EnvoySidecarSession?> EnsureSidecarRunningAsync(
        ContainerExecutorOptions targetOptions,
        SandboxScopeDescriptor scope,
        ContainerEgressOptions egressOptions,
        ContainerRuntimeCapabilities runtime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetOptions);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(egressOptions);
        ArgumentNullException.ThrowIfNull(runtime);

        // Opt-in policy and strict offline isolation precedence: never launch a sidecar when disabled,
        // Unrestricted, StrictAirGapped (enforced via --network none), RestrictedReadOnly, DisableNetwork, or AirGappedMode.
        if (!egressOptions.IsFilteringActive ||
            egressOptions.Profile == EgressProfile.StrictAirGapped ||
            scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly ||
            targetOptions.IsRestrictedReadOnly ||
            targetOptions.DisableNetwork ||
            scope.DisableNetwork ||
            targetOptions.AirGappedMode)
        {
            return null;
        }

        _configGenerator.ValidateOptions(egressOptions);

        var sidecarName = ResolveSidecarContainerName(targetOptions.ContainerNameOrId, scope.TaskId);
        var envoyYaml = _configGenerator.GenerateEnvoyYaml(egressOptions);
        var configHash = ComputeSha256Hex(envoyYaml);
        var configFilePath = ResolveConfigFilePath(sidecarName);
        var mountSourcePath = targetOptions.UseWsl
            ? Git.WslPathConverter.ToWslPath(configFilePath)
            : configFilePath;

        var requestedMode = egressOptions.RedirectionMode;
        if (requestedMode == EgressRedirectionMode.Transparent)
        {
            var capability = EvaluateNetAdminCapability(runtime);
            if (!capability.SupportsNetAdmin)
            {
                _logger.LogWarning(
                    "Transparent egress redirection unavailable for sidecar '{SidecarName}' ({Reason}). Falling back to ExplicitProxy mode.",
                    sidecarName,
                    capability.Reason);
                requestedMode = EgressRedirectionMode.ExplicitProxy;
            }
        }

        // Reuse an already-running sidecar when config hash and mode match so active worker namespaces aren't disrupted.
        var reusableSession = await TryReuseExistingSidecarAsync(
            targetOptions,
            sidecarName,
            configFilePath,
            configHash,
            requestedMode,
            cancellationToken).ConfigureAwait(false);
        if (reusableSession != null)
        {
            _activeSidecarConfigPaths[sidecarName] = configFilePath;
            return reusableSession;
        }

        await WriteConfigFileAsync(configFilePath, envoyYaml, cancellationToken).ConfigureAwait(false);

        try
        {
            if (requestedMode == EgressRedirectionMode.Transparent)
            {
                var transparentResult = await TryStartTransparentSidecarAsync(
                    targetOptions,
                    sidecarName,
                    configFilePath,
                    mountSourcePath,
                    configHash,
                    egressOptions,
                    cancellationToken).ConfigureAwait(false);

                if (transparentResult.Session != null)
                {
                    _activeSidecarConfigPaths[sidecarName] = configFilePath;
                    return transparentResult.Session;
                }

                _logger.LogWarning(
                    "Sidecar '{SidecarName}' cannot use transparent iptables redirection ({Reason}). Falling back to ExplicitProxy mode.",
                    sidecarName,
                    transparentResult.FallbackReason);
                await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);
            }

            var explicitSession = await StartExplicitProxySidecarAsync(
                targetOptions,
                sidecarName,
                configFilePath,
                mountSourcePath,
                configHash,
                egressOptions.EnvoyImage,
                cancellationToken).ConfigureAwait(false);

            _activeSidecarConfigPaths[sidecarName] = configFilePath;
            return explicitSession;
        }
        catch
        {
            await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);
            TryDeleteConfigFile(configFilePath);
            _activeSidecarConfigPaths.TryRemove(sidecarName, out _);
            throw;
        }
    }

    public async Task TeardownSidecarAsync(
        ContainerExecutorOptions targetOptions,
        string workerContainerName,
        int? taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetOptions);

        var sidecarName = ResolveSidecarContainerName(workerContainerName, taskId);
        await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);

        var configPath = _activeSidecarConfigPaths.TryRemove(sidecarName, out var trackedPath)
            ? trackedPath
            : ResolveConfigFilePath(sidecarName);

        TryDeleteConfigFile(configPath);
    }

    private async Task<EnvoySidecarSession?> TryReuseExistingSidecarAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        string configFilePath,
        string expectedConfigHash,
        EgressRedirectionMode requestedMode,
        CancellationToken cancellationToken)
    {
        var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["inspect", "-f", SidecarReuseInspectFormat, sidecarName],
            timeoutSeconds: InspectTimeoutSeconds);

        ProcessExecutionResult result;
        try
        {
            result = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to inspect existing Envoy sidecar '{SidecarName}' for reuse.", sidecarName);
            return null;
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return null;
        }

        var parts = result.StandardOutput.Trim().Split('|');
        if (parts.Length < SidecarInspectFieldCount)
        {
            return null;
        }

        var isRunning = bool.TryParse(parts[0].Trim(), out var runningFlag) && runningFlag;
        var actualHash = parts[1].Trim();
        if (string.Equals(actualHash, GoTemplateNoValueMarker, StringComparison.OrdinalIgnoreCase))
        {
            actualHash = string.Empty;
        }

        var actualNetworkMode = parts[2].Trim();
        if (!isRunning || !string.Equals(actualHash, expectedConfigHash, StringComparison.Ordinal))
        {
            return null;
        }

        var isExplicitNetwork = string.Equals(
            actualNetworkMode,
            ContainerEgressConstants.ExplicitProxyNetworkName,
            StringComparison.OrdinalIgnoreCase);
        var isTransparentCompatible = !isExplicitNetwork &&
            !string.Equals(actualNetworkMode, NoneNetworkMode, StringComparison.OrdinalIgnoreCase);

        if (requestedMode == EgressRedirectionMode.ExplicitProxy && isExplicitNetwork)
        {
            _logger.LogInformation("Reusing running explicit-proxy Envoy sidecar '{SidecarName}' (config hash match).", sidecarName);
            return BuildExplicitProxySession(sidecarName, configFilePath);
        }

        if (requestedMode == EgressRedirectionMode.Transparent && isTransparentCompatible)
        {
            _logger.LogInformation("Reusing running transparent Envoy sidecar '{SidecarName}' (config hash match).", sidecarName);
            return new EnvoySidecarSession(
                SidecarContainerName: sidecarName,
                ConfigFilePath: configFilePath,
                EffectiveMode: EgressRedirectionMode.Transparent);
        }

        return null;
    }

    private static NetAdminCapabilityResult EvaluateNetAdminCapability(ContainerRuntimeCapabilities runtime)
    {
        if (runtime.RuntimeFlavor == ContainerRuntimeFlavor.DockerRootlessLinux ||
            runtime.RuntimeFlavor == ContainerRuntimeFlavor.PodmanRootless ||
            runtime.IsRootless)
        {
            return new NetAdminCapabilityResult(
                SupportsNetAdmin: false,
                IsRootless: true,
                Reason: $"Container runtime '{runtime.RuntimeFlavor}' is rootless and restricts {NetAdminCapFlag}.");
        }

        return new NetAdminCapabilityResult(
            SupportsNetAdmin: true,
            IsRootless: false,
            Reason: $"Container runtime '{runtime.RuntimeFlavor}' supports {NetAdminCapFlag}.");
    }

    private async Task<(EnvoySidecarSession? Session, string? FallbackReason)> TryStartTransparentSidecarAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        string configFilePath,
        string mountSourcePath,
        string configHash,
        ContainerEgressOptions egressOptions,
        CancellationToken cancellationToken)
    {
        await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);

        var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            [
                "run", "-d",
                "--name", sidecarName,
                NetAdminCapFlag,
                "-e", $"{ContainerEgressConstants.EnvoyUidEnvVar}={ContainerEgressConstants.EnvoyUid}",
                "-e", $"{ContainerEgressConstants.EnvoyGidEnvVar}={ContainerEgressConstants.EnvoyGid}",
                "--label", $"{ContainerEgressConstants.EgressConfigHashLabelKey}={configHash}",
                "-v", $"{mountSourcePath}:{ContainerEgressConstants.EnvoyConfigContainerPath}:ro",
                egressOptions.EnvoyImage
            ],
            timeoutSeconds: DockerCommandTimeoutSeconds);

        var runResult = await _processRunner.RunAsync(runSpec, cancellationToken).ConfigureAwait(false);
        if (runResult.ExitCode != 0)
        {
            var combined = $"{runResult.StandardError} {runResult.StandardOutput}".Trim();
            if (IsCapabilityPermissionError(combined))
            {
                return (null, combined);
            }

            throw new EnvoySidecarException(
                $"Failed to start Envoy egress sidecar '{sidecarName}' (exit code {runResult.ExitCode}): {combined}");
        }

        var iptablesScript = BuildIptablesRedirectScript();
        ProcessStartSpec iptablesSpec;
        if (!string.IsNullOrWhiteSpace(egressOptions.IptablesInitImage))
        {
            iptablesSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                [
                    "run", "--rm",
                    NetAdminCapFlag,
                    $"--net={ContainerNetworkModePrefix}{sidecarName}",
                    egressOptions.IptablesInitImage.Trim(),
                    "sh", "-c", iptablesScript
                ],
                timeoutSeconds: DockerCommandTimeoutSeconds);
        }
        else
        {
            var checkedScript = $"command -v iptables >/dev/null 2>&1 || exit {CommandNotFoundExitCode}; {iptablesScript}";
            iptablesSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["exec", "--user", RootUserId, sidecarName, "sh", "-c", checkedScript],
                timeoutSeconds: DockerCommandTimeoutSeconds);
        }

        var execResult = await _processRunner.RunAsync(iptablesSpec, cancellationToken).ConfigureAwait(false);
        if (execResult.ExitCode != 0)
        {
            var combined = $"{execResult.StandardError} {execResult.StandardOutput}".Trim();
            if (IsCapabilityPermissionError(combined) ||
                IsMissingIptablesError(execResult.ExitCode, combined, usingInitImage: !string.IsNullOrWhiteSpace(egressOptions.IptablesInitImage)))
            {
                return (null, string.IsNullOrWhiteSpace(combined)
                    ? $"iptables unavailable or not permitted (exit code {execResult.ExitCode})"
                    : combined);
            }

            throw new EnvoySidecarException(
                $"Failed to configure iptables egress redirection inside Envoy sidecar '{sidecarName}' (exit code {execResult.ExitCode}): {combined}");
        }

        _logger.LogInformation(
            "Started transparent Envoy egress sidecar '{SidecarName}' using image '{EnvoyImage}' (UID={EnvoyUid}, GID={EnvoyGid}).",
            sidecarName,
            egressOptions.EnvoyImage,
            ContainerEgressConstants.EnvoyUid,
            ContainerEgressConstants.EnvoyGid);

        return (new EnvoySidecarSession(
            SidecarContainerName: sidecarName,
            ConfigFilePath: configFilePath,
            EffectiveMode: EgressRedirectionMode.Transparent), null);
    }

    private async Task<EnvoySidecarSession> StartExplicitProxySidecarAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        string configFilePath,
        string mountSourcePath,
        string configHash,
        string envoyImage,
        CancellationToken cancellationToken)
    {
        await EnsureExplicitProxyNetworkExistsAsync(targetOptions, cancellationToken).ConfigureAwait(false);
        await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);

        var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            [
                "run", "-d",
                "--name", sidecarName,
                "--network", ContainerEgressConstants.ExplicitProxyNetworkName,
                "--network-alias", sidecarName,
                "--label", $"{ContainerEgressConstants.EgressConfigHashLabelKey}={configHash}",
                "-v", $"{mountSourcePath}:{ContainerEgressConstants.EnvoyConfigContainerPath}:ro",
                envoyImage
            ],
            timeoutSeconds: DockerCommandTimeoutSeconds);

        var runResult = await _processRunner.RunAsync(runSpec, cancellationToken).ConfigureAwait(false);
        if (runResult.ExitCode != 0)
        {
            var combined = $"{runResult.StandardError} {runResult.StandardOutput}".Trim();
            throw new EnvoySidecarException(
                $"Failed to start explicit-proxy Envoy egress sidecar '{sidecarName}' (exit code {runResult.ExitCode}): {combined}");
        }

        var session = BuildExplicitProxySession(sidecarName, configFilePath);
        _logger.LogInformation(
            "Started explicit-proxy Envoy egress sidecar '{SidecarName}' on network '{NetworkName}' ({ProxyUrl}).",
            sidecarName,
            session.ExplicitProxyNetwork,
            session.ExplicitProxyUrl);

        return session;
    }

    private static EnvoySidecarSession BuildExplicitProxySession(string sidecarName, string configFilePath) =>
        new(
            SidecarContainerName: sidecarName,
            ConfigFilePath: configFilePath,
            EffectiveMode: EgressRedirectionMode.ExplicitProxy,
            ExplicitProxyUrl: $"http://{sidecarName}:{ContainerEgressConstants.ExplicitProxyPort}",
            ExplicitProxyNetwork: ContainerEgressConstants.ExplicitProxyNetworkName);

    private async Task EnsureExplicitProxyNetworkExistsAsync(
        ContainerExecutorOptions targetOptions,
        CancellationToken cancellationToken)
    {
        var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["network", "inspect", ContainerEgressConstants.ExplicitProxyNetworkName],
            timeoutSeconds: RemoveTimeoutSeconds);

        var inspectResult = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
        if (inspectResult.ExitCode == 0)
        {
            return;
        }

        var createSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["network", "create", ContainerEgressConstants.ExplicitProxyNetworkName],
            timeoutSeconds: DockerCommandTimeoutSeconds);

        var createResult = await _processRunner.RunAsync(createSpec, cancellationToken).ConfigureAwait(false);
        if (createResult.ExitCode == 0)
        {
            return;
        }

        var combined = $"{createResult.StandardError} {createResult.StandardOutput}".Trim();
        if (combined.Contains(AlreadyExistsMessage, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new EnvoySidecarException(
            $"Failed to create Docker network '{ContainerEgressConstants.ExplicitProxyNetworkName}' for explicit Envoy egress proxy (exit code {createResult.ExitCode}): {combined}");
    }

    private async Task TryRemoveContainerAsync(
        ContainerExecutorOptions targetOptions,
        string containerName,
        CancellationToken cancellationToken)
    {
        var rmSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["rm", "-f", containerName],
            timeoutSeconds: RemoveTimeoutSeconds);

        try
        {
            var result = await _processRunner.RunAsync(rmSpec, cancellationToken).ConfigureAwait(false);
            var combined = $"{result.StandardError} {result.StandardOutput}".Trim();
            if (result.ExitCode != 0 &&
                !combined.Contains(NoSuchContainerMessage, StringComparison.OrdinalIgnoreCase) &&
                !combined.Contains(NoSuchObjectMessage, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Failed to remove Envoy egress sidecar '{SidecarName}' (exit code {ExitCode}): {Error}",
                    containerName,
                    result.ExitCode,
                    combined);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while removing Envoy egress sidecar '{SidecarName}'.", containerName);
        }
    }

    private string ResolveConfigFilePath(string sidecarName)
    {
        var baseDir = !string.IsNullOrWhiteSpace(TempDirectoryOverride)
            ? TempDirectoryOverride
            : Path.Combine(Path.GetTempPath(), ContainerEgressConstants.EnvoyTempDirectoryName);

        return Path.Combine(baseDir, $"{sidecarName}{YamlExtension}");
    }

    private async Task WriteConfigFileAsync(string configFilePath, string yamlContent, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(configFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(configFilePath, yamlContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(configFilePath, ConfigFileUnixMode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _logger.LogDebug(ex, "Failed to set Unix file mode 0644 on Envoy config '{ConfigFilePath}'.", configFilePath);
            }
        }
    }

    private void TryDeleteConfigFile(string configFilePath)
    {
        try
        {
            if (File.Exists(configFilePath))
            {
                File.Delete(configFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete temporary Envoy egress config file '{ConfigFilePath}'.", configFilePath);
        }
    }

    private static string BuildIptablesRedirectScript() =>
        $"iptables -t nat -A OUTPUT -o lo -j RETURN && " +
        $"iptables -t nat -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j RETURN && " +
        $"iptables -t nat -A OUTPUT -p tcp --dport {TcpHttpPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpPort} && " +
        $"iptables -t nat -A OUTPUT -p tcp --dport {TcpHttpsPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpsPort} && " +
        $"if command -v ip6tables >/dev/null 2>&1; then " +
        $"ip6tables -A OUTPUT -o lo -j RETURN && " +
        $"ip6tables -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j RETURN && " +
        $"ip6tables -A OUTPUT -j REJECT || true; fi";

    private static bool IsCapabilityPermissionError(string errorText)
    {
        foreach (var marker in CapabilityErrorMarkers)
        {
            if (errorText.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMissingIptablesError(int exitCode, string errorText, bool usingInitImage)
    {
        if (!usingInitImage && exitCode == CommandNotFoundExitCode)
        {
            return true;
        }

        foreach (var marker in MissingIptablesMarkers)
        {
            if (errorText.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ComputeSha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string SanitizeContainerNameSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append('-');
            }
        }

        var normalized = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(normalized))
        {
            normalized = ComputeSha256Hex(value)[..DnsHashSuffixLength];
        }

        var maxSegmentLength = MaxDnsLabelLength - ContainerEgressConstants.SidecarContainerPrefix.Length;
        if (normalized.Length > maxSegmentLength)
        {
            var hashSuffix = ComputeSha256Hex(value)[..DnsHashSuffixLength];
            var truncatedLength = maxSegmentLength - DnsHashSuffixLength - 1;
            var prefix = normalized[..truncatedLength].TrimEnd('-');
            normalized = $"{prefix}-{hashSuffix}";
        }

        return normalized;
    }
}
