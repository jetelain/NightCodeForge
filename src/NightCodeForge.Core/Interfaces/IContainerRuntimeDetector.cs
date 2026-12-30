namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Identified host/WSL container runtime flavor used to apply appropriate UID/GID, userns, SELinux, and cache mount policies.
/// </summary>
public enum ContainerRuntimeFlavor
{
    DockerRootfulLinux = 0,
    DockerRootlessLinux = 1,
    PodmanRootless = 2,
    DockerWsl2 = 3,
    MacOsDockerDesktop = 4,
    MacOsOrbStack = 5,
    MacOsColima = 6
}

/// <summary>
/// Probed container runtime capabilities for the active host or WSL2 environment.
/// </summary>
public sealed record ContainerRuntimeCapabilities(
    ContainerRuntimeFlavor RuntimeFlavor,
    string ContainerCliExecutable,
    string ContainerArchitecture,
    bool IsRootless,
    bool IsSelinuxEnforcing)
{
    public bool IsMacOs => RuntimeFlavor is
        ContainerRuntimeFlavor.MacOsDockerDesktop or
        ContainerRuntimeFlavor.MacOsOrbStack or
        ContainerRuntimeFlavor.MacOsColima;

    public bool IsPodman => RuntimeFlavor == ContainerRuntimeFlavor.PodmanRootless;
}

/// <summary>
/// Probes and caches container runtime capabilities (CLI executable, flavor, architecture, rootless, SELinux).
/// </summary>
public interface IContainerRuntimeDetector
{
    /// <summary>
    /// Detects container runtime capabilities synchronously (cached per target environment).
    /// </summary>
    ContainerRuntimeCapabilities Detect(bool useWsl, string? wslDistribution, string? wslExecutable);

    /// <summary>
    /// Detects container runtime capabilities asynchronously (cached per target environment).
    /// </summary>
    Task<ContainerRuntimeCapabilities> DetectAsync(
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears cached runtime capability probe results.
    /// </summary>
    void ClearCache();
}
