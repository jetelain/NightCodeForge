using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Core.Tailscale;

/// <summary>Result of a Tailscale CLI invocation.</summary>
public record TailscaleCliResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Executes the <c>tailscale</c> CLI.</summary>
public interface ITailscaleCliRunner
{
    Task<TailscaleCliResult> RunAsync(
        IReadOnlyList<string> arguments,
        int timeoutSeconds,
        CancellationToken cancellationToken);
}

/// <summary>Metadata describing a tailnet peer returned by <c>tailscale status --json</c>.</summary>
public sealed record TailscalePeerInfo(
    string HostName,
    string DnsName,
    string Os,
    bool Online,
    IReadOnlyList<string> TailscaleIps,
    string TargetName);

/// <summary>Tailscale / Taildrop availability probe result and discovered tailnet peers.</summary>
public sealed record TaildropAvailability(
    bool IsAvailable,
    bool IsAuthenticated,
    string? SelfDnsName,
    string? ErrorMessage,
    IReadOnlyList<TailscalePeerInfo> Peers);

/// <summary>A received <c>.ncf-handoff</c> archive retrieved via <c>tailscale file get</c>.</summary>
public sealed record TaildropReceivedBundle(
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTimeOffset ReceivedAtUtc,
    HandoffManifest? Manifest,
    string? InspectionError);

/// <summary>
/// Optional Taildrop transfer service (<c>tailscale file cp</c> / <c>tailscale file get</c>)
/// shared across Web UI and <c>ncf handoff</c> CLI.
/// </summary>
public interface ITaildropTransferService
{
    /// <summary>
    /// Validates and normalizes a Tailscale peer target name, rejecting leading hyphens,
    /// whitespace, colons, slashes, and control characters.
    /// </summary>
    string ValidatePeerTarget(string peerTarget);

    /// <summary>
    /// Probes local Tailscale CLI availability, daemon authentication, and tailnet peer list.
    /// </summary>
    Task<TaildropAvailability> ProbePeersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes a <c>.ncf-handoff</c> archive directly to <paramref name="peerTarget"/> via <c>tailscale file cp</c>.
    /// </summary>
    Task SendBundleAsync(string bundlePath, string peerTarget, CancellationToken cancellationToken = default);

    /// <summary>
    /// Receives pending Taildrop files into <paramref name="incomingStagingDir"/> via <c>tailscale file get</c>,
    /// filters <c>.ncf-handoff</c> files, and inspects their manifests.
    /// </summary>
    Task<IReadOnlyList<TaildropReceivedBundle>> ReceiveBundlesAsync(
        string incomingStagingDir,
        CancellationToken cancellationToken = default);
}
