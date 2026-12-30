namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Result of probing or provisioning the container-native Antigravity ACP (<c>agy</c>) binary inside a named volume.
/// </summary>
public sealed record ContainerAcpProvisionResult(
    bool Succeeded,
    string VolumeName,
    string Architecture,
    string? Version,
    string? DiagnosticMessage);

/// <summary>
/// Manages the architecture-qualified <c>ncf-acp-tools-{arch}</c> named volume containing the Linux <c>agy</c> binary.
/// </summary>
public interface IContainerAcpProvisioner
{
    /// <summary>
    /// Returns the architecture-qualified named volume name (<c>ncf-acp-tools-{arch}</c>).
    /// </summary>
    string GetAcpToolsVolumeName(string containerArchitecture);

    /// <summary>
    /// Checks whether <c>/opt/ncf-acp/agy</c> is already provisioned and executable inside the named volume.
    /// </summary>
    Task<bool> IsAgyProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures the Linux <c>agy</c> binary is installed inside <c>ncf-acp-tools-{arch}</c>, failing fast in air-gapped mode if unpopulated.
    /// </summary>
    Task<ContainerAcpProvisionResult> EnsureAgyProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        bool airGappedMode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Probes <c>/opt/ncf-acp/agy --version</c> inside <c>ncf-agent-base:v7</c> with the named volume mounted read-only.
    /// </summary>
    Task<string?> ProbeAgyVersionAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        CancellationToken cancellationToken = default);
}
