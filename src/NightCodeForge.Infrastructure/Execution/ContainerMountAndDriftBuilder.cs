using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;

namespace NightCodeForge.Infrastructure.Execution;

public enum ContainerImageInspectionStatus
{
    Fresh,
    Expired,
    Missing,
    DockerUnavailable
}

public readonly record struct ContainerImageInspectionResult(
    ContainerImageInspectionStatus Status,
    DateTime? CreatedUtc = null,
    string? DiagnosticOutput = null,
    int? ExitCode = null);

public sealed class DockerUnavailableException : InvalidOperationException
{
    public DockerUnavailableException(string message) : base(message) { }
    public DockerUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class ContainerImageBuildException : InvalidOperationException
{
    public string ImageName { get; }
    public int ExitCode { get; }
    public string DiagnosticOutput { get; }

    public ContainerImageBuildException(string imageName, int exitCode, string diagnosticOutput, string message)
        : base(message)
    {
        ImageName = imageName;
        ExitCode = exitCode;
        DiagnosticOutput = diagnosticOutput;
    }

    public ContainerImageBuildException(string imageName, int exitCode, string diagnosticOutput, string message, Exception innerException)
        : base(message, innerException)
    {
        ImageName = imageName;
        ExitCode = exitCode;
        DiagnosticOutput = diagnosticOutput;
    }
}

/// <summary>
/// Builds Docker volume bind mounts, container run arguments, synthesized PATH values, and container drift inspections
/// from a <see cref="SandboxScopeDescriptor"/> / <see cref="SandboxMountTable"/> and <see cref="ContainerExecutorOptions"/>.
/// </summary>
public class ContainerMountAndDriftBuilder
{
    private static readonly ConcurrentDictionary<string, object> ImageEnsureLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<IProcessRunner, ConcurrentDictionary<string, object>> NonHostRunnerImageEnsureLocks = new();
    public const string ReadOnlyContainerSuffix = SandboxScopeDescriptor.ReadOnlyContainerSuffix;
    private const string MountInspectFormat = "{{range .Mounts}}{{.Destination}}={{.Source}}={{.RW}};{{end}}";
    private const string ImageInspectFormat = "{{.Config.Image}}";
    private const string ContainerImageIdInspectFormat = "{{.Image}}";
    private const string TargetImageIdInspectFormat = "{{.Id}}";
    private const string UserInspectFormat = "{{.Config.User}}";
    private const string RunningInspectFormat = "{{.State.Running}}";
    // codecondenser:ignore-string
    private const string NoSuchFileOrDirectoryMarker = "no such file or directory";
    private const int InspectTimeoutSeconds = 5;
    private const string NoSuchContainerMessage = "No such container";
    private const string NoSuchObjectMessage = "No such object";
    private const string NetworkModeInspectFormat = "{{.HostConfig.NetworkMode}}";
    private const string ExtraHostsInspectFormat = "{{range .HostConfig.ExtraHosts}}{{.}};{{end}}";
    private const string TmpfsInspectFormat = "{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}";
    private const string EnvInspectFormat = "{{range .Config.Env}}{{.}}\n{{end}}";
    private const string ReadonlyRootfsInspectFormat = "{{.HostConfig.ReadonlyRootfs}}";
    private const string NoneNetworkMode = "none";
    private const string ReadOnlyTmpfsOption = "ro";
    private const string BlockedHostLoopbackIp = "127.0.0.1";
    private const string DotnetDirectorySuffix = "/.dotnet";
    private const string DotnetToolsSubdirectorySuffix = "/tools";
    private const string DotnetToolsDirectorySuffix = DotnetDirectorySuffix + DotnetToolsSubdirectorySuffix;
    private const int PosixCommandNotFoundExitCode = 127;
    private const int ImageRefreshMaxAgeDays = 30;
    private const int DockerBuildTimeoutSeconds = 600;
    private const string DockerTargetHostPrefix = "host";
    private const string DockerTargetWslPrefix = "wsl";
    private const string DefaultDockerExecutable = "docker";
    private const string DefaultWslExecutable = "wsl.exe";
    private const string ManagedAlternateBaseImagePrefix = "nightcodeforge-agent";
    private static readonly TimeSpan ImageClockSkewTolerance = TimeSpan.FromMinutes(5);
    private static readonly string[] ManagedHostSdkEnvVarNames =
    [
        ContainerExecutorOptions.RustupHomeEnvVarName,
        ContainerExecutorOptions.JavaHomeEnvVarName,
        ContainerExecutorOptions.AndroidHomeEnvVarName,
        ContainerExecutorOptions.AndroidSdkRootEnvVarName
    ];
    private static readonly string[] BaseImageRegistryFailureMarkers =
    [
        "load metadata for",
        "failed to resolve source metadata",
        "failed to authorize",
        "failed to fetch oauth token",
        "toomanyrequests",
        "pull access denied",
        "manifest unknown",
        "error pulling image configuration",
        "too many failed login attempts"
    ];

    private sealed record SdkMountCandidate(
        string ResolvedHostSdk,
        string NormResolvedHostSdk,
        string TrimmedSdk,
        string NormSdk,
        bool IsUserDotnetRoot);

    /// <summary>
    /// Appends the '-ro' suffix to a container name when the security tier is <see cref="SandboxSecurityTier.RestrictedReadOnly"/>.
    /// </summary>
    public static string ApplySecurityTierSuffix(string containerName, SandboxSecurityTier securityTier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        var trimmed = containerName.Trim();
        if (securityTier == SandboxSecurityTier.RestrictedReadOnly &&
            !trimmed.EndsWith(ReadOnlyContainerSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}{ReadOnlyContainerSuffix}";
        }

        return trimmed;
    }

    /// <summary>
    /// Resolves the canonical container name for a <see cref="SandboxScopeDescriptor"/>, enforcing '-ro' isolation for RestrictedReadOnly.
    /// </summary>
    public static string ResolveContainerName(SandboxScopeDescriptor scope, string? fallbackBaseName = null)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            var nwBase = !string.IsNullOrWhiteSpace(scope.ContainerName)
                ? scope.ContainerName
                : SandboxScopeDescriptor.NightwatchContainerBaseName;
            return ApplySecurityTierSuffix(nwBase, scope.SecurityTier);
        }

        var baseName = !string.IsNullOrWhiteSpace(scope.ContainerName)
            ? scope.ContainerName
            : (!string.IsNullOrWhiteSpace(fallbackBaseName)
                ? fallbackBaseName
                : (scope.WorkspaceId is > 0 ? $"ncf-sandbox-{scope.WorkspaceId.Value}" : "ncf-sandbox"));

        var taskSuffix = scope.TaskId is > 0 ? $"-task-{scope.TaskId.Value}" : string.Empty;
        var nameWithTask = scope.TaskId is > 0 && !baseName.Contains(taskSuffix, StringComparison.OrdinalIgnoreCase)
            ? $"{baseName}{taskSuffix}"
            : baseName;

        return ApplySecurityTierSuffix(nameWithTask, scope.SecurityTier);
    }

    /// <summary>
    /// Computes <c>entry.IsReadOnly || (isRestrictedReadOnly &amp;&amp; !entry.AllowWriteInReadOnlyScope)</c>.
    /// </summary>
    public static bool ResolveEffectiveReadOnly(VirtualMountEntry entry, bool isRestrictedReadOnly)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.IsReadOnly || (isRestrictedReadOnly && !entry.AllowWriteInReadOnlyScope);
    }

    /// <summary>
    /// Builds the list of Docker volume bind mounts according to <see cref="ContainerExecutorOptions"/> and any attached <see cref="SandboxMountTable"/>.
    /// </summary>
    public static IReadOnlyList<ContainerVolumeMount> BuildVolumeMounts(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mounts = new List<ContainerVolumeMount>();
        var mountedContainerPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddMount(string hostPath, string containerPath, bool isReadOnly)
        {
            var normContainer = NormalizeContainerPath(containerPath);
            if (string.IsNullOrEmpty(normContainer) || !mountedContainerPaths.Add(normContainer))
            {
                return;
            }
            mounts.Add(new ContainerVolumeMount(hostPath, containerPath, isReadOnly));
        }

        // 1A. Declarative SandboxMountTable mounts (e.g. /nightcodeforge/wks, /nightcodeforge/ncf-logs, or explicit mount table entries)
        if (options.MountTable != null &&
            (string.IsNullOrWhiteSpace(options.HostWorkspacePath) ||
             string.Equals(options.MountTable.VirtualRootPath, SandboxMountTable.NightwatchVirtualRoot, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var entry in options.MountTable.Entries)
            {
                var isAttachmentsEntry = string.Equals(
                    NormalizeContainerPath(entry.VirtualMountPath),
                    AttachmentConstants.VirtualAttachmentsMountPath,
                    StringComparison.OrdinalIgnoreCase);

                if (isAttachmentsEntry && !string.IsNullOrWhiteSpace(options.AttachmentsPath))
                {
                    continue;
                }

                var sourcePath = options.UseWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                    ? entry.WslTargetDirectoryPath
                    : entry.HostDirectoryPath;

                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    continue;
                }

                var effectiveReadOnly = ResolveEffectiveReadOnly(entry, options.IsRestrictedReadOnly) || isAttachmentsEntry;
                if (options.IsRestrictedReadOnly &&
                    effectiveReadOnly &&
                    HasNestedContainerMountUnder(entry.VirtualMountPath, options))
                {
                    // Avoid binding a :ro parent directory (e.g. /workspace) over nested child mounts:
                    // runc cannot mkdir missing mountpoints inside a read-only host bind mount.
                    continue;
                }

                AddMount(
                    ResolveHostPath(sourcePath, options),
                    entry.VirtualMountPath,
                    isReadOnly: effectiveReadOnly);
            }
        }

        // 1B. Workspace mount: HostWorkspacePath -> ContainerWorkspacePath
        if (!string.IsNullOrWhiteSpace(options.HostWorkspacePath))
        {
            var hostWks = ResolveHostPath(options.HostWorkspacePath, options);
            var containerWks = !string.IsNullOrWhiteSpace(options.ContainerWorkspacePath)
                ? options.ContainerWorkspacePath
                : "/workspace";
            AddMount(hostWks, containerWks, isReadOnly: options.IsRestrictedReadOnly);

            var normHost = hostWks.Replace('\\', '/').TrimEnd('/');
            var normContainer = containerWks.Replace('\\', '/').TrimEnd('/');
            string? protectedCloneSubPath = null;

            if (!string.IsNullOrWhiteSpace(options.CanonicalClonePath))
            {
                var normClone = ResolveHostPath(options.CanonicalClonePath, options).Replace('\\', '/').TrimEnd('/');
                if (!normClone.StartsWith(normHost + "/", StringComparison.OrdinalIgnoreCase) &&
                    !normClone.Equals(normHost, StringComparison.OrdinalIgnoreCase))
                {
                    AddMount(normClone, "/clone", isReadOnly: true);
                    AddMount($"{normClone}/.git", "/clone/.git", isReadOnly: options.IsRestrictedReadOnly);
                }
            }

            if (options.ProtectCloneWorkingTree &&
                !options.IsRestrictedReadOnly &&
                TryResolveInWorkspaceCloneSubPath(options, out var protectedHostClone, out var protectedContainerClone, out var relCloneSubPath))
            {
                protectedCloneSubPath = relCloneSubPath;
                AddMount(protectedHostClone, protectedContainerClone, isReadOnly: true);
                AddMount($"{protectedHostClone}/.git", $"{protectedContainerClone}/.git", isReadOnly: false);
            }

            // 1C. External or read-only sub-mounts declared in SandboxMountTable alongside HostWorkspacePath
            if (options.MountTable != null &&
                !string.Equals(options.MountTable.VirtualRootPath, SandboxMountTable.NightwatchVirtualRoot, StringComparison.OrdinalIgnoreCase))
            {
                var normCloneResolved = !string.IsNullOrWhiteSpace(options.CanonicalClonePath)
                    ? ResolveHostPath(options.CanonicalClonePath, options).Replace('\\', '/').TrimEnd('/')
                    : null;

                foreach (var entry in options.MountTable.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.VirtualSubPath) ||
                        string.Equals(entry.VirtualSubPath, "clone", StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(protectedCloneSubPath) &&
                         string.Equals(entry.VirtualSubPath, protectedCloneSubPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var sourcePath = options.UseWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                        ? entry.WslTargetDirectoryPath
                        : entry.HostDirectoryPath;

                    if (string.IsNullOrWhiteSpace(sourcePath))
                    {
                        continue;
                    }

                    var resolvedSource = ResolveHostPath(sourcePath, options);
                    var normSource = resolvedSource.Replace('\\', '/').TrimEnd('/');
                    var isAttachmentsMount = string.Equals(
                        NormalizeContainerPath(entry.VirtualMountPath),
                        AttachmentConstants.VirtualAttachmentsMountPath,
                        StringComparison.OrdinalIgnoreCase);

                    if (isAttachmentsMount && !string.IsNullOrWhiteSpace(options.AttachmentsPath))
                    {
                        continue;
                    }

                    var isMemoryMount = string.Equals(
                        NormalizeContainerPath(entry.VirtualMountPath),
                        NormalizeContainerPath(AgentMemoryConstants.VirtualLocalMemoryPath),
                        StringComparison.OrdinalIgnoreCase);
                    var effectiveReadOnly = ResolveEffectiveReadOnly(entry, options.IsRestrictedReadOnly) || isAttachmentsMount;

                    var isInsideHostWorkspace =
                        normSource.Equals(normHost, StringComparison.OrdinalIgnoreCase) ||
                        normSource.StartsWith(normHost + "/", StringComparison.OrdinalIgnoreCase);

                    var isCanonicalClone =
                        !string.IsNullOrEmpty(normCloneResolved) &&
                        normSource.Equals(normCloneResolved, StringComparison.OrdinalIgnoreCase);

                    // Skip subpaths already exposed identically through the parent /workspace bind mount
                    // (but always keep explicit read-only /workspace/attachments mount even in RestrictedReadOnly mode).
                    if (!isAttachmentsMount &&
                        !(isMemoryMount && options.IsRestrictedReadOnly) &&
                        (isInsideHostWorkspace || isCanonicalClone) &&
                        effectiveReadOnly == options.IsRestrictedReadOnly)
                    {
                        continue;
                    }

                    AddMount(resolvedSource, entry.VirtualMountPath, isReadOnly: effectiveReadOnly);
                }
            }
        }

        // 1D. Explicit workspace attachments directory bind-mounted strictly read-only at /workspace/attachments
        if (!string.IsNullOrWhiteSpace(options.AttachmentsPath))
        {
            AddMount(
                ResolveHostPath(options.AttachmentsPath, options),
                AttachmentConstants.VirtualAttachmentsMountPath,
                isReadOnly: true);
        }

        // 2. Package caches (NuGet, npm, pnpm, uv, Maven, Playwright)
        if (options.MountPackageCaches)
        {
            if (!string.IsNullOrWhiteSpace(options.NugetPackageCachePath))
            {
                AddMount(ResolveHostPath(options.NugetPackageCachePath, options), "/cache/nuget", isReadOnly: false);
            }

            if (ShouldMountNuGetFallbackPackages(options))
            {
                AddMount(
                    ResolveHostPath(options.NugetFallbackPackagesPath!, options),
                    ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath,
                    isReadOnly: true);
            }

            if (!string.IsNullOrWhiteSpace(options.NpmCachePath) &&
                !options.IsRestrictedReadOnly &&
                !options.DisableNetwork)
            {
                AddMount(ResolveHostPath(options.NpmCachePath, options), ContainerExecutorOptions.ContainerNpmCachePath, isReadOnly: false);
            }

            if (!string.IsNullOrWhiteSpace(options.PnpmCachePath))
            {
                AddMount(ResolveHostPath(options.PnpmCachePath, options), "/cache/pnpm", isReadOnly: false);
            }

            if (!string.IsNullOrWhiteSpace(options.UvCachePath))
            {
                AddMount(ResolveHostPath(options.UvCachePath, options), "/cache/uv", isReadOnly: false);
            }

            if (!string.IsNullOrWhiteSpace(options.MavenCachePath))
            {
                AddMount(ResolveHostPath(options.MavenCachePath, options), "/cache/m2", isReadOnly: false);
            }

            if (!string.IsNullOrWhiteSpace(options.PlaywrightCachePath))
            {
                AddMount(ResolveHostPath(options.PlaywrightCachePath, options), "/cache/ms-playwright", isReadOnly: false);
            }

            if (!string.IsNullOrWhiteSpace(options.CargoCachePath))
            {
                AddMount(
                    ResolveHostPath(options.CargoCachePath, options),
                    ContainerExecutorOptions.ContainerCargoCachePath,
                    isReadOnly: options.IsRestrictedReadOnly);
            }
        }

        // 3. Host SDKs (ReadOnly, or writable container ~/.dotnet mapped to host user root when not RestrictedReadOnly)
        if (options.MountHostSdks && options.SdkMountPaths != null)
        {
            var containerHomeDotnet = GetUserDotnetContainerPath(options);
            var hasMappedHomeDotnet = false;
            var (candidateSdkMounts, readOnlySdkRoots) = ResolveSdkMountCandidates(options, mountedContainerPaths);

            foreach (var (resolvedHostSdk, normResolvedHostSdk, trimmedSdk, normSdk, isUserDotnetRoot) in candidateSdkMounts)
            {
                if (isUserDotnetRoot)
                {
                    if (!hasMappedHomeDotnet)
                    {
                        AddMount(resolvedHostSdk, containerHomeDotnet, isReadOnly: options.IsRestrictedReadOnly);
                        hasMappedHomeDotnet = true;
                    }
                    continue;
                }

                if (normResolvedHostSdk.Equals(normSdk, StringComparison.OrdinalIgnoreCase) &&
                    readOnlySdkRoots.Any(parent =>
                        !normSdk.Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                        normSdk.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                AddMount(resolvedHostSdk, trimmedSdk, isReadOnly: true);
            }
        }

        // 4. Additional custom volume mounts
        if (options.AdditionalVolumeMounts != null)
        {
            foreach (var customMount in options.AdditionalVolumeMounts)
            {
                if (!options.MountHostDotnetTools &&
                    string.Equals(
                        NormalizeContainerPath(customMount.ContainerPath),
                        ContainerExecutorOptions.HostDotnetToolsContainerPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AddMount(
                    ResolveHostPath(customMount.HostPath, options),
                    customMount.ContainerPath,
                    isReadOnly: customMount.IsReadOnly);
            }
        }

        // 5. NuGet.Config mount (read-only, excluded from RestrictedReadOnly and SystemNightwatch scopes)
        if (ShouldMountNuGetConfig(options))
        {
            AddMount(
                ResolveHostPath(options.NugetConfigPath!, options),
                ResolveNuGetConfigContainerPath(options),
                isReadOnly: true);
        }

        return mounts;
    }

    private static bool HasNestedContainerMountUnder(string parentContainerPath, ContainerExecutorOptions options)
    {
        var normParent = NormalizeContainerPath(parentContainerPath);
        if (string.IsNullOrEmpty(normParent))
        {
            return false;
        }

        var prefix = normParent == "/" ? "/" : normParent + "/";

        bool IsStrictlyUnder(string? candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                return false;
            }

            var normCandidate = NormalizeContainerPath(candidatePath);
            return !string.IsNullOrEmpty(normCandidate) &&
                   !normCandidate.Equals(normParent, StringComparison.OrdinalIgnoreCase) &&
                   normCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        if (options.MountTable != null &&
            options.MountTable.Entries.Any(entry =>
            {
                var sourcePath = options.UseWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                    ? entry.WslTargetDirectoryPath
                    : entry.HostDirectoryPath;
                return !string.IsNullOrWhiteSpace(sourcePath) && IsStrictlyUnder(entry.VirtualMountPath);
            }))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(options.AttachmentsPath) &&
            IsStrictlyUnder(AttachmentConstants.VirtualAttachmentsMountPath))
        {
            return true;
        }

        if (options.AdditionalVolumeMounts != null &&
            options.AdditionalVolumeMounts.Any(mount =>
            {
                if (string.IsNullOrWhiteSpace(mount.HostPath))
                {
                    return false;
                }

                if (!options.MountHostDotnetTools &&
                    string.Equals(
                        NormalizeContainerPath(mount.ContainerPath),
                        ContainerExecutorOptions.HostDotnetToolsContainerPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return IsStrictlyUnder(mount.ContainerPath);
            }))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Compares the existing container's mounts, tmpfs masks, image, user, network isolation, and environment with the expected configuration asynchronously.
    /// Returns a description of the drift, or null when the container can be safely reused.
    /// </summary>
    public static async Task<string?> DetectContainerDriftAsync(
        IProcessRunner processRunner,
        ContainerExecutorOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(options);

        return await DetectContainerDriftCoreAsync(
            spec => new ValueTask<ProcessExecutionResult>(processRunner.RunAsync(spec, cancellationToken)),
            options).ConfigureAwait(false);
    }

    /// <summary>
    /// Probes whether the configured container is currently running via <c>docker inspect -f {{.State.Running}}</c>.
    /// Returns <see langword="true"/> if running, <see langword="false"/> if stopped or absent, or <see langword="null"/> when status cannot be determined.
    /// </summary>
    public static async Task<bool?> IsContainerRunningAsync(
        IProcessRunner processRunner,
        ContainerExecutorOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(options);

        if (options.CustomProcessFactory != null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(options.ContainerNameOrId))
        {
            return false;
        }

        var result = await processRunner.RunAsync(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", RunningInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds), cancellationToken);

        if (result.ExitCode == 0)
        {
            return result.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        if (IsMissingContainerInspectMessage(result.StandardError))
        {
            return false;
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a Docker inspect diagnostic message indicates that the container does not exist yet.
    /// </summary>
    public static bool IsMissingContainerInspectMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains(NoSuchContainerMessage, StringComparison.OrdinalIgnoreCase) ||
         message.Contains(NoSuchObjectMessage, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Compares the existing container's mounts, tmpfs masks, image, user, network isolation, and environment with the expected configuration synchronously.
    /// Returns a description of the drift, or null when the container can be safely reused.
    /// </summary>
    public static string? DetectContainerDrift(IProcessRunner processRunner, ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(options);

        var vt = DetectContainerDriftCoreAsync(
            spec => ValueTask.FromResult(processRunner.Run(spec)),
            options);
        return vt.IsCompletedSuccessfully ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
    }

    private static async ValueTask<string?> DetectContainerDriftCoreAsync(
        Func<ProcessStartSpec, ValueTask<ProcessExecutionResult>> runInspect,
        ContainerExecutorOptions options)
    {
        var mountResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", MountInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (mountResult == null || mountResult.ExitCode != 0)
        {
            return $"Failed to inspect mounts of container (exit code {mountResult?.ExitCode ?? -1}): {mountResult?.StandardError}";
        }

        var driftFromMounts = EvaluateMountDrift(mountResult.StandardOutput, options, out var expectedMounts);
        if (driftFromMounts != null)
        {
            return driftFromMounts;
        }

        var mountedDotnetRoots = GetMountedDotnetRoots(expectedMounts);
        if (mountedDotnetRoots.Count > 0)
        {
            var tmpfsResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", TmpfsInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (tmpfsResult == null || tmpfsResult.ExitCode != 0)
            {
                return $"Failed to inspect tmpfs mounts of container (exit code {tmpfsResult?.ExitCode ?? -1}): {tmpfsResult?.StandardError}";
            }

            var tmpfsDrift = EvaluateDotnetToolsTmpfsMaskDrift(
                tmpfsResult.StandardOutput,
                mountedDotnetRoots,
                expectMask: !options.MountHostDotnetTools);
            if (tmpfsDrift != null)
            {
                return tmpfsDrift;
            }
        }

        var expectedImage = !string.IsNullOrWhiteSpace(options.ContainerImage)
            ? options.ContainerImage
            : ContainerExecutorOptions.DefaultAgentBaseImage;
        var imageResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", ImageInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (imageResult == null || imageResult.ExitCode != 0)
        {
            return $"Failed to inspect image of container (exit code {imageResult?.ExitCode ?? -1}): {imageResult?.StandardError}";
        }

        var actualImage = imageResult.StandardOutput.Trim();
        if (!IsMatchingImage(actualImage, expectedImage))
        {
            return $"Image mismatch: '{actualImage}' vs '{expectedImage}'";
        }

        var containerImageIdResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", ContainerImageIdInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (containerImageIdResult == null || containerImageIdResult.ExitCode != 0)
        {
            return $"Failed to inspect image ID of container (exit code {containerImageIdResult?.ExitCode ?? -1}): {containerImageIdResult?.StandardError}";
        }

        var targetImageIdResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["image", "inspect", "-f", TargetImageIdInspectFormat, expectedImage],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (targetImageIdResult == null || targetImageIdResult.ExitCode != 0)
        {
            return $"Failed to inspect target image '{expectedImage}' ID (exit code {targetImageIdResult?.ExitCode ?? -1}): {targetImageIdResult?.StandardError}";
        }

        var actualContainerImageId = containerImageIdResult.StandardOutput.Trim();
        var expectedTargetImageId = targetImageIdResult.StandardOutput.Trim();
        if (string.IsNullOrEmpty(actualContainerImageId) ||
            string.IsNullOrEmpty(expectedTargetImageId) ||
            !string.Equals(actualContainerImageId, expectedTargetImageId, StringComparison.OrdinalIgnoreCase))
        {
            return $"Image mismatch: container image ID '{actualContainerImageId}' vs '{expectedTargetImageId}'";
        }

        var expectedUser = options.IsRestrictedReadOnly ? ContainerExecutorOptions.RestrictedReadOnlyUserUidGid : options.UserUidGid;
        if (!string.IsNullOrWhiteSpace(expectedUser))
        {
            var userResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", UserInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (userResult == null || userResult.ExitCode != 0)
            {
                return $"Failed to inspect user of container (exit code {userResult?.ExitCode ?? -1}): {userResult?.StandardError}";
            }

            var actualUser = userResult.StandardOutput.Trim();
            if (!string.Equals(actualUser, expectedUser, StringComparison.Ordinal))
            {
                return $"User mismatch: '{actualUser}' vs '{expectedUser}'";
            }
        }

        var readonlyRootfsResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", ReadonlyRootfsInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (readonlyRootfsResult == null || readonlyRootfsResult.ExitCode != 0)
        {
            return $"Failed to inspect readonly rootfs of container (exit code {readonlyRootfsResult?.ExitCode ?? -1}): {readonlyRootfsResult?.StandardError}";
        }

        var rawReadonlyRootfs = readonlyRootfsResult.StandardOutput.Trim();
        if (!bool.TryParse(rawReadonlyRootfs, out var actualReadonlyRootfs) || actualReadonlyRootfs != options.IsRestrictedReadOnly)
        {
            return $"Readonly rootfs mismatch: '{rawReadonlyRootfs}' vs '{options.IsRestrictedReadOnly.ToString().ToLowerInvariant()}'";
        }

        var networkExpectedNone = options.IsRestrictedReadOnly || options.DisableNetwork;
        var networkResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", NetworkModeInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (networkResult == null || networkResult.ExitCode != 0)
        {
            return $"Failed to inspect network mode of container (exit code {networkResult?.ExitCode ?? -1}): {networkResult?.StandardError}";
        }

        var networkDrift = EvaluateNetworkModeDrift(networkResult.StandardOutput, expectNone: networkExpectedNone);
        if (networkDrift != null)
        {
            return networkDrift;
        }

        if (!networkExpectedNone)
        {
            var blockedHosts = NormalizeBlockedHosts(options.BlockedHosts);
            var extraHostsResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", ExtraHostsInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (extraHostsResult == null || extraHostsResult.ExitCode != 0)
            {
                return $"Failed to inspect extra hosts of container (exit code {extraHostsResult?.ExitCode ?? -1}): {extraHostsResult?.StandardError}";
            }

            var hostsDrift = EvaluateBlockedHostsDrift(extraHostsResult.StandardOutput, blockedHosts);
            if (hostsDrift != null)
            {
                return hostsDrift;
            }
        }

        var expectCargoHome = options.MountPackageCaches && !string.IsNullOrWhiteSpace(options.CargoCachePath);
        var expectOfflineNpmEnv = networkExpectedNone;
        var expectFallbackNpmCacheEnv = networkExpectedNone && options.MountPackageCaches;
        var expectOnlineNpmCacheEnv = !networkExpectedNone && options.MountPackageCaches;

        var envResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", EnvInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (envResult == null || envResult.ExitCode != 0)
        {
            return $"Failed to inspect environment of container (exit code {envResult?.ExitCode ?? -1}): {envResult?.StandardError}";
        }

        if (IsManagedBaseImage(options.ContainerImage))
        {
            var dotnetRootDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.DotNetRootEnvVarName,
                ResolveDotnetRootPath(options));
            if (dotnetRootDrift != null)
            {
                return dotnetRootDrift;
            }
        }

        var expectedHostSdkEnvVars = ResolveHostSdkEnvironmentVariables(options);
        var expectedHostSdkEnvNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (envVarName, expectedValue) in expectedHostSdkEnvVars)
        {
            expectedHostSdkEnvNames.Add(envVarName);
            var sdkEnvDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                envVarName,
                expectedValue);
            if (sdkEnvDrift != null)
            {
                return sdkEnvDrift;
            }
        }

        if (IsManagedBaseImage(options.ContainerImage))
        {
            foreach (var sdkEnvVarName in ManagedHostSdkEnvVarNames)
            {
                if (expectedHostSdkEnvNames.Contains(sdkEnvVarName))
                {
                    continue;
                }

                var staleSdkEnvDrift = EvaluateUnexpectedEnvVarDrift(envResult.StandardOutput, sdkEnvVarName);
                if (staleSdkEnvDrift != null)
                {
                    return staleSdkEnvDrift;
                }
            }
        }

        if (expectCargoHome)
        {
            var cargoDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.CargoHomeEnvVarName,
                ContainerExecutorOptions.ContainerCargoCachePath);
            if (cargoDrift != null)
            {
                return cargoDrift;
            }
        }

        if (expectOfflineNpmEnv)
        {
            var offlineLowerDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmConfigOfflineEnvVarName,
                ContainerExecutorOptions.OfflineTrueValue);
            if (offlineLowerDrift != null)
            {
                return offlineLowerDrift;
            }

            var offlineUpperDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName,
                ContainerExecutorOptions.OfflineTrueValue);
            if (offlineUpperDrift != null)
            {
                return offlineUpperDrift;
            }
        }
        else
        {
            var staleOfflineLowerDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmConfigOfflineEnvVarName,
                ContainerExecutorOptions.OfflineTrueValue);
            if (staleOfflineLowerDrift != null)
            {
                return staleOfflineLowerDrift;
            }

            var staleOfflineUpperDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName,
                ContainerExecutorOptions.OfflineTrueValue);
            if (staleOfflineUpperDrift != null)
            {
                return staleOfflineUpperDrift;
            }
        }

        if (expectFallbackNpmCacheEnv)
        {
            var npmCacheDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmCacheEnvVarName,
                ContainerExecutorOptions.FallbackNpmCachePath);
            if (npmCacheDrift != null)
            {
                return npmCacheDrift;
            }
        }
        else if (expectOnlineNpmCacheEnv)
        {
            var npmCacheDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmCacheEnvVarName,
                ContainerExecutorOptions.ContainerNpmCachePath);
            if (npmCacheDrift != null)
            {
                return npmCacheDrift;
            }
        }
        else
        {
            var staleFallbackNpmCacheDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NpmCacheEnvVarName,
                ContainerExecutorOptions.FallbackNpmCachePath);
            if (staleFallbackNpmCacheDrift != null)
            {
                return staleFallbackNpmCacheDrift;
            }
        }

        if (ShouldMountNuGetFallbackPackages(options))
        {
            var nugetFallbackEnvDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName,
                ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
            if (nugetFallbackEnvDrift != null)
            {
                return nugetFallbackEnvDrift;
            }
        }
        else
        {
            var staleNugetFallbackEnvDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName,
                ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
            if (staleNugetFallbackEnvDrift != null)
            {
                return staleNugetFallbackEnvDrift;
            }
        }

        if (ShouldUseOfflineNuGetRestore(options))
        {
            var restoreSourcesDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.RestoreSourcesEnvVarName,
                BuildOfflineRestoreSources(options));
            if (restoreSourcesDrift != null)
            {
                return restoreSourcesDrift;
            }

            var ignoreFailedDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.RestoreIgnoreFailedSourcesEnvVarName,
                ContainerExecutorOptions.RestoreIgnoreFailedSourcesTrueValue);
            if (ignoreFailedDrift != null)
            {
                return ignoreFailedDrift;
            }
        }
        else if (!options.IsRestrictedReadOnly)
        {
            var staleIgnoreFailedDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.RestoreIgnoreFailedSourcesEnvVarName,
                ContainerExecutorOptions.RestoreIgnoreFailedSourcesTrueValue);
            if (staleIgnoreFailedDrift != null)
            {
                return staleIgnoreFailedDrift;
            }
        }

        return null;
    }

    private static string? EvaluateMountDrift(
        string mountInspectOutput,
        ContainerExecutorOptions options,
        out IReadOnlyList<ContainerVolumeMount> expectedMounts)
    {
        var actual = new Dictionary<string, (string Source, bool IsRw)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (mountInspectOutput ?? string.Empty).Trim().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Trim().Split('=');
            if (parts.Length < 3) continue;
            var isRw = bool.TryParse(parts[^1].Trim(), out var rw) && rw;
            var destination = NormalizeContainerPath(parts[0]);
            var source = string.Join('=', parts[1..^1]).Trim();
            actual[destination] = (NormalizeMountSourcePath(source), isRw);
        }

        expectedMounts = BuildVolumeMounts(options);
        var problems = new List<string>();
        foreach (var expected in expectedMounts)
        {
            var expectedDest = NormalizeContainerPath(expected.ContainerPath);
            if (!actual.TryGetValue(expectedDest, out var current))
            {
                problems.Add($"{expected.ContainerPath} (missing)");
                continue;
            }

            var expectedRw = !expected.IsReadOnly;
            if (current.IsRw != expectedRw)
            {
                problems.Add($"{expected.ContainerPath} (expected {(expected.IsReadOnly ? "ro" : "rw")})");
            }
        }

        var normClone = NormalizeContainerPath("/clone");
        var expectedHasClone = expectedMounts.Any(m => string.Equals(NormalizeContainerPath(m.ContainerPath), normClone, StringComparison.OrdinalIgnoreCase));
        if (!expectedHasClone && (actual.ContainsKey(normClone) || actual.ContainsKey(NormalizeContainerPath("/clone/.git"))))
        {
            problems.Add("/clone (expected absent)");
        }

        var containerWks = !string.IsNullOrWhiteSpace(options.ContainerWorkspacePath)
            ? options.ContainerWorkspacePath
            : "/workspace";
        var normWks = NormalizeContainerPath(containerWks);
        var expectedHasWks = expectedMounts.Any(m =>
            string.Equals(NormalizeContainerPath(m.ContainerPath), normWks, StringComparison.OrdinalIgnoreCase));
        if (!expectedHasWks && actual.ContainsKey(normWks))
        {
            problems.Add($"{containerWks} (expected absent)");
        }

        if (!string.IsNullOrWhiteSpace(options.HostWorkspacePath) &&
            actual.TryGetValue(normWks, out var wks))
        {
            var expectedSource = NormalizeMountSourcePath(ResolveHostPath(options.HostWorkspacePath, options));
            if (!string.Equals(wks.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{containerWks} (source '{wks.Source}' vs '{expectedSource}')");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.CanonicalClonePath) &&
            actual.TryGetValue(normClone, out var cloneMount))
        {
            var expectedCloneSource = NormalizeMountSourcePath(ResolveHostPath(options.CanonicalClonePath, options));
            if (!string.Equals(cloneMount.Source, expectedCloneSource, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"/clone (source '{cloneMount.Source}' vs '{expectedCloneSource}')");
            }
        }

        var normAttachments = NormalizeContainerPath(AttachmentConstants.VirtualAttachmentsMountPath);
        var attachmentsSourceValidated = false;
        if (!string.IsNullOrWhiteSpace(options.AttachmentsPath) &&
            actual.TryGetValue(normAttachments, out var attachmentsMount))
        {
            var expectedAttachmentsSource = NormalizeMountSourcePath(ResolveHostPath(options.AttachmentsPath, options));
            if (!string.Equals(attachmentsMount.Source, expectedAttachmentsSource, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{AttachmentConstants.VirtualAttachmentsMountPath} (source '{attachmentsMount.Source}' vs '{expectedAttachmentsSource}')");
            }
            attachmentsSourceValidated = true;
        }

        if (options.MountTable != null)
        {
            var inspectAllMountTableEntries =
                string.IsNullOrWhiteSpace(options.HostWorkspacePath) ||
                string.Equals(options.MountTable.VirtualRootPath, SandboxMountTable.NightwatchVirtualRoot, StringComparison.OrdinalIgnoreCase);

            var expectedDestSet = expectedMounts
                .Select(m => NormalizeContainerPath(m.ContainerPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in options.MountTable.Entries)
            {
                if (!inspectAllMountTableEntries &&
                    (string.IsNullOrWhiteSpace(entry.VirtualSubPath) ||
                     string.Equals(entry.VirtualSubPath, "clone", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var normDest = NormalizeContainerPath(entry.VirtualMountPath);
                if (!expectedDestSet.Contains(normDest))
                {
                    continue;
                }

                if (attachmentsSourceValidated && string.Equals(normDest, normAttachments, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var backing = options.UseWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                    ? entry.WslTargetDirectoryPath
                    : entry.HostDirectoryPath;

                if (!string.IsNullOrWhiteSpace(backing) && actual.TryGetValue(normDest, out var actualMount))
                {
                    var expectedSource = NormalizeMountSourcePath(ResolveHostPath(backing, options));
                    if (!string.Equals(actualMount.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
                    {
                        problems.Add($"{entry.VirtualMountPath} (source '{actualMount.Source}' vs '{expectedSource}')");
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(options.HostWorkspacePath) &&
            !options.ProtectCloneWorkingTree &&
            !options.IsRestrictedReadOnly)
        {
            var protectedCloneContainerPath = TryResolveInWorkspaceCloneSubPath(options, out _, out var resolvedCloneContainerPath, out _)
                ? resolvedCloneContainerPath
                : $"{normWks}/clone";
            var normProtectedClone = NormalizeContainerPath(protectedCloneContainerPath);
            var expectedHasProtectedClone = expectedMounts.Any(m =>
                string.Equals(NormalizeContainerPath(m.ContainerPath), normProtectedClone, StringComparison.OrdinalIgnoreCase));
            if (!expectedHasProtectedClone &&
                actual.TryGetValue(normProtectedClone, out var staleProtectedCloneMount) &&
                !staleProtectedCloneMount.IsRw)
            {
                problems.Add($"{normProtectedClone} (expected absent or rw)");
            }

            var normProtectedCloneGit = NormalizeContainerPath($"{protectedCloneContainerPath}/.git");
            var expectedHasProtectedCloneGit = expectedMounts.Any(m =>
                string.Equals(NormalizeContainerPath(m.ContainerPath), normProtectedCloneGit, StringComparison.OrdinalIgnoreCase));
            if (!expectedHasProtectedCloneGit &&
                actual.ContainsKey(normProtectedCloneGit))
            {
                problems.Add($"{normProtectedCloneGit} (expected absent)");
            }
        }

        if (!options.MountHostDotnetTools)
        {
            var hostToolsDest = NormalizeContainerPath(ContainerExecutorOptions.HostDotnetToolsContainerPath);
            if (actual.ContainsKey(hostToolsDest))
            {
                problems.Add($"{ContainerExecutorOptions.HostDotnetToolsContainerPath} (expected absent)");
            }

            foreach (var (dest, info) in actual)
            {
                if (dest.EndsWith(DotnetToolsDirectorySuffix, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(info.Source))
                {
                    problems.Add($"{dest} (expected absent)");
                }
            }
        }

        if (options.IsRestrictedReadOnly || options.DisableNetwork)
        {
            var npmCacheDest = NormalizeContainerPath(ContainerExecutorOptions.ContainerNpmCachePath);
            if (actual.TryGetValue(npmCacheDest, out var npmMount) && !string.IsNullOrEmpty(npmMount.Source))
            {
                problems.Add($"{ContainerExecutorOptions.ContainerNpmCachePath} (expected absent)");
            }
        }

        {
            var expectedDestSet = expectedMounts
                .Select(m => NormalizeContainerPath(m.ContainerPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var isManagedBaseImage = IsManagedBaseImage(options.ContainerImage);
            foreach (var (dest, info) in actual)
            {
                if (string.IsNullOrEmpty(info.Source) || expectedDestSet.Contains(dest))
                {
                    continue;
                }

                if (IsHostMultiarchSharedLibraryPath(dest) ||
                    (!isManagedBaseImage && IsHostDotnetSdkPath(dest)))
                {
                    problems.Add($"{dest} (expected absent)");
                }
            }
        }

        if (options.IsRestrictedReadOnly &&
            !expectedMounts.Any(m => string.Equals(NormalizeContainerPath(m.ContainerPath), "/tmp", StringComparison.OrdinalIgnoreCase)) &&
            actual.TryGetValue("/tmp", out var staleTmpMount) &&
            !string.IsNullOrEmpty(staleTmpMount.Source))
        {
            problems.Add("/tmp (expected absent)");
        }

        var nugetConfigDest = NormalizeContainerPath(ResolveNuGetConfigContainerPath(options));
        var nugetRelSuffix = "/" + ContainerExecutorOptions.NuGetConfigRelativeContainerPath;
        var possibleNugetConfigDests = actual.Keys
            .Where(dest =>
                dest.EndsWith(nugetRelSuffix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dest, ContainerExecutorOptions.CustomImageNuGetConfigContainerPath, StringComparison.OrdinalIgnoreCase))
            .Concat([
                nugetConfigDest,
                NormalizeContainerPath(ContainerExecutorOptions.CustomImageNuGetConfigContainerPath),
                NormalizeContainerPath($"{ContainerExecutorOptions.ContainerHomePath}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}"),
                NormalizeContainerPath($"{ContainerExecutorOptions.CustomImageDefaultHomePath}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}")
            ])
            .Distinct(StringComparer.OrdinalIgnoreCase);

        if (ShouldMountNuGetConfig(options))
        {
            if (actual.TryGetValue(nugetConfigDest, out var actualNugetConfig))
            {
                var expectedNugetConfigSource = NormalizeMountSourcePath(ResolveHostPath(options.NugetConfigPath!, options));
                if (!string.Equals(actualNugetConfig.Source, expectedNugetConfigSource, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{nugetConfigDest} (source '{actualNugetConfig.Source}' vs '{expectedNugetConfigSource}')");
                }
            }

            foreach (var candidateDest in possibleNugetConfigDests)
            {
                if (!string.Equals(candidateDest, nugetConfigDest, StringComparison.OrdinalIgnoreCase) &&
                    actual.TryGetValue(candidateDest, out var staleNugetConfig) &&
                    !string.IsNullOrEmpty(staleNugetConfig.Source))
                {
                    problems.Add($"{candidateDest} (expected absent)");
                }
            }
        }
        else
        {
            foreach (var candidateDest in possibleNugetConfigDests)
            {
                if (actual.TryGetValue(candidateDest, out var staleNugetConfig) &&
                    !string.IsNullOrEmpty(staleNugetConfig.Source))
                {
                    problems.Add($"{candidateDest} (expected absent)");
                }
            }
        }

        var nugetFallbackDest = NormalizeContainerPath(ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
        if (ShouldMountNuGetFallbackPackages(options))
        {
            if (actual.TryGetValue(nugetFallbackDest, out var actualFallbackMount))
            {
                var expectedFallbackSource = NormalizeMountSourcePath(ResolveHostPath(options.NugetFallbackPackagesPath!, options));
                if (!string.Equals(actualFallbackMount.Source, expectedFallbackSource, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{nugetFallbackDest} (source '{actualFallbackMount.Source}' vs '{expectedFallbackSource}')");
                }
            }
        }
        else if (actual.TryGetValue(nugetFallbackDest, out var staleFallbackMount) &&
                 !string.IsNullOrEmpty(staleFallbackMount.Source))
        {
            problems.Add($"{nugetFallbackDest} (expected absent)");
        }

        if (problems.Count > 0)
        {
            return $"Missing/Mismatched mounts: {string.Join(", ", problems)}";
        }

        return null;
    }

    private static string? EvaluateDotnetToolsTmpfsMaskDrift(
        string tmpfsInspectOutput,
        IReadOnlyList<string> mountedDotnetRoots,
        bool expectMask)
    {
        var actualTmpfs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (tmpfsInspectOutput ?? string.Empty).Trim().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = entry.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var destination = NormalizeContainerPath(entry[..separatorIndex]);
            var optionsText = entry[(separatorIndex + 1)..].Trim();
            actualTmpfs[destination] = optionsText;
        }

        var problems = new List<string>();
        foreach (var dotnetRoot in mountedDotnetRoots)
        {
            var toolsDest = $"{dotnetRoot}{DotnetToolsSubdirectorySuffix}";
            if (expectMask)
            {
                if (!actualTmpfs.TryGetValue(toolsDest, out var mountOpts) ||
                    !HasTmpfsOption(mountOpts, ReadOnlyTmpfsOption))
                {
                    problems.Add($"{toolsDest} (missing ro tmpfs mask)");
                }
            }
            else if (actualTmpfs.ContainsKey(toolsDest))
            {
                problems.Add($"{toolsDest} (stale tmpfs mask)");
            }
        }

        return problems.Count > 0
            ? $"Missing/Mismatched mounts: {string.Join(", ", problems)}"
            : null;
    }

    private static bool HasTmpfsOption(string mountOptions, string expectedOption)
    {
        foreach (var part in mountOptions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, expectedOption, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? EvaluateNetworkModeDrift(string networkInspectOutput, bool expectNone)
    {
        var actualMode = (networkInspectOutput ?? string.Empty).Trim();
        if (expectNone)
        {
            return string.Equals(actualMode, NoneNetworkMode, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"Network mode mismatch: '{actualMode}' vs '{NoneNetworkMode}'";
        }

        return string.Equals(actualMode, NoneNetworkMode, StringComparison.OrdinalIgnoreCase)
            ? $"Network mode mismatch: '{actualMode}' vs online network"
            : null;
    }

    private static string? EvaluateBlockedHostsDrift(string extraHostsInspectOutput, IReadOnlyList<string> expectedBlockedHosts)
    {
        var actualHosts = new HashSet<string>(
            (extraHostsInspectOutput ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        var expectedMappings = expectedBlockedHosts
            .Select(host => $"{host}:{BlockedHostLoopbackIp}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!expectedBlockedHosts.Any(h => string.Equals(h, ContainerExecutorOptions.HostDockerInternalHostName, StringComparison.OrdinalIgnoreCase)))
        {
            expectedMappings.Add(ContainerExecutorOptions.HostDockerInternalGatewayMapping);
        }

        var missing = expectedMappings
            .Where(mapping => !actualHosts.Contains(mapping))
            .ToList();

        var loopbackSuffix = $":{BlockedHostLoopbackIp}";
        var unexpected = actualHosts
            .Where(actual => actual.EndsWith(loopbackSuffix, StringComparison.OrdinalIgnoreCase) && !expectedMappings.Contains(actual))
            .ToList();

        if (missing.Count == 0 && unexpected.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        if (missing.Count > 0)
        {
            parts.Add($"missing {string.Join(", ", missing)}");
        }

        if (unexpected.Count > 0)
        {
            parts.Add($"unexpected {string.Join(", ", unexpected)}");
        }

        return $"Blocked hosts mismatch: {string.Join("; ", parts)}";
    }

    private static string? EvaluateRequiredEnvVarDrift(string envInspectOutput, string envVarName, string expectedValue)
    {
        var expectedEntry = $"{envVarName}={expectedValue}";
        var envEntries = (envInspectOutput ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var entry in envEntries)
        {
            if (string.Equals(entry.Trim(), expectedEntry, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return $"Environment mismatch: missing {envVarName}='{expectedValue}'";
    }

    private static string? EvaluateForbiddenEnvVarDrift(string envInspectOutput, string envVarName, string forbiddenValue)
    {
        var envEntries = (envInspectOutput ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var entry in envEntries)
        {
            var trimmed = entry.Trim();
            var eqIdx = trimmed.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var name = trimmed[..eqIdx];
            var value = trimmed[(eqIdx + 1)..];
            if (string.Equals(name, envVarName, StringComparison.Ordinal) &&
                string.Equals(value, forbiddenValue, StringComparison.OrdinalIgnoreCase))
            {
                return $"Environment mismatch: stale {envVarName}='{forbiddenValue}'";
            }
        }

        return null;
    }

    private static string? EvaluateUnexpectedEnvVarDrift(string envInspectOutput, string envVarName)
    {
        var envEntries = (envInspectOutput ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var entry in envEntries)
        {
            var trimmed = entry.Trim();
            var eqIdx = trimmed.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var name = trimmed[..eqIdx];
            var value = trimmed[(eqIdx + 1)..];
            if (string.Equals(name, envVarName, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(value))
            {
                return $"Environment mismatch: stale {envVarName}='{value}'";
            }
        }

        return null;
    }

    private static List<string> NormalizeBlockedHosts(IEnumerable<string>? blockedHosts)
    {
        var result = new List<string>();
        if (blockedHosts == null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawHost in blockedHosts)
        {
            if (string.IsNullOrWhiteSpace(rawHost))
            {
                continue;
            }

            var host = rawHost.Trim();
            if (host.StartsWith('-') ||
                host.Contains(':') ||
                host.Contains('/') ||
                host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new ArgumentException($"Invalid blocked host entry '{host}'.", nameof(blockedHosts));
            }

            if (seen.Add(host))
            {
                result.Add(host);
            }
        }

        return result;
    }

    private static IReadOnlyList<string> GetDotnetRootsRequiringToolsMask(
        IReadOnlyList<ContainerVolumeMount> mounts,
        ContainerExecutorOptions options)
    {
        if (options.MountHostDotnetTools)
        {
            return Array.Empty<string>();
        }

        return GetMountedDotnetRoots(mounts);
    }

    private static IReadOnlyList<string> GetMountedDotnetRoots(IReadOnlyList<ContainerVolumeMount> mounts)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mount in mounts)
        {
            var normPath = NormalizeContainerPath(mount.ContainerPath);
            if ((normPath.EndsWith(DotnetDirectorySuffix, StringComparison.OrdinalIgnoreCase) ||
                 normPath.Equals(ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath, StringComparison.OrdinalIgnoreCase)) &&
                seen.Add(normPath))
            {
                roots.Add(normPath);
            }
        }

        return roots;
    }

    private static string GetUserDotnetContainerPath(ContainerExecutorOptions options) =>
        options.IsRestrictedReadOnly
            ? ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath
            : $"{ContainerExecutorOptions.ContainerHomePath}{DotnetDirectorySuffix}";

    public static bool IsUserDotnetRoot(string trimmedPath)
    {
        var normalized = trimmedPath.Trim().TrimEnd('/', '\\');
        if (normalized.Equals($"~{DotnetDirectorySuffix}", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals($"{WslHomePathHelper.RootHomeDirectory}{DotnetDirectorySuffix}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalized.StartsWith("/home/", StringComparison.OrdinalIgnoreCase) &&
               normalized.EndsWith(DotnetDirectorySuffix, StringComparison.OrdinalIgnoreCase) &&
               !normalized.Equals($"{ContainerExecutorOptions.ContainerHomePath}{DotnetDirectorySuffix}", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveContainerSdkPath(string sdkPath, ContainerExecutorOptions options)
    {
        var trimmed = sdkPath.Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed == "~" || trimmed.StartsWith("~/") || trimmed.StartsWith("~\\") || options.UseWsl)
        {
            var expanded = ResolveHostPath(trimmed, options).TrimEnd('/', '\\');
            return expanded.StartsWith('/') ? expanded : null;
        }

        return trimmed.StartsWith('/') ? trimmed : null;
    }

    public static string ResolveHostPath(string path, ContainerExecutorOptions options)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (options.ExpandTildeInMounts && (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\")))
        {
            var subPath = path.Length > 1 ? path[1..].TrimStart('/', '\\').Replace('\\', '/') : string.Empty;
            if (options.UseWsl)
            {
                if (!string.IsNullOrWhiteSpace(options.WslUserName))
                {
                    var homeDir = WslHomePathHelper.GetLinuxHomeDirectory(options.WslUserName);
                    return string.IsNullOrEmpty(subPath) ? homeDir : $"{homeDir}/{subPath}";
                }

                return string.IsNullOrEmpty(subPath) ? "~" : $"~/{subPath}";
            }

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var hostHome = !string.IsNullOrWhiteSpace(profile) ? profile.Replace('\\', '/').TrimEnd('/') : "~";
            return string.IsNullOrEmpty(subPath) ? hostHome : $"{hostHome}/{subPath}";
        }

        if (options.UseWsl)
        {
            if (Git.WslPathConverter.TryExtractWslUnc(path, out _, out var wslLinuxPath))
            {
                return wslLinuxPath;
            }

            if (path.Contains(":\\") || path.Contains(":/"))
            {
                return Git.WslPathConverter.ToWslPath(path);
            }

            if (path.StartsWith('\\') || path.Contains('\\'))
            {
                var norm = path.Replace('\\', '/');
                if (path.StartsWith('\\') && !norm.StartsWith('/'))
                {
                    norm = "/" + norm;
                }
                return norm;
            }
        }

        return path;
    }

    public static string ResolveContainerWorkingDirectory(string? workingDirectory, ContainerExecutorOptions options)
    {
        var defaultDir = !string.IsNullOrWhiteSpace(options.DefaultWorkingDirectory)
            ? options.DefaultWorkingDirectory
            : (!string.IsNullOrWhiteSpace(options.ContainerWorkspacePath) ? options.ContainerWorkspacePath : "/workspace");

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return defaultDir;
        }

        var targetDir = workingDirectory.Trim();
        if (targetDir == "/workspace" ||
            targetDir == SandboxMountTable.NightwatchVirtualRoot ||
            string.Equals(targetDir, options.ContainerWorkspacePath, StringComparison.OrdinalIgnoreCase))
        {
            return defaultDir;
        }

        if (targetDir == "." || targetDir == "./")
        {
            return defaultDir;
        }

        if (targetDir.Equals("/clone", StringComparison.OrdinalIgnoreCase))
        {
            return defaultDir;
        }

        if (targetDir.StartsWith("/clone/", StringComparison.OrdinalIgnoreCase))
        {
            var rel = targetDir[7..].TrimStart('/');
            return string.IsNullOrEmpty(rel) ? defaultDir : $"{defaultDir}/{rel}";
        }

        if (targetDir.StartsWith("/workspace/", StringComparison.Ordinal) ||
            targetDir.StartsWith("/nightcodeforge/", StringComparison.Ordinal))
        {
            return targetDir;
        }

        if (!Path.IsPathRooted(targetDir) && !targetDir.StartsWith('/') && !targetDir.StartsWith('\\') && !targetDir.Contains(":\\") && !targetDir.Contains(":/"))
        {
            var cleanRel = targetDir.Replace('\\', '/').TrimStart('.', '/');
            return string.IsNullOrEmpty(cleanRel) ? defaultDir : $"{defaultDir}/{cleanRel}";
        }

        var containerWks = !string.IsNullOrWhiteSpace(options.ContainerWorkspacePath)
            ? options.ContainerWorkspacePath
            : "/workspace";

        var normTarget = targetDir.Replace('\\', '/').TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(options.AttachmentsPath) &&
            TryMatchHostOrWslPrefix(normTarget, options.AttachmentsPath, out var attachRel))
        {
            return string.IsNullOrEmpty(attachRel)
                ? AttachmentConstants.VirtualAttachmentsMountPath
                : $"{AttachmentConstants.VirtualAttachmentsMountPath}/{attachRel}";
        }

        if (!string.IsNullOrWhiteSpace(options.CanonicalClonePath) &&
            TryMatchHostOrWslPrefix(normTarget, options.CanonicalClonePath, out var cloneRelFromHost))
        {
            return string.IsNullOrEmpty(cloneRelFromHost)
                ? defaultDir
                : $"{defaultDir}/{cloneRelFromHost}";
        }

        var hostWks = !string.IsNullOrWhiteSpace(options.HostWorkspacePath)
            ? ResolveHostPath(options.HostWorkspacePath, options)
            : null;
        if (!string.IsNullOrWhiteSpace(hostWks) &&
            TryMatchHostOrWslPrefix(normTarget, hostWks, out var wksRel))
        {
            return string.IsNullOrEmpty(wksRel)
                ? defaultDir
                : $"{containerWks}/{wksRel}";
        }

        if (targetDir.Contains(":\\") ||
            targetDir.Contains(":/") ||
            targetDir.StartsWith("/mnt/") ||
            targetDir.StartsWith("/home/") ||
            targetDir.Equals(WslHomePathHelper.RootHomeDirectory, StringComparison.Ordinal) ||
            targetDir.StartsWith(WslHomePathHelper.RootHomeDirectory + "/", StringComparison.Ordinal))
        {
            return defaultDir;
        }

        return targetDir;
    }

    public static string ComputePathEnvironmentVariable(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var pathEntries = new List<string>();

        if (options.ExtraPathDirectories != null)
        {
            pathEntries.AddRange(options.ExtraPathDirectories.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        var isManagedBaseImage = IsManagedBaseImage(options.ContainerImage);

        if (options.MountHostSdks && options.SdkMountPaths != null)
        {
            var resolvedJavaHome = ResolveJavaHomePath(options);
            if (!string.IsNullOrWhiteSpace(resolvedJavaHome))
            {
                pathEntries.Add(resolvedJavaHome.EndsWith("/bin", StringComparison.OrdinalIgnoreCase)
                    ? resolvedJavaHome
                    : $"{resolvedJavaHome}/bin");
            }

            var resolvedAndroidHome = ResolveAndroidHomePath(options);
            if (!string.IsNullOrWhiteSpace(resolvedAndroidHome))
            {
                pathEntries.Add($"{resolvedAndroidHome}/platform-tools");
                pathEntries.Add($"{resolvedAndroidHome}/cmdline-tools/latest/bin");
            }

            var containerHomeDotnet = GetUserDotnetContainerPath(options);
            if (isManagedBaseImage && !string.IsNullOrWhiteSpace(options.DotnetRootPath))
            {
                var primaryDotnetRoot = ResolveDotnetRootCandidate(options.DotnetRootPath, options);
                if (!string.IsNullOrEmpty(primaryDotnetRoot))
                {
                    if (options.MountHostDotnetTools)
                    {
                        var primaryToolsDir = primaryDotnetRoot.Equals(containerHomeDotnet, StringComparison.OrdinalIgnoreCase) ||
                                              primaryDotnetRoot.EndsWith(DotnetDirectorySuffix, StringComparison.OrdinalIgnoreCase)
                            ? $"{primaryDotnetRoot}{DotnetToolsSubdirectorySuffix}"
                            : $"{WslHomePathHelper.RootHomeDirectory}{DotnetDirectorySuffix}{DotnetToolsSubdirectorySuffix}";
                        pathEntries.Add(primaryToolsDir);
                    }

                    pathEntries.Add(primaryDotnetRoot);
                }
            }

            var userDotnetRoots = isManagedBaseImage
                ? options.SdkMountPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p =>
                    {
                        var resolvedContainer = ResolveContainerSdkPath(p, options);
                        if (resolvedContainer != null && IsUserDotnetRoot(resolvedContainer))
                        {
                            return resolvedContainer;
                        }

                        var rawTrimmed = p.Trim().TrimEnd('/');
                        return IsUserDotnetRoot(rawTrimmed) ? rawTrimmed : null;
                    })
                    .Where(p => p != null)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)!
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var sdk in options.SdkMountPaths)
            {
                if (string.IsNullOrWhiteSpace(sdk)) continue;
                var rawTrimmed = sdk.Trim().TrimEnd('/');
                var trimmedSdk = ResolveContainerSdkPath(sdk, options)
                    ?? (IsUserDotnetRoot(rawTrimmed) || rawTrimmed.Equals($"~{DotnetToolsDirectorySuffix}", StringComparison.OrdinalIgnoreCase)
                        ? rawTrimmed
                        : null);
                if (string.IsNullOrEmpty(trimmedSdk)) continue;

                if (trimmedSdk.StartsWith("/etc/", StringComparison.OrdinalIgnoreCase) ||
                    trimmedSdk.Equals("/etc", StringComparison.OrdinalIgnoreCase) ||
                    trimmedSdk.StartsWith("/usr/share/fonts", StringComparison.OrdinalIgnoreCase) ||
                    IsHostMultiarchSharedLibraryPath(trimmedSdk) ||
                    (!isManagedBaseImage && (IsHostDotnetSdkPath(trimmedSdk) || IsHostDotnetSdkPath(rawTrimmed))) ||
                    trimmedSdk.Equals("/usr/lib/snapd", StringComparison.OrdinalIgnoreCase) ||
                    trimmedSdk.StartsWith("/snap", StringComparison.OrdinalIgnoreCase) ||
                    IsRustupHomePath(trimmedSdk))
                {
                    continue;
                }

                if (trimmedSdk.EndsWith(DotnetToolsDirectorySuffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (!options.MountHostDotnetTools)
                    {
                        continue;
                    }

                    var parentDotnet = trimmedSdk[..^DotnetToolsSubdirectorySuffix.Length];
                    if (userDotnetRoots.Contains(parentDotnet))
                    {
                        pathEntries.Add($"{containerHomeDotnet}{DotnetToolsSubdirectorySuffix}");
                        continue;
                    }

                    if (!trimmedSdk.StartsWith('/'))
                    {
                        continue;
                    }
                }

                if (trimmedSdk.EndsWith(DotnetDirectorySuffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (userDotnetRoots.Contains(trimmedSdk))
                    {
                        if (options.MountHostDotnetTools)
                        {
                            pathEntries.Add($"{containerHomeDotnet}{DotnetToolsSubdirectorySuffix}");
                        }
                        pathEntries.Add(containerHomeDotnet);
                    }
                    else
                    {
                        if (options.MountHostDotnetTools)
                        {
                            pathEntries.Add($"{trimmedSdk}{DotnetToolsSubdirectorySuffix}");
                        }
                        pathEntries.Add(trimmedSdk);
                    }
                }
                else if (trimmedSdk.EndsWith("/dotnet", StringComparison.OrdinalIgnoreCase) || trimmedSdk == "/usr/share/dotnet")
                {
                    pathEntries.Add(trimmedSdk);
                    if (options.MountHostDotnetTools)
                    {
                        pathEntries.Add("/root/.dotnet/tools");
                    }
                }
                else if (trimmedSdk.Contains("jvm", StringComparison.OrdinalIgnoreCase) ||
                         trimmedSdk.Contains("jdk", StringComparison.OrdinalIgnoreCase))
                {
                    if (trimmedSdk.Equals("/usr/lib/jvm", StringComparison.OrdinalIgnoreCase))
                    {
                        pathEntries.Add("/usr/lib/jvm/default-java/bin");
                    }
                    else
                    {
                        pathEntries.Add(trimmedSdk.EndsWith("/bin", StringComparison.OrdinalIgnoreCase)
                            ? trimmedSdk
                            : $"{trimmedSdk}/bin");
                    }
                }
                else if (trimmedSdk.Contains("android", StringComparison.OrdinalIgnoreCase))
                {
                    if (trimmedSdk.EndsWith("/cmdline-tools/latest", StringComparison.OrdinalIgnoreCase))
                    {
                        pathEntries.Add($"{trimmedSdk}/bin");
                    }
                    else if (trimmedSdk.EndsWith("/platform-tools", StringComparison.OrdinalIgnoreCase))
                    {
                        pathEntries.Add(trimmedSdk);
                    }
                    else
                    {
                        pathEntries.Add($"{trimmedSdk}/platform-tools");
                        pathEntries.Add($"{trimmedSdk}/cmdline-tools/latest/bin");
                    }
                }
                else if (trimmedSdk.Contains("/toolchains/", StringComparison.OrdinalIgnoreCase))
                {
                    pathEntries.Add(trimmedSdk.EndsWith("/bin", StringComparison.OrdinalIgnoreCase)
                        ? trimmedSdk
                        : $"{trimmedSdk}/bin");
                }
                else if (trimmedSdk.EndsWith("/bin", StringComparison.OrdinalIgnoreCase))
                {
                    pathEntries.Add(trimmedSdk);
                }
                else if (trimmedSdk.Contains("cargo", StringComparison.OrdinalIgnoreCase) ||
                         trimmedSdk.Contains("go", StringComparison.OrdinalIgnoreCase) ||
                         trimmedSdk.Contains("node", StringComparison.OrdinalIgnoreCase) ||
                         trimmedSdk.Contains("nvm", StringComparison.OrdinalIgnoreCase))
                {
                    pathEntries.Add($"{trimmedSdk}/bin");
                    pathEntries.Add(trimmedSdk);
                }
                else
                {
                    pathEntries.Add(trimmedSdk);
                }
            }
        }
        else
        {
            if (isManagedBaseImage)
            {
                pathEntries.Add("/usr/share/dotnet");
            }

            if (options.MountHostDotnetTools)
            {
                pathEntries.Add("/root/.dotnet/tools");
            }
        }

        if (options.MountHostDotnetTools)
        {
            pathEntries.Add(ContainerExecutorOptions.HostDotnetToolsContainerPath);
            pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}{DotnetToolsDirectorySuffix}");
        }
        pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}/.local/bin");
        pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}/.cargo/bin");
        if (options.MountHostDotnetTools)
        {
            pathEntries.Add($"/root{DotnetToolsDirectorySuffix}");
        }
        pathEntries.Add("/root/.local/bin");
        pathEntries.Add("/root/.cargo/bin");
        pathEntries.Add("/root/.npm-global/bin");

        pathEntries.Add("/usr/local/sbin");
        pathEntries.Add("/usr/local/bin");
        pathEntries.Add("/usr/sbin");
        pathEntries.Add("/usr/bin");
        pathEntries.Add("/sbin");
        pathEntries.Add("/bin");

        var distinct = new List<string>();
        foreach (var entry in pathEntries)
        {
            var trimmed = entry.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !distinct.Contains(trimmed, StringComparer.Ordinal))
            {
                distinct.Add(trimmed);
            }
        }

        return string.Join(":", distinct);
    }

    public static string? ResolveRustupHomePath(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.MountHostSdks || options.SdkMountPaths == null)
        {
            return null;
        }

        foreach (var sdk in options.SdkMountPaths)
        {
            if (string.IsNullOrWhiteSpace(sdk))
            {
                continue;
            }

            var resolved = ResolveContainerSdkPath(sdk, options);
            if (!string.IsNullOrEmpty(resolved) && IsRustupHomePath(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    public static string? ResolveJavaHomePath(ContainerExecutorOptions options) =>
        ResolveMountedSdkHomePath(options.JavaHomePath, options);

    public static string? ResolveAndroidHomePath(ContainerExecutorOptions options) =>
        ResolveMountedSdkHomePath(options.AndroidHomePath, options);

    public static IReadOnlyList<(string Name, string Value)> ResolveHostSdkEnvironmentVariables(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var envVars = new List<(string Name, string Value)>();

        var rustupHome = ResolveRustupHomePath(options);
        if (!string.IsNullOrWhiteSpace(rustupHome))
        {
            envVars.Add((ContainerExecutorOptions.RustupHomeEnvVarName, rustupHome));
        }

        var javaHome = ResolveJavaHomePath(options);
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            envVars.Add((ContainerExecutorOptions.JavaHomeEnvVarName, javaHome));
        }

        var androidHome = ResolveAndroidHomePath(options);
        if (!string.IsNullOrWhiteSpace(androidHome))
        {
            envVars.Add((ContainerExecutorOptions.AndroidHomeEnvVarName, androidHome));
            envVars.Add((ContainerExecutorOptions.AndroidSdkRootEnvVarName, androidHome));
        }

        return envVars;
    }

    private static string? ResolveMountedSdkHomePath(string? configuredPath, ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.MountHostSdks || string.IsNullOrWhiteSpace(configuredPath) || options.SdkMountPaths == null)
        {
            return null;
        }

        var resolved = ResolveContainerSdkPath(configuredPath, options);
        if (string.IsNullOrEmpty(resolved))
        {
            return null;
        }

        var normResolved = NormalizeContainerPath(resolved);
        var (candidates, _) = ResolveSdkMountCandidates(options, existingContainerPaths: null);
        foreach (var candidate in candidates)
        {
            if (candidate.IsUserDotnetRoot)
            {
                continue;
            }

            if (normResolved.Equals(candidate.NormSdk, StringComparison.OrdinalIgnoreCase) ||
                normResolved.StartsWith(candidate.NormSdk + "/", StringComparison.OrdinalIgnoreCase))
            {
                return normResolved;
            }
        }

        return null;
    }

    private static (List<SdkMountCandidate> Candidates, HashSet<string> ReadOnlySdkRoots) ResolveSdkMountCandidates(
        ContainerExecutorOptions options,
        HashSet<string>? existingContainerPaths)
    {
        var isManagedBaseImage = IsManagedBaseImage(options.ContainerImage);
        var userDotnetRoots = isManagedBaseImage
            ? options.SdkMountPaths!
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p =>
                {
                    var resolvedContainer = ResolveContainerSdkPath(p, options);
                    if (resolvedContainer != null && IsUserDotnetRoot(resolvedContainer))
                    {
                        return resolvedContainer;
                    }

                    var rawTrimmed = p.Trim().TrimEnd('/');
                    return IsUserDotnetRoot(rawTrimmed) ? rawTrimmed : null;
                })
                .Where(p => p != null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)!
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rustupHomes = options.SdkMountPaths!
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => NormalizeContainerPath(ResolveHostPath(p, options)))
            .Where(IsRustupHomePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidateSdkMounts = new List<SdkMountCandidate>();
        var readOnlySdkRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sdkPath in options.SdkMountPaths!)
        {
            if (string.IsNullOrWhiteSpace(sdkPath))
            {
                continue;
            }

            var rawTrimmed = sdkPath.Trim().TrimEnd('/');
            var containerSdkPath = ResolveContainerSdkPath(sdkPath, options);
            var trimmedSdk = containerSdkPath ?? (IsUserDotnetRoot(rawTrimmed) || rawTrimmed.Equals($"~{DotnetToolsDirectorySuffix}", StringComparison.OrdinalIgnoreCase)
                ? rawTrimmed
                : null);
            if (trimmedSdk == null)
            {
                continue;
            }

            var normSdk = NormalizeContainerPath(trimmedSdk);
            if (IsHostMultiarchSharedLibraryPath(normSdk))
            {
                continue;
            }

            if (!isManagedBaseImage && (IsHostDotnetSdkPath(normSdk) || IsHostDotnetSdkPath(rawTrimmed)))
            {
                continue;
            }

            if (trimmedSdk.EndsWith(DotnetToolsDirectorySuffix, StringComparison.OrdinalIgnoreCase))
            {
                if (!options.MountHostDotnetTools)
                {
                    continue;
                }

                var parentDotnet = trimmedSdk[..^DotnetToolsSubdirectorySuffix.Length];
                if (userDotnetRoots.Contains(parentDotnet) || !trimmedSdk.StartsWith('/'))
                {
                    continue;
                }
            }

            var resolvedHostSdk = ResolveHostPath(sdkPath, options);
            var normResolvedHostSdk = NormalizeContainerPath(resolvedHostSdk);
            if (!IsRustupHomePath(normResolvedHostSdk) &&
                rustupHomes.Any(home => normResolvedHostSdk.StartsWith(home + "/", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isUserDotnetRoot = userDotnetRoots.Contains(trimmedSdk);
            candidateSdkMounts.Add(new SdkMountCandidate(resolvedHostSdk, normResolvedHostSdk, trimmedSdk, normSdk, isUserDotnetRoot));

            if (!isUserDotnetRoot &&
                (existingContainerPaths == null || !existingContainerPaths.Contains(normSdk)) &&
                normResolvedHostSdk.Equals(normSdk, StringComparison.OrdinalIgnoreCase))
            {
                readOnlySdkRoots.Add(normSdk);
            }
        }

        return (candidateSdkMounts, readOnlySdkRoots);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> is a host OS multiarch shared-library directory
    /// (such as <c>/usr/lib/x86_64-linux-gnu</c>, <c>/usr/lib/aarch64-linux-gnu</c>, or <c>/lib/*-linux-gnu*</c>).
    /// </summary>
    public static bool IsHostMultiarchSharedLibraryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var norm = NormalizeContainerPath(path);
        string? remainder = null;
        if (norm.StartsWith("/usr/lib/", StringComparison.OrdinalIgnoreCase))
        {
            remainder = norm["/usr/lib/".Length..];
        }
        else if (norm.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase))
        {
            remainder = norm["/lib/".Length..];
        }

        if (string.IsNullOrEmpty(remainder))
        {
            return false;
        }

        var slashIndex = remainder.IndexOf('/');
        var firstSegment = slashIndex >= 0 ? remainder[..slashIndex] : remainder;
        return firstSegment.Contains("-linux-gnu", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRustupHomePath(string trimmedPath) =>
        trimmedPath.EndsWith("/.rustup", StringComparison.OrdinalIgnoreCase) ||
        trimmedPath.EndsWith("/rustup", StringComparison.OrdinalIgnoreCase);

    public static string ResolveDotnetRootPath(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.MountHostSdks)
        {
            return "/usr/share/dotnet";
        }

        if (!string.IsNullOrWhiteSpace(options.DotnetRootPath))
        {
            var explicitCandidate = ResolveDotnetRootCandidate(options.DotnetRootPath, options);
            if (explicitCandidate != null)
            {
                return explicitCandidate;
            }
        }

        if (options.SdkMountPaths != null)
        {
            foreach (var sdkPath in options.SdkMountPaths)
            {
                if (string.IsNullOrWhiteSpace(sdkPath))
                {
                    continue;
                }

                var candidate = ResolveDotnetRootCandidate(sdkPath, options);
                if (candidate != null)
                {
                    return candidate;
                }
            }
        }

        return "/usr/share/dotnet";
    }

    private static string? ResolveDotnetRootCandidate(string sdkPath, ContainerExecutorOptions options)
    {
        var rawTrimmed = sdkPath.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(rawTrimmed))
        {
            return null;
        }

        var resolved = ResolveContainerSdkPath(sdkPath, options);
        if (resolved != null && IsUserDotnetRoot(resolved))
        {
            return GetUserDotnetContainerPath(options);
        }

        if (IsUserDotnetRoot(rawTrimmed))
        {
            return GetUserDotnetContainerPath(options);
        }

        if (resolved == null || resolved.EndsWith(DotnetToolsDirectorySuffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (resolved.Equals("/usr/lib/dotnet", StringComparison.OrdinalIgnoreCase) ||
            resolved.Equals("/usr/share/dotnet", StringComparison.OrdinalIgnoreCase) ||
            resolved.Equals(ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath, StringComparison.OrdinalIgnoreCase) ||
            resolved.Equals($"{ContainerExecutorOptions.ContainerHomePath}{DotnetDirectorySuffix}", StringComparison.OrdinalIgnoreCase) ||
            (resolved.EndsWith("/dotnet", StringComparison.OrdinalIgnoreCase) &&
             !resolved.StartsWith($"{SandboxMountTable.WorkspaceVirtualRoot}/", StringComparison.OrdinalIgnoreCase) &&
             !resolved.StartsWith($"{SandboxMountTable.NightwatchVirtualRoot}/", StringComparison.OrdinalIgnoreCase)))
        {
            return resolved;
        }

        return null;
    }

    public static List<string> BuildDockerRunArgs(ContainerExecutorOptions options)
    {
        var args = new List<string> { "run", "-d" };

        if (!string.IsNullOrWhiteSpace(options.ContainerNameOrId))
        {
            args.AddRange(["--name", options.ContainerNameOrId]);
        }

        var isManagedBaseImage = IsManagedBaseImage(options.ContainerImage);
        var containerHome = ResolveContainerHomePath(options);
        var containerLocale = isManagedBaseImage
            ? ContainerExecutorOptions.ManagedBaseImageLocale
            : ContainerExecutorOptions.CustomImageFallbackLocale;
        var vsTestArtifactsBaseDir = isManagedBaseImage
            ? ContainerExecutorOptions.ContainerVsTestArtifactsBaseDirectory
            : $"{containerHome}/{ContainerExecutorOptions.VsTestArtifactsSubDirectoryName}";

        var computedPath = ComputePathEnvironmentVariable(options);
        args.AddRange(["-e", $"PATH={computedPath}"]);
        args.AddRange(["-e", $"HOME={containerHome}"]);
        args.AddRange(["-e", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0"]);
        args.AddRange(["-e", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.NoLogoEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}={DotNetCliEnvironmentConstants.EnglishUiLanguage}"]);
        args.AddRange(["-e", $"{ContainerExecutorOptions.DotNetRollForwardEnvVar}={ContainerExecutorOptions.DotNetRollForwardLatestMajor}"]);
        args.AddRange(["-e", $"{ContainerExecutorOptions.VsTestArtifactsBaseDirectoryEnvVar}={vsTestArtifactsBaseDir}"]);
        args.AddRange(["-e", $"LANG={containerLocale}"]);
        args.AddRange(["-e", $"LC_ALL={containerLocale}"]);

        if (isManagedBaseImage)
        {
            args.AddRange(["-e", $"{ContainerExecutorOptions.DotNetRootEnvVarName}={ResolveDotnetRootPath(options)}"]);
        }

        foreach (var (envVarName, envValue) in ResolveHostSdkEnvironmentVariables(options))
        {
            args.AddRange(["-e", $"{envVarName}={envValue}"]);
        }

        if (options.MountPackageCaches)
        {
            var isOffline = options.IsRestrictedReadOnly || options.DisableNetwork;
            foreach (var (name, value) in ContainerExecutorOptions.PackageCacheEnvironment)
            {
                if (string.Equals(name, ContainerExecutorOptions.CargoHomeEnvVarName, StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(options.CargoCachePath))
                {
                    continue;
                }

                var effectiveValue = isOffline && string.Equals(name, ContainerExecutorOptions.NpmCacheEnvVarName, StringComparison.Ordinal)
                    ? ContainerExecutorOptions.FallbackNpmCachePath
                    : value;

                args.AddRange(["-e", $"{name}={effectiveValue}"]);
            }

            if (ShouldMountNuGetFallbackPackages(options))
            {
                args.AddRange([
                    "-e",
                    $"{ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName}={ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}"
                ]);
            }

            if (ShouldUseOfflineNuGetRestore(options))
            {
                args.AddRange([
                    "-e",
                    $"{ContainerExecutorOptions.RestoreSourcesEnvVarName}={BuildOfflineRestoreSources(options)}"
                ]);
                args.AddRange([
                    "-e",
                    $"{ContainerExecutorOptions.RestoreIgnoreFailedSourcesEnvVarName}={ContainerExecutorOptions.RestoreIgnoreFailedSourcesTrueValue}"
                ]);
            }
        }

        var mounts = BuildVolumeMounts(options);
        foreach (var mount in mounts)
        {
            args.Add("-v");
            args.Add(mount.ToString());
        }

        foreach (var dotnetRoot in GetDotnetRootsRequiringToolsMask(mounts, options))
        {
            args.AddRange(["--tmpfs", $"{dotnetRoot}{DotnetToolsSubdirectorySuffix}:{ReadOnlyTmpfsOption},noexec,nosuid,size=1m"]);
        }

        var workDir = !string.IsNullOrWhiteSpace(options.DefaultWorkingDirectory)
            ? options.DefaultWorkingDirectory
            : options.ContainerWorkspacePath;
        if (!string.IsNullOrWhiteSpace(workDir))
        {
            args.AddRange(["-w", workDir]);
        }

        var effectiveUser = options.IsRestrictedReadOnly
            ? ContainerExecutorOptions.RestrictedReadOnlyUserUidGid
            : options.UserUidGid;

        if (!string.IsNullOrWhiteSpace(effectiveUser))
        {
            args.AddRange(["--user", effectiveUser]);
        }

        if (!string.IsNullOrWhiteSpace(options.SharedMemorySize))
        {
            args.AddRange(["--shm-size", options.SharedMemorySize]);
        }

        args.AddRange(["--ulimit", "core=0"]);
        args.Add("--init");

        if (options.PidsLimit > 0)
        {
            args.AddRange(["--pids-limit", options.PidsLimit.ToString()]);
        }

        if (options.IsRestrictedReadOnly || options.DisableNetwork)
        {
            args.AddRange(["--network", NoneNetworkMode]);
            args.AddRange(["-e", $"{ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}"]);
            args.AddRange(["-e", $"{ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}"]);
        }
        else
        {
            var blockedHosts = NormalizeBlockedHosts(options.BlockedHosts);
            if (!blockedHosts.Any(h => string.Equals(h, ContainerExecutorOptions.HostDockerInternalHostName, StringComparison.OrdinalIgnoreCase)))
            {
                args.AddRange(["--add-host", ContainerExecutorOptions.HostDockerInternalGatewayMapping]);
            }

            foreach (var host in blockedHosts)
            {
                args.AddRange(["--add-host", $"{host}:{BlockedHostLoopbackIp}"]);
            }
        }

        if (options.IsRestrictedReadOnly)
        {
            args.AddRange(["--read-only"]);
            if (!mounts.Any(m => string.Equals(NormalizeContainerPath(m.ContainerPath), "/tmp", StringComparison.OrdinalIgnoreCase)))
            {
                args.AddRange(["--tmpfs", "/tmp:rw,noexec,nosuid,size=32m"]);
            }
            args.AddRange(["--tmpfs", $"{ContainerExecutorOptions.ContainerHomePath}:rw,noexec,nosuid,size=16m"]);
            args.AddRange(["--cap-drop=ALL"]);
            args.AddRange(["--security-opt", "no-new-privileges:true"]);
        }

        var image = !string.IsNullOrWhiteSpace(options.ContainerImage)
            ? options.ContainerImage
            : ContainerExecutorOptions.DefaultAgentBaseImage;
        args.Add(image);

        args.AddRange(["tail", "-f", "/dev/null"]);
        return args;
    }

    public static ProcessStartSpec BuildDockerProcessSpec(
        ContainerExecutorOptions options,
        IEnumerable<string> dockerArgs,
        int timeoutSeconds = 10,
        string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dockerArgs);

        var argsList = dockerArgs.ToList();

        if (options.UseWsl)
        {
            var wslArgs = new List<string>();
            if (!string.IsNullOrWhiteSpace(options.WslDistribution))
            {
                wslArgs.AddRange(["-d", options.WslDistribution.Trim()]);
            }
            wslArgs.AddRange(["--", options.ShellExecutable]);
            wslArgs.AddRange(argsList);

            return new ProcessStartSpec
            {
                FileName = options.WslExecutable,
                ArgumentList = wslArgs,
                WorkingDirectory = workingDirectory,
                TimeoutSeconds = timeoutSeconds
            };
        }

        return new ProcessStartSpec
        {
            FileName = options.ShellExecutable,
            ArgumentList = argsList,
            WorkingDirectory = workingDirectory,
            TimeoutSeconds = timeoutSeconds
        };
    }

    public static (string Executable, string Arguments) BuildDockerCommand(
        string dockerCommand,
        bool useWsl = false,
        string? wslDistribution = null,
        string shellExecutable = "docker",
        string wslExecutable = "wsl.exe")
    {
        if (useWsl)
        {
            var distroArg = !string.IsNullOrWhiteSpace(wslDistribution)
                ? $"-d {wslDistribution.Trim()} "
                : string.Empty;
            return (wslExecutable, $"{distroArg}-- {shellExecutable} {dockerCommand}".Trim());
        }

        return (shellExecutable, dockerCommand);
    }

    public static ProcessStartSpec BuildDockerRunProcessSpec(ContainerExecutorOptions options)
    {
        var runArgs = BuildDockerRunArgs(options);

        if (options.UseWsl)
        {
            var wslArgs = new List<string>();
            if (!string.IsNullOrWhiteSpace(options.WslDistribution))
            {
                wslArgs.AddRange(["-d", options.WslDistribution]);
            }
            wslArgs.AddRange(["--", options.ShellExecutable]);
            wslArgs.AddRange(runArgs);

            return new ProcessStartSpec
            {
                FileName = options.WslExecutable,
                ArgumentList = wslArgs,
                TimeoutSeconds = options.DefaultTimeoutSeconds
            };
        }

        return new ProcessStartSpec
        {
            FileName = options.ShellExecutable,
            ArgumentList = runArgs,
            TimeoutSeconds = options.DefaultTimeoutSeconds
        };
    }

    public static (string Executable, string Arguments) BuildDockerRunCommand(ContainerExecutorOptions options)
    {
        var runArgs = BuildDockerRunArgs(options);
        var formattedArgs = string.Join(" ", runArgs.Select(arg => arg.Contains(' ') ? $"\"{arg}\"" : arg));
        return BuildDockerCommand(formattedArgs, options.UseWsl, options.WslDistribution, options.ShellExecutable, options.WslExecutable);
    }

    public static ProcessStartInfo BuildDockerRunProcessStartInfo(ContainerExecutorOptions options)
    {
        var (exe, args) = BuildDockerRunCommand(options);
        return new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    /// <summary>
    /// Returns the deterministic container <c>HOME</c> path for the configured image.
    /// </summary>
    public static string ResolveContainerHomePath(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return IsManagedBaseImage(options.ContainerImage)
            ? ContainerExecutorOptions.ContainerHomePath
            : ResolveDeterministicTmpHomePath(options);
    }

    /// <summary>
    /// Returns the deterministic fallback <c>/tmp/ncf-home</c> (or <c>/tmp/ncf-home-&lt;uid&gt;</c>) path
    /// that can be resolved consistently at both <c>docker run</c> mount time and shell preamble time.
    /// </summary>
    public static string ResolveDeterministicTmpHomePath(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var effectiveUser = options.IsRestrictedReadOnly
            ? ContainerExecutorOptions.RestrictedReadOnlyUserUidGid
            : options.UserUidGid;

        if (!string.IsNullOrWhiteSpace(effectiveUser))
        {
            var colonIdx = effectiveUser.IndexOf(':');
            var uidSegment = (colonIdx >= 0 ? effectiveUser[..colonIdx] : effectiveUser).Trim();
            if (int.TryParse(uidSegment, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid >= 0)
            {
                return $"{ContainerExecutorOptions.CustomImageHomePrefix}-{uid}";
            }
        }

        return ContainerExecutorOptions.CustomImageHomePrefix;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> targets a host <c>.NET</c> SDK or runtime installation.
    /// </summary>
    public static bool IsHostDotnetSdkPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var norm = NormalizeContainerPath(path);
        if (norm.Equals(ContainerExecutorOptions.HostDotnetToolsContainerPath, StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(DotnetToolsDirectorySuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var containerHomeDotnet = $"{ContainerExecutorOptions.ContainerHomePath}{DotnetDirectorySuffix}";
        var rootHomeDotnet = $"{WslHomePathHelper.RootHomeDirectory}{DotnetDirectorySuffix}";
        var tildeDotnet = $"~{DotnetDirectorySuffix}";

        return MatchesPathOrSubpath(norm, "/usr/share/dotnet") ||
               MatchesPathOrSubpath(norm, "/usr/lib/dotnet") ||
               MatchesPathOrSubpath(norm, ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath) ||
               MatchesPathOrSubpath(norm, containerHomeDotnet) ||
               MatchesPathOrSubpath(norm, rootHomeDotnet) ||
               MatchesPathOrSubpath(norm, tildeDotnet) ||
               IsUserDotnetRoot(norm) ||
               (norm.StartsWith("/home/", StringComparison.OrdinalIgnoreCase) &&
                norm.Contains($"{DotnetDirectorySuffix}/", StringComparison.OrdinalIgnoreCase)) ||
               (norm.EndsWith("/dotnet", StringComparison.OrdinalIgnoreCase) &&
                !norm.StartsWith($"{SandboxMountTable.WorkspaceVirtualRoot}/", StringComparison.OrdinalIgnoreCase) &&
                !norm.StartsWith($"{SandboxMountTable.NightwatchVirtualRoot}/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesPathOrSubpath(string normalizedPath, string rootPath) =>
        normalizedPath.Equals(rootPath, StringComparison.OrdinalIgnoreCase) ||
        normalizedPath.StartsWith(rootPath + "/", StringComparison.OrdinalIgnoreCase);

    private static bool TryResolveInWorkspaceCloneSubPath(
        ContainerExecutorOptions options,
        out string hostClonePath,
        out string containerClonePath,
        out string relativeSubPath)
    {
        hostClonePath = string.Empty;
        containerClonePath = string.Empty;
        relativeSubPath = string.Empty;

        if (string.IsNullOrWhiteSpace(options.HostWorkspacePath) ||
            string.IsNullOrWhiteSpace(options.CanonicalClonePath))
        {
            return false;
        }

        var hostWks = ResolveHostPath(options.HostWorkspacePath, options);
        var normHost = hostWks.Replace('\\', '/').TrimEnd('/');
        var containerWks = !string.IsNullOrWhiteSpace(options.ContainerWorkspacePath)
            ? options.ContainerWorkspacePath
            : "/workspace";
        var normContainer = containerWks.Replace('\\', '/').TrimEnd('/');

        var normClone = ResolveHostPath(options.CanonicalClonePath, options).Replace('\\', '/').TrimEnd('/');
        if (!normClone.StartsWith(normHost + "/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        relativeSubPath = normClone[(normHost.Length + 1)..].Trim('/');
        if (string.IsNullOrEmpty(relativeSubPath))
        {
            return false;
        }

        hostClonePath = normClone;
        containerClonePath = $"{normContainer}/{relativeSubPath}";
        return true;
    }

    /// <summary>
    /// Returns the container path where <c>NuGet.Config</c> is mounted for the configured image.
    /// </summary>
    public static string ResolveNuGetConfigContainerPath(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return IsManagedBaseImage(options.ContainerImage)
            ? $"{ContainerExecutorOptions.ContainerHomePath}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}"
            : ContainerExecutorOptions.CustomImageNuGetConfigContainerPath;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <c>NuGet.Config</c> should be bind-mounted into the container.
    /// </summary>
    public static bool ShouldMountNuGetConfig(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return !string.IsNullOrWhiteSpace(options.NugetConfigPath) &&
               !options.IsRestrictedReadOnly &&
               options.Scope?.ScopeKind != SandboxScopeKind.SystemNightwatch;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the host NuGet fallback package cache should be mounted and exposed via <c>NUGET_FALLBACK_PACKAGES</c>.
    /// </summary>
    public static bool ShouldMountNuGetFallbackPackages(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.MountPackageCaches &&
               !string.IsNullOrWhiteSpace(options.NugetFallbackPackagesPath) &&
               options.Scope?.ScopeKind != SandboxScopeKind.SystemNightwatch;
    }

    /// <summary>
    /// Returns <see langword="true"/> when offline NuGet restore overrides (<c>RestoreSources</c> and <c>RestoreIgnoreFailedSources</c>)
    /// should be exported so repo-level HTTP(S) feeds cannot trigger <c>NU1301</c>.
    /// </summary>
    public static bool ShouldUseOfflineNuGetRestore(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return (options.DisableNetwork || options.AirGappedMode) &&
               options.MountPackageCaches &&
               !options.IsRestrictedReadOnly &&
               options.Scope?.ScopeKind != SandboxScopeKind.SystemNightwatch;
    }

    /// <summary>
    /// Builds the semicolon-delimited offline <c>RestoreSources</c> value targeting mounted container caches.
    /// </summary>
    public static string BuildOfflineRestoreSources(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ShouldMountNuGetFallbackPackages(options)
            ? $"{ContainerExecutorOptions.ContainerNuGetCachePath};{ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}"
            : ContainerExecutorOptions.ContainerNuGetCachePath;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the configured image is a managed NightCodeForge base image (<c>ncf-agent-base*</c> or <c>nightcodeforge-agent*</c>).
    /// </summary>
    public static bool IsManagedBaseImage(string? containerImage)
    {
        var image = !string.IsNullOrWhiteSpace(containerImage)
            ? containerImage.Trim()
            : ContainerExecutorOptions.DefaultAgentBaseImage;

        return image.StartsWith("ncf-agent-base", StringComparison.OrdinalIgnoreCase) ||
               image.StartsWith("nightcodeforge-agent", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds an actionable diagnostic message when launching the Docker CLI executable itself fails.
    /// </summary>
    public static string BuildMissingDockerExecutableMessage(ContainerExecutorOptions options, string? underlyingError = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var distroLabel = !string.IsNullOrWhiteSpace(options.WslDistribution)
            ? options.WslDistribution.Trim()
            : "default";

        var baseMsg = options.UseWsl
            ? $"Docker CLI '{options.ShellExecutable}' could not be launched in WSL distro '{distroLabel}'. " +
              $"Install and start Docker Engine inside WSL distribution '{distroLabel}' (e.g. 'sudo service docker start' or 'sudo systemctl start docker')."
            : $"Docker CLI executable '{options.ShellExecutable}' could not be found or launched. " +
              "Install Docker and ensure it is available on PATH.";

        return string.IsNullOrWhiteSpace(underlyingError)
            ? baseMsg
            : $"{baseMsg} Details: {underlyingError.Trim()}";
    }

    /// <summary>
    /// Classifies Docker CLI/daemon availability failures across WSL integration missing/disabled stubs,
    /// <c>/var/run/docker.sock</c> permission denied, and stopped/unreachable Docker daemon.
    /// </summary>
    public static bool TryDiagnoseDockerAvailabilityFailure(
        int exitCode,
        string? standardOutput,
        string? standardError,
        ContainerExecutorOptions options,
        out string diagnosticMessage)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (exitCode == 0)
        {
            diagnosticMessage = string.Empty;
            return false;
        }

        var combined = $"{standardError ?? string.Empty}\n{standardOutput ?? string.Empty}".Trim();
        var distroLabel = !string.IsNullOrWhiteSpace(options.WslDistribution)
            ? options.WslDistribution.Trim()
            : "default";

        var hasDaemonOrBuildResponse =
            combined.Contains("error response from daemon", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("oci runtime", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("did not complete successfully", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("executor failed running", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("failed to solve", StringComparison.OrdinalIgnoreCase);

        // 1. Permission denied on /var/run/docker.sock (check BEFORE generic daemon-connect messages,
        //    because Docker's permission denied message also mentions "connect" and "docker daemon").
        var hasPermissionDenied = combined.Contains("permission denied", StringComparison.OrdinalIgnoreCase);
        if (hasPermissionDenied &&
            (combined.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("docker daemon", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("docker socket", StringComparison.OrdinalIgnoreCase) ||
             (combined.Contains("unix://", StringComparison.OrdinalIgnoreCase) &&
              combined.Contains("docker", StringComparison.OrdinalIgnoreCase))))
        {
            diagnosticMessage = options.UseWsl
                ? $"Permission denied accessing the Docker socket (/var/run/docker.sock) in WSL distro '{distroLabel}'. " +
                  "Add your user to the 'docker' group (`sudo usermod -aG docker $USER`) and restart the WSL distro (`wsl --terminate " +
                  $"{distroLabel}`)." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}")
                : "Permission denied accessing the Docker socket (/var/run/docker.sock). " +
                  "Add your user to the 'docker' group (`sudo usermod -aG docker $USER`) and start a new login session (or run `newgrp docker`)." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}");
            return true;
        }

        if (combined.Contains(SystemProcessRunner.ProcessLaunchFailureMarkerPrefix, StringComparison.Ordinal))
        {
            diagnosticMessage = BuildMissingDockerExecutableMessage(options, combined);
            return true;
        }

        // 2. Docker CLI missing in WSL or host PATH.
        var isMissingCliOrWslIntegration =
            (exitCode == PosixCommandNotFoundExitCode && !hasDaemonOrBuildResponse) ||
            combined.Contains("could not be found in this wsl", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("wsl integration", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("docker desktop settings", StringComparison.OrdinalIgnoreCase) ||
            (combined.Contains("execvpe(", StringComparison.OrdinalIgnoreCase) &&
             combined.Contains("docker", StringComparison.OrdinalIgnoreCase)) ||
            combined.Contains("docker: not found", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("docker: command not found", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("command not found: docker", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("'docker' is not recognized", StringComparison.OrdinalIgnoreCase);

        if (isMissingCliOrWslIntegration)
        {
            diagnosticMessage = options.UseWsl
                ? $"Docker CLI is unavailable in WSL distro '{distroLabel}'. " +
                  $"Install Docker Engine inside WSL distribution '{distroLabel}' and ensure 'docker' is available on PATH." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}")
                : $"Docker CLI '{options.ShellExecutable}' was not found on PATH. " +
                  "Install Docker and ensure 'docker' is available." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}");
            return true;
        }

        // 3. Docker daemon unreachable / stopped.
        var isDaemonStopped =
            combined.Contains("cannot connect to the docker daemon", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("is the docker daemon running", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("error during connect", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("failed to connect to the docker api", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("docker_engine", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("dockerdesktoplinuxengine", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("daemon is not running", StringComparison.OrdinalIgnoreCase) ||
            (combined.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) &&
             (combined.Contains(NoSuchFileOrDirectoryMarker, StringComparison.OrdinalIgnoreCase) ||
              combined.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
              combined.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)));

        if (isDaemonStopped)
        {
            diagnosticMessage = options.UseWsl
                ? $"Docker daemon is unreachable or stopped for WSL distro '{distroLabel}'. " +
                  "Start the Docker Engine service inside WSL (`sudo service docker start` or `sudo systemctl start docker`)." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}")
                : "Docker daemon is unreachable or stopped. Start the Docker Engine service." +
                  (string.IsNullOrWhiteSpace(combined) ? string.Empty : $" Raw output: {combined}");
            return true;
        }

        if (exitCode == -1 && !hasDaemonOrBuildResponse)
        {
            diagnosticMessage = BuildMissingDockerExecutableMessage(options, combined);
            return true;
        }

        diagnosticMessage = string.Empty;
        return false;
    }

    internal static string BuildImageEnsureLockKey(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var shell = string.IsNullOrWhiteSpace(options.ShellExecutable)
            ? DefaultDockerExecutable
            : options.ShellExecutable.Trim();
        if (!options.UseWsl)
        {
            return $"{DockerTargetHostPrefix}|{shell}";
        }

        var wslExe = string.IsNullOrWhiteSpace(options.WslExecutable)
            ? DefaultWslExecutable
            : options.WslExecutable.Trim();
        var distro = options.WslDistribution?.Trim() ?? string.Empty;
        return $"{DockerTargetWslPrefix}|{wslExe}|{distro}|{shell}";
    }

    private static IProcessRunner UnwrapProcessRunner(IProcessRunner processRunner)
    {
        var current = processRunner;
        while (current is TelemetryProcessRunner telemetryRunner)
        {
            current = telemetryRunner.InnerRunner;
        }

        return current;
    }

    internal static object GetImageEnsureLock(IProcessRunner processRunner, ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        var lockKey = BuildImageEnsureLockKey(options);
        var unwrapped = UnwrapProcessRunner(processRunner);
        if (unwrapped is SystemProcessRunner)
        {
            return ImageEnsureLocks.GetOrAdd(lockKey, static _ => new object());
        }

        var runnerLocks = NonHostRunnerImageEnsureLocks.GetValue(
            unwrapped,
            static _ => new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase));
        return runnerLocks.GetOrAdd(lockKey, static _ => new object());
    }

    public static void EnsureImageReady(
        IProcessRunner processRunner,
        ContainerExecutorOptions options,
        ILogger logger)
    {
        var image = !string.IsNullOrWhiteSpace(options.ContainerImage)
            ? options.ContainerImage.Trim()
            : ContainerExecutorOptions.DefaultAgentBaseImage;

        if (!IsManagedBaseImage(image))
        {
            return;
        }

        var imageLock = GetImageEnsureLock(processRunner, options);
        lock (imageLock)
        {
            try
            {
                var maxAge = TimeSpan.FromDays(ImageRefreshMaxAgeDays);
                var primaryState = InspectImage(processRunner, image, options, maxAge, logger);

                if (primaryState.Status == ContainerImageInspectionStatus.DockerUnavailable)
                {
                    throw new DockerUnavailableException(primaryState.DiagnosticOutput!);
                }

                if (primaryState.Status == ContainerImageInspectionStatus.Fresh)
                {
                    return;
                }

                if (primaryState.Status == ContainerImageInspectionStatus.Expired)
                {
                    if (options.AirGappedMode)
                    {
                        logger.LogInformation(
                            "AirGappedMode is enabled; preserving existing local base image {Image} (created {CreatedUtc:O}) without online rebuild.",
                            image,
                            primaryState.CreatedUtc);
                        return;
                    }

                    try
                    {
                        BuildLocalAgentBaseImage(processRunner, image, options, logger);
                    }
                    catch (ContainerImageBuildException ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Refresh build for expired base image {Image} failed (exit code {ExitCode}); preserving existing local image (created {CreatedUtc:O}). Details: {Details}",
                            image,
                            ex.ExitCode,
                            primaryState.CreatedUtc,
                            ex.DiagnosticOutput);
                    }

                    return;
                }

                // Primary image is missing; check alternate base image tag before building.
                var altImage = image.StartsWith(ManagedAlternateBaseImagePrefix, StringComparison.OrdinalIgnoreCase)
                    ? ContainerExecutorOptions.DefaultAgentBaseImage
                    : ContainerExecutorOptions.AlternateAgentBaseImage;

                var altState = InspectImage(processRunner, altImage, options, maxAge, logger);
                if (altState.Status == ContainerImageInspectionStatus.DockerUnavailable)
                {
                    throw new DockerUnavailableException(altState.DiagnosticOutput!);
                }

                if (altState.Status == ContainerImageInspectionStatus.Fresh)
                {
                    if (TryTagExistingImage(processRunner, altImage, image, options, logger))
                    {
                        return;
                    }
                }
                else if (altState.Status == ContainerImageInspectionStatus.Expired)
                {
                    if (options.AirGappedMode)
                    {
                        if (TryTagExistingImage(processRunner, altImage, image, options, logger))
                        {
                            logger.LogInformation(
                                "AirGappedMode is enabled; preserved existing local alternate base image {AltImage} as {Image} without online rebuild.",
                                altImage,
                                image);
                            return;
                        }
                    }
                    else
                    {
                        try
                        {
                            BuildLocalAgentBaseImage(processRunner, image, options, logger);
                            return;
                        }
                        catch (ContainerImageBuildException ex)
                        {
                            if (TryTagExistingImage(processRunner, altImage, image, options, logger))
                            {
                                logger.LogWarning(
                                    ex,
                                    "Online build for {Image} failed (exit code {ExitCode}); fell back to tagging existing local image {AltImage}. Details: {Details}",
                                    image,
                                    ex.ExitCode,
                                    altImage,
                                    ex.DiagnosticOutput);
                                return;
                            }

                            throw;
                        }
                    }
                }

                if (options.AirGappedMode)
                {
                    throw new InvalidOperationException(
                        $"AirGappedMode is enabled and local base container image '{image}' is not present. " +
                        $"Pre-load or build '{image}' before running in air-gapped mode.");
                }

                BuildLocalAgentBaseImage(processRunner, image, options, logger);
            }
            catch (NotImplementedException)
            {
                // Unit test mock runner did not implement Run - ignore
            }
        }
    }

    private static bool TryTagExistingImage(
        IProcessRunner processRunner,
        string sourceImage,
        string targetImage,
        ContainerExecutorOptions options,
        ILogger logger)
    {
        var tagSpec = BuildDockerProcessSpec(options, ["tag", sourceImage, targetImage], timeoutSeconds: 10);
        var tagResult = processRunner.Run(tagSpec);
        if (tagResult != null && tagResult.ExitCode == 0)
        {
            logger.LogInformation("Tagged existing image {AltImage} as {Image}", sourceImage, targetImage);
            return true;
        }

        if (tagResult != null && tagResult.ExitCode != 0)
        {
            if (TryDiagnoseDockerAvailabilityFailure(
                    tagResult.ExitCode,
                    tagResult.StandardOutput,
                    tagResult.StandardError,
                    options,
                    out var dockerDiagnostic))
            {
                throw new DockerUnavailableException(dockerDiagnostic);
            }

            var details = !string.IsNullOrWhiteSpace(tagResult.StandardError)
                ? tagResult.StandardError.Trim()
                : tagResult.StandardOutput.Trim();
            logger.LogWarning(
                "Failed to tag existing image {AltImage} as {Image} (exit code {ExitCode}): {Details}",
                sourceImage,
                targetImage,
                tagResult.ExitCode,
                details);
        }

        return false;
    }

    public static ContainerImageInspectionResult InspectImage(
        IProcessRunner processRunner,
        string imageName,
        ContainerExecutorOptions options,
        TimeSpan maxAge,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageName);
        ArgumentNullException.ThrowIfNull(options);

        ProcessExecutionResult? inspectResult;
        try
        {
            var inspectSpec = BuildDockerProcessSpec(
                options,
                ["image", "inspect", "-f", "{{.Created}}", imageName],
                timeoutSeconds: InspectTimeoutSeconds);

            inspectResult = processRunner.Run(inspectSpec);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            var message = BuildMissingDockerExecutableMessage(options, ex.Message);
            logger?.LogWarning(ex, "{DockerUnavailableMessage}", message);
            return new ContainerImageInspectionResult(
                ContainerImageInspectionStatus.DockerUnavailable,
                DiagnosticOutput: message);
        }

        if (inspectResult == null)
        {
            return new ContainerImageInspectionResult(ContainerImageInspectionStatus.Missing);
        }

        if (inspectResult.ExitCode == 0)
        {
            var createdStr = inspectResult.StandardOutput.Trim();
            if (DateTime.TryParse(createdStr, null, DateTimeStyles.RoundtripKind, out var createdDate))
            {
                var createdUtc = createdDate.ToUniversalTime();
                var age = DateTime.UtcNow - createdUtc;
                var status = age >= -ImageClockSkewTolerance && age < maxAge
                    ? ContainerImageInspectionStatus.Fresh
                    : ContainerImageInspectionStatus.Expired;
                return new ContainerImageInspectionResult(status, CreatedUtc: createdUtc, ExitCode: 0);
            }

            return new ContainerImageInspectionResult(
                ContainerImageInspectionStatus.Expired,
                DiagnosticOutput: createdStr,
                ExitCode: 0);
        }

        if (TryDiagnoseDockerAvailabilityFailure(
                inspectResult.ExitCode,
                inspectResult.StandardOutput,
                inspectResult.StandardError,
                options,
                out var dockerDiagnostic))
        {
            return new ContainerImageInspectionResult(
                ContainerImageInspectionStatus.DockerUnavailable,
                DiagnosticOutput: dockerDiagnostic,
                ExitCode: inspectResult.ExitCode);
        }

        var combinedOutput = $"{inspectResult.StandardError}\n{inspectResult.StandardOutput}".Trim();
        return new ContainerImageInspectionResult(
            ContainerImageInspectionStatus.Missing,
            DiagnosticOutput: combinedOutput,
            ExitCode: inspectResult.ExitCode);
    }

    public static bool IsImageFresh(
        IProcessRunner processRunner,
        string imageName,
        ContainerExecutorOptions options,
        TimeSpan maxAge,
        ILogger? logger = null)
    {
        try
        {
            var inspection = InspectImage(processRunner, imageName, options, maxAge, logger);
            return inspection.Status == ContainerImageInspectionStatus.Fresh;
        }
        catch (NotImplementedException)
        {
            // Unit test mock runner did not implement synchronous Run; treat image as not verified fresh.
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "Docker image freshness inspection failed for {ImageName}", imageName);
            return false;
        }
    }

    internal static bool IsBaseImageRegistryFailure(string? buildOutput)
    {
        if (string.IsNullOrWhiteSpace(buildOutput))
        {
            return false;
        }

        return BaseImageRegistryFailureMarkers.Any(marker =>
            buildOutput.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static void BuildLocalAgentBaseImage(
        IProcessRunner processRunner,
        string imageName,
        ContainerExecutorOptions options,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageName);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        string? tempDir = null;
        try
        {
            tempDir = Path.Combine(Path.GetTempPath(), $"ncf-build-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var dockerfilePath = Path.Combine(tempDir, "Dockerfile");
            File.WriteAllText(dockerfilePath, ContainerExecutorOptions.DefaultAgentBaseDockerfile.Replace("\r\n", "\n"));

            var buildContext = options.UseWsl
                ? Git.WslPathConverter.ToWslPath(tempDir)
                : tempDir;

            logger.LogInformation("Building local base container image {Image} with git, ripgrep, python3, and nodejs...", imageName);

            var candidates = ContainerExecutorOptions.BaseOsImageCandidates;
            for (var i = 0; i < candidates.Count; i++)
            {
                var baseOsImage = candidates[i];
                IEnumerable<string> dockerArgs = i == 0
                    ? ["build", "-t", imageName, buildContext]
                    : [
                        "build",
                        "--build-arg",
                        $"{ContainerExecutorOptions.BaseImageBuildArgName}={baseOsImage}",
                        "-t",
                        imageName,
                        buildContext
                    ];

                var buildSpec = BuildDockerProcessSpec(
                    options,
                    dockerArgs,
                    timeoutSeconds: DockerBuildTimeoutSeconds);

                var buildResult = processRunner.Run(buildSpec);

                if (buildResult == null)
                {
                    throw new ContainerImageBuildException(
                        imageName,
                        -1,
                        "Docker build process runner returned null.",
                        $"Failed to build local base container image '{imageName}': process runner returned null.");
                }

                if (buildResult.ExitCode == 0)
                {
                    logger.LogInformation("Successfully built local base image {Image}.", imageName);
                    return;
                }

                if (TryDiagnoseDockerAvailabilityFailure(
                        buildResult.ExitCode,
                        buildResult.StandardOutput,
                        buildResult.StandardError,
                        options,
                        out var dockerDiagnostic))
                {
                    logger.LogError(
                        "Docker is unavailable while building local base image {Image}: {Diagnostic}",
                        imageName,
                        dockerDiagnostic);
                    throw new DockerUnavailableException(dockerDiagnostic);
                }

                var trimmedError = buildResult.StandardError.Trim();
                var trimmedOutput = buildResult.StandardOutput.Trim();
                var details = (trimmedError, trimmedOutput) switch
                {
                    ({ Length: > 0 }, { Length: > 0 }) => $"{trimmedError}\n{trimmedOutput}",
                    ({ Length: > 0 }, _) => trimmedError,
                    _ => trimmedOutput
                };

                if (i + 1 < candidates.Count && IsBaseImageRegistryFailure(details))
                {
                    logger.LogWarning(
                        "Building local base image {Image} from base OS image '{BaseOsImage}' failed with a registry pull error (exit code {ExitCode}); falling back to '{NextBaseOsImage}'. Details: {Details}",
                        imageName,
                        baseOsImage,
                        buildResult.ExitCode,
                        candidates[i + 1],
                        details);
                    continue;
                }

                logger.LogError(
                    "Failed to build local base image {Image} (exit code {ExitCode}): {Error}",
                    imageName,
                    buildResult.ExitCode,
                    details);
                throw new ContainerImageBuildException(
                    imageName,
                    buildResult.ExitCode,
                    details,
                    $"Failed to build local base container image '{imageName}' (exit code {buildResult.ExitCode}): {details}");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            var message = BuildMissingDockerExecutableMessage(options, ex.Message);
            logger.LogError(ex, "{DockerUnavailableMessage}", message);
            throw new DockerUnavailableException(message, ex);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (Exception deleteEx)
                {
                    logger.LogWarning(deleteEx, "Failed to clean up temporary container build directory '{TempDir}'", tempDir);
                }
            }
        }
    }

    private static string NormalizeContainerPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim().Replace('\\', '/');
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static bool IsMatchingImage(string actual, string expected)
    {
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (expected.IndexOf(':') < 0 && string.Equals(actual, expected + ":latest", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (actual.IndexOf(':') < 0 && string.Equals(actual + ":latest", expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeMountSourcePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var norm = path.Replace('\\', '/').TrimEnd('/');
        if (norm.StartsWith("/host_mnt/", StringComparison.OrdinalIgnoreCase))
        {
            norm = "/mnt/" + norm["/host_mnt/".Length..];
        }
        else if (norm.StartsWith("/run/desktop/mnt/host/", StringComparison.OrdinalIgnoreCase))
        {
            norm = "/mnt/" + norm["/run/desktop/mnt/host/".Length..];
        }
        return Git.WslPathConverter.ToWslPath(norm).TrimEnd('/');
    }

    private static bool TryMatchHostOrWslPrefix(string normTarget, string basePath, out string relativeSubPath)
    {
        var normBase = basePath.Replace('\\', '/').TrimEnd('/');
        var normBaseWsl = Git.WslPathConverter.ToWslPath(basePath).Replace('\\', '/').TrimEnd('/');
        var normTargetWsl = Git.WslPathConverter.ToWslPath(normTarget).Replace('\\', '/').TrimEnd('/');

        if (normTarget.Equals(normBase, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(normBaseWsl) &&
             (normTarget.Equals(normBaseWsl, StringComparison.OrdinalIgnoreCase) ||
              normTargetWsl.Equals(normBaseWsl, StringComparison.OrdinalIgnoreCase))))
        {
            relativeSubPath = string.Empty;
            return true;
        }

        if (normTarget.StartsWith(normBase + "/", StringComparison.OrdinalIgnoreCase))
        {
            relativeSubPath = normTarget[(normBase.Length + 1)..];
            return true;
        }

        if (!string.IsNullOrEmpty(normBaseWsl))
        {
            if (normTarget.StartsWith(normBaseWsl + "/", StringComparison.OrdinalIgnoreCase))
            {
                relativeSubPath = normTarget[(normBaseWsl.Length + 1)..];
                return true;
            }

            if (normTargetWsl.StartsWith(normBaseWsl + "/", StringComparison.OrdinalIgnoreCase))
            {
                relativeSubPath = normTargetWsl[(normBaseWsl.Length + 1)..];
                return true;
            }
        }

        relativeSubPath = string.Empty;
        return false;
    }
}

