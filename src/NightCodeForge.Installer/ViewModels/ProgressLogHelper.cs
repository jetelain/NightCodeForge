namespace NightCodeForge.Installer.ViewModels;

using System.Collections.ObjectModel;
using NightCodeForge.Installer.Core.Models;

/// <summary>
/// Formats progress log entries and coalesces consecutive download progress lines for the same component
/// so high-frequency transfer updates replace the active line instead of flooding the log view.
/// </summary>
public static class ProgressLogHelper
{
    private const string DownloadingPrefix = "Downloading ";
    private const string SizeParenDelimiter = " (";
    private const string EllipsisSuffix = "...";

    public static void AppendOrCoalesce(ObservableCollection<string> logLines, InstallerProgressEvent progressEvent)
    {
        ArgumentNullException.ThrowIfNull(logLines);
        ArgumentNullException.ThrowIfNull(progressEvent);

        var formatted = $"[{progressEvent.Step}] {progressEvent.Message}";
        var downloadKey = TryExtractDownloadCoalescePrefix(progressEvent.Step, progressEvent.Message);

        if (downloadKey is not null && logLines.Count > 0)
        {
            var last = logLines[^1];
            if (last.StartsWith(downloadKey, StringComparison.Ordinal) &&
                last.EndsWith(EllipsisSuffix, StringComparison.Ordinal) &&
                last.Length > downloadKey.Length &&
                char.IsAsciiDigit(last[downloadKey.Length]))
            {
                logLines[^1] = formatted;
                return;
            }
        }

        logLines.Add(formatted);
    }

    private static string? TryExtractDownloadCoalescePrefix(string step, string message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            !message.StartsWith(DownloadingPrefix, StringComparison.Ordinal) ||
            !message.EndsWith(EllipsisSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        var parenIndex = message.IndexOf(SizeParenDelimiter, DownloadingPrefix.Length, StringComparison.Ordinal);
        if (parenIndex <= DownloadingPrefix.Length)
        {
            return null;
        }

        var sizeStartIndex = parenIndex + SizeParenDelimiter.Length;
        if (sizeStartIndex >= message.Length || !char.IsAsciiDigit(message[sizeStartIndex]))
        {
            return null;
        }

        var componentSegment = message[..parenIndex];
        return $"[{step}] {componentSegment}{SizeParenDelimiter}";
    }
}
