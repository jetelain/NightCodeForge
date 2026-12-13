namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Diagnostic result of probing the host's WSL2 environment.
/// </summary>
/// <param name="IsAvailable">True when at least one usable WSL2 Linux distribution is available.</param>
/// <param name="DefaultDistribution">Detected or configured default WSL2 distribution name, or null when unavailable.</param>
/// <param name="AvailableDistributions">All detected non-Docker WSL2 distributions.</param>
/// <param name="ErrorMessage">Actionable diagnostic error when WSL2 is unavailable or probing failed.</param>
public record WslProbeResult(
    bool IsAvailable,
    string? DefaultDistribution,
    IReadOnlyList<string> AvailableDistributions,
    string? ErrorMessage);

/// <summary>
/// Provides cached metadata about the local WSL2 environment, including default distribution name and Linux username.
/// </summary>
public interface IWslMetadataService
{
    /// <summary>
    /// Probes the local WSL2 environment and returns availability, detected distributions, and any diagnostic errors
    /// without fabricating a synthetic fallback distribution.
    /// </summary>
    WslProbeResult ProbeEnvironment();

    /// <summary>
    /// Gets the default WSL2 distribution name (e.g. "Ubuntu"). Cached across invocations.
    /// </summary>
    string GetDefaultDistributionName();

    /// <summary>
    /// Gets the default Linux username within the target WSL2 distribution (or the default distribution when omitted).
    /// Cached per distribution across invocations.
    /// </summary>
    string GetDefaultUserName(string? distribution = null);

    /// <summary>
    /// Clears any cached metadata, forcing subsequent queries to re-evaluate from the system.
    /// </summary>
    void ClearCache();
}
