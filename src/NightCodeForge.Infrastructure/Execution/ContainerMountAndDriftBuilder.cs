using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

public enum ContainerImageInspectionStatus
{
    Fresh,
    Expired,
    Missing,
    HashMismatch,
    DockerUnavailable
}

public readonly record struct ContainerImageInspectionResult(
    ContainerImageInspectionStatus Status,
    DateTime? CreatedUtc = null,
    string? DiagnosticOutput = null,
    int? ExitCode = null);

public readonly record struct ContainerImageDriftResult(
    bool HasDrift,
    string? ActualImageTag,
    string TargetImageTag,
    string? ActualImageId,
    string? TargetImageId,
    string? Reason);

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
public partial class ContainerMountAndDriftBuilder
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")]
    private static partial Regex DotnetToolNameValidationRegex();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvVarKeyValidationRegex();

    private const string MarkdownFetchToolCommand = "mdfetch";

    private static readonly HashSet<string> PackageCacheBindContainerPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ContainerExecutorOptions.ContainerNuGetCachePath,
        ContainerExecutorOptions.ContainerNpmCachePath,
        ContainerExecutorOptions.ContainerPnpmStorePath,
        "/cache/uv",
        "/cache/m2",
        ContainerExecutorOptions.ContainerCargoCachePath
    };

    private static readonly ConcurrentDictionary<string, object> ImageEnsureLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<IProcessRunner, ConcurrentDictionary<string, object>> NonHostRunnerImageEnsureLocks = new();
    public const string ReadOnlyContainerSuffix = SandboxScopeDescriptor.ReadOnlyContainerSuffix;
    private const string MountInspectFormat = "{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}";
    private const string ImageInspectFormat = "{{.Config.Image}}";
    private const string ContainerImageIdInspectFormat = "{{.Image}}";
    private const string ContainerIdInspectFormat = "{{.Id}}";
    private const string TargetImageIdInspectFormat = "{{.Id}}";
    private const string UserInspectFormat = "{{.Config.User}}";
    internal const string RunningInspectFormat = "{{.State.Running}}";
    // codecondenser:ignore-string
    private const string NoSuchFileOrDirectoryMarker = "no such file or directory";
    private const int InspectTimeoutSeconds = 5;
    private const string NoSuchContainerMessage = "No such container";
    private const string NoSuchObjectMessage = "No such object";
    private const string NetworkModeInspectFormat = "{{.HostConfig.NetworkMode}}";
    private const string ExtraHostsInspectFormat = "{{range .HostConfig.ExtraHosts}}{{.}};{{end}}";
    private const string TmpfsInspectFormat = "{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}";
    private const string EnvInspectFormat = "{{range .Config.Env}}{{.}}\n{{end}}";
    private const string CustomEnvHashLabelInspectFormat = "{{if .Config.Labels}}{{index .Config.Labels \"" + ContainerExecutorOptions.CustomEnvHashLabelKey + "\"}}{{end}}";
    private const string MdfetchSafetyHashLabelInspectFormat = "{{if .Config.Labels}}{{index .Config.Labels \"" + ContainerExecutorOptions.MdfetchSafetyHashLabelKey + "\"}}{{end}}";
    private const string GoTemplateNoValueMarker = "<no value>";
    private const string ReadonlyRootfsInspectFormat = "{{.HostConfig.ReadonlyRootfs}}";
    private const string NoneNetworkMode = "none";
    private const string ContainerNetworkModePrefix = "container:";
    private const string ReadOnlyTmpfsOption = "ro";
    private const string BlockedHostLoopbackIp = "127.0.0.1";
    private const string DotnetDirectorySuffix = "/.dotnet";
    private const string DotnetToolsDirectorySuffix = DotnetDirectorySuffix + "/tools";
    private const int PosixCommandNotFoundExitCode = 127;
    private const int ImageRefreshMaxAgeDays = 30;
    private const int DockerBuildTimeoutSeconds = 600;
    private const string DockerTargetHostPrefix = "host";
    private const string DockerTargetWslPrefix = "wsl";
    private const string DefaultDockerExecutable = "docker";
    private const string DefaultWslExecutable = "wsl.exe";
    private const string ManagedAlternateBaseImagePrefix = WorkspaceContainerConfigStore.ManagedAlternateBaseImagePrefix;
    private static readonly TimeSpan ImageClockSkewTolerance = TimeSpan.FromMinutes(5);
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

    /// <summary>
    /// Resolves the effective <c>--user</c> argument for the configured runtime flavor and security tier.
    /// Returns <see langword="null"/> when <c>--user</c> must be omitted (rootless Docker Standard mode).
    /// </summary>
    public static string? ResolveEffectiveUser(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.IsRestrictedReadOnly)
        {
            return ContainerExecutorOptions.RestrictedReadOnlyUserUidGid;
        }

        return options.RuntimeFlavor switch
        {
            ContainerRuntimeFlavor.DockerRootlessLinux => null,
            ContainerRuntimeFlavor.MacOsDockerDesktop => ContainerExecutorOptions.RestrictedReadOnlyUserUidGid,
            ContainerRuntimeFlavor.MacOsOrbStack => ContainerExecutorOptions.RestrictedReadOnlyUserUidGid,
            ContainerRuntimeFlavor.MacOsColima => ContainerExecutorOptions.RestrictedReadOnlyUserUidGid,
            _ => string.IsNullOrWhiteSpace(options.UserUidGid) ? null : options.UserUidGid
        };
    }

    /// <summary>
    /// Resolves the normalized architecture token (<c>amd64</c> or <c>arm64</c>) for architecture-qualified named volumes,
    /// honoring an explicit <see cref="ContainerExecutorOptions.ContainerPlatform"/> override.
    /// </summary>
    public static string ResolveEffectiveVolumeArchitecture(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.ContainerPlatform))
        {
            var platform = options.ContainerPlatform.Trim().ToLowerInvariant();
            if (platform.EndsWith("amd64", StringComparison.Ordinal) || platform.EndsWith("x86_64", StringComparison.Ordinal))
            {
                return ContainerRuntimeDetector.ArchAmd64;
            }
            if (platform.EndsWith("arm64", StringComparison.Ordinal) || platform.EndsWith("aarch64", StringComparison.Ordinal))
            {
                return ContainerRuntimeDetector.ArchArm64;
            }
        }

        return ContainerRuntimeDetector.NormalizeArchitecture(options.ContainerArchitecture);
    }

    /// <summary>
    /// Resolves the effective host path for a package cache, preferring a non-whitespace per-scope override
    /// over the configured default cache path.
    /// </summary>
    internal static (string? EffectivePath, bool IsOverridden) ResolvePackageCachePath(
        string? overridePath,
        string? defaultPath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return (overridePath.Trim(), true);
        }

        return (defaultPath, false);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <c>CARGO_HOME=/cache/cargo</c> should be emitted and verified
    /// based on package cache mounting, named-volume selection, and any per-scope Cargo cache override.
    /// </summary>
    internal static bool ShouldExportCargoHome(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.MountPackageCaches)
        {
            return false;
        }

        var (effectiveCargoPath, isCargoOverridden) = ResolvePackageCachePath(
            options.PackageCacheOverrides?.CargoCachePath,
            options.CargoCachePath);

        return ShouldUseNamedVolumeForCache(options, isOsIndependent: false, isOverridden: isCargoOverridden) ||
               !string.IsNullOrWhiteSpace(effectiveCargoPath);
    }

    /// <summary>
    /// Validates and deduplicates an optional companion tool allowlist while preserving order.
    /// Returns <see langword="null"/> when unrestricted, or an empty list when all companion tools must be masked.
    /// </summary>
    internal static IReadOnlyList<string>? NormalizeAndValidateAllowedDotnetTools(IReadOnlyList<string>? allowedTools)
    {
        if (allowedTools == null)
        {
            return null;
        }

        var normalized = new List<string>(allowedTools.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawTool in allowedTools)
        {
            if (string.IsNullOrWhiteSpace(rawTool))
            {
                throw new ArgumentException("Allowed dotnet tool names must not be null or whitespace.", nameof(allowedTools));
            }

            var trimmed = rawTool.Trim();
            if (!DotnetToolNameValidationRegex().IsMatch(trimmed))
            {
                throw new ArgumentException($"Invalid allowed dotnet tool name '{trimmed}'.", nameof(allowedTools));
            }

            if (seen.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return normalized;
    }

    /// <summary>
    /// Validates optional per-scope extra environment variables, rejecting invalid POSIX keys
    /// or values containing NUL/CR/LF control characters. Returns pairs ordered by key (<see cref="StringComparer.Ordinal"/>).
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> NormalizeAndValidateExtraEnvironmentVariables(
        IReadOnlyDictionary<string, string>? environmentVariables)
    {
        if (environmentVariables == null || environmentVariables.Count == 0)
        {
            return Array.Empty<KeyValuePair<string, string>>();
        }

        var validated = new List<KeyValuePair<string, string>>(environmentVariables.Count);
        foreach (var (rawKey, rawValue) in environmentVariables)
        {
            if (string.IsNullOrEmpty(rawKey) || !EnvVarKeyValidationRegex().IsMatch(rawKey))
            {
                throw new ArgumentException(
                    $"Invalid environment variable name '{rawKey}'. Names must match [A-Za-z_][A-Za-z0-9_]*.",
                    nameof(environmentVariables));
            }

            if (rawValue == null)
            {
                throw new ArgumentException(
                    $"Environment variable '{rawKey}' value must not be null.",
                    nameof(environmentVariables));
            }

            if (rawValue.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            {
                throw new ArgumentException(
                    $"Environment variable '{rawKey}' value must not contain NUL, CR, or LF characters.",
                    nameof(environmentVariables));
            }

            validated.Add(new KeyValuePair<string, string>(rawKey, rawValue));
        }

        validated.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        return validated;
    }

    private static bool IsRestrictedCustomizationScope(ContainerExecutorOptions options) =>
        options.Scope?.ScopeKind == SandboxScopeKind.SystemNightwatch ||
        options.Scope?.IsTriageScope() == true;

    internal static IReadOnlyList<ResolvedSandboxEnvVar> NormalizeAndValidateCustomEnvironmentVariables(
        ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsRestrictedCustomizationScope(options) ||
            options.CustomEnvironmentVariables == null ||
            options.CustomEnvironmentVariables.Count == 0)
        {
            return Array.Empty<ResolvedSandboxEnvVar>();
        }

        var validated = new List<ResolvedSandboxEnvVar>(options.CustomEnvironmentVariables.Count);
        foreach (var entry in options.CustomEnvironmentVariables)
        {
            if (entry == null)
            {
                throw new ArgumentException("Custom environment variable entry must not be null.", nameof(options));
            }

            if (string.IsNullOrEmpty(entry.Name) || !EnvVarKeyValidationRegex().IsMatch(entry.Name))
            {
                throw new ArgumentException(
                    $"Invalid environment variable name '{entry.Name}'. Names must match [A-Za-z_][A-Za-z0-9_]*.",
                    nameof(options));
            }

            if (entry.Value == null)
            {
                throw new ArgumentException(
                    $"Environment variable '{entry.Name}' value must not be null.",
                    nameof(options));
            }

            if (entry.Value.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            {
                throw new ArgumentException(
                    $"Environment variable '{entry.Name}' value must not contain NUL, CR, or LF characters.",
                    nameof(options));
            }

            validated.Add(entry);
        }

        validated.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return validated;
    }

    private static string ResolveExpectedCustomEnvironmentHash(ContainerExecutorOptions options) =>
        IsRestrictedCustomizationScope(options) || string.IsNullOrWhiteSpace(options.CustomEnvironmentHash)
            ? string.Empty
            : options.CustomEnvironmentHash.Trim();

    private static Dictionary<string, string>? BuildSecretEnvironmentVariablesForDockerRun(ContainerExecutorOptions options)
    {
        var customEnv = NormalizeAndValidateCustomEnvironmentVariables(options);
        Dictionary<string, string>? secrets = null;
        foreach (var entry in customEnv)
        {
            if (!entry.IsSecret)
            {
                continue;
            }

            secrets ??= new Dictionary<string, string>(StringComparer.Ordinal);
            secrets[entry.Name] = entry.Value;
        }

        return secrets;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the specified package cache should use a Docker/Podman named volume
    /// instead of a host bind mount.
    /// </summary>
    public static bool ShouldUseNamedVolumeForCache(ContainerExecutorOptions options, bool isOsIndependent) =>
        ShouldUseNamedVolumeForCache(options, isOsIndependent, isOverridden: false);

    /// <summary>
    /// Returns <see langword="true"/> when the specified package cache should use a Docker/Podman named volume
    /// instead of a host bind mount. Explicit per-scope host cache overrides always bind-mount.
    /// </summary>
    public static bool ShouldUseNamedVolumeForCache(
        ContainerExecutorOptions options,
        bool isOsIndependent,
        bool isOverridden)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (isOverridden)
        {
            return false;
        }

        if (options.UseNamedVolumePackageCaches)
        {
            return true;
        }

        var isMacOs = options.RuntimeFlavor is
            ContainerRuntimeFlavor.MacOsDockerDesktop or
            ContainerRuntimeFlavor.MacOsOrbStack or
            ContainerRuntimeFlavor.MacOsColima;

        if (isMacOs)
        {
            return !(isOsIndependent && options.BindMountOsIndependentCachesOnMacOs);
        }

        return false;
    }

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

        void AddMount(string hostPath, string containerPath, bool isReadOnly, ContainerMountKind kind = ContainerMountKind.Bind)
        {
            var normContainer = NormalizeContainerPath(containerPath);
            if (string.IsNullOrEmpty(normContainer) || !mountedContainerPaths.Add(normContainer))
            {
                return;
            }
            mounts.Add(new ContainerVolumeMount(hostPath, containerPath, isReadOnly, kind));
        }

        // 1A. Declarative SandboxMountTable mounts (e.g. /nightcodeforge/wks, /nightcodeforge/ncf-logs, or explicit mount table entries)
        var isRestrictedCustomizationScope = IsRestrictedCustomizationScope(options);
        if (options.MountTable != null &&
            (string.IsNullOrWhiteSpace(options.HostWorkspacePath) ||
             string.Equals(options.MountTable.VirtualRootPath, SandboxMountTable.NightwatchVirtualRoot, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var entry in options.MountTable.Entries)
            {
                var normEntryPath = NormalizeContainerPath(entry.VirtualMountPath);
                if (isRestrictedCustomizationScope && SandboxMountTable.IsVirtualReferenceMountPath(normEntryPath))
                {
                    continue;
                }

                var isAttachmentsEntry = string.Equals(
                    normEntryPath,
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

                var isReferenceMount = SandboxMountTable.IsVirtualReferenceMountPath(normEntryPath);
                var effectiveReadOnly = ResolveEffectiveReadOnly(entry, options.IsRestrictedReadOnly) || isAttachmentsEntry || isReferenceMount;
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
                    var normEntryMountPath = NormalizeContainerPath(entry.VirtualMountPath);
                    var isReferenceMount = SandboxMountTable.IsVirtualReferenceMountPath(normEntryMountPath);
                    if (isRestrictedCustomizationScope && isReferenceMount)
                    {
                        continue;
                    }

                    var isAttachmentsMount = string.Equals(
                        normEntryMountPath,
                        AttachmentConstants.VirtualAttachmentsMountPath,
                        StringComparison.OrdinalIgnoreCase);

                    if (isAttachmentsMount && !string.IsNullOrWhiteSpace(options.AttachmentsPath))
                    {
                        continue;
                    }

                    var isMemoryMount = string.Equals(
                        normEntryMountPath,
                        NormalizeContainerPath(AgentMemoryConstants.VirtualLocalMemoryPath),
                        StringComparison.OrdinalIgnoreCase);
                    var effectiveReadOnly = ResolveEffectiveReadOnly(entry, options.IsRestrictedReadOnly) || isAttachmentsMount || isReferenceMount;

                    var isInsideHostWorkspace =
                        normSource.Equals(normHost, StringComparison.OrdinalIgnoreCase) ||
                        normSource.StartsWith(normHost + "/", StringComparison.OrdinalIgnoreCase);

                    var isCanonicalClone =
                        !string.IsNullOrEmpty(normCloneResolved) &&
                        normSource.Equals(normCloneResolved, StringComparison.OrdinalIgnoreCase);

                    // Skip subpaths already exposed identically through the parent /workspace bind mount
                    // (but always keep explicit read-only /workspace/attachments and /workspace/refs/* mounts even in RestrictedReadOnly mode).
                    if (!isAttachmentsMount &&
                        !isReferenceMount &&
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

        // 2. Package caches (NuGet, npm, pnpm, uv, Maven, Playwright, Cargo)
        var volumeArch = ResolveEffectiveVolumeArchitecture(options);
        if (options.MountPackageCaches)
        {
            var overrides = options.PackageCacheOverrides;
            var cacheReadOnly = options.ReadOnlyPackageCaches;

            var (effectiveNugetPath, isNugetOverridden) = ResolvePackageCachePath(overrides?.NugetPackageCachePath, options.NugetPackageCachePath);
            if (ShouldUseNamedVolumeForCache(options, isOsIndependent: true, isOverridden: isNugetOverridden))
            {
                AddMount($"{ContainerExecutorOptions.NuGetCacheVolumePrefix}{volumeArch}", ContainerExecutorOptions.ContainerNuGetCachePath, isReadOnly: cacheReadOnly, ContainerMountKind.NamedVolume);
            }
            else if (!string.IsNullOrWhiteSpace(effectiveNugetPath))
            {
                AddMount(ResolveHostPath(effectiveNugetPath, options), ContainerExecutorOptions.ContainerNuGetCachePath, isReadOnly: cacheReadOnly);
            }

            if (ShouldMountNuGetFallbackPackages(options))
            {
                AddMount(
                    ResolveHostPath(options.NugetFallbackPackagesPath!, options),
                    ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath,
                    isReadOnly: true);
            }

            if (!IsNetworkNoneExpected(options))
            {
                var (effectiveNpmPath, isNpmOverridden) = ResolvePackageCachePath(overrides?.NpmCachePath, options.NpmCachePath);
                if (ShouldUseNamedVolumeForCache(options, isOsIndependent: false, isOverridden: isNpmOverridden))
                {
                    AddMount($"{ContainerExecutorOptions.NpmCacheVolumePrefix}{volumeArch}", ContainerExecutorOptions.ContainerNpmCachePath, isReadOnly: cacheReadOnly, ContainerMountKind.NamedVolume);
                }
                else if (!string.IsNullOrWhiteSpace(effectiveNpmPath))
                {
                    AddMount(ResolveHostPath(effectiveNpmPath, options), ContainerExecutorOptions.ContainerNpmCachePath, isReadOnly: cacheReadOnly);
                }
            }

            var (effectivePnpmPath, isPnpmOverridden) = ResolvePackageCachePath(overrides?.PnpmCachePath, options.PnpmCachePath);
            if (ShouldUseNamedVolumeForCache(options, isOsIndependent: false, isOverridden: isPnpmOverridden))
            {
                AddMount($"{ContainerExecutorOptions.PnpmCacheVolumePrefix}{volumeArch}", ContainerExecutorOptions.ContainerPnpmStorePath, isReadOnly: cacheReadOnly, ContainerMountKind.NamedVolume);
            }
            else if (!string.IsNullOrWhiteSpace(effectivePnpmPath))
            {
                AddMount(ResolveHostPath(effectivePnpmPath, options), ContainerExecutorOptions.ContainerPnpmStorePath, isReadOnly: cacheReadOnly);
            }

            var (effectiveUvPath, isUvOverridden) = ResolvePackageCachePath(overrides?.UvCachePath, options.UvCachePath);
            if (ShouldUseNamedVolumeForCache(options, isOsIndependent: false, isOverridden: isUvOverridden))
            {
                AddMount($"{ContainerExecutorOptions.UvCacheVolumePrefix}{volumeArch}", "/cache/uv", isReadOnly: cacheReadOnly, ContainerMountKind.NamedVolume);
            }
            else if (!string.IsNullOrWhiteSpace(effectiveUvPath))
            {
                AddMount(ResolveHostPath(effectiveUvPath, options), "/cache/uv", isReadOnly: cacheReadOnly);
            }

            var (effectiveMavenPath, isMavenOverridden) = ResolvePackageCachePath(overrides?.MavenCachePath, options.MavenCachePath);
            if (ShouldUseNamedVolumeForCache(options, isOsIndependent: true, isOverridden: isMavenOverridden))
            {
                AddMount($"{ContainerExecutorOptions.MavenCacheVolumePrefix}{volumeArch}", "/cache/m2", isReadOnly: cacheReadOnly, ContainerMountKind.NamedVolume);
            }
            else if (!string.IsNullOrWhiteSpace(effectiveMavenPath))
            {
                AddMount(ResolveHostPath(effectiveMavenPath, options), "/cache/m2", isReadOnly: cacheReadOnly);
            }

            // Playwright browser binaries are ALWAYS an architecture-qualified named volume (ABI isolated from host).
            AddMount(
                $"{ContainerExecutorOptions.PlaywrightVolumePrefix}{volumeArch}",
                ContainerExecutorOptions.ContainerPlaywrightCachePath,
                isReadOnly: options.IsRestrictedReadOnly || cacheReadOnly,
                ContainerMountKind.NamedVolume);

            var (effectiveCargoPath, isCargoOverridden) = ResolvePackageCachePath(overrides?.CargoCachePath, options.CargoCachePath);
            if (ShouldUseNamedVolumeForCache(options, isOsIndependent: false, isOverridden: isCargoOverridden))
            {
                AddMount(
                    $"{ContainerExecutorOptions.CargoCacheVolumePrefix}{volumeArch}",
                    ContainerExecutorOptions.ContainerCargoCachePath,
                    isReadOnly: options.IsRestrictedReadOnly || cacheReadOnly,
                    ContainerMountKind.NamedVolume);
            }
            else if (!string.IsNullOrWhiteSpace(effectiveCargoPath))
            {
                AddMount(
                    ResolveHostPath(effectiveCargoPath, options),
                    ContainerExecutorOptions.ContainerCargoCachePath,
                    isReadOnly: options.IsRestrictedReadOnly || cacheReadOnly);
            }
        }

        // 3. Architecture-qualified Android SDK named volume when requested or auto-detected.
        if (options.IncludeAndroidSdk)
        {
            AddMount(
                $"{ContainerExecutorOptions.AndroidSdkVolumePrefix}{volumeArch}",
                ContainerExecutorOptions.ContainerAndroidSdkPath,
                isReadOnly: options.IsRestrictedReadOnly,
                ContainerMountKind.NamedVolume);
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
                    ResolveHostPath(customMount.HostPath, options, customMount.Kind),
                    customMount.ContainerPath,
                    isReadOnly: customMount.IsReadOnly,
                    kind: customMount.Kind);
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

        // 6. mdfetch-safety.json mount (read-only)
        if (ShouldMountMdfetchSafetyConfig(options))
        {
            AddMount(
                ResolveHostPath(options.MdfetchSafetyConfigPath!, options),
                ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath,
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

    /// <summary>
    /// Compares an existing container's image tag and image ID against the expected target image in <paramref name="options"/>.
    /// Shared single source of truth used by both lazy <see cref="DetectContainerDriftAsync"/> and eager startup recovery.
    /// </summary>
    public static ValueTask<ContainerImageDriftResult> InspectContainerImageDriftAsync(
        IProcessRunner processRunner,
        ContainerExecutorOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(options);

        return InspectContainerImageDriftCoreAsync(
            spec => new ValueTask<ProcessExecutionResult>(processRunner.RunAsync(spec, cancellationToken)),
            options);
    }

    private static async ValueTask<ContainerImageDriftResult> InspectContainerImageDriftCoreAsync(
        Func<ProcessStartSpec, ValueTask<ProcessExecutionResult>> runInspect,
        ContainerExecutorOptions options)
    {
        var expectedImage = !string.IsNullOrWhiteSpace(options.ContainerImage)
            ? options.ContainerImage
            : ContainerExecutorOptions.DefaultAgentBaseImage;

        var imageResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", ImageInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (imageResult == null || imageResult.ExitCode != 0)
        {
            return new ContainerImageDriftResult(
                HasDrift: true,
                ActualImageTag: null,
                TargetImageTag: expectedImage,
                ActualImageId: null,
                TargetImageId: null,
                Reason: $"Failed to inspect image of container (exit code {imageResult?.ExitCode ?? -1}): {imageResult?.StandardError}");
        }

        var actualImage = imageResult.StandardOutput.Trim();
        if (!IsMatchingImage(actualImage, expectedImage))
        {
            return new ContainerImageDriftResult(
                HasDrift: true,
                ActualImageTag: actualImage,
                TargetImageTag: expectedImage,
                ActualImageId: null,
                TargetImageId: null,
                Reason: $"Image mismatch: '{actualImage}' vs '{expectedImage}'");
        }

        var containerImageIdResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", ContainerImageIdInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (containerImageIdResult == null || containerImageIdResult.ExitCode != 0)
        {
            return new ContainerImageDriftResult(
                HasDrift: true,
                ActualImageTag: actualImage,
                TargetImageTag: expectedImage,
                ActualImageId: null,
                TargetImageId: null,
                Reason: $"Failed to inspect image ID of container (exit code {containerImageIdResult?.ExitCode ?? -1}): {containerImageIdResult?.StandardError}");
        }

        var targetImageIdResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["image", "inspect", "-f", TargetImageIdInspectFormat, expectedImage],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (targetImageIdResult == null || targetImageIdResult.ExitCode != 0)
        {
            return new ContainerImageDriftResult(
                HasDrift: true,
                ActualImageTag: actualImage,
                TargetImageTag: expectedImage,
                ActualImageId: containerImageIdResult.StandardOutput.Trim(),
                TargetImageId: null,
                Reason: $"Failed to inspect target image '{expectedImage}' ID (exit code {targetImageIdResult?.ExitCode ?? -1}): {targetImageIdResult?.StandardError}");
        }

        var actualContainerImageId = containerImageIdResult.StandardOutput.Trim();
        var expectedTargetImageId = targetImageIdResult.StandardOutput.Trim();
        if (string.IsNullOrEmpty(actualContainerImageId) ||
            string.IsNullOrEmpty(expectedTargetImageId) ||
            !string.Equals(actualContainerImageId, expectedTargetImageId, StringComparison.OrdinalIgnoreCase))
        {
            return new ContainerImageDriftResult(
                HasDrift: true,
                ActualImageTag: actualImage,
                TargetImageTag: expectedImage,
                ActualImageId: actualContainerImageId,
                TargetImageId: expectedTargetImageId,
                Reason: $"Image mismatch: container image ID '{actualContainerImageId}' vs '{expectedTargetImageId}'");
        }

        return new ContainerImageDriftResult(
            HasDrift: false,
            ActualImageTag: actualImage,
            TargetImageTag: expectedImage,
            ActualImageId: actualContainerImageId,
            TargetImageId: expectedTargetImageId,
            Reason: null);
    }

    private static async ValueTask<string?> DetectContainerDriftCoreAsync(
        Func<ProcessStartSpec, ValueTask<ProcessExecutionResult>> runInspect,
        ContainerExecutorOptions options)
    {
        var maskedPaths = GetDotnetToolsMaskPaths(options);
        var validatedExtraEnv = NormalizeAndValidateExtraEnvironmentVariables(options.ExtraEnvironmentVariables);
        var validatedCustomEnv = NormalizeAndValidateCustomEnvironmentVariables(options);
        var secretCustomEnvNames = validatedCustomEnv
            .Where(e => e.IsSecret)
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);
        var expectedCustomEnvHash = ResolveExpectedCustomEnvironmentHash(options);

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

        if (maskedPaths.Count > 0 || IsManagedBaseImage(options.ContainerImage))
        {
            var tmpfsResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", TmpfsInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (tmpfsResult == null || tmpfsResult.ExitCode != 0)
            {
                return $"Failed to inspect tmpfs mounts of container (exit code {tmpfsResult?.ExitCode ?? -1}): {tmpfsResult?.StandardError}";
            }

            var allKnownDotnetToolsPaths = GetAllKnownDotnetToolsMaskPaths();
            var tmpfsDrift = EvaluateDotnetToolsTmpfsMaskDrift(
                tmpfsResult.StandardOutput,
                allKnownDotnetToolsPaths,
                maskedPaths);
            if (tmpfsDrift != null)
            {
                return tmpfsDrift;
            }
        }

        var imageDrift = await InspectContainerImageDriftCoreAsync(runInspect, options).ConfigureAwait(false);
        if (imageDrift.HasDrift)
        {
            return imageDrift.Reason;
        }

        var expectedUser = ResolveEffectiveUser(options);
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

        var networkExpectedNone = IsNetworkNoneExpected(options);
        var egressActive = IsEgressFilteringActive(options);
        var isTransparentEgress = egressActive && options.EgressRedirectionMode == EgressRedirectionMode.Transparent;
        var isExplicitProxyEgress = egressActive && options.EgressRedirectionMode == EgressRedirectionMode.ExplicitProxy;

        var networkResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", NetworkModeInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (networkResult == null || networkResult.ExitCode != 0)
        {
            return $"Failed to inspect network mode of container (exit code {networkResult?.ExitCode ?? -1}): {networkResult?.StandardError}";
        }

        string? expectedSidecarContainerId = null;
        if (isTransparentEgress && !string.IsNullOrWhiteSpace(options.EgressSidecarContainerName))
        {
            var sidecarIdResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", ContainerIdInspectFormat, options.EgressSidecarContainerName.Trim()],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (sidecarIdResult is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(sidecarIdResult.StandardOutput))
            {
                expectedSidecarContainerId = sidecarIdResult.StandardOutput.Trim();
            }
        }

        var networkDrift = EvaluateNetworkModeDrift(networkResult.StandardOutput, options, expectedSidecarContainerId);
        if (networkDrift != null)
        {
            return networkDrift;
        }

        if (!networkExpectedNone && !isTransparentEgress)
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

        var expectCargoHome = ShouldExportCargoHome(options);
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

        var dotnetCliHomeDrift = EvaluateRequiredEnvVarDrift(
            envResult.StandardOutput,
            DotNetCliEnvironmentConstants.CliHomeEnvVar,
            ContainerExecutorOptions.ContainerDotNetCliHomePath);
        if (dotnetCliHomeDrift != null)
        {
            return dotnetCliHomeDrift;
        }

        if (options.IncludeAndroidSdk)
        {
            var androidHomeDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.AndroidHomeEnvVarName,
                ContainerExecutorOptions.ContainerAndroidSdkPath);
            if (androidHomeDrift != null)
            {
                return androidHomeDrift;
            }

            var androidSdkRootDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.AndroidSdkRootEnvVarName,
                ContainerExecutorOptions.ContainerAndroidSdkPath);
            if (androidSdkRootDrift != null)
            {
                return androidSdkRootDrift;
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

        if (isExplicitProxyEgress)
        {
            var expectedProxyUrl = ResolveEffectiveEgressProxyUrl(options);
            foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
            {
                var proxyDrift = EvaluateRequiredEnvVarDrift(envResult.StandardOutput, proxyVar, expectedProxyUrl);
                if (proxyDrift != null)
                {
                    return proxyDrift;
                }
            }
        }
        else
        {
            foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
            {
                var staleProxyDrift = EvaluateForbiddenEnvVarKeyDrift(envResult.StandardOutput, proxyVar);
                if (staleProxyDrift != null)
                {
                    return staleProxyDrift;
                }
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

        foreach (var (extraKey, extraValue) in validatedExtraEnv)
        {
            if (secretCustomEnvNames.Contains(extraKey))
            {
                continue;
            }

            var extraEnvDrift = EvaluateRequiredEnvVarDrift(envResult.StandardOutput, extraKey, extraValue);
            if (extraEnvDrift != null)
            {
                return extraEnvDrift;
            }
        }

        var customEnvLabelResult = await runInspect(BuildDockerProcessSpec(
            options,
            ["inspect", "-f", CustomEnvHashLabelInspectFormat, options.ContainerNameOrId],
            timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
        if (customEnvLabelResult == null || customEnvLabelResult.ExitCode != 0)
        {
            return $"Failed to inspect custom environment label '{ContainerExecutorOptions.CustomEnvHashLabelKey}' of container (exit code {customEnvLabelResult?.ExitCode ?? -1}): {customEnvLabelResult?.StandardError}";
        }

        var actualCustomEnvHash = (customEnvLabelResult.StandardOutput ?? string.Empty).Trim();
        if (string.Equals(actualCustomEnvHash, GoTemplateNoValueMarker, StringComparison.OrdinalIgnoreCase))
        {
            actualCustomEnvHash = string.Empty;
        }

        if (!string.Equals(actualCustomEnvHash, expectedCustomEnvHash, StringComparison.Ordinal))
        {
            return $"Environment mismatch: custom environment label '{ContainerExecutorOptions.CustomEnvHashLabelKey}' changed.";
        }

        if (ShouldMountMdfetchSafetyConfig(options))
        {
            var mdfetchEnvDrift = EvaluateRequiredEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName,
                ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath);
            if (mdfetchEnvDrift != null)
            {
                return mdfetchEnvDrift;
            }

            var expectedMdfetchHash = options.MdfetchSafetyConfigHash?.Trim() ?? string.Empty;
            var mdfetchLabelResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", MdfetchSafetyHashLabelInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (mdfetchLabelResult == null || mdfetchLabelResult.ExitCode != 0)
            {
                return $"Failed to inspect mdfetch safety label '{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}' of container (exit code {mdfetchLabelResult?.ExitCode ?? -1}): {mdfetchLabelResult?.StandardError}";
            }

            var actualMdfetchHash = (mdfetchLabelResult.StandardOutput ?? string.Empty).Trim();
            if (string.Equals(actualMdfetchHash, GoTemplateNoValueMarker, StringComparison.OrdinalIgnoreCase))
            {
                actualMdfetchHash = string.Empty;
            }

            if (!string.Equals(actualMdfetchHash, expectedMdfetchHash, StringComparison.Ordinal))
            {
                return $"mdfetch safety config mismatch: label '{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}' changed ('{actualMdfetchHash}' vs '{expectedMdfetchHash}').";
            }
        }
        else
        {
            var staleMdfetchEnvDrift = EvaluateForbiddenEnvVarDrift(
                envResult.StandardOutput,
                ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName,
                ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath);
            if (staleMdfetchEnvDrift != null)
            {
                return staleMdfetchEnvDrift;
            }

            var mdfetchLabelResult = await runInspect(BuildDockerProcessSpec(
                options,
                ["inspect", "-f", MdfetchSafetyHashLabelInspectFormat, options.ContainerNameOrId],
                timeoutSeconds: InspectTimeoutSeconds)).ConfigureAwait(false);
            if (mdfetchLabelResult == null || mdfetchLabelResult.ExitCode != 0)
            {
                return $"Failed to inspect mdfetch safety label '{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}' of container (exit code {mdfetchLabelResult?.ExitCode ?? -1}): {mdfetchLabelResult?.StandardError}";
            }

            var actualMdfetchHash = (mdfetchLabelResult.StandardOutput ?? string.Empty).Trim();
            if (string.Equals(actualMdfetchHash, GoTemplateNoValueMarker, StringComparison.OrdinalIgnoreCase))
            {
                actualMdfetchHash = string.Empty;
            }

            if (!string.IsNullOrEmpty(actualMdfetchHash))
            {
                return $"mdfetch safety config mismatch: stale label '{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}' present ('{actualMdfetchHash}').";
            }
        }

        return null;
    }

    private static string? EvaluateMountDrift(
        string mountInspectOutput,
        ContainerExecutorOptions options,
        out IReadOnlyList<ContainerVolumeMount> expectedMounts)
    {
        var actual = new Dictionary<string, (string Type, string Source, bool IsRw)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (mountInspectOutput ?? string.Empty).Trim().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Trim().Split('=');
            if (parts.Length < 3) continue;
            var isRw = bool.TryParse(parts[^1].Trim(), out var rw) && rw;

            string mountType;
            string destination;
            string source;
            if (parts.Length >= 4 &&
                (string.Equals(parts[0].Trim(), "bind", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parts[0].Trim(), "volume", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parts[0].Trim(), "tmpfs", StringComparison.OrdinalIgnoreCase)))
            {
                mountType = parts[0].Trim().ToLowerInvariant();
                destination = NormalizeContainerPath(parts[1]);
                source = string.Join('=', parts[2..^1]).Trim();
            }
            else
            {
                mountType = "bind";
                destination = NormalizeContainerPath(parts[0]);
                source = string.Join('=', parts[1..^1]).Trim();
            }

            var normalizedSource = string.Equals(mountType, "volume", StringComparison.OrdinalIgnoreCase)
                ? source
                : NormalizeMountSourcePath(source, options.UseWsl);
            actual[destination] = (mountType, normalizedSource, isRw);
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

            if (expected.Kind == ContainerMountKind.NamedVolume)
            {
                if (!string.Equals(current.Type, "volume", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{expected.ContainerPath} (expected volume '{expected.HostPath}', got '{current.Type}')");
                }
                else if (!string.Equals(current.Source, expected.HostPath, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{expected.ContainerPath} (volume '{current.Source}' vs '{expected.HostPath}')");
                }
            }
            else if (string.Equals(current.Type, "volume", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{expected.ContainerPath} (expected bind '{expected.HostPath}', got 'volume' '{current.Source}')");
            }
            else if (PackageCacheBindContainerPaths.Contains(expectedDest))
            {
                var expectedCacheSource = NormalizeMountSourcePath(expected.HostPath, options.UseWsl);
                if (!string.Equals(current.Source, expectedCacheSource, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{expected.ContainerPath} (source '{current.Source}' vs '{expectedCacheSource}')");
                }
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
            var expectedSource = NormalizeMountSourcePath(ResolveHostPath(options.HostWorkspacePath, options), options.UseWsl);
            if (!string.Equals(wks.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{containerWks} (source '{wks.Source}' vs '{expectedSource}')");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.CanonicalClonePath) &&
            actual.TryGetValue(normClone, out var cloneMount))
        {
            var expectedCloneSource = NormalizeMountSourcePath(ResolveHostPath(options.CanonicalClonePath, options), options.UseWsl);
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
            var expectedAttachmentsSource = NormalizeMountSourcePath(ResolveHostPath(options.AttachmentsPath, options), options.UseWsl);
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
                    var expectedSource = NormalizeMountSourcePath(ResolveHostPath(backing, options), options.UseWsl);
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

        if (IsNetworkNoneExpected(options))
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

            foreach (var (dest, info) in actual)
            {
                if (string.IsNullOrEmpty(info.Source) || expectedDestSet.Contains(dest))
                {
                    continue;
                }

                if (dest.StartsWith("/usr/lib/", StringComparison.OrdinalIgnoreCase) &&
                    dest.Contains("-linux-gnu", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{dest} (expected absent)");
                }

                if (SandboxMountTable.IsVirtualReferenceMountPath(dest))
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
                var expectedNugetConfigSource = NormalizeMountSourcePath(ResolveHostPath(options.NugetConfigPath!, options), options.UseWsl);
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
                var expectedFallbackSource = NormalizeMountSourcePath(ResolveHostPath(options.NugetFallbackPackagesPath!, options), options.UseWsl);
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

        var mdfetchConfigDest = NormalizeContainerPath(ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath);
        if (ShouldMountMdfetchSafetyConfig(options))
        {
            if (actual.TryGetValue(mdfetchConfigDest, out var actualMdfetchMount))
            {
                var expectedMdfetchSource = NormalizeMountSourcePath(ResolveHostPath(options.MdfetchSafetyConfigPath!, options), options.UseWsl);
                if (!string.Equals(actualMdfetchMount.Source, expectedMdfetchSource, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{mdfetchConfigDest} (source '{actualMdfetchMount.Source}' vs '{expectedMdfetchSource}')");
                }
            }
        }
        else if (actual.TryGetValue(mdfetchConfigDest, out var staleMdfetchMount) &&
                 !string.IsNullOrEmpty(staleMdfetchMount.Source))
        {
            problems.Add($"{mdfetchConfigDest} (expected absent)");
        }

        if (problems.Count > 0)
        {
            return $"Missing/Mismatched mounts: {string.Join(", ", problems)}";
        }

        return null;
    }

    private static string? EvaluateDotnetToolsTmpfsMaskDrift(
        string tmpfsInspectOutput,
        IReadOnlyList<string> allKnownPaths,
        IReadOnlyList<string> expectedMaskedPaths)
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

        var expectedSet = new HashSet<string>(expectedMaskedPaths, StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var toolsDest in allKnownPaths)
        {
            if (expectedSet.Contains(toolsDest))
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

    private static bool IsNetworkNoneExpected(ContainerExecutorOptions options) =>
        options.IsRestrictedReadOnly ||
        options.DisableNetwork ||
        options.AirGappedMode ||
        (options.EgressFilteringEnabled && options.EgressProfile == EgressProfile.StrictAirGapped);

    private static bool IsEgressFilteringActive(ContainerExecutorOptions options) =>
        !IsNetworkNoneExpected(options) &&
        options.EgressFilteringEnabled &&
        options.EgressProfile != EgressProfile.Unrestricted;

    private static string ResolveEffectiveEgressProxyNetworkName(ContainerExecutorOptions options) =>
        !string.IsNullOrWhiteSpace(options.EgressProxyNetworkName)
            ? options.EgressProxyNetworkName.Trim()
            : ContainerEgressConstants.ExplicitProxyNetworkName;

    private static string ResolveEffectiveEgressProxyUrl(ContainerExecutorOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.EgressProxyUrl))
        {
            throw new ContainerEgressConfigurationException(
                "EgressProxyUrl must be set when ExplicitProxy egress filtering is enabled.");
        }

        return options.EgressProxyUrl.Trim();
    }

    private static string? EvaluateNetworkModeDrift(
        string networkInspectOutput,
        ContainerExecutorOptions options,
        string? expectedSidecarContainerId = null)
    {
        var actualMode = (networkInspectOutput ?? string.Empty).Trim();

        if (IsNetworkNoneExpected(options))
        {
            return string.Equals(actualMode, NoneNetworkMode, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"Network mode mismatch: '{actualMode}' vs '{NoneNetworkMode}'";
        }

        if (IsEgressFilteringActive(options))
        {
            if (options.EgressRedirectionMode == EgressRedirectionMode.Transparent)
            {
                if (string.IsNullOrWhiteSpace(options.EgressSidecarContainerName))
                {
                    throw new ContainerEgressConfigurationException(
                        "EgressSidecarContainerName must be set when Transparent egress filtering is enabled.");
                }

                var expectedContainerMode = $"{ContainerNetworkModePrefix}{options.EgressSidecarContainerName.Trim()}";
                if (string.Equals(actualMode, expectedContainerMode, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(expectedSidecarContainerId))
                {
                    var expectedContainerIdMode = $"{ContainerNetworkModePrefix}{expectedSidecarContainerId.Trim()}";
                    if (string.Equals(actualMode, expectedContainerIdMode, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                }

                return $"Network mode mismatch: '{actualMode}' vs '{expectedContainerMode}'";
            }

            var expectedProxyNetwork = ResolveEffectiveEgressProxyNetworkName(options);
            return string.Equals(actualMode, expectedProxyNetwork, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"Network mode mismatch: '{actualMode}' vs '{expectedProxyNetwork}'";
        }

        if (string.Equals(actualMode, NoneNetworkMode, StringComparison.OrdinalIgnoreCase))
        {
            return $"Network mode mismatch: '{actualMode}' vs online network";
        }

        if (actualMode.StartsWith(ContainerNetworkModePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return $"Network mode mismatch: stale sidecar network '{actualMode}' when egress filtering is disabled";
        }

        if (string.Equals(actualMode, ContainerEgressConstants.ExplicitProxyNetworkName, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(options.EgressProxyNetworkName) &&
             string.Equals(actualMode, options.EgressProxyNetworkName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return $"Network mode mismatch: stale egress proxy network '{actualMode}' when egress filtering is disabled";
        }

        return null;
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

    private static string? EvaluateForbiddenEnvVarKeyDrift(string envInspectOutput, string envVarName)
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
            if (string.Equals(name, envVarName, StringComparison.Ordinal))
            {
                return $"Environment mismatch: stale {envVarName}='{trimmed[(eqIdx + 1)..]}'";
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

    private static IReadOnlyList<string> GetAllKnownDotnetToolsMaskPaths()
    {
        var paths = new List<string>(1 + ContainerExecutorOptions.BakedDotnetToolPackageIds.Count)
        {
            ContainerExecutorOptions.HostDotnetToolsContainerPath
        };

        foreach (var packageId in ContainerExecutorOptions.BakedDotnetToolPackageIds.Values)
        {
            paths.Add($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/{ContainerExecutorOptions.DotnetToolsStoreRelativePath}/{packageId}");
        }

        return paths;
    }

    private static IReadOnlyList<string> GetDotnetToolsMaskPaths(ContainerExecutorOptions options)
    {
        var allowedTools = NormalizeAndValidateAllowedDotnetTools(options.AllowedDotnetTools);
        if (!IsManagedBaseImage(options.ContainerImage))
        {
            return Array.Empty<string>();
        }

        if (!options.MountHostDotnetTools || (allowedTools != null && allowedTools.Count == 0))
        {
            return [ContainerExecutorOptions.HostDotnetToolsContainerPath];
        }

        if (allowedTools == null)
        {
            return Array.Empty<string>();
        }

        // In --read-only rootfs mode, runc cannot create missing .store/<pkg-id> mountpoints.
        // On .NET stack images all 5 .store/<pkg-id> directories exist; non-.NET stack images ship mdfetch and devskim;
        // base images have an empty /opt/ncf-dotnet-tools directory. When ResolvedStackImageSpec is unknown in
        // --read-only mode, emit all excluded .store/<pkg-id> masks (intended for .NET stack images; use
        // MountHostDotnetTools=false or AllowedDotnetTools=[] for full masking on base images).
        var spec = options.ResolvedStackImageSpec;
        var hasKnownSpec = options.IsRestrictedReadOnly && spec != null;
        var specHasDotnet = hasKnownSpec && spec!.Stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase);
        var specHasAnyStack = hasKnownSpec && spec!.Stacks.Count > 0;

        var allowedSet = new HashSet<string>(allowedTools, StringComparer.OrdinalIgnoreCase);
        var maskPaths = new List<string>();
        foreach (var (toolCommand, packageId) in ContainerExecutorOptions.BakedDotnetToolPackageIds)
        {
            if (allowedSet.Contains(toolCommand))
            {
                continue;
            }

            if (hasKnownSpec && !specHasDotnet)
            {
                var isBakedInNonDotnetStack =
                    specHasAnyStack &&
                    (string.Equals(toolCommand, MarkdownFetchToolCommand, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(toolCommand, SecurityConstants.DevSkimToolCommand, StringComparison.OrdinalIgnoreCase));
                if (!isBakedInNonDotnetStack)
                {
                    continue;
                }
            }

            maskPaths.Add($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/{ContainerExecutorOptions.DotnetToolsStoreRelativePath}/{packageId}");
        }

        return maskPaths;
    }

    public static string ResolveHostPath(string path, ContainerExecutorOptions options, ContainerMountKind kind) =>
        kind == ContainerMountKind.NamedVolume ? path : ResolveHostPath(path, options);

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

        if (options.ResolvedStackImageSpec?.ExtraPathDirectories != null)
        {
            pathEntries.AddRange(options.ResolvedStackImageSpec.ExtraPathDirectories.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        var isManagedBaseImage = IsManagedBaseImage(options.ContainerImage);

        if (options.IncludeAndroidSdk)
        {
            pathEntries.Add($"{ContainerExecutorOptions.ContainerAndroidSdkPath}/platform-tools");
            pathEntries.Add($"{ContainerExecutorOptions.ContainerAndroidSdkPath}/cmdline-tools/latest/bin");
        }

        if (isManagedBaseImage && options.ResolvedStackImageSpec == null)
        {
            pathEntries.Add("/usr/share/dotnet");
        }

        var allowedTools = NormalizeAndValidateAllowedDotnetTools(options.AllowedDotnetTools);
        var dotnetToolsFullyDisabled = !options.MountHostDotnetTools || (allowedTools != null && allowedTools.Count == 0);
        var dotnetToolsAllowlisted = options.MountHostDotnetTools && allowedTools is { Count: > 0 };

        if (dotnetToolsAllowlisted)
        {
            pathEntries.Add(ContainerExecutorOptions.AllowedDotnetToolsContainerPath);
        }
        else if (!dotnetToolsFullyDisabled)
        {
            pathEntries.Add(ContainerExecutorOptions.HostDotnetToolsContainerPath);
            pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}{DotnetToolsDirectorySuffix}");
        }
        pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}/.local/bin");
        pathEntries.Add($"{ContainerExecutorOptions.ContainerHomePath}/.cargo/bin");
        if (!dotnetToolsFullyDisabled && !dotnetToolsAllowlisted)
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

    public static List<string> BuildDockerRunArgs(ContainerExecutorOptions options)
    {
        var args = new List<string> { "run", "-d" };

        if (!string.IsNullOrWhiteSpace(options.ContainerNameOrId))
        {
            args.AddRange(["--name", options.ContainerNameOrId]);
        }

        if (!string.IsNullOrWhiteSpace(options.ContainerPlatform))
        {
            args.AddRange(["--platform", options.ContainerPlatform]);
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
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.NoLogoEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}={DotNetCliEnvironmentConstants.EnabledFlagValue}"]);
        args.AddRange(["-e", $"{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}={DotNetCliEnvironmentConstants.EnglishUiLanguage}"]);
        args.AddRange(["-e", $"{ContainerExecutorOptions.DotNetRollForwardEnvVar}={ContainerExecutorOptions.DotNetRollForwardLatestMajor}"]);
        args.AddRange(["-e", $"{ContainerExecutorOptions.VsTestArtifactsBaseDirectoryEnvVar}={vsTestArtifactsBaseDir}"]);
        args.AddRange(["-e", $"LANG={containerLocale}"]);
        args.AddRange(["-e", $"LC_ALL={containerLocale}"]);

        if (options.IncludeAndroidSdk)
        {
            args.AddRange(["-e", $"{ContainerExecutorOptions.AndroidHomeEnvVarName}={ContainerExecutorOptions.ContainerAndroidSdkPath}"]);
            args.AddRange(["-e", $"{ContainerExecutorOptions.AndroidSdkRootEnvVarName}={ContainerExecutorOptions.ContainerAndroidSdkPath}"]);
        }

        if (options.MountPackageCaches)
        {
            var isOffline = IsNetworkNoneExpected(options);
            foreach (var (name, value) in ContainerExecutorOptions.PackageCacheEnvironment)
            {
                if (string.Equals(name, ContainerExecutorOptions.CargoHomeEnvVarName, StringComparison.Ordinal) &&
                    !ShouldExportCargoHome(options))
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

        foreach (var toolsMaskPath in GetDotnetToolsMaskPaths(options))
        {
            args.AddRange(["--tmpfs", $"{toolsMaskPath}:{ReadOnlyTmpfsOption},noexec,nosuid,size=1m"]);
        }

        var workDir = !string.IsNullOrWhiteSpace(options.DefaultWorkingDirectory)
            ? options.DefaultWorkingDirectory
            : options.ContainerWorkspacePath;
        if (!string.IsNullOrWhiteSpace(workDir))
        {
            args.AddRange(["-w", workDir]);
        }

        if (options.RuntimeFlavor == ContainerRuntimeFlavor.PodmanRootless && !options.IsRestrictedReadOnly)
        {
            args.Add("--userns=keep-id");
        }

        var effectiveUser = ResolveEffectiveUser(options);
        if (!string.IsNullOrWhiteSpace(effectiveUser))
        {
            args.AddRange(["--user", effectiveUser]);
        }

        if (options.IsSelinuxEnforcing)
        {
            args.AddRange(["--security-opt", "label=disable"]);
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

        if (IsNetworkNoneExpected(options))
        {
            args.AddRange(["--network", NoneNetworkMode]);
            args.AddRange(["-e", $"{ContainerExecutorOptions.NpmConfigOfflineEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}"]);
            args.AddRange(["-e", $"{ContainerExecutorOptions.NpmConfigOfflineUpperEnvVarName}={ContainerExecutorOptions.OfflineTrueValue}"]);
        }
        else if (IsEgressFilteringActive(options) && options.EgressRedirectionMode == EgressRedirectionMode.Transparent)
        {
            if (string.IsNullOrWhiteSpace(options.EgressSidecarContainerName))
            {
                throw new ContainerEgressConfigurationException(
                    "EgressSidecarContainerName must be set when Transparent egress filtering is enabled.");
            }

            // Docker rejects --add-host when sharing another container's network namespace (--net=container:...).
            args.Add($"--net={ContainerNetworkModePrefix}{options.EgressSidecarContainerName.Trim()}");
        }
        else
        {
            if (IsEgressFilteringActive(options) && options.EgressRedirectionMode == EgressRedirectionMode.ExplicitProxy)
            {
                var proxyNetwork = ResolveEffectiveEgressProxyNetworkName(options);
                var proxyUrl = ResolveEffectiveEgressProxyUrl(options);
                args.AddRange(["--network", proxyNetwork]);
                foreach (var proxyVar in ContainerEgressConstants.ProxyEnvironmentVariableNames)
                {
                    args.AddRange(["-e", $"{proxyVar}={proxyUrl}"]);
                }
            }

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

        var validatedCustomEnv = NormalizeAndValidateCustomEnvironmentVariables(options);
        var customEnvNames = validatedCustomEnv
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);
        var expectedCustomEnvHash = ResolveExpectedCustomEnvironmentHash(options);
        if (!string.IsNullOrEmpty(expectedCustomEnvHash))
        {
            args.AddRange(["--label", $"{ContainerExecutorOptions.CustomEnvHashLabelKey}={expectedCustomEnvHash}"]);
        }

        foreach (var customEnv in validatedCustomEnv)
        {
            if (customEnv.IsSecret)
            {
                // Key-only forwarding: secret value is supplied exclusively via ProcessStartSpec.EnvironmentVariables.
                args.AddRange(["-e", customEnv.Name]);
            }
            else
            {
                args.AddRange(["-e", $"{customEnv.Name}={customEnv.Value}"]);
            }
        }

        foreach (var (extraKey, extraValue) in NormalizeAndValidateExtraEnvironmentVariables(options.ExtraEnvironmentVariables))
        {
            if (customEnvNames.Contains(extraKey))
            {
                continue;
            }

            args.AddRange(["-e", $"{extraKey}={extraValue}"]);
        }

        if (ShouldMountMdfetchSafetyConfig(options))
        {
            args.AddRange(["-e", $"{ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName}={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}"]);
            var mdfetchHash = options.MdfetchSafetyConfigHash?.Trim();
            if (!string.IsNullOrEmpty(mdfetchHash))
            {
                args.AddRange(["--label", $"{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}={mdfetchHash}"]);
            }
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
            wslArgs.AddRange(["--exec", options.ShellExecutable]);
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
        var secretEnv = BuildSecretEnvironmentVariablesForDockerRun(options);

        if (options.UseWsl)
        {
            ValidateNoUnexpandedTildeVolumeMountsForWslExec(runArgs);

            var wslArgs = new List<string>();
            if (!string.IsNullOrWhiteSpace(options.WslDistribution))
            {
                wslArgs.AddRange(["-d", options.WslDistribution.Trim()]);
            }
            wslArgs.AddRange(["--exec", options.ShellExecutable]);
            wslArgs.AddRange(runArgs);

            return new ProcessStartSpec
            {
                FileName = options.WslExecutable,
                ArgumentList = wslArgs,
                TimeoutSeconds = options.DefaultTimeoutSeconds,
                EnvironmentVariables = secretEnv is { Count: > 0 }
                    ? WslEnvHelper.BuildForwardedEnvironment(secretEnv)
                    : null
            };
        }

        return new ProcessStartSpec
        {
            FileName = options.ShellExecutable,
            ArgumentList = runArgs,
            TimeoutSeconds = options.DefaultTimeoutSeconds,
            EnvironmentVariables = secretEnv
        };
    }

    private static void ValidateNoUnexpandedTildeVolumeMountsForWslExec(IReadOnlyList<string> runArgs)
    {
        for (var i = 0; i < runArgs.Count; i++)
        {
            var arg = runArgs[i];
            string? mountSpec = null;

            if ((arg is "-v" or "--volume") && i + 1 < runArgs.Count)
            {
                mountSpec = runArgs[++i];
            }
            else if (arg.StartsWith("--volume=", StringComparison.Ordinal))
            {
                mountSpec = arg["--volume=".Length..];
            }

            if (string.IsNullOrEmpty(mountSpec))
            {
                continue;
            }

            var separatorIndex = mountSpec.IndexOf(':');
            var source = separatorIndex >= 0 ? mountSpec[..separatorIndex] : mountSpec;
            if (IsUnexpandedTildeSource(source))
            {
                throw new InvalidOperationException(
                    $"Unexpanded tilde bind mount source '{source}' cannot be passed directly to 'wsl.exe --exec {DefaultDockerExecutable}' because no shell expands '~'. " +
                    $"Enable {nameof(ContainerExecutorOptions.ExpandTildeInMounts)} and provide a valid {nameof(ContainerExecutorOptions.WslUserName)}.");
            }
        }
    }

    private static bool IsUnexpandedTildeSource(string source) =>
        source == "~" ||
        source.StartsWith("~/", StringComparison.Ordinal) ||
        source.StartsWith("~\\", StringComparison.Ordinal);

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
    /// Returns <see langword="true"/> when <c>mdfetch-safety.json</c> should be bind-mounted read-only into the container.
    /// Excluded from <c>RestrictedReadOnly</c> (<c>--read-only</c> rootfs) and <c>SystemNightwatch</c> scopes, mirroring <see cref="ShouldMountNuGetConfig"/>.
    /// </summary>
    public static bool ShouldMountMdfetchSafetyConfig(ContainerExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return !string.IsNullOrWhiteSpace(options.MdfetchSafetyConfigPath) &&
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
        return IsNetworkNoneExpected(options) &&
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
    /// Returns <see langword="true"/> when the configured image is a managed NightCodeForge base or stack image
    /// (<c>ncf-agent-base*</c>, <c>ncf-agent-*</c>, <c>ncf-stack-*</c>, or <c>nightcodeforge-agent*</c>, excluding <c>ncf-bench-*</c>).
    /// </summary>
    public static bool IsManagedBaseImage(string? containerImage)
    {
        var image = !string.IsNullOrWhiteSpace(containerImage)
            ? containerImage.Trim()
            : ContainerExecutorOptions.DefaultAgentBaseImage;

        if (image.StartsWith("ncf-bench-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return image.StartsWith("ncf-agent-base", StringComparison.OrdinalIgnoreCase) ||
               image.StartsWith("ncf-agent-", StringComparison.OrdinalIgnoreCase) ||
               image.StartsWith("ncf-stack-", StringComparison.OrdinalIgnoreCase) ||
               image.StartsWith(ManagedAlternateBaseImagePrefix, StringComparison.OrdinalIgnoreCase);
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
            var baseDockerfile = ContainerStackImageBuilder.AppendBaseDockerfileHashLabel(
                ContainerExecutorOptions.DefaultAgentBaseDockerfile);
            File.WriteAllText(dockerfilePath, baseDockerfile);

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

    private static string NormalizeMountSourcePath(string path, bool useWsl = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var norm = path.Replace('\\', '/').TrimEnd('/');

        if (norm.StartsWith("/private/var/", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("/private/var", StringComparison.OrdinalIgnoreCase))
        {
            norm = norm["/private".Length..];
        }
        else if (norm.StartsWith("/private/tmp/", StringComparison.OrdinalIgnoreCase) ||
                 norm.Equals("/private/tmp", StringComparison.OrdinalIgnoreCase))
        {
            norm = norm["/private".Length..];
        }

        if (norm.StartsWith("/host_mnt/Users/", StringComparison.OrdinalIgnoreCase) && !useWsl)
        {
            norm = norm["/host_mnt".Length..];
        }
        else if (norm.StartsWith("/host_mnt/", StringComparison.OrdinalIgnoreCase))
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

