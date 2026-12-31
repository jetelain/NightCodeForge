using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// DB-free, architecture-aware provisioner for the <c>ncf-android-sdk-{arch}</c> named volume.
/// </summary>
public sealed class ContainerAndroidSdkProvisioner : IContainerAndroidSdkProvisioner
{
    public const string VolumeNamePrefix = ContainerExecutorOptions.AndroidSdkVolumePrefix;
    public const string ContainerMountPath = ContainerExecutorOptions.ContainerAndroidSdkPath;
    public const string DefaultFallbackCmdlineToolsZip = "commandlinetools-linux-17093898_latest.zip";
    public const string RepositoryXmlUrl = "https://dl.google.com/android/repository/repository2-3.xml";
    public const string CmdlineToolsDownloadBaseUrl = "https://dl.google.com/android/repository";
    public const string JvmBootstrapImageTag = $"ncf-agent-{CodeStack.Jvm}:{ContainerStackImageBuilder.StackImageVersionTag}";

    private const int ProbeTimeoutSeconds = 60;
    private const int ProvisionTimeoutSeconds = 600;
    private const string ScriptContainerDir = "/tmp/ncf-android-script";
    private const string ScriptFileName = "run.sh";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    internal const string ProbeScript =
        $"SDK_ROOT={ContainerMountPath}\n" +
        "if [ -x \"$SDK_ROOT/cmdline-tools/latest/bin/sdkmanager\" ] || [ -x \"$SDK_ROOT/cmdline-tools/latest/bin/android\" ]; then echo 'HAS_CMDLINE=1'; else echo 'HAS_CMDLINE=0'; fi\n" +
        "[ -x \"$SDK_ROOT/platform-tools/adb\" ] && echo 'HAS_PLATFORM_TOOLS=1' || echo 'HAS_PLATFORM_TOOLS=0'\n" +
        "if [ -d \"$SDK_ROOT/licenses\" ] && [ -n \"$(ls -A \"$SDK_ROOT/licenses\" 2>/dev/null)\" ]; then echo 'HAS_LICENSES=1'; else echo 'HAS_LICENSES=0'; fi\n" +
        "if [ -d \"$SDK_ROOT/platforms\" ]; then for p in \"$SDK_ROOT/platforms\"/android-*; do [ -d \"$p\" ] && echo \"PLATFORM=$(basename \"$p\")\"; done; fi\n";

    private sealed record ProbeOutcome(ContainerAndroidSdkStatus Status, bool ProbeFailed);

    private readonly IProcessRunner _processRunner;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly ILogger<ContainerAndroidSdkProvisioner> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _volumeLocks = new(StringComparer.OrdinalIgnoreCase);

    public ContainerAndroidSdkProvisioner(
        IProcessRunner processRunner,
        IContainerStackImageBuilder stackImageBuilder,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        ILogger<ContainerAndroidSdkProvisioner> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetAndroidSdkVolumeName(string containerArchitecture) =>
        $"{VolumeNamePrefix}{ContainerRuntimeDetector.NormalizeArchitecture(containerArchitecture)}";

    public async Task<ContainerAndroidSdkStatus> ProbeAndroidSdkAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string? platform,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var effectiveArch = ResolveEffectiveArchitecture(runtime, platform);
        var volumeName = GetAndroidSdkVolumeName(effectiveArch);
        var targetOptions = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);
        var probeImage = ContainerStackImageBuilder.GetBaseImageTag(platform, runtime.ContainerArchitecture);

        if (!await IsImagePresentLocallyAsync(targetOptions, probeImage, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug(
                "Base container image '{Image}' is not present locally; skipping passive read-only Android SDK probe for volume '{VolumeName}'.",
                probeImage,
                volumeName);
            return new ContainerAndroidSdkStatus(
                IsReady: false,
                HasCmdlineTools: false,
                HasPlatformTools: false,
                HasAcceptedLicenses: false,
                InstalledPlatforms: [],
                DiagnosticMessage: $"Base image '{probeImage}' is not built locally; probe skipped.");
        }

        var probeOutcome = await RunProbeContainerAsync(targetOptions, runtime, volumeName, probeImage, platform, cancellationToken)
            .ConfigureAwait(false);
        return probeOutcome.Status;
    }

    public async Task<ContainerAndroidSdkProvisionResult> EnsureAndroidSdkProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string? platform,
        IReadOnlyList<string>? apiLevels,
        string? bootstrapImageTag,
        bool airGappedMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var normalizedApiLevels = WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(apiLevels);
        var effectiveArch = ResolveEffectiveArchitecture(runtime, platform);
        var volumeName = GetAndroidSdkVolumeName(effectiveArch);
        var targetOptions = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);

        var volumeLock = _volumeLocks.GetOrAdd(volumeName, static _ => new SemaphoreSlim(1, 1));
        await volumeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var probeImage = await ResolveExistingProbeImageAsync(targetOptions, bootstrapImageTag, platform, runtime.ContainerArchitecture, cancellationToken)
                .ConfigureAwait(false);

            ContainerAndroidSdkStatus currentStatus;
            if (!string.IsNullOrWhiteSpace(probeImage))
            {
                var probeOutcome = await RunProbeContainerAsync(targetOptions, runtime, volumeName, probeImage, platform, cancellationToken)
                    .ConfigureAwait(false);
                if (probeOutcome.ProbeFailed)
                {
                    _logger.LogWarning(
                        "Android SDK pre-bootstrap probe failed for volume '{VolumeName}' ({Diagnostic}); retrying once before bootstrapping.",
                        volumeName,
                        probeOutcome.Status.DiagnosticMessage);
                    probeOutcome = await RunProbeContainerAsync(targetOptions, runtime, volumeName, probeImage, platform, cancellationToken)
                        .ConfigureAwait(false);
                }

                currentStatus = probeOutcome.Status;
            }
            else
            {
                currentStatus = new ContainerAndroidSdkStatus(
                    IsReady: false,
                    HasCmdlineTools: false,
                    HasPlatformTools: false,
                    HasAcceptedLicenses: false,
                    InstalledPlatforms: [],
                    DiagnosticMessage: "No local managed image available for Android SDK probe.");
            }

            if (HasRequiredComponents(currentStatus, normalizedApiLevels))
            {
                return new ContainerAndroidSdkProvisionResult(
                    Succeeded: true,
                    VolumeName: volumeName,
                    Architecture: effectiveArch,
                    Status: currentStatus,
                    DiagnosticMessage: null);
            }

            if (airGappedMode)
            {
                var missingSummary = DescribeMissingComponents(currentStatus, normalizedApiLevels);
                var airGapMsg =
                    $"AirGappedMode is enabled and Android SDK volume '{volumeName}' is incomplete ({missingSummary}). " +
                    $"Pre-populate '{volumeName}' with cmdline-tools, platform-tools, build-tools, {string.Join(", ", normalizedApiLevels)}, and accepted licenses before running in air-gapped mode.";
                return new ContainerAndroidSdkProvisionResult(
                    Succeeded: false,
                    VolumeName: volumeName,
                    Architecture: effectiveArch,
                    Status: currentStatus,
                    DiagnosticMessage: airGapMsg);
            }

            var effectiveWslExe = string.IsNullOrWhiteSpace(wslExecutable) ? _options.WslExecutable : wslExecutable;
            string effectiveBootstrapImage;
            if (!string.IsNullOrWhiteSpace(bootstrapImageTag))
            {
                effectiveBootstrapImage = bootstrapImageTag.Trim();
            }
            else
            {
                var jvmSpec = BuildJvmBootstrapSpec(runtime, platform, effectiveArch);
                try
                {
                    await _stackImageBuilder.EnsureImageReadyAsync(
                        jvmSpec,
                        useWsl,
                        wslDistribution,
                        effectiveWslExe,
                        targetOptions.ShellExecutable,
                        airGappedMode: false,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return new ContainerAndroidSdkProvisionResult(
                        Succeeded: false,
                        VolumeName: volumeName,
                        Architecture: effectiveArch,
                        Status: currentStatus,
                        DiagnosticMessage: $"Failed to prepare JVM bootstrap image '{jvmSpec.ImageTag}' for Android SDK volume '{volumeName}': {ex.Message}");
                }

                effectiveBootstrapImage = jvmSpec.ImageTag;
            }

            var script = BuildBootstrapScript(normalizedApiLevels);
            var scriptTempDir = CreateTempScriptDirectory(script);
            try
            {
                var scriptHostDir = useWsl ? WslPathConverter.ToWslPath(scriptTempDir) : scriptTempDir;
                var runArgs = new List<string> { "run", "--rm" };
                if (!string.IsNullOrWhiteSpace(platform))
                {
                    runArgs.AddRange(["--platform", platform.Trim()]);
                }
                if (runtime.IsSelinuxEnforcing)
                {
                    runArgs.AddRange(["--security-opt", "label=disable"]);
                }
                runArgs.AddRange(["-v", $"{volumeName}:{ContainerMountPath}:rw"]);
                runArgs.AddRange(["-v", $"{scriptHostDir}:{ScriptContainerDir}:ro"]);
                runArgs.Add(effectiveBootstrapImage);
                runArgs.AddRange(["sh", $"{ScriptContainerDir}/{ScriptFileName}"]);

                _logger.LogInformation(
                    "Bootstrapping Android SDK volume '{VolumeName}' ({Platforms}) using image '{Image}'...",
                    volumeName,
                    string.Join(", ", normalizedApiLevels),
                    effectiveBootstrapImage);

                ProcessExecutionResult result;
                try
                {
                    var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                        targetOptions,
                        runArgs,
                        timeoutSeconds: ProvisionTimeoutSeconds);
                    result = await _processRunner.RunAsync(runSpec, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Exception while bootstrapping Android SDK volume '{VolumeName}'.", volumeName);
                    return new ContainerAndroidSdkProvisionResult(
                        Succeeded: false,
                        VolumeName: volumeName,
                        Architecture: effectiveArch,
                        Status: currentStatus,
                        DiagnosticMessage: $"Failed to bootstrap Android SDK volume '{volumeName}': {ex.Message}");
                }

                if (result is not { ExitCode: 0 })
                {
                    var details = CombineOutput(result?.StandardError, result?.StandardOutput);
                    return new ContainerAndroidSdkProvisionResult(
                        Succeeded: false,
                        VolumeName: volumeName,
                        Architecture: effectiveArch,
                        Status: currentStatus,
                        DiagnosticMessage: $"Failed to bootstrap Android SDK volume '{volumeName}' (exit code {result?.ExitCode ?? -1}): {details}");
                }

                var postOutcome = await RunProbeContainerAsync(
                    targetOptions,
                    runtime,
                    volumeName,
                    effectiveBootstrapImage,
                    platform,
                    cancellationToken).ConfigureAwait(false);
                var postStatus = postOutcome.Status;

                if (!HasRequiredComponents(postStatus, normalizedApiLevels))
                {
                    var missingSummary = DescribeMissingComponents(postStatus, normalizedApiLevels);
                    var stdout = (result.StandardOutput ?? string.Empty).Trim();
                    var stderr = (result.StandardError ?? string.Empty).Trim();
                    var extra = CombineOutput(stderr, stdout);
                    var msg = $"Android SDK bootstrap completed for '{volumeName}' but volume is still incomplete ({missingSummary})." +
                              (string.IsNullOrWhiteSpace(postStatus.DiagnosticMessage) ? string.Empty : $" Probe diagnostic: {postStatus.DiagnosticMessage}") +
                              (string.IsNullOrWhiteSpace(extra) ? string.Empty : $" Output: {extra}");
                    return new ContainerAndroidSdkProvisionResult(
                        Succeeded: false,
                        VolumeName: volumeName,
                        Architecture: effectiveArch,
                        Status: postStatus,
                        DiagnosticMessage: msg);
                }

                _logger.LogInformation(
                    "Android SDK volume '{VolumeName}' bootstrapped successfully (platforms: {Platforms}).",
                    volumeName,
                    string.Join(", ", postStatus.InstalledPlatforms));

                return new ContainerAndroidSdkProvisionResult(
                    Succeeded: true,
                    VolumeName: volumeName,
                    Architecture: effectiveArch,
                    Status: postStatus,
                    DiagnosticMessage: null);
            }
            finally
            {
                CleanupTempDirectory(scriptTempDir);
            }
        }
        finally
        {
            volumeLock.Release();
        }
    }

    internal static string BuildBootstrapScript(IReadOnlyList<string> normalizedApiLevels)
    {
        ArgumentNullException.ThrowIfNull(normalizedApiLevels);
        if (normalizedApiLevels.Count == 0)
        {
            normalizedApiLevels = [WorkspaceContainerConfigStore.DefaultAndroidApiLevel];
        }

        var maxApi = normalizedApiLevels
            .Select(level => int.Parse(level["android-".Length..], CultureInfo.InvariantCulture))
            .Max();
        var platformPackages = string.Join(' ', normalizedApiLevels.Select(level => $"\"platforms;{level}\""));

        // Deliberately omit pipefail so `yes | sdkmanager --licenses` never fails on SIGPIPE (exit 141).
        return
            "set -e\n" +
            $"SDK_ROOT={ContainerMountPath}\n" +
            "mkdir -p \"$SDK_ROOT/cmdline-tools\" \"$SDK_ROOT/licenses\"\n" +
            "if [ ! -x \"$SDK_ROOT/cmdline-tools/latest/bin/sdkmanager\" ]; then\n" +
            "  TMP_DIR=$(mktemp -d)\n" +
            $"  ZIP_NAME=$(curl -fsSL --max-time 30 {RepositoryXmlUrl} | grep -oE 'commandlinetools-linux-[0-9]+_latest\\.zip' | awk -F'[-_]' '{{print $3, $0}}' | sort -nr | head -n 1 | awk '{{print $2}}' || true)\n" +
            $"  if [ -z \"$ZIP_NAME\" ]; then ZIP_NAME='{DefaultFallbackCmdlineToolsZip}'; fi\n" +
            $"  curl -fsSL --retry 3 --max-time 300 \"{CmdlineToolsDownloadBaseUrl}/${{ZIP_NAME}}\" -o \"$TMP_DIR/cmdline-tools.zip\"\n" +
            "  unzip -q \"$TMP_DIR/cmdline-tools.zip\" -d \"$TMP_DIR/extract\"\n" +
            "  rm -rf \"$SDK_ROOT/cmdline-tools/latest\"\n" +
            "  mv \"$TMP_DIR/extract/cmdline-tools\" \"$SDK_ROOT/cmdline-tools/latest\"\n" +
            "  rm -rf \"$TMP_DIR\"\n" +
            "fi\n" +
            "SDKMGR=\"$SDK_ROOT/cmdline-tools/latest/bin/sdkmanager\"\n" +
            "yes | \"$SDKMGR\" --sdk_root=\"$SDK_ROOT\" --licenses >/dev/null || true\n" +
            $"MAX_API={maxApi}\n" +
            "BT_PKG=$(\"$SDKMGR\" --sdk_root=\"$SDK_ROOT\" --list 2>/dev/null | grep -oE \"build-tools;${MAX_API}\\.[0-9]+\\.[0-9]+\" | sort -V | tail -n 1 || true)\n" +
            "if [ -z \"$BT_PKG\" ]; then BT_PKG=\"build-tools;${MAX_API}.0.0\"; fi\n" +
            $"\"$SDKMGR\" --sdk_root=\"$SDK_ROOT\" --install \"platform-tools\" \"$BT_PKG\" {platformPackages}\n" +
            "chmod -R 777 \"$SDK_ROOT\"\n";
    }

    internal static ContainerAndroidSdkStatus ParseProbeOutput(string? stdout)
    {
        var hasCmdline = false;
        var hasPlatformTools = false;
        var hasLicenses = false;
        var platforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(rawLine, "HAS_CMDLINE=1", StringComparison.OrdinalIgnoreCase))
                {
                    hasCmdline = true;
                }
                else if (string.Equals(rawLine, "HAS_PLATFORM_TOOLS=1", StringComparison.OrdinalIgnoreCase))
                {
                    hasPlatformTools = true;
                }
                else if (string.Equals(rawLine, "HAS_LICENSES=1", StringComparison.OrdinalIgnoreCase))
                {
                    hasLicenses = true;
                }
                else if (rawLine.StartsWith("PLATFORM=", StringComparison.OrdinalIgnoreCase))
                {
                    var name = rawLine["PLATFORM=".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        platforms.Add(name);
                    }
                }
            }
        }

        var sortedPlatforms = platforms
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var isReady = hasCmdline && hasPlatformTools && hasLicenses && sortedPlatforms.Count > 0;
        var diag = isReady ? null : DescribeMissingComponents(
            new ContainerAndroidSdkStatus(false, hasCmdline, hasPlatformTools, hasLicenses, sortedPlatforms, null),
            requiredApiLevels: []);

        return new ContainerAndroidSdkStatus(
            IsReady: isReady,
            HasCmdlineTools: hasCmdline,
            HasPlatformTools: hasPlatformTools,
            HasAcceptedLicenses: hasLicenses,
            InstalledPlatforms: sortedPlatforms,
            DiagnosticMessage: diag);
    }

    private static bool HasRequiredComponents(ContainerAndroidSdkStatus status, IReadOnlyList<string> requiredApiLevels)
    {
        if (!status.IsReady)
        {
            return false;
        }

        foreach (var level in requiredApiLevels)
        {
            if (!status.InstalledPlatforms.Contains(level, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string DescribeMissingComponents(ContainerAndroidSdkStatus status, IReadOnlyList<string> requiredApiLevels)
    {
        var missing = new List<string>();
        if (!status.HasCmdlineTools) missing.Add("cmdline-tools");
        if (!status.HasPlatformTools) missing.Add("platform-tools");
        if (!status.HasAcceptedLicenses) missing.Add("licenses");

        if (requiredApiLevels.Count > 0)
        {
            foreach (var level in requiredApiLevels)
            {
                if (!status.InstalledPlatforms.Contains(level, StringComparer.OrdinalIgnoreCase))
                {
                    missing.Add($"platforms;{level}");
                }
            }
        }
        else if (status.InstalledPlatforms.Count == 0)
        {
            missing.Add("platforms/android-*");
        }

        return missing.Count > 0 ? $"missing {string.Join(", ", missing)}" : "incomplete";
    }

    private static string ResolveEffectiveArchitecture(ContainerRuntimeCapabilities runtime, string? platform) =>
        ContainerStackImageBuilder.ExtractPlatformArchitecture(platform)
        ?? ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);

    private static ContainerStackImageSpec BuildJvmBootstrapSpec(
        ContainerRuntimeCapabilities runtime,
        string? platform,
        string effectiveArch)
    {
        var nativeArch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);
        var isCrossArch = !string.IsNullOrWhiteSpace(platform) &&
                          !string.Equals(effectiveArch, nativeArch, StringComparison.OrdinalIgnoreCase);

        if (!isCrossArch)
        {
            return ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(JvmBootstrapImageTag, runtime)!;
        }

        var stacks = new[] { CodeStack.Jvm };
        return new ContainerStackImageSpec(
            ImageTag: $"ncf-agent-{CodeStack.Jvm}-{effectiveArch}:{ContainerStackImageBuilder.StackImageVersionTag}",
            Stacks: stacks,
            SdkVersions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            DotnetWorkloads: [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: platform!.Trim(),
            TargetArchitecture: nativeArch,
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [ContainerStackImageBuilder.JavaBinPath],
            StackEnvironmentVariables: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ContainerExecutorOptions.JavaHomeEnvVarName] = "/opt/java/openjdk"
            });
    }

    private async Task<string?> ResolveExistingProbeImageAsync(
        ContainerExecutorOptions targetOptions,
        string? bootstrapImageTag,
        string? platform,
        string nativeArch,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(bootstrapImageTag))
        {
            var trimmed = bootstrapImageTag.Trim();
            if (await IsImagePresentLocallyAsync(targetOptions, trimmed, cancellationToken).ConfigureAwait(false))
            {
                return trimmed;
            }
        }

        var baseTag = ContainerStackImageBuilder.GetBaseImageTag(platform, nativeArch);
        if (await IsImagePresentLocallyAsync(targetOptions, baseTag, cancellationToken).ConfigureAwait(false))
        {
            return baseTag;
        }

        return null;
    }

    private async Task<ProbeOutcome> RunProbeContainerAsync(
        ContainerExecutorOptions targetOptions,
        ContainerRuntimeCapabilities runtime,
        string volumeName,
        string probeImage,
        string? platform,
        CancellationToken cancellationToken)
    {
        var scriptTempDir = CreateTempScriptDirectory(ProbeScript);
        try
        {
            var scriptHostDir = targetOptions.UseWsl ? WslPathConverter.ToWslPath(scriptTempDir) : scriptTempDir;
            var args = new List<string> { "run", "--rm" };
            if (!string.IsNullOrWhiteSpace(platform))
            {
                args.AddRange(["--platform", platform.Trim()]);
            }
            if (runtime.IsSelinuxEnforcing)
            {
                args.AddRange(["--security-opt", "label=disable"]);
            }
            args.AddRange(["-v", $"{volumeName}:{ContainerMountPath}:ro"]);
            args.AddRange(["-v", $"{scriptHostDir}:{ScriptContainerDir}:ro"]);
            args.Add(probeImage);
            args.AddRange(["sh", $"{ScriptContainerDir}/{ScriptFileName}"]);

            try
            {
                var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOptions, args, timeoutSeconds: ProbeTimeoutSeconds);
                var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
                if (result is not { ExitCode: 0 })
                {
                    var err = CombineOutput(result?.StandardError, result?.StandardOutput);
                    return new ProbeOutcome(
                        new ContainerAndroidSdkStatus(
                            IsReady: false,
                            HasCmdlineTools: false,
                            HasPlatformTools: false,
                            HasAcceptedLicenses: false,
                            InstalledPlatforms: [],
                            DiagnosticMessage: $"Android SDK probe failed for '{volumeName}' (exit code {result?.ExitCode ?? -1}): {err}"),
                        ProbeFailed: true);
                }

                return new ProbeOutcome(ParseProbeOutput(result.StandardOutput), ProbeFailed: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to probe Android SDK volume '{VolumeName}'.", volumeName);
                return new ProbeOutcome(
                    new ContainerAndroidSdkStatus(
                        IsReady: false,
                        HasCmdlineTools: false,
                        HasPlatformTools: false,
                        HasAcceptedLicenses: false,
                        InstalledPlatforms: [],
                        DiagnosticMessage: ex.Message),
                    ProbeFailed: true);
            }
        }
        finally
        {
            CleanupTempDirectory(scriptTempDir);
        }
    }

    private static string CreateTempScriptDirectory(string scriptContent)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-android-script-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var normalized = scriptContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(tempDir, ScriptFileName), normalized, Utf8NoBom);
        return tempDir;
    }

    private void CleanupTempDirectory(string tempDir)
    {
        if (string.IsNullOrWhiteSpace(tempDir) || !Directory.Exists(tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up temporary Android SDK script directory '{TempDir}'.", tempDir);
        }
    }

    private async Task<bool> IsImagePresentLocallyAsync(
        ContainerExecutorOptions targetOptions,
        string imageTag,
        CancellationToken cancellationToken)
    {
        try
        {
            var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOptions,
                ["image", "inspect", "-f", "{{.Created}}", imageTag],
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
            _logger.LogDebug(ex, "Failed to inspect local container image '{Image}'.", imageTag);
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

    private static string CombineOutput(string? stderr, string? stdout)
    {
        var e = (stderr ?? string.Empty).Trim();
        var o = (stdout ?? string.Empty).Trim();
        return (e, o) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{e}\n{o}",
            ({ Length: > 0 }, _) => e,
            _ => o
        };
    }
}
