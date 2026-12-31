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
public sealed class EnvoyEgressProxyManager : IEnvoyEgressProxyManager, IDisposable
{
    private const int DockerCommandTimeoutSeconds = 30;
    private const int RemoveTimeoutSeconds = 10;
    private const int InspectTimeoutSeconds = 5;
    private const int LogTailTimeoutSeconds = 2_592_000;
    private const int LogTailStopTimeoutMs = 2_000;
    private const int MaxLogLineBufferChars = 65_536;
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
    private const string OutboundBridgeNetworkName = "bridge";
    private const string OutboundPodmanNetworkName = "podman";
    private const string NetworkInternalInspectFormat = "{{.Internal}}";
    private const string GoTemplateNoValueMarker = "<no value>";
    private const string SidecarReuseInspectFormat =
        "{{.State.Running}}|{{if .Config.Labels}}{{index .Config.Labels \"" +
        ContainerEgressConstants.EgressConfigHashLabelKey +
        "\"}}{{end}}|{{.HostConfig.NetworkMode}}|{{range $k, $_ := .NetworkSettings.Networks}}{{$k}},{{end}}";
    private const int DnsPort = 53;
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
        "can't initialize iptables",
        "can't initialize ip6tables"
    ];

    private static readonly string[] MissingIptablesMarkers =
    [
        "iptables: not found",
        "iptables: command not found",
        "ip6tables is not available",
        "ip6tables: not found",
        "ip6tables: command not found",
        "command not found"
    ];

    private sealed record SidecarLogTailHandle(CancellationTokenSource Cts, Task TailTask);

    private readonly IProcessRunner _processRunner;
    private readonly IEnvoyConfigGenerator _configGenerator;
    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly IEnvoyEgressAuditService _auditService;
    private readonly ILogger<EnvoyEgressProxyManager> _logger;
    private readonly ConcurrentDictionary<string, string> _activeSidecarConfigPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SidecarLogTailHandle> _logTailHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sidecarLocks = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    internal string? TempDirectoryOverride { get; set; }

    public EnvoyEgressProxyManager(
        IProcessRunner processRunner,
        IEnvoyConfigGenerator configGenerator,
        IContainerRuntimeDetector runtimeDetector,
        IEnvoyEgressAuditService auditService,
        ILogger<EnvoyEgressProxyManager> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _configGenerator = configGenerator ?? throw new ArgumentNullException(nameof(configGenerator));
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ResolveSidecarContainerName(string workerContainerName, int? taskId)
    {
        var trimmed = (workerContainerName ?? string.Empty).Trim().TrimStart('/');
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            var segment = trimmed.StartsWith(ContainerEgressConstants.SidecarContainerPrefix, StringComparison.OrdinalIgnoreCase)
                ? trimmed[ContainerEgressConstants.SidecarContainerPrefix.Length..]
                : trimmed;

            var sanitized = SanitizeContainerNameSegment(segment);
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

        var sidecarLock = _sidecarLocks.GetOrAdd(sidecarName, static _ => new SemaphoreSlim(1, 1));
        await sidecarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Reuse an already-running sidecar when config hash, mode, and enforcement rules match so active worker namespaces aren't disrupted.
            var reusableSession = await TryReuseExistingSidecarAsync(
                targetOptions,
                sidecarName,
                configFilePath,
                configHash,
                requestedMode,
                egressOptions,
                runtime,
                cancellationToken).ConfigureAwait(false);
            if (reusableSession != null)
            {
                _activeSidecarConfigPaths[sidecarName] = configFilePath;
                await EnsureSidecarLogTailOnReuseAsync(targetOptions, sidecarName, scope).ConfigureAwait(false);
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
                        await StartSidecarLogTailAsync(targetOptions, sidecarName, scope, onlyNewEntries: false).ConfigureAwait(false);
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
                    runtime,
                    cancellationToken).ConfigureAwait(false);

                _activeSidecarConfigPaths[sidecarName] = configFilePath;
                await StartSidecarLogTailAsync(targetOptions, sidecarName, scope, onlyNewEntries: false).ConfigureAwait(false);
                return explicitSession;
            }
            catch
            {
                try
                {
                    using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(RemoveTimeoutSeconds));
                    await TryRemoveContainerAsync(targetOptions, sidecarName, cleanupCts.Token).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(
                        cleanupEx,
                        "Failed to remove Envoy egress sidecar '{SidecarName}' during error cleanup.",
                        sidecarName);
                }

                TryDeleteConfigFile(configFilePath);
                _activeSidecarConfigPaths.TryRemove(sidecarName, out _);
                throw;
            }
        }
        finally
        {
            sidecarLock.Release();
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
        var sidecarLock = _sidecarLocks.GetOrAdd(sidecarName, static _ => new SemaphoreSlim(1, 1));
        await sidecarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopSidecarLogTailAsync(sidecarName).ConfigureAwait(false);
            await TryRemoveContainerAsync(targetOptions, sidecarName, cancellationToken).ConfigureAwait(false);

            var configPath = _activeSidecarConfigPaths.TryRemove(sidecarName, out var trackedPath)
                ? trackedPath
                : ResolveConfigFilePath(sidecarName);

            TryDeleteConfigFile(configPath);
        }
        finally
        {
            sidecarLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        var sidecarNames = _logTailHandles.Keys.ToList();
        var pending = new List<(CancellationTokenSource Cts, Task TailTask)>(sidecarNames.Count);

        foreach (var sidecarName in sidecarNames)
        {
            if (_logTailHandles.TryRemove(sidecarName, out var handle))
            {
                try
                {
                    handle.Cts.Cancel();
                }
                catch (ObjectDisposedException ex)
                {
                    _logger.LogDebug(ex, "Log tail CTS for sidecar '{SidecarName}' was already disposed.", sidecarName);
                }
                pending.Add((handle.Cts, handle.TailTask));
            }
        }

        if (pending.Count > 0)
        {
            try
            {
                Task.WaitAll(pending.Select(p => p.TailTask).ToArray(), TimeSpan.FromMilliseconds(LogTailStopTimeoutMs));
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex, "One or more Envoy sidecar log tail tasks faulted or cancelled during Dispose.");
            }

            foreach (var (cts, tailTask) in pending)
            {
                DisposeCtsWhenTaskCompletes(cts, tailTask);
            }
        }
    }

    private async Task EnsureSidecarLogTailOnReuseAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        SandboxScopeDescriptor scope)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_logTailHandles.TryGetValue(sidecarName, out var existing) && !existing.TailTask.IsCompleted)
        {
            return;
        }

        // Re-attaching after restart/completion: start from --tail 0 to avoid replaying historical BLOCKED alerts.
        await StartSidecarLogTailAsync(targetOptions, sidecarName, scope, onlyNewEntries: true).ConfigureAwait(false);
    }

    private async Task StartSidecarLogTailAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        SandboxScopeDescriptor scope,
        bool onlyNewEntries)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await StopSidecarLogTailAsync(sidecarName).ConfigureAwait(false);

        string[] logArgs = onlyNewEntries
            ? ["logs", "-f", "--tail", "0", sidecarName]
            : ["logs", "-f", sidecarName];

        var logSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            logArgs,
            timeoutSeconds: LogTailTimeoutSeconds);

        var cts = new CancellationTokenSource();
        var workspaceId = scope.WorkspaceId;
        var taskId = scope.TaskId;

        var tailTask = Task.Run(
            () => RunLogTailLoopAsync(logSpec, sidecarName, workspaceId, taskId, cts.Token),
            CancellationToken.None);

        var handle = new SidecarLogTailHandle(cts, tailTask);
        if (!_logTailHandles.TryAdd(sidecarName, handle))
        {
            await StopHandleAsync(sidecarName, handle).ConfigureAwait(false);
            return;
        }

        if (Volatile.Read(ref _disposed) != 0 &&
            _logTailHandles.TryRemove(new KeyValuePair<string, SidecarLogTailHandle>(sidecarName, handle)))
        {
            await StopHandleAsync(sidecarName, handle).ConfigureAwait(false);
        }
    }

    private async Task StopSidecarLogTailAsync(string sidecarName)
    {
        if (_logTailHandles.TryRemove(sidecarName, out var existing))
        {
            await StopHandleAsync(sidecarName, existing).ConfigureAwait(false);
        }
    }

    private async Task StopHandleAsync(string sidecarName, SidecarLogTailHandle handle)
    {
        try
        {
            handle.Cts.Cancel();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Log tail CTS for sidecar '{SidecarName}' was already disposed.", sidecarName);
        }

        try
        {
            await handle.TailTask.WaitAsync(TimeSpan.FromMilliseconds(LogTailStopTimeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Timed out waiting for Envoy sidecar log tail '{SidecarName}' to stop.", sidecarName);
        }
        catch (OperationCanceledException)
        {
            // Expected during cancellation/teardown.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Envoy sidecar log tail '{SidecarName}' ended with exception during shutdown.", sidecarName);
        }
        finally
        {
            DisposeCtsWhenTaskCompletes(handle.Cts, handle.TailTask);
        }
    }

    private static void DisposeCtsWhenTaskCompletes(CancellationTokenSource cts, Task tailTask)
    {
        if (tailTask.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        _ = tailTask.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunLogTailLoopAsync(
        ProcessStartSpec logSpec,
        string sidecarName,
        int? workspaceId,
        int? taskId,
        CancellationToken cancellationToken)
    {
        var lineBuffer = new StringBuilder();
        var discardUntilNewline = false;
        try
        {
            var stream = _processRunner.RunStreamingAsync(logSpec, cancellationToken);
            if (stream is null)
            {
                _logger.LogDebug(
                    "Process runner returned null stream when tailing Envoy sidecar logs for '{SidecarName}'.",
                    sidecarName);
                return;
            }

            await foreach (var chunk in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (chunk.Kind != ProcessStreamKind.StandardOutput || string.IsNullOrEmpty(chunk.Text))
                {
                    continue;
                }

                FlushCompletedLines(lineBuffer, ref discardUntilNewline, chunk.Text, workspaceId, taskId, sidecarName);
            }

            FlushTrailingBuffer(lineBuffer, ref discardUntilNewline, workspaceId, taskId, sidecarName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Stopped Envoy sidecar log tail for '{SidecarName}'.", sidecarName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Envoy sidecar log tail failed for '{SidecarName}'.", sidecarName);
        }
    }

    private void FlushCompletedLines(
        StringBuilder lineBuffer,
        ref bool discardUntilNewline,
        string text,
        int? workspaceId,
        int? taskId,
        string sidecarName)
    {
        var startIndex = 0;
        while (startIndex < text.Length)
        {
            var newlineIndex = text.IndexOf('\n', startIndex);
            if (newlineIndex < 0)
            {
                if (discardUntilNewline)
                {
                    break;
                }

                var remaining = text.AsSpan(startIndex);
                if (lineBuffer.Length + remaining.Length > MaxLogLineBufferChars)
                {
                    _logger.LogDebug(
                        "Discarding oversized partial Envoy sidecar log line buffer ({Length} chars) for '{SidecarName}'.",
                        lineBuffer.Length + remaining.Length,
                        sidecarName);
                    lineBuffer.Clear();
                    discardUntilNewline = true;
                }
                else
                {
                    lineBuffer.Append(remaining);
                }

                break;
            }

            if (discardUntilNewline)
            {
                lineBuffer.Clear();
                discardUntilNewline = false;
                startIndex = newlineIndex + 1;
                continue;
            }

            var segment = text.AsSpan(startIndex, newlineIndex - startIndex);
            string line;
            if (lineBuffer.Length > 0)
            {
                if (lineBuffer.Length + segment.Length > MaxLogLineBufferChars)
                {
                    _logger.LogDebug(
                        "Discarding oversized Envoy sidecar log line ({Length} chars) for '{SidecarName}'.",
                        lineBuffer.Length + segment.Length,
                        sidecarName);
                    lineBuffer.Clear();
                    startIndex = newlineIndex + 1;
                    continue;
                }

                lineBuffer.Append(segment);
                line = lineBuffer.ToString();
                lineBuffer.Clear();
            }
            else
            {
                if (segment.Length > MaxLogLineBufferChars)
                {
                    _logger.LogDebug(
                        "Discarding oversized Envoy sidecar log line ({Length} chars) for '{SidecarName}'.",
                        segment.Length,
                        sidecarName);
                    startIndex = newlineIndex + 1;
                    continue;
                }

                line = segment.ToString();
            }

            var trimmedLine = line.TrimEnd('\r');
            if (trimmedLine.Length > 0)
            {
                _auditService.IngestLogLine(trimmedLine, workspaceId, taskId, sidecarName);
            }

            startIndex = newlineIndex + 1;
        }
    }

    private void FlushTrailingBuffer(
        StringBuilder lineBuffer,
        ref bool discardUntilNewline,
        int? workspaceId,
        int? taskId,
        string sidecarName)
    {
        if (discardUntilNewline)
        {
            lineBuffer.Clear();
            discardUntilNewline = false;
            return;
        }

        if (lineBuffer.Length == 0)
        {
            return;
        }

        var trailing = lineBuffer.ToString().TrimEnd('\r');
        lineBuffer.Clear();
        if (trailing.Length > 0)
        {
            _auditService.IngestLogLine(trailing, workspaceId, taskId, sidecarName);
        }
    }

    private async Task<EnvoySidecarSession?> TryReuseExistingSidecarAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        string configFilePath,
        string expectedConfigHash,
        EgressRedirectionMode requestedMode,
        ContainerEgressOptions egressOptions,
        ContainerRuntimeCapabilities runtime,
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
        var attachedNetworks = parts.Length > SidecarInspectFieldCount
            ? parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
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
            var outboundNetworkName = ResolveOutboundBridgeNetworkName(runtime);
            var isConnectedToOutboundBridge = attachedNetworks.Any(
                n => string.Equals(n, outboundNetworkName, StringComparison.OrdinalIgnoreCase));
            var isNetworkInternal = await IsExplicitProxyNetworkInternalAsync(targetOptions, cancellationToken).ConfigureAwait(false);
            if (!isNetworkInternal || !isConnectedToOutboundBridge)
            {
                _logger.LogWarning(
                    "Existing explicit-proxy Envoy sidecar '{SidecarName}' is not dual-homed on an --internal network and '{OutboundNetwork}'; recreating it.",
                    sidecarName,
                    outboundNetworkName);
                return null;
            }

            _logger.LogInformation("Reusing running explicit-proxy Envoy sidecar '{SidecarName}' (config hash match).", sidecarName);
            return BuildExplicitProxySession(sidecarName, configFilePath);
        }

        if (requestedMode == EgressRedirectionMode.Transparent && isTransparentCompatible)
        {
            var rulesIntact = await VerifyTransparentIptablesRulesAsync(
                targetOptions,
                sidecarName,
                egressOptions,
                cancellationToken).ConfigureAwait(false);
            if (!rulesIntact)
            {
                _logger.LogWarning(
                    "Existing transparent Envoy sidecar '{SidecarName}' is missing required iptables egress rules; recreating it.",
                    sidecarName);
                return null;
            }

            _logger.LogInformation("Reusing running transparent Envoy sidecar '{SidecarName}' (config hash match).", sidecarName);
            return new EnvoySidecarSession(
                SidecarContainerName: sidecarName,
                ConfigFilePath: configFilePath,
                EffectiveMode: EgressRedirectionMode.Transparent);
        }

        return null;
    }

    private async Task<bool> VerifyTransparentIptablesRulesAsync(
        ContainerExecutorOptions targetOptions,
        string sidecarName,
        ContainerEgressOptions egressOptions,
        CancellationToken cancellationToken)
    {
        var verifyScript = BuildIptablesVerifyScript();
        ProcessStartSpec verifySpec;
        if (!string.IsNullOrWhiteSpace(egressOptions.IptablesInitImage))
        {
            verifySpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                [
                    "run", "--rm",
                    NetAdminCapFlag,
                    $"--net={ContainerNetworkModePrefix}{sidecarName}",
                    egressOptions.IptablesInitImage.Trim(),
                    "sh", "-c", verifyScript
                ],
                timeoutSeconds: InspectTimeoutSeconds);
        }
        else
        {
            verifySpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["exec", "--user", RootUserId, sidecarName, "sh", "-c", verifyScript],
                timeoutSeconds: InspectTimeoutSeconds);
        }

        try
        {
            var verifyResult = await _processRunner.RunAsync(verifySpec, cancellationToken).ConfigureAwait(false);
            return verifyResult.ExitCode == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to verify iptables egress rules inside transparent Envoy sidecar '{SidecarName}'.",
                sidecarName);
            return false;
        }
    }

    private async Task<bool> IsExplicitProxyNetworkInternalAsync(
        ContainerExecutorOptions targetOptions,
        CancellationToken cancellationToken)
    {
        var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["network", "inspect", "-f", NetworkInternalInspectFormat, ContainerEgressConstants.ExplicitProxyNetworkName],
            timeoutSeconds: InspectTimeoutSeconds);

        try
        {
            var inspectResult = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
            return inspectResult.ExitCode == 0 &&
                   bool.TryParse(inspectResult.StandardOutput.Trim(), out var isInternal) &&
                   isInternal;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to verify --internal flag on Docker network '{NetworkName}'.",
                ContainerEgressConstants.ExplicitProxyNetworkName);
            return false;
        }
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
        ContainerRuntimeCapabilities runtime,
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

        var outboundNetworkName = ResolveOutboundBridgeNetworkName(runtime);
        var connectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["network", "connect", outboundNetworkName, sidecarName],
            timeoutSeconds: DockerCommandTimeoutSeconds);

        var connectResult = await _processRunner.RunAsync(connectSpec, cancellationToken).ConfigureAwait(false);
        if (connectResult.ExitCode != 0)
        {
            var combined = $"{connectResult.StandardError} {connectResult.StandardOutput}".Trim();
            throw new EnvoySidecarException(
                $"Failed to connect explicit-proxy Envoy egress sidecar '{sidecarName}' to outbound network '{outboundNetworkName}' (exit code {connectResult.ExitCode}): {combined}");
        }

        var session = BuildExplicitProxySession(sidecarName, configFilePath);
        _logger.LogInformation(
            "Started dual-homed explicit-proxy Envoy egress sidecar '{SidecarName}' on internal network '{NetworkName}' and outbound network '{OutboundNetwork}' ({ProxyUrl}).",
            sidecarName,
            session.ExplicitProxyNetwork,
            outboundNetworkName,
            session.ExplicitProxyUrl);

        return session;
    }

    internal static string ResolveOutboundBridgeNetworkName(ContainerRuntimeCapabilities runtime) =>
        runtime.RuntimeFlavor == ContainerRuntimeFlavor.PodmanRootless
            ? OutboundPodmanNetworkName
            : OutboundBridgeNetworkName;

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
            ["network", "inspect", "-f", NetworkInternalInspectFormat, ContainerEgressConstants.ExplicitProxyNetworkName],
            timeoutSeconds: RemoveTimeoutSeconds);

        var inspectResult = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
        if (inspectResult.ExitCode == 0)
        {
            var isInternal = bool.TryParse(inspectResult.StandardOutput.Trim(), out var internalFlag) && internalFlag;
            if (isInternal)
            {
                return;
            }

            _logger.LogWarning(
                "Existing Docker network '{NetworkName}' is not marked --internal; removing and recreating it for strict explicit-proxy egress isolation.",
                ContainerEgressConstants.ExplicitProxyNetworkName);

            var removeSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["network", "rm", ContainerEgressConstants.ExplicitProxyNetworkName],
                timeoutSeconds: RemoveTimeoutSeconds);

            var removeResult = await _processRunner.RunAsync(removeSpec, cancellationToken).ConfigureAwait(false);
            if (removeResult.ExitCode != 0)
            {
                var rmCombined = $"{removeResult.StandardError} {removeResult.StandardOutput}".Trim();
                throw new EnvoySidecarException(
                    $"Existing Docker network '{ContainerEgressConstants.ExplicitProxyNetworkName}' is not --internal and could not be removed for recreation (exit code {removeResult.ExitCode}): {rmCombined}");
            }
        }

        var createSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOptions,
            ["network", "create", "--internal", ContainerEgressConstants.ExplicitProxyNetworkName],
            timeoutSeconds: DockerCommandTimeoutSeconds);

        var createResult = await _processRunner.RunAsync(createSpec, cancellationToken).ConfigureAwait(false);
        if (createResult.ExitCode == 0)
        {
            return;
        }

        var combined = $"{createResult.StandardError} {createResult.StandardOutput}".Trim();
        if (combined.Contains(AlreadyExistsMessage, StringComparison.OrdinalIgnoreCase))
        {
            var recheckResult = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
            if (recheckResult.ExitCode == 0 &&
                bool.TryParse(recheckResult.StandardOutput.Trim(), out var recheckInternal) &&
                recheckInternal)
            {
                return;
            }

            throw new EnvoySidecarException(
                $"Docker network '{ContainerEgressConstants.ExplicitProxyNetworkName}' already exists but is not marked --internal.");
        }

        throw new EnvoySidecarException(
            $"Failed to create internal Docker network '{ContainerEgressConstants.ExplicitProxyNetworkName}' for explicit Envoy egress proxy (exit code {createResult.ExitCode}): {combined}");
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
        var baseDir = Path.GetFullPath(!string.IsNullOrWhiteSpace(TempDirectoryOverride)
            ? TempDirectoryOverride
            : Path.Combine(Path.GetTempPath(), ContainerEgressConstants.EnvoyTempDirectoryName));
        var normalizedBaseDir = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var candidatePath = Path.GetFullPath(Path.Combine(baseDir, $"{sidecarName}{YamlExtension}"));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidatePath.StartsWith(normalizedBaseDir, comparison))
        {
            throw new ContainerEgressConfigurationException(
                $"Resolved Envoy config path for sidecar '{sidecarName}' escapes base directory '{baseDir}'.");
        }

        return candidatePath;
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

    internal static string BuildIptablesRedirectScript() =>
        $"iptables -t nat -A OUTPUT -o lo -j RETURN && " +
        $"iptables -t nat -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j RETURN && " +
        $"iptables -t nat -A OUTPUT -p tcp --dport {TcpHttpPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpPort} && " +
        $"iptables -t nat -A OUTPUT -p tcp --dport {TcpHttpsPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpsPort} && " +
        $"iptables -A OUTPUT -o lo -j ACCEPT && " +
        $"iptables -A OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT && " +
        $"iptables -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT && " +
        // Transparent sidecars on Docker's default bridge network use host/upstream /etc/resolv.conf IPs (127.0.0.11 only exists on user-defined bridge networks).
        $"iptables -A OUTPUT -p udp --dport {DnsPort} -j ACCEPT && " +
        $"iptables -A OUTPUT -p tcp --dport {DnsPort} -j ACCEPT && " +
        $"iptables -A OUTPUT -j REJECT && " +
        $"if [ -s /proc/net/if_inet6 ]; then " +
        $"if ! command -v ip6tables >/dev/null 2>&1; then echo \"IPv6 is active but ip6tables is not available\" >&2; exit {CommandNotFoundExitCode}; fi; " +
        $"ip6tables -A OUTPUT -o lo -j ACCEPT && " +
        $"ip6tables -A OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT && " +
        $"ip6tables -A OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT && " +
        $"ip6tables -A OUTPUT -j REJECT; " +
        $"fi";

    internal static string BuildIptablesVerifyScript() =>
        $"command -v iptables >/dev/null 2>&1 && " +
        $"iptables -t nat -C OUTPUT -o lo -j RETURN && " +
        $"iptables -t nat -C OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j RETURN && " +
        $"iptables -t nat -C OUTPUT -p tcp --dport {TcpHttpPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpPort} && " +
        $"iptables -t nat -C OUTPUT -p tcp --dport {TcpHttpsPort} -j REDIRECT --to-ports {ContainerEgressConstants.TransparentHttpsPort} && " +
        $"iptables -C OUTPUT -o lo -j ACCEPT && " +
        $"iptables -C OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT && " +
        $"iptables -C OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT && " +
        $"iptables -C OUTPUT -p udp --dport {DnsPort} -j ACCEPT && " +
        $"iptables -C OUTPUT -p tcp --dport {DnsPort} -j ACCEPT && " +
        $"iptables -C OUTPUT -j REJECT && " +
        $"if [ -s /proc/net/if_inet6 ]; then " +
        $"command -v ip6tables >/dev/null 2>&1 && " +
        $"ip6tables -C OUTPUT -o lo -j ACCEPT && " +
        $"ip6tables -C OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT && " +
        $"ip6tables -C OUTPUT -m owner --uid-owner {ContainerEgressConstants.EnvoyUid} -j ACCEPT && " +
        $"ip6tables -C OUTPUT -j REJECT; " +
        $"fi";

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
