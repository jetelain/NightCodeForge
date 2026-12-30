namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Resolves the host or WSL user identity (UID:GID) to maintain consistent file ownership inside containers.
/// </summary>
public interface IHostUserIdentityResolver
{
    /// <summary>
    /// Resolves the host user UID and GID formatted as 'uid:gid' (e.g. '1000:1000').
    /// </summary>
    string ResolveUserIdentity(bool useWsl, string? wslDistribution, string? wslExecutable);

    /// <summary>
    /// Resolves the effective <c>--user</c> argument for the given container runtime and security tier.
    /// Returns <see langword="null"/> when <c>--user</c> must be omitted (e.g., rootless Docker Standard mode).
    /// </summary>
    string? ResolveUserIdentity(
        ContainerRuntimeCapabilities runtime,
        bool isRestrictedReadOnly,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable) =>
        isRestrictedReadOnly ? "1000:1000" : ResolveUserIdentity(useWsl, wslDistribution, wslExecutable);
}
