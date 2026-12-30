using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Provisions and probes the container-native Linux Antigravity ACP (<c>agy</c>) binary inside
/// the architecture-qualified <c>ncf-acp-tools-{arch}</c> named volume.
/// </summary>
public sealed class ContainerAcpProvisioner : IContainerAcpProvisioner
{
    public const string VolumeNamePrefix = "ncf-acp-tools-";
    public const string ContainerMountPath = ContainerExecutorOptions.HostAgyContainerDirectory;
    public const string ContainerAgyBinaryPath = ContainerExecutorOptions.HostAgyContainerBinaryPath;
    private const int ProbeTimeoutSeconds = 20;
    private const int ProvisionTimeoutSeconds = 180;
    private const string InstallScript = "set -euo pipefail; if [ -x /opt/ncf-acp/agy ]; then exit 0; fi; rm -f /opt/ncf-acp/agy; mkdir -p /opt/ncf-acp; curl -fsSL https://antigravity.google/install.sh | HOME=/tmp bash -s -- --dir /opt/ncf-acp; if [ ! -f /opt/ncf-acp/agy ]; then if [ -f /tmp/.local/bin/agy ]; then cp /tmp/.local/bin/agy /opt/ncf-acp/agy; elif command -v agy >/dev/null 2>&1; then cp \"$(command -v agy)\" /opt/ncf-acp/agy; fi; fi; chmod 0755 /opt/ncf-acp /opt/ncf-acp/agy; test -x /opt/ncf-acp/agy";

    private readonly IProcessRunner _processRunner;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly ILogger<ContainerAcpProvisioner> _logger;

    public ContainerAcpProvisioner(
        IProcessRunner processRunner,
        IContainerStackImageBuilder stackImageBuilder,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        ILogger<ContainerAcpProvisioner> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetAcpToolsVolumeName(string containerArchitecture) =>
        $"{VolumeNamePrefix}{ContainerRuntimeDetector.NormalizeArchitecture(containerArchitecture)}";

    public async Task<bool> IsAgyProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default)
    {
        var version = await ProbeAgyVersionAsync(runtime, useWsl, wslDistribution, wslExecutable, cancellationToken)
            .ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(version);
    }

    public async Task<string?> ProbeAgyVersionAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var arch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);
        var volumeName = GetAcpToolsVolumeName(arch);
        var targetOptions = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);

        if (!await IsBaseImagePresentLocallyAsync(targetOptions, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug(
                "Base container image '{Image}' is not present locally; skipping read-only ACP probe for volume '{VolumeName}'.",
                ContainerStackImageBuilder.BaseImageTag,
                volumeName);
            return null;
        }

        var args = new List<string> { "run", "--rm" };
        if (runtime.IsSelinuxEnforcing)
        {
            args.AddRange(["--security-opt", "label=disable"]);
        }
        args.AddRange(["-v", $"{volumeName}:{ContainerMountPath}:ro"]);
        args.Add(ContainerStackImageBuilder.BaseImageTag);
        args.Add(ContainerAgyBinaryPath);
        args.Add("--version");

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOptions, args, timeoutSeconds: ProbeTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            if (result is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return result.StandardOutput
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to probe agy version inside volume '{VolumeName}'.", volumeName);
            return null;
        }
    }

    public async Task<ContainerAcpProvisionResult> EnsureAgyProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        bool airGappedMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var arch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);
        var volumeName = GetAcpToolsVolumeName(arch);

        var existingVersion = await ProbeAgyVersionAsync(runtime, useWsl, wslDistribution, wslExecutable, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existingVersion))
        {
            return new ContainerAcpProvisionResult(
                Succeeded: true,
                VolumeName: volumeName,
                Architecture: arch,
                Version: existingVersion,
                DiagnosticMessage: null);
        }

        if (airGappedMode)
        {
            var airGapMsg = $"AirGappedMode is enabled and container ACP volume '{volumeName}' does not contain '{ContainerAgyBinaryPath}'. " +
                            "Pre-populate the volume before running ACP agents offline.";
            return new ContainerAcpProvisionResult(
                Succeeded: false,
                VolumeName: volumeName,
                Architecture: arch,
                Version: null,
                DiagnosticMessage: airGapMsg);
        }

        var targetOptions = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);
        var effectiveWslExe = string.IsNullOrWhiteSpace(wslExecutable) ? _options.WslExecutable : wslExecutable;
        var baseSpec = ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(ContainerStackImageBuilder.BaseImageTag, runtime)!;
        try
        {
            await _stackImageBuilder.EnsureImageReadyAsync(
                baseSpec,
                useWsl,
                wslDistribution,
                effectiveWslExe,
                targetOptions.ShellExecutable,
                airGappedMode,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ContainerAcpProvisionResult(
                Succeeded: false,
                VolumeName: volumeName,
                Architecture: arch,
                Version: null,
                DiagnosticMessage: ex.Message);
        }

        var args = new List<string> { "run", "--rm" };
        if (runtime.IsSelinuxEnforcing)
        {
            args.AddRange(["--security-opt", "label=disable"]);
        }
        args.AddRange(["-v", $"{volumeName}:{ContainerMountPath}:rw"]);
        args.Add(ContainerStackImageBuilder.BaseImageTag);
        args.AddRange(["bash", "-c", InstallScript]);

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOptions, args, timeoutSeconds: ProvisionTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            if (result is not { ExitCode: 0 })
            {
                var err = !string.IsNullOrWhiteSpace(result?.StandardError)
                    ? result.StandardError.Trim()
                    : (result?.StandardOutput?.Trim() ?? "Unknown error");
                return new ContainerAcpProvisionResult(
                    Succeeded: false,
                    VolumeName: volumeName,
                    Architecture: arch,
                    Version: null,
                    DiagnosticMessage: $"Failed to provision '{ContainerAgyBinaryPath}' into volume '{volumeName}' (exit code {result?.ExitCode ?? -1}): {err}");
            }

            var version = await ProbeAgyVersionAsync(runtime, useWsl, wslDistribution, wslExecutable, cancellationToken)
                .ConfigureAwait(false);
            return new ContainerAcpProvisionResult(
                Succeeded: !string.IsNullOrWhiteSpace(version),
                VolumeName: volumeName,
                Architecture: arch,
                Version: version,
                DiagnosticMessage: string.IsNullOrWhiteSpace(version)
                    ? $"Provisioning completed for '{volumeName}' but '{ContainerAgyBinaryPath} --version' did not report a version."
                    : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception while provisioning agy into container volume '{VolumeName}'.", volumeName);
            return new ContainerAcpProvisionResult(
                Succeeded: false,
                VolumeName: volumeName,
                Architecture: arch,
                Version: null,
                DiagnosticMessage: ex.Message);
        }
    }

    private async Task<bool> IsBaseImagePresentLocallyAsync(ContainerExecutorOptions targetOptions, CancellationToken cancellationToken)
    {
        try
        {
            var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["image", "inspect", "-f", "{{.Created}}", ContainerStackImageBuilder.BaseImageTag],
                timeoutSeconds: ProbeTimeoutSeconds);
            var result = await _processRunner.RunAsync(inspectSpec, cancellationToken).ConfigureAwait(false);
            return result is { ExitCode: 0 };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to inspect local base image '{Image}'.", ContainerStackImageBuilder.BaseImageTag);
            return false;
        }
    }

    private ContainerExecutorOptions BuildTargetOptions(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable) =>
        new()
        {
            ShellExecutable = string.IsNullOrWhiteSpace(runtime.ContainerCliExecutable)
                ? ContainerRuntimeDetector.DefaultDockerCli
                : runtime.ContainerCliExecutable,
            UseWsl = useWsl,
            WslDistribution = wslDistribution,
            WslExecutable = string.IsNullOrWhiteSpace(wslExecutable) ? _options.WslExecutable : wslExecutable
        };
}
