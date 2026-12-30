namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Readiness details probed from the architecture-qualified <c>ncf-android-sdk-{arch}</c> named volume.
/// </summary>
public sealed record ContainerAndroidSdkStatus(
    bool IsReady,
    bool HasCmdlineTools,
    bool HasPlatformTools,
    bool HasAcceptedLicenses,
    IReadOnlyList<string> InstalledPlatforms,
    string? DiagnosticMessage);

/// <summary>
/// Result of probing or provisioning the Android SDK inside the <c>ncf-android-sdk-{arch}</c> named volume.
/// </summary>
public sealed record ContainerAndroidSdkProvisionResult(
    bool Succeeded,
    string VolumeName,
    string Architecture,
    ContainerAndroidSdkStatus Status,
    string? DiagnosticMessage);

/// <summary>
/// Manages the architecture-qualified <c>ncf-android-sdk-{arch}</c> named volume containing Android
/// <c>cmdline-tools</c>, <c>platform-tools</c>, <c>build-tools</c>, API platforms, and accepted licenses.
/// </summary>
public interface IContainerAndroidSdkProvisioner
{
    /// <summary>
    /// Returns the architecture-qualified named volume name (<c>ncf-android-sdk-{arch}</c>).
    /// </summary>
    string GetAndroidSdkVolumeName(string containerArchitecture);

    /// <summary>
    /// Passively probes Android SDK readiness inside <c>ncf-android-sdk-{arch}</c> mounted read-only,
    /// without downloading tools or auto-building missing container images.
    /// </summary>
    Task<ContainerAndroidSdkStatus> ProbeAndroidSdkAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string? platform,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures <c>ncf-android-sdk-{arch}</c> contains <c>cmdline-tools</c>, <c>platform-tools</c>, <c>build-tools</c>,
    /// requested Android API platforms, and accepted licenses. Fails fast in air-gapped mode if unpopulated.
    /// </summary>
    Task<ContainerAndroidSdkProvisionResult> EnsureAndroidSdkProvisionedAsync(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string? wslExecutable,
        string? platform,
        IReadOnlyList<string>? apiLevels,
        string? bootstrapImageTag,
        bool airGappedMode,
        CancellationToken cancellationToken = default);
}
