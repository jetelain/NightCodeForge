using System.Text;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Formats structured markdown diagnostics and concise gate summaries for SAST scanner results.
/// </summary>
public static class SecurityReportFormatter
{
    public static string FormatFindingsSummary(
        SecurityScanStatus status,
        int blockingCount,
        int advisoryCount,
        int scannedFilesCount)
    {
        return status switch
        {
            SecurityScanStatus.Disabled => "SAST disabled",
            SecurityScanStatus.Skipped => "SAST skipped (tool unavailable)",
            SecurityScanStatus.Failed => $"{blockingCount} blocking, {advisoryCount} advisory across {scannedFilesCount} file(s)",
            SecurityScanStatus.Warning => $"0 blocking, {advisoryCount} advisory across {scannedFilesCount} file(s)",
            _ => $"0 findings across {scannedFilesCount} file(s)"
        };
    }

    public static string FormatDevSkimMarkdown(
        SecurityScanStatus status,
        IReadOnlyList<SecurityFinding> findings,
        int blockingCount,
        int advisoryCount,
        int scannedFilesCount,
        double durationMs,
        SecurityFindingSeverity failThreshold,
        int totalFindingsCount,
        string? notice = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### {SecurityConstants.DevSkimScannerName} ({status})");
        sb.AppendLine();
        sb.AppendLine($"- **Scanned diff files:** {scannedFilesCount}");
        sb.AppendLine($"- **Failure threshold:** {failThreshold} (blocking: {blockingCount}, advisory: {advisoryCount})");
        sb.AppendLine($"- **Duration:** {durationMs:F0} ms");

        if (!string.IsNullOrWhiteSpace(notice))
        {
            sb.AppendLine($"- **Notice:** {notice}");
        }

        if (findings.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No security findings detected in diff-scoped files.");
            return sb.ToString().TrimEnd();
        }

        var severityCounts = findings
            .GroupBy(f => f.Severity)
            .OrderByDescending(g => g.Key)
            .Select(g => $"{g.Key}: {g.Count()}");
        sb.AppendLine($"- **Severity breakdown (shown):** {string.Join(", ", severityCounts)}");
        sb.AppendLine();
        sb.AppendLine("| Rule ID | Severity | Disposition | Location | Message | Recommendation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var finding in findings)
        {
            var location = string.IsNullOrWhiteSpace(finding.FilePath)
                ? "(unknown)"
                : (finding.StartLine.HasValue ? $"{finding.FilePath}:{finding.StartLine.Value}" : finding.FilePath);
            var rule = EscapeTableCell(finding.RuleId);
            var sev = finding.Severity.ToString();
            var disp = finding.Disposition.ToString();
            var loc = EscapeTableCell(location);
            var msg = EscapeTableCell(finding.Message);
            var rec = EscapeTableCell(finding.Recommendation ?? "-");

            sb.AppendLine($"| `{rule}` | {sev} | {disp} | `{loc}` | {msg} | {rec} |");
        }

        if (totalFindingsCount > findings.Count)
        {
            sb.AppendLine();
            sb.AppendLine($"*Showing {findings.Count} of {totalFindingsCount} total findings (capped at {SecurityConstants.MaxPersistedFindingsPerReport}).*");
        }

        return sb.ToString().TrimEnd();
    }

    private static string EscapeTableCell(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Trim();
    }
}
