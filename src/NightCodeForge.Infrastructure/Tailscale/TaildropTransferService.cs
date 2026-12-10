using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Tailscale;

namespace NightCodeForge.Infrastructure.Tailscale;

/// <summary>
/// Implements peer enumeration and Taildrop bundle transfer (<c>tailscale file cp</c> / <c>tailscale file get</c>)
/// over <see cref="ITailscaleCliRunner"/> with strict target validation and actionable offline/permission diagnostics.
/// </summary>
public sealed class TaildropTransferService : ITaildropTransferService
{
    private const int ProbeTimeoutSeconds = 10;
    private const int TransferTimeoutSeconds = 300;

    private readonly ITailscaleCliRunner _cli;
    private readonly IHandoffBundleEngine _bundleEngine;
    private readonly ILogger<TaildropTransferService> _logger;

    public TaildropTransferService(
        ITailscaleCliRunner cli,
        IHandoffBundleEngine bundleEngine,
        ILogger<TaildropTransferService> logger)
    {
        _cli = cli ?? throw new ArgumentNullException(nameof(cli));
        _bundleEngine = bundleEngine ?? throw new ArgumentNullException(nameof(bundleEngine));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ValidatePeerTarget(string peerTarget)
    {
        if (string.IsNullOrWhiteSpace(peerTarget))
        {
            throw new HandoffSecurityException("Taildrop peer target cannot be empty.");
        }

        var trimmed = peerTarget.Trim();
        if (trimmed.StartsWith('-'))
        {
            throw new HandoffSecurityException($"Invalid Taildrop peer target '{trimmed}': target must not start with '-'.");
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is ':' or '/' or '\\')
            {
                throw new HandoffSecurityException(
                    $"Invalid Taildrop peer target '{trimmed}': whitespace, colons, slashes, and control characters are forbidden.");
            }
        }

        return trimmed;
    }

    public async Task<TaildropAvailability> ProbePeersAsync(CancellationToken cancellationToken = default)
    {
        var version = await _cli.RunAsync(["version"], ProbeTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (!version.Succeeded)
        {
            var msg = string.IsNullOrWhiteSpace(version.StandardError)
                ? "Tailscale CLI is not available in PATH. Local .ncf-handoff file export/import remains available."
                : $"Tailscale CLI is unavailable ({version.StandardError.Trim()}). Local .ncf-handoff file export/import remains available.";
            return new TaildropAvailability(false, false, null, msg, []);
        }

        var status = await _cli.RunAsync(["status", "--json"], ProbeTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (!status.Succeeded || !TailscaleStatusParser.IsAuthenticated(status.StandardOutput))
        {
            var errDetail = string.IsNullOrWhiteSpace(status.StandardError)
                ? "Tailscale is offline or unauthenticated (run 'tailscale up')."
                : $"Tailscale is offline or unauthenticated ({status.StandardError.Trim()}).";
            return new TaildropAvailability(
                false,
                false,
                null,
                $"{errDetail} Local .ncf-handoff file export/import remains available.",
                []);
        }

        var selfDns = TailscaleStatusParser.GetNodeDnsName(status.StandardOutput);
        var peers = TailscaleStatusParser.GetPeers(status.StandardOutput);
        return new TaildropAvailability(true, true, selfDns, null, peers);
    }

    public async Task SendBundleAsync(string bundlePath, string peerTarget, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            throw new ArgumentException("Bundle path cannot be empty.", nameof(bundlePath));
        }

        var fullBundlePath = Path.GetFullPath(bundlePath);
        if (!File.Exists(fullBundlePath))
        {
            throw new FileNotFoundException($"Handoff bundle '{fullBundlePath}' does not exist.", fullBundlePath);
        }

        var validatedTarget = ValidatePeerTarget(peerTarget);
        var availability = await ProbePeersAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.IsAvailable)
        {
            throw new HandoffException(availability.ErrorMessage ?? "Tailscale is offline or unauthenticated.");
        }

        var destination = $"{validatedTarget}:";
        _logger.LogInformation("Sending handoff bundle '{BundlePath}' via Taildrop to '{Destination}'.", fullBundlePath, destination);

        var result = await _cli.RunAsync(["file", "cp", fullBundlePath, destination], TransferTimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw new HandoffException(FormatTaildropFailure("send", result));
        }
    }

    public async Task<IReadOnlyList<TaildropReceivedBundle>> ReceiveBundlesAsync(
        string incomingStagingDir,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(incomingStagingDir))
        {
            throw new ArgumentException("Incoming staging directory cannot be empty.", nameof(incomingStagingDir));
        }

        var fullDir = Path.GetFullPath(incomingStagingDir);
        Directory.CreateDirectory(fullDir);

        var availability = await ProbePeersAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.IsAvailable)
        {
            throw new HandoffException(availability.ErrorMessage ?? "Tailscale is offline or unauthenticated.");
        }

        var result = await _cli.RunAsync(["file", "get", fullDir], TransferTimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new HandoffException(FormatTaildropFailure("receive", result));
        }

        var files = Directory.EnumerateFiles(fullDir, $"*{HandoffConstants.BundleFileExtension}", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();

        var received = new List<TaildropReceivedBundle>(files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HandoffManifest? manifest = null;
            string? inspectionError = null;
            try
            {
                manifest = await _bundleEngine.InspectBundleAsync(file.FullName, verifyChecksums: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HandoffException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                inspectionError = ex.Message;
                _logger.LogWarning(ex, "Taildrop file '{FilePath}' failed handoff manifest inspection.", file.FullName);
            }

            received.Add(new TaildropReceivedBundle(
                FilePath: file.FullName,
                FileName: file.Name,
                SizeBytes: file.Length,
                ReceivedAtUtc: new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
                Manifest: manifest,
                InspectionError: inspectionError));
        }

        return received;
    }

    private static string FormatTaildropFailure(string operation, TailscaleCliResult result)
    {
        var raw = $"{result.StandardError} {result.StandardOutput}".Trim();
        var lower = raw.ToLowerInvariant();

        if (lower.Contains("operator", StringComparison.Ordinal) ||
            lower.Contains("access denied", StringComparison.Ordinal) ||
            lower.Contains("permission", StringComparison.Ordinal))
        {
            return $"Taildrop {operation} failed due to Tailscale operator permissions ({raw}). " +
                   "Run 'sudo tailscale set --operator=$USER' on Linux/macOS or verify Tailscale desktop permissions, " +
                   "or use local .ncf-handoff file export/import instead.";
        }

        if (lower.Contains("not running", StringComparison.Ordinal) ||
            lower.Contains("stopped", StringComparison.Ordinal) ||
            lower.Contains("needs login", StringComparison.Ordinal) ||
            lower.Contains("logged out", StringComparison.Ordinal))
        {
            return $"Taildrop {operation} failed because Tailscale is offline or unauthenticated ({raw}). " +
                   "Run 'tailscale up' or use local .ncf-handoff file export/import.";
        }

        if (lower.Contains("taildrop is not enabled", StringComparison.Ordinal) ||
            lower.Contains("taildrop disabled", StringComparison.Ordinal) ||
            lower.Contains("file sharing is not enabled", StringComparison.Ordinal) ||
            lower.Contains("file sharing disabled", StringComparison.Ordinal) ||
            lower.Contains("not enabled", StringComparison.Ordinal))
        {
            return $"Taildrop {operation} failed because Taildrop is disabled on your tailnet ({raw}). " +
                   "Enable Taildrop in the Tailscale admin console or use local .ncf-handoff file export/import.";
        }

        return string.IsNullOrWhiteSpace(raw)
            ? $"Taildrop {operation} failed with exit code {result.ExitCode}. Local .ncf-handoff file export/import remains available."
            : $"Taildrop {operation} failed (exit code {result.ExitCode}): {raw}";
    }
}
