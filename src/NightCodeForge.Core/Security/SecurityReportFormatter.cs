using System.Globalization;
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
            SecurityScanStatus.Failed => FormattableString.Invariant($"{blockingCount} blocking, {advisoryCount} advisory across {scannedFilesCount} file(s)"),
            SecurityScanStatus.Warning => FormattableString.Invariant($"0 blocking, {advisoryCount} advisory across {scannedFilesCount} file(s)"),
            _ => FormattableString.Invariant($"0 findings across {scannedFilesCount} file(s)")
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
        sb.AppendLine(FormattableString.Invariant($"- **Scanned diff files:** {scannedFilesCount}"));
        sb.AppendLine(FormattableString.Invariant($"- **Failure threshold:** {failThreshold} (blocking: {blockingCount}, advisory: {advisoryCount})"));
        sb.AppendLine(FormattableString.Invariant($"- **Duration:** {durationMs:F0} ms"));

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
            .Select(g => FormattableString.Invariant($"{g.Key}: {g.Count()}"));
        sb.AppendLine($"- **Severity breakdown (shown):** {string.Join(", ", severityCounts)}");
        sb.AppendLine();
        sb.AppendLine("| Rule ID | Severity | Disposition | Location | Message | Recommendation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var finding in findings)
        {
            var location = string.IsNullOrWhiteSpace(finding.FilePath)
                ? "(unknown)"
                : (finding.StartLine.HasValue ? FormattableString.Invariant($"{finding.FilePath}:{finding.StartLine.Value}") : finding.FilePath);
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
            sb.AppendLine(FormattableString.Invariant($"*Showing {findings.Count} of {totalFindingsCount} total findings (capped at {SecurityConstants.MaxPersistedFindingsPerReport}).*"));
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatGuardrailSummary(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        return report.Status switch
        {
            SecurityScanStatus.Disabled => "Security guardrail disabled",
            SecurityScanStatus.Skipped => "Security guardrail skipped",
            SecurityScanStatus.Failed =>
                FormattableString.Invariant($"{report.BlockingCount} risk(s) requiring human review, {report.AdvisoryCount} advisory ({report.CodebaseImpactPercent:F1}% impact)"),
            SecurityScanStatus.Warning =>
                FormattableString.Invariant($"0 blocking, {report.AdvisoryCount} advisory ({report.CodebaseImpactPercent:F1}% impact)"),
            _ => FormattableString.Invariant($"Clean (0 findings across {report.ScannedFilesCount} file(s), {report.CodebaseImpactPercent:F1}% impact)")
        };
    }

    public static string FormatDiffGuardMarkdown(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine($"### {SecurityConstants.DiffGuardScannerName} Security Guardrail ({report.Status})");
        sb.AppendLine();
        sb.AppendLine(FormattableString.Invariant($"- **Scanned diff files:** {report.ScannedFilesCount} (+{report.AddedLinesCount} / -{report.DeletedLinesCount} lines, {report.CodebaseImpactPercent:F1}% codebase impact)"));
        sb.AppendLine(FormattableString.Invariant($"- **Findings:** {report.BlockingCount} human review required, {report.AdvisoryCount} advisory"));
        sb.AppendLine($"- **LLM Judge:** {(string.IsNullOrWhiteSpace(report.JudgeModelId) ? "Disabled / Unavailable" : report.JudgeModelId)}");
        sb.AppendLine(FormattableString.Invariant($"- **Duration:** {report.DurationMs:F0} ms"));

        if (!string.IsNullOrWhiteSpace(report.Notice))
        {
            sb.AppendLine($"- **Notice:** {report.Notice}");
        }

        if (report.Findings.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No security guardrail findings detected.");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine();
        sb.AppendLine("| Rule ID | Source | Severity | Disposition | Location | Message |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var finding in report.Findings)
        {
            var location = string.IsNullOrWhiteSpace(finding.FilePath)
                ? "(diff)"
                : (finding.StartLine.HasValue ? FormattableString.Invariant($"{finding.FilePath}:{finding.StartLine.Value}") : finding.FilePath);
            sb.AppendLine(
                $"| `{EscapeTableCell(finding.RuleId)}` | {finding.Source} | {finding.Severity} | {finding.Disposition} | `{EscapeTableCell(location)}` | {EscapeTableCell(finding.Message)} |");
        }

        var totalFindings = report.BlockingCount + report.AdvisoryCount;
        if (totalFindings > report.Findings.Count)
        {
            sb.AppendLine();
            sb.AppendLine(FormattableString.Invariant($"*Showing {report.Findings.Count} of {totalFindings} total findings (capped at {SecurityConstants.MaxPersistedFindingsPerReport}).*"));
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
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Trim();
    }
}
