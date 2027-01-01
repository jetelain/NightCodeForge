namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Resolved specification for a managed layered NightCodeForge container stack image.
/// </summary>
public sealed record ContainerStackImageSpec(
    string ImageTag,
    IReadOnlyList<string> Stacks,
    IReadOnlyDictionary<string, string> SdkVersions,
    IReadOnlyList<string> DotnetWorkloads,
    bool IncludePlaywrightDeps,
    bool IncludeAndroidSdk,
    string? Platform,
    string TargetArchitecture,
    string? CustomDockerfilePath,
    bool IsBaseImage,
    IReadOnlyList<string> ExtraPathDirectories,
    IReadOnlyDictionary<string, string> StackEnvironmentVariables)
{
    /// <summary>
    /// When <see langword="true"/>, installs only the Temurin JDK and <c>JAVA_HOME</c> without <c>maven</c>/<c>gradle</c>
    /// (used for .NET MAUI/Android repos that do not use JVM build tools).
    /// </summary>
    public bool IncludeJdk { get; init; }

    /// <summary>
    /// Optional validated Android API platform levels (e.g. <c>["android-36"]</c>) configured for bootstrapping
    /// the <c>ncf-android-sdk-{arch}</c> named volume.
    /// </summary>
    public IReadOnlyList<string> AndroidApiLevels { get; init; } = [];
    /// <summary>
    /// Gets the normalized architecture token used for named volumes (<c>amd64</c> or <c>arm64</c>),
    /// honoring an explicit <see cref="Platform"/> override when present.
    /// </summary>
    public string EffectiveVolumeArchitecture
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Platform))
            {
                var p = Platform.Trim().ToLowerInvariant();
                if (p.EndsWith("amd64", StringComparison.Ordinal) || p.EndsWith("x86_64", StringComparison.Ordinal))
                {
                    return "amd64";
                }
                if (p.EndsWith("arm64", StringComparison.Ordinal) || p.EndsWith("aarch64", StringComparison.Ordinal))
                {
                    return "arm64";
                }
            }

            return string.IsNullOrWhiteSpace(TargetArchitecture) ? "amd64" : TargetArchitecture;
        }
    }
}

/// <summary>
/// Result of resolving a container image for a sandbox scope.
/// </summary>
public sealed record ContainerStackResolution(
    string ImageTag,
    ContainerStackImageSpec? Spec,
    bool IsManagedStackImage);

/// <summary>
/// Resolves, generates Dockerfiles for, and builds layered multi-stage NightCodeForge stack images (<c>ncf-agent-base:v7</c>,
/// <c>ncf-agent-{stack}:v7</c>, <c>ncf-stack-{sha12}:v7</c>).
/// </summary>
public interface IContainerStackImageBuilder
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="containerImage"/> is a managed NightCodeForge base or stack image
    /// (excluding custom benchmark images such as <c>ncf-bench-*</c>).
    /// </summary>
    bool IsManagedStackImage(string? containerImage);

    /// <summary>
    /// Maps legacy managed aliases (<c>ncf-agent-base[:latest|:v1..v6]</c>, <c>nightcodeforge-agent[:latest|:v1..v6]</c>)
    /// to <see cref="ContainerStackImageSpec"/> and resolves workspace stack layers, workloads, Playwright deps, and custom Dockerfiles.
    /// </summary>
    ContainerStackImageSpec ResolveStackImage(SandboxScopeDescriptor scope, ContainerRuntimeCapabilities runtime);

    /// <summary>
    /// Generates the deterministic multi-stage Dockerfile for the given <paramref name="spec"/>.
    /// </summary>
    string GenerateDockerfile(ContainerStackImageSpec spec, string? offlineNuGetPackagesContextRelativePath = null);

    /// <summary>
    /// Ensures the base and derived stack image specified by <paramref name="spec"/> exist and are fresh, building on demand with per-tag locking.
    /// </summary>
    void EnsureImageReady(
        ContainerStackImageSpec spec,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        bool airGappedMode);

    /// <summary>
    /// Asynchronously ensures the base and derived stack image specified by <paramref name="spec"/> exist and are fresh.
    /// </summary>
    Task EnsureImageReadyAsync(
        ContainerStackImageSpec spec,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        bool airGappedMode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans local <c>ncf-stack-*</c> images, excludes any image referenced by running or stopped containers
    /// or present in <paramref name="protectedImageTags"/>, and removes the remaining orphaned images when
    /// <paramref name="dryRun"/> is <see langword="false"/>.
    /// </summary>
    Task<StackImagePruneResult> PruneOrphanedStackImagesAsync(
        IReadOnlySet<string> protectedImageTags,
        bool dryRun,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string containerCliExecutable,
        CancellationToken cancellationToken = default);
}
