using System.Globalization;
using System.Text;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Filter tabs supported by the unified Security Review panel.
/// </summary>
public enum SecurityFilterTab
{
    All = 0,
    HumanReview = 1,
    SastAndAdvisory = 2
}

/// <summary>
/// Contextual 1-click actions available from security finding rows in the Review Room.
/// </summary>
public enum SecurityActionKind
{
    AllowDomain = 0,
    AllowPackage = 1,
    IgnoreSastRule = 2
}

public sealed record SecurityFindingActionDescriptor(
    SecurityActionKind Kind,
    string ButtonLabel,
    string TargetValue,
    string SuccessTitle,
    string SuccessMessage);

public sealed record SecurityAlertBannerModel(
    string CssClass,
    string Message);

public sealed record SecurityGateCardModel(
    string StatusCssClass,
    string ValueText,
    string Subtitle);

public sealed record SecurityBadgeDescriptor(
    string Label,
    string CssClass);

public sealed record JudgeModelAvailability(
    string ModelId,
    bool IsAvailable,
    string BadgeLabel,
    string BadgeCssClass);

public sealed record SecurityListEditorSpec(
    string Key,
    string Title,
    string Placeholder,
    Func<SecuritySettings, List<string>> Selector);

/// <summary>
/// Isolates presentation formatting, filtering, badge mapping, path normalization,
/// contextual allowlist actions, and settings helpers for unified DevSkim + DiffGuard UI components.
/// </summary>
public static class SecurityPresentationHelper
{
    public const string NetUrlRulePrefix = "NET-URL-";
    public const string DepNewRulePrefix = "DEP-NEW-";

    private const string GatePassCssClass = "gate-pass";
    private const string GateWarnCssClass = "gate-warn";
    private const string GateMutedCssClass = "gate-muted";
    private const string GateFailCssClass = "gate-fail";

    private const string AlertDangerCssClass = "security-alert-danger";
    private const string AlertWarningCssClass = "security-alert-warning";

    private const string BadgeCrimson = "badge-crimson";
    private const string BadgeAmber = "badge-amber";
    private const string BadgeIndigo = "badge-indigo";
    private const string BadgeTeal = "badge-teal";
    private const string BadgeEmerald = "badge-emerald";
    private const string BadgePurple = "badge-purple";
    private const string BadgeGray = "badge-gray";

    public static readonly IReadOnlyList<SecurityListEditorSpec> SastListEditors =
    [
        new("sast-ignore-rules", "Ignored SAST Rule IDs", "e.g. DS126858", s => s.Sast.IgnoreRules),
        new("sast-ignore-globs", "Ignored SAST Path Globs", "e.g. **/Generated/**", s => s.Sast.IgnoreGlobs)
    ];

    public static readonly IReadOnlyList<SecurityListEditorSpec> GuardrailListEditors =
    [
        new("safe-domains", "Well-Known Safe Domains", "e.g. *.nuget.org", s => s.Guardrail.WellKnownSafeDomains),
        new("safe-packages", "Well-Known Safe Packages", "e.g. Microsoft.*", s => s.Guardrail.WellKnownSafePackages),
        new("safe-test-packages", "Well-Known Safe Test Packages", "e.g. xunit.*", s => s.Guardrail.WellKnownSafeTestPackages),
        new("allowed-ips", "Allowed IP Addresses", "e.g. 10.0.0.5", s => s.Guardrail.AllowedIpAddresses),
        new("allowed-images", "Allowed Image Extensions", "e.g. .png", s => s.Guardrail.AllowedImageExtensions),
        new("max-line-ext", "Max Line Length Excluded Extensions", "e.g. .svg", s => s.Guardrail.MaxLineLengthExcludedExtensions),
        new("excluded-globs", "Excluded File Globs", "e.g. vendor/**", s => s.Guardrail.ExcludedFileGlobs),
        new("test-globs", "Test File Globs", "e.g. tests/**", s => s.Guardrail.TestFileGlobs)
    ];

    public static readonly IReadOnlyList<SecurityListEditorSpec> AllListEditors =
        SastListEditors.Concat(GuardrailListEditors).ToList();

    public static SecurityAlertBannerModel? TryBuildAlertBanner(TaskSecurityReport? report)
    {
        if (report == null)
        {
            return null;
        }

        if (!report.HasHumanReviewBlockers && !report.HasUnresolvedAgentBlockers)
        {
            return report.OverallStatus == SecurityScanStatus.Failed
                ? new SecurityAlertBannerModel(
                    AlertDangerCssClass,
                    "🛡️ Security Gate Alert: Security scan failed. Expand the Unified Security Review panel for details.")
                : null;
        }

        var humanReviewCount = Math.Max(report.HumanReviewFindings.Count, report.GuardrailReport?.BlockingCount ?? 0);
        var agentBlockerCount = Math.Max(report.UnresolvedAgentBlockers.Count, report.SastReport?.BlockingCount ?? 0);

        if (report.AutoMergeDowngraded)
        {
            var blockingCount = humanReviewCount > 0 ? humanReviewCount : agentBlockerCount;

            return new SecurityAlertBannerModel(
                AlertDangerCssClass,
                $"🛡️ Auto-Merge Blocked by Security Guardrail: {blockingCount} point(s) require human review. Merge mode was automatically changed from Automatic to Manual Review.");
        }

        if (report.HasHumanReviewBlockers)
        {
            return new SecurityAlertBannerModel(
                AlertDangerCssClass,
                $"🛡️ Human Security Review Required: DiffGuard flagged {humanReviewCount} point(s) requiring maintainer inspection before merging.");
        }

        return new SecurityAlertBannerModel(
            AlertWarningCssClass,
            $"🛡️ Security Gate Alert: {agentBlockerCount} unresolved SAST point(s) remain from {GetSastScannerShortName(report.SastReport)}.");
    }

    public static SecurityGateCardModel BuildGateCard(TaskSecurityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var summary = BuildScannerTelemetrySummary(report);

        if (report.OverallStatus == SecurityScanStatus.Failed)
        {
            var allOrSplitFindings = report.AllFindings.Count > 0
                ? report.AllFindings
                : report.HumanReviewFindings
                    .Concat(report.UnresolvedAgentBlockers)
                    .Concat(report.AdvisoryFindings)
                    .ToList();

            var blockingFindings = allOrSplitFindings
                .Where(f => f.Disposition != SecurityFindingDisposition.Advisory)
                .ToList();

            var blockingCount = Math.Max(
                blockingFindings.Count,
                (report.SastReport?.BlockingCount ?? 0) + (report.GuardrailReport?.BlockingCount ?? 0));

            var valueText = blockingCount > 0 ? $"{blockingCount} Risk(s)" : "Scan Failed";

            var subtitleParts = new List<string>();
            var highestSource = blockingFindings.Count > 0 ? blockingFindings : allOrSplitFindings;
            if (highestSource.Count > 0)
            {
                var highestSeverity = highestSource.Max(f => f.Severity);
                subtitleParts.Add($"Highest: {GetSeverityBadge(highestSeverity).Label}");
            }

            if (report.AutoMergeDowngraded)
            {
                subtitleParts.Add("Auto-Merge Blocked");
            }
            else if (!string.IsNullOrWhiteSpace(summary))
            {
                subtitleParts.Add(summary);
            }

            var subtitle = subtitleParts.Count > 0 ? string.Join(" · ", subtitleParts) : "Security gate failed";
            return new SecurityGateCardModel(GateFailCssClass, valueText, subtitle);
        }

        if (report.OverallStatus == SecurityScanStatus.Disabled)
        {
            return new SecurityGateCardModel(
                GateMutedCssClass,
                "Disabled",
                string.IsNullOrWhiteSpace(summary) ? "Security scanners disabled" : summary);
        }

        if (report.OverallStatus is SecurityScanStatus.Warning or SecurityScanStatus.Skipped)
        {
            var advisoryCount = Math.Max(
                report.AdvisoryFindings.Count,
                (report.SastReport?.AdvisoryCount ?? 0) + (report.GuardrailReport?.AdvisoryCount ?? 0));

            var hasSkippedScanner = report.OverallStatus == SecurityScanStatus.Skipped ||
                                    report.SastReport?.Status == SecurityScanStatus.Skipped ||
                                    report.GuardrailReport?.Status == SecurityScanStatus.Skipped;

            var valueText = advisoryCount > 0
                ? $"{advisoryCount} Advisory"
                : (hasSkippedScanner ? "Skipped" : "Warning");

            return new SecurityGateCardModel(
                GateWarnCssClass,
                valueText,
                string.IsNullOrWhiteSpace(summary) ? "Security advisory notes" : summary);
        }

        return new SecurityGateCardModel(
            GatePassCssClass,
            "0 Findings",
            string.IsNullOrWhiteSpace(summary) ? "Security gates clean" : summary);
    }

    public static string BuildScannerTelemetrySummary(TaskSecurityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var parts = new List<string>();
        if (report.SastReport != null)
        {
            parts.Add(FormatSastScannerSummary(report.SastReport));
        }

        if (report.GuardrailReport != null)
        {
            parts.Add(FormatGuardrailScannerSummary(report.GuardrailReport));
        }

        return string.Join(" · ", parts);
    }

    public static bool ShouldAutoExpandScannerReport(SecurityScannerReport? report)
    {
        if (report == null)
        {
            return false;
        }

        if (report.Findings.Count > 0 || report.BlockingCount > 0 || report.Status == SecurityScanStatus.Failed)
        {
            return true;
        }

        return report.Status != SecurityScanStatus.Disabled && !string.IsNullOrWhiteSpace(report.Notice);
    }

    public static bool ShouldAutoExpandPanel(TaskSecurityReport? report)
    {
        if (report == null)
        {
            return false;
        }

        if (report.AllFindings.Count > 0 ||
            report.HasHumanReviewBlockers ||
            report.HasUnresolvedAgentBlockers ||
            report.OverallStatus == SecurityScanStatus.Failed)
        {
            return true;
        }

        return ShouldAutoExpandScannerReport(report.SastReport) ||
               ShouldAutoExpandScannerReport(report.GuardrailReport);
    }

    public static (int AllCount, int HumanReviewCount, int SastAndAdvisoryCount) GetFilterCounts(TaskSecurityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var allCount = report.AllFindings.Count;
        var humanReviewCount = report.AllFindings.Count(IsHumanReviewFinding);
        var sastAndAdvisoryCount = report.AllFindings.Count(IsSastOrAdvisoryFinding);
        return (allCount, humanReviewCount, sastAndAdvisoryCount);
    }

    public static IReadOnlyList<SecurityFinding> FilterAndOrderFindings(
        IEnumerable<SecurityFinding>? findings,
        SecurityFilterTab filter)
    {
        if (findings == null)
        {
            return Array.Empty<SecurityFinding>();
        }

        IEnumerable<SecurityFinding> filtered = filter switch
        {
            SecurityFilterTab.HumanReview => findings.Where(IsHumanReviewFinding),
            SecurityFilterTab.SastAndAdvisory => findings.Where(IsSastOrAdvisoryFinding),
            _ => findings
        };

        return SecurityFindingOrdering.Order(filtered).ToList();
    }

    public static SecurityBadgeDescriptor GetSourceBadge(SecurityFindingSource source) => source switch
    {
        SecurityFindingSource.DevSkimSast => new SecurityBadgeDescriptor("🛡️ DevSkim", BadgeTeal),
        SecurityFindingSource.CustomSast => new SecurityBadgeDescriptor("🛡️ Custom SAST", BadgeTeal),
        SecurityFindingSource.DiffGuardStatic => new SecurityBadgeDescriptor("🔍 DiffGuard", BadgeIndigo),
        SecurityFindingSource.DiffGuardLlmJudge => new SecurityBadgeDescriptor("🧠 LLM Judge", BadgePurple),
        _ => new SecurityBadgeDescriptor(source.ToString(), BadgeGray)
    };

    public static SecurityBadgeDescriptor GetSeverityBadge(SecurityFindingSeverity severity) => severity switch
    {
        SecurityFindingSeverity.Critical => new SecurityBadgeDescriptor("Critical", BadgeCrimson),
        SecurityFindingSeverity.High => new SecurityBadgeDescriptor("High", BadgeCrimson),
        SecurityFindingSeverity.Medium => new SecurityBadgeDescriptor("Medium", BadgeAmber),
        SecurityFindingSeverity.Low => new SecurityBadgeDescriptor("Low", BadgeIndigo),
        SecurityFindingSeverity.Info => new SecurityBadgeDescriptor("Info", BadgeGray),
        _ => new SecurityBadgeDescriptor(severity.ToString(), BadgeGray)
    };

    public static SecurityBadgeDescriptor GetDispositionBadge(
        SecurityFindingDisposition disposition,
        bool autoMergeDowngraded = false) => disposition switch
    {
        SecurityFindingDisposition.HumanReviewRequired when autoMergeDowngraded =>
            new SecurityBadgeDescriptor("Blocks Auto-Merge", BadgeCrimson),
        SecurityFindingDisposition.HumanReviewRequired =>
            new SecurityBadgeDescriptor("Triggers Human Review", BadgeCrimson),
        SecurityFindingDisposition.AgentLoopback =>
            new SecurityBadgeDescriptor("LLM Loopback Gate", BadgeAmber),
        SecurityFindingDisposition.Advisory =>
            new SecurityBadgeDescriptor("Advisory", BadgeGray),
        _ => new SecurityBadgeDescriptor(disposition.ToString(), BadgeGray)
    };

    public static SecurityBadgeDescriptor GetScanStatusBadge(SecurityScanStatus status) => status switch
    {
        SecurityScanStatus.Passed => new SecurityBadgeDescriptor("Passed", BadgeEmerald),
        SecurityScanStatus.Failed => new SecurityBadgeDescriptor("Failed", BadgeCrimson),
        SecurityScanStatus.Warning => new SecurityBadgeDescriptor("Warning", BadgeAmber),
        SecurityScanStatus.Skipped => new SecurityBadgeDescriptor("Skipped", BadgeAmber),
        SecurityScanStatus.Disabled => new SecurityBadgeDescriptor("Disabled", BadgeGray),
        _ => new SecurityBadgeDescriptor(status.ToString(), BadgeGray)
    };

    public static string FormatCategoryLabel(SecurityFindingCategory category) => category switch
    {
        SecurityFindingCategory.SecurityVulnerability => "Security Vulnerability",
        SecurityFindingCategory.HardcodedNetworkEndpoint => "Hardcoded Network Endpoint",
        SecurityFindingCategory.BackdoorPattern => "Backdoor Pattern",
        SecurityFindingCategory.SuspiciousPayload => "Suspicious Payload",
        SecurityFindingCategory.BinaryArtifact => "Binary Artifact",
        SecurityFindingCategory.UnverifiedDependency => "Unverified Dependency",
        SecurityFindingCategory.DependencyDowngrade => "Dependency Downgrade",
        SecurityFindingCategory.ExcessiveBlastRadius => "Excessive Blast Radius",
        _ => category.ToString()
    };

    public static string NormalizeRepoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    public static Dictionary<string, int> NormalizeFileFindingCounts(IReadOnlyDictionary<string, int>? rawCounts)
    {
        var normalizedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (rawCounts == null)
        {
            return normalizedCounts;
        }

        foreach (var kvp in rawCounts)
        {
            if (kvp.Value <= 0)
            {
                continue;
            }

            var normalized = NormalizeRepoPath(kvp.Key);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            normalizedCounts[normalized] = normalizedCounts.TryGetValue(normalized, out var existing)
                ? existing + kvp.Value
                : kvp.Value;
        }

        return normalizedCounts;
    }

    public static IReadOnlyList<SecurityScannerReport> GetFailedScannersWithoutFindings(TaskSecurityReport? report)
    {
        if (report == null)
        {
            return Array.Empty<SecurityScannerReport>();
        }

        var list = new List<SecurityScannerReport>();
        if (report.SastReport is { Status: SecurityScanStatus.Failed, Findings.Count: 0 } sast &&
            !string.IsNullOrWhiteSpace(sast.MarkdownSummary))
        {
            list.Add(sast);
        }

        if (report.GuardrailReport is { Status: SecurityScanStatus.Failed, Findings.Count: 0 } guardrail &&
            !string.IsNullOrWhiteSpace(guardrail.MarkdownSummary))
        {
            list.Add(guardrail);
        }

        return list;
    }

    public static string GetEmptyFindingsMessage(TaskSecurityReport report, SecurityFilterTab activeFilter)
    {
        ArgumentNullException.ThrowIfNull(report);

        return activeFilter switch
        {
            SecurityFilterTab.HumanReview => "No DiffGuard findings require human review.",
            SecurityFilterTab.SastAndAdvisory => "No SAST or advisory security findings recorded.",
            _ => report.OverallStatus switch
            {
                SecurityScanStatus.Failed => "Scanner execution failed without structured line-level findings. See failure summary above.",
                SecurityScanStatus.Disabled => "Security scanners are disabled for this configuration.",
                SecurityScanStatus.Skipped or SecurityScanStatus.Warning
                    when report.SastReport?.Status == SecurityScanStatus.Skipped || report.GuardrailReport?.Status == SecurityScanStatus.Skipped =>
                    "One or more security scanners were skipped; no active findings recorded.",
                _ => "All executed security scanners reported zero findings."
            }
        };
    }

    public static string GetEffectiveFindingCountLabel(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Findings.Count == 0 && report.BlockingCount > 0)
        {
            return FormattableString.Invariant($"{report.BlockingCount} risk(s)");
        }

        var total = report.BlockingCount + report.AdvisoryCount;
        if (total > report.Findings.Count)
        {
            return FormattableString.Invariant($"{report.Findings.Count} of {total} finding(s)");
        }

        return FormattableString.Invariant($"{report.Findings.Count} finding(s)");
    }

    public static bool IsActionAlreadyApplied(SecurityFindingActionDescriptor? action, SecuritySettings? settings)
    {
        if (action == null || settings == null || string.IsNullOrWhiteSpace(action.TargetValue))
        {
            return false;
        }

        var target = action.TargetValue.Trim();
        var list = action.Kind switch
        {
            SecurityActionKind.AllowDomain => settings.Guardrail.WellKnownSafeDomains,
            SecurityActionKind.AllowPackage => settings.Guardrail.WellKnownSafePackages,
            SecurityActionKind.IgnoreSastRule => settings.Sast.IgnoreRules,
            _ => null
        };

        return list != null && list.Contains(target, StringComparer.OrdinalIgnoreCase);
    }

    public static string GetAppliedActionLabel(SecurityFindingActionDescriptor action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Kind == SecurityActionKind.IgnoreSastRule
            ? $"✓ Ignored ({action.TargetValue})"
            : $"✓ Allowlisted ({action.TargetValue})";
    }

    public static int FlushPendingListInputs(SecuritySettings settings, IDictionary<string, string> pendingInputs)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(pendingInputs);

        var totalAdded = 0;
        foreach (var spec in AllListEditors)
        {
            if (pendingInputs.TryGetValue(spec.Key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                totalAdded += AddTokensToList(spec.Selector(settings), raw);
            }
        }

        pendingInputs.Clear();
        return totalAdded;
    }

    public static void ResetListToSource(
        SecuritySettings target,
        SecurityListEditorSpec spec,
        SecuritySettings source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(source);

        var targetList = spec.Selector(target);
        var sourceList = spec.Selector(source);
        targetList.Clear();
        targetList.AddRange(sourceList);
    }

    public static IReadOnlyDictionary<string, int> CountFindingsByNormalizedFile(IEnumerable<SecurityFinding>? findings)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (findings == null)
        {
            return counts;
        }

        foreach (var finding in findings)
        {
            var normalized = NormalizeRepoPath(finding.FilePath);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            counts[normalized] = counts.TryGetValue(normalized, out var existing) ? existing + 1 : 1;
        }

        return counts;
    }

    public static FileDiffSummary? FindMatchingDiffFile(
        IReadOnlyList<FileDiffSummary>? files,
        string? findingFilePath)
    {
        if (files == null || files.Count == 0 || string.IsNullOrWhiteSpace(findingFilePath))
        {
            return null;
        }

        var normalizedTarget = NormalizeRepoPath(findingFilePath);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return null;
        }

        return files.FirstOrDefault(f =>
            string.Equals(NormalizeRepoPath(f.Path), normalizedTarget, StringComparison.OrdinalIgnoreCase));
    }

    public static SecurityFindingActionDescriptor? GetContextualAction(SecurityFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);

        var ruleId = finding.RuleId?.Trim() ?? string.Empty;

        if (finding.Source is SecurityFindingSource.DiffGuardStatic or SecurityFindingSource.DiffGuardLlmJudge)
        {
            if (ruleId.StartsWith(NetUrlRulePrefix, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ruleId, SecurityConstants.DiffGuardExfiltrationDomainRuleId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(finding.AllowlistTarget))
            {
                var target = finding.AllowlistTarget.Trim();
                return new SecurityFindingActionDescriptor(
                    SecurityActionKind.AllowDomain,
                    "Allow Domain",
                    target,
                    "Domain Allowlisted",
                    $"Added '{target}' to Well-Known Safe Domains.");
            }

            if (ruleId.StartsWith(DepNewRulePrefix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(finding.AllowlistTarget))
            {
                var target = finding.AllowlistTarget.Trim();
                return new SecurityFindingActionDescriptor(
                    SecurityActionKind.AllowPackage,
                    "Allow Package",
                    target,
                    "Package Allowlisted",
                    $"Added '{target}' to Well-Known Safe Packages.");
            }

            return null;
        }

        if (finding.Source is SecurityFindingSource.DevSkimSast or SecurityFindingSource.CustomSast)
        {
            var target = !string.IsNullOrWhiteSpace(finding.AllowlistTarget)
                ? finding.AllowlistTarget.Trim()
                : ruleId;

            if (!string.IsNullOrWhiteSpace(target))
            {
                return new SecurityFindingActionDescriptor(
                    SecurityActionKind.IgnoreSastRule,
                    "Ignore Rule",
                    target,
                    "SAST Rule Ignored",
                    $"Added '{target}' to SAST Ignored Rules.");
            }
        }

        return null;
    }

    public static bool CanDraftReviewComment(SecurityFinding finding, bool isPendingReview)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return isPendingReview && !string.IsNullOrEmpty(NormalizeRepoPath(finding.FilePath));
    }

    public static int ResolveCommentLineNumber(SecurityFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return finding.StartLine is > 0 ? finding.StartLine.Value : 1;
    }

    public static string FormatDraftReviewComment(SecurityFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);

        var sourceLabel = GetSourceBadge(finding.Source).Label;
        var sb = new StringBuilder();
        sb.Append($"[{sourceLabel} {finding.RuleId} · {finding.Severity}] {finding.Title}: {finding.Message}");

        if (!string.IsNullOrWhiteSpace(finding.Recommendation))
        {
            sb.Append($" Recommendation: {finding.Recommendation.Trim()}");
        }

        return sb.ToString();
    }

    public static string FormatLocationLabel(SecurityFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (string.IsNullOrWhiteSpace(finding.FilePath))
        {
            return string.Empty;
        }

        return finding.StartLine is > 0
            ? $"{finding.FilePath}:{finding.StartLine.Value}"
            : finding.FilePath;
    }

    public static string GetFindingRowCssClass(SecurityFindingDisposition disposition) => disposition switch
    {
        SecurityFindingDisposition.HumanReviewRequired => "finding-human-review",
        SecurityFindingDisposition.AgentLoopback => "finding-agent-loopback",
        _ => "finding-advisory"
    };

    public static string GetScannerDisplayName(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!string.IsNullOrWhiteSpace(report.ScannerName))
        {
            return report.ScannerName.Trim();
        }

        return report.Source switch
        {
            SecurityFindingSource.CustomSast => SecurityConstants.CustomSastScannerName,
            SecurityFindingSource.DevSkimSast => SecurityConstants.DevSkimScannerName,
            SecurityFindingSource.DiffGuardStatic or SecurityFindingSource.DiffGuardLlmJudge => SecurityConstants.DiffGuardScannerName,
            _ => report.Source.ToString()
        };
    }

    public static string GetScannerNoticeLabel(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Source switch
        {
            SecurityFindingSource.CustomSast => "Custom SAST Notice",
            SecurityFindingSource.DevSkimSast => "DevSkim Notice",
            SecurityFindingSource.DiffGuardStatic or SecurityFindingSource.DiffGuardLlmJudge => "DiffGuard Notice",
            _ => $"{GetScannerDisplayName(report)} Notice"
        };
    }

    public static IReadOnlyList<string> BuildJudgeModelSuggestions(IReadOnlyList<AvailableModelInfo>? availableModels)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var suggestions = new List<string>();

        void TryAdd(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            if (seen.Add(trimmed))
            {
                suggestions.Add(trimmed);
            }
        }

        if (availableModels != null)
        {
            foreach (var model in availableModels)
            {
                TryAdd(model.ModelId);
            }
        }

        return suggestions;
    }

    public static int AddTokensToList(List<string> list, string? rawInput)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return 0;
        }

        var existing = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        var added = 0;

        foreach (var token in rawInput.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (existing.Add(token))
            {
                list.Add(token);
                added++;
            }
        }

        return added;
    }

    public static bool RemoveTokenFromList(List<string> list, string token)
    {
        ArgumentNullException.ThrowIfNull(list);
        var index = list.FindIndex(item => string.Equals(item, token, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        list.RemoveAt(index);
        return true;
    }

    public static JudgeModelAvailability EvaluateJudgeModelAvailability(
        string? modelId,
        IReadOnlyList<AvailableModelInfo>? availableModels)
    {
        var trimmed = modelId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return new JudgeModelAvailability(string.Empty, false, "Not Selected", BadgeGray);
        }

        if (availableModels == null || availableModels.Count == 0)
        {
            return new JudgeModelAvailability(trimmed, false, "Catalog Unavailable", BadgeGray);
        }

        const string latestSuffix = ":latest";
        var baseCandidate = trimmed.EndsWith(latestSuffix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^latestSuffix.Length]
            : trimmed;

        var isAvailable = availableModels.Any(m => MatchesJudgeModelId(m.ModelId, trimmed, baseCandidate));

        return isAvailable
            ? new JudgeModelAvailability(trimmed, true, "Available", BadgeTeal)
            : new JudgeModelAvailability(trimmed, false, "Not in Catalog", BadgeAmber);
    }

    public static string? TryBuildLlmJudgeConfigurationWarning(
        SecurityGuardrailOptions? guardrail,
        IReadOnlyList<AvailableModelInfo>? availableModels)
    {
        if (guardrail == null || !guardrail.Enabled || !guardrail.EnableLlmJudge)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(guardrail.ExplicitJudgeModelId))
        {
            var availability = EvaluateJudgeModelAvailability(guardrail.ExplicitJudgeModelId, availableModels);
            if (availability.IsAvailable)
            {
                return null;
            }

            if (availableModels == null || availableModels.Count == 0)
            {
                return guardrail.FailClosedOnError
                    ? $"LLM-as-a-Judge is enabled with '{availability.ModelId}', but the active LLM model catalog is unavailable or returned no models. Stage 6 may fail closed if this model cannot be served."
                    : $"LLM-as-a-Judge is enabled with '{availability.ModelId}', but the active LLM model catalog is unavailable or returned no models. Stage 6 will record an advisory warning if this model cannot be served.";
            }

            return guardrail.FailClosedOnError
                ? $"Configured judge model '{availability.ModelId}' was not found in the active model catalog. Select an available model or disable Fail Closed on LLM Judge Error to avoid blocking Stage 6."
                : $"Configured judge model '{availability.ModelId}' was not found in the active model catalog. Select an available model so LLM-as-a-Judge screening can run in Stage 6.";
        }

        var preferredModels = (guardrail.PreferredJudgeModels ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .ToList();

        if (preferredModels.Count > 0)
        {
            foreach (var preferred in preferredModels)
            {
                if (EvaluateJudgeModelAvailability(preferred, availableModels).IsAvailable)
                {
                    return null;
                }

                var slashIdx = preferred.LastIndexOf('/');
                if (slashIdx >= 0 && slashIdx + 1 < preferred.Length)
                {
                    var shortName = preferred[(slashIdx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(shortName) &&
                        EvaluateJudgeModelAvailability(shortName, availableModels).IsAvailable)
                    {
                        return null;
                    }
                }
            }

            if (availableModels == null || availableModels.Count == 0)
            {
                return guardrail.FailClosedOnError
                    ? "LLM-as-a-Judge is enabled with preferred judge models, but the active LLM model catalog is unavailable or returned no models. Stage 6 may fail closed with LLM-JUDGE-UNAVAILABLE."
                    : "LLM-as-a-Judge is enabled with preferred judge models, but the active LLM model catalog is unavailable or returned no models. Stage 6 may skip LLM screening with an advisory LLM-JUDGE-UNAVAILABLE finding.";
            }

            return guardrail.FailClosedOnError
                ? "None of the configured preferred judge models are available in the active model catalog. Select an explicit judge model below to avoid Stage 6 failing closed."
                : "None of the configured preferred judge models are available in the active model catalog. Select an explicit judge model below so LLM-as-a-Judge screening can run in Stage 6.";
        }

        return guardrail.FailClosedOnError
            ? "LLM-as-a-Judge is enabled, but no judge model is selected. Choose a judge model from your active provider catalog below, or Stage 6 will fail closed with LLM-JUDGE-UNAVAILABLE."
            : "LLM-as-a-Judge is enabled, but no judge model is selected. Choose a judge model from your active provider catalog below, or Stage 6 will skip LLM screening with an advisory LLM-JUDGE-UNAVAILABLE finding.";
    }

    public static bool IsScannerReportAutoMergeDowngraded(
        SecurityScannerReport? report,
        TaskSecurityReport? taskSecurityReport)
    {
        if (report == null)
        {
            return false;
        }

        if (report.AutoMergeDowngraded)
        {
            return true;
        }

        return taskSecurityReport is { AutoMergeDowngraded: true } &&
               report.Source is SecurityFindingSource.DiffGuardStatic or SecurityFindingSource.DiffGuardLlmJudge &&
               report.BlockingCount > 0;
    }

    private static bool MatchesJudgeModelId(string? catalogModelId, string candidate, string baseCandidate)
    {
        if (string.IsNullOrWhiteSpace(catalogModelId))
        {
            return false;
        }

        var id = catalogModelId.Trim();
        if (string.Equals(id, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(baseCandidate, candidate, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(id, baseCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!candidate.Contains(':', StringComparison.Ordinal) &&
            id.StartsWith(baseCandidate + ":", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return id.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase) ||
               id.EndsWith("/" + baseCandidate, StringComparison.OrdinalIgnoreCase) ||
               (!candidate.Contains(':', StringComparison.Ordinal) &&
                id.Contains("/" + baseCandidate + ":", StringComparison.OrdinalIgnoreCase));
    }

    private static string GetSastScannerShortName(SecurityScannerReport? report) =>
        report?.Source == SecurityFindingSource.CustomSast ? SecurityConstants.CustomSastScannerName : "DevSkim";

    private static bool IsHumanReviewFinding(SecurityFinding finding) =>
        finding.Disposition == SecurityFindingDisposition.HumanReviewRequired;

    private static bool IsSastOrAdvisoryFinding(SecurityFinding finding) =>
        finding.Source is SecurityFindingSource.DevSkimSast or SecurityFindingSource.CustomSast ||
        finding.Disposition == SecurityFindingDisposition.Advisory;

    private static string FormatSastScannerSummary(SecurityScannerReport report)
    {
        var name = GetSastScannerShortName(report);
        return report.Status switch
        {
            SecurityScanStatus.Disabled => $"{name}: Disabled",
            SecurityScanStatus.Skipped => $"{name}: Skipped",
            SecurityScanStatus.Failed => report.BlockingCount > 0
                ? $"{name}: {report.BlockingCount} blocker(s)"
                : $"{name}: Failed",
            SecurityScanStatus.Warning => report.AdvisoryCount > 0
                ? $"{name}: {report.AdvisoryCount} {(report.AdvisoryCount == 1 ? "note" : "notes")}"
                : $"{name}: Warning",
            SecurityScanStatus.Passed => report.AdvisoryCount > 0
                ? $"{name}: {report.AdvisoryCount} {(report.AdvisoryCount == 1 ? "note" : "notes")}"
                : $"{name}: Clean",
            _ => $"{name}: {report.Status}"
        };
    }

    private static string FormatGuardrailScannerSummary(SecurityScannerReport report)
    {
        const string name = "DiffGuard";
        return report.Status switch
        {
            SecurityScanStatus.Disabled => $"{name}: Disabled",
            SecurityScanStatus.Skipped => $"{name}: Skipped",
            SecurityScanStatus.Failed => report.BlockingCount > 0
                ? $"{name}: {report.BlockingCount} risk(s)"
                : $"{name}: Blocked",
            SecurityScanStatus.Warning => report.AdvisoryCount > 0
                ? $"{name}: {report.AdvisoryCount} {(report.AdvisoryCount == 1 ? "note" : "notes")}"
                : $"{name}: Warning",
            SecurityScanStatus.Passed => report.CodebaseImpactPercent > 0
                ? $"{name}: Clean ({report.CodebaseImpactPercent.ToString("F1", CultureInfo.InvariantCulture)}% impact)"
                : $"{name}: Clean",
            _ => $"{name}: {report.Status}"
        };
    }
}
