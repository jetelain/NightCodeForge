using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Active Envoy egress proxy sidecar session attached to a sandbox container.
/// </summary>
public sealed record EnvoySidecarSession(
    string SidecarContainerName,
    string ConfigFilePath,
    EgressRedirectionMode EffectiveMode,
    string? ExplicitProxyUrl = null,
    string? ExplicitProxyNetwork = null);

/// <summary>
/// Outcome of probing whether the active Docker/Podman runtime supports <c>--cap-add=NET_ADMIN</c>
/// for transparent <c>iptables</c> egress redirection.
/// </summary>
public sealed record NetAdminCapabilityResult(
    bool SupportsNetAdmin,
    bool IsRootless,
    string Reason);

/// <summary>
/// Manages the lifecycle of opt-in Envoy egress proxy sidecar containers and <c>iptables</c> redirection rules.
/// </summary>
public interface IEnvoyEgressProxyManager
{
    string ResolveSidecarContainerName(string workerContainerName, int? taskId);
    bool HasActiveSidecar(string workerContainerName, int? taskId);
    bool HasPersistedSidecarConfig(string workerContainerName, int? taskId);

    Task<NetAdminCapabilityResult> ProbeNetAdminSupportAsync(
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default);

    Task<EnvoySidecarSession?> EnsureSidecarRunningAsync(
        ContainerExecutorOptions targetOptions,
        SandboxScopeDescriptor scope,
        ContainerEgressOptions egressOptions,
        ContainerRuntimeCapabilities runtime,
        CancellationToken cancellationToken = default);

    Task TeardownSidecarAsync(
        ContainerExecutorOptions targetOptions,
        string workerContainerName,
        int? taskId,
        CancellationToken cancellationToken = default);
}
