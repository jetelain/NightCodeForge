namespace NightCodeForge.Core.Security;

/// <summary>
/// Maps parsed SARIF 2.1.0 documents produced by Microsoft DevSkim CLI into canonical <see cref="SecurityFinding"/> instances.
/// </summary>
public static class DevSkimSarifMapper
{
    private const string DevSkimSeverityProperty = "DevSkimSeverity";
    private const string GenericSeverityProperty = "Severity";

    private static readonly string[] ExplicitSeverityTagPrefixes =
    [
        "DevSkim.Severity.",
        "DevSkim:Severity:",
        "DevSkimSeverity:",
        "DevSkimSeverity.",
        "Severity:",
        "Severity."
    ];

    public static List<SecurityFinding> Map(
        SarifDocument document,
        SecurityFindingSeverity failThreshold,
        IReadOnlyCollection<string>? ignoreRules = null,
        IReadOnlySet<string>? allowedDiffFiles = null,
        bool? caseInsensitivePaths = null)
    {
        ArgumentNullException.ThrowIfNull(document);

        var ignoredRuleSet = ignoreRules != null && ignoreRules.Count > 0
            ? new HashSet<string>(ignoreRules.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        HashSet<string>? allowedExact = null;
        HashSet<string>? allowedCaseInsensitive = null;
        if (allowedDiffFiles != null)
        {
            allowedExact = new HashSet<string>(
                allowedDiffFiles.Select(NormalizeRelativePath),
                StringComparer.Ordinal);
            if (caseInsensitivePaths ?? OperatingSystem.IsWindows())
            {
                allowedCaseInsensitive = new HashSet<string>(allowedExact, StringComparer.OrdinalIgnoreCase);
            }
        }

        var findings = new List<SecurityFinding>();

        foreach (var run in document.Runs)
        {
            foreach (var result in run.Results)
            {
                if (ignoredRuleSet != null &&
                    !string.IsNullOrWhiteSpace(result.RuleId) &&
                    ignoredRuleSet.Contains(result.RuleId.Trim()))
                {
                    continue;
                }

                var normalizedFile = result.FilePath != null ? NormalizeRelativePath(result.FilePath) : null;
                if (allowedExact != null)
                {
                    if (string.IsNullOrWhiteSpace(normalizedFile))
                    {
                        continue;
                    }

                    var inScope = allowedExact.Contains(normalizedFile) ||
                                  (allowedCaseInsensitive != null && allowedCaseInsensitive.Contains(normalizedFile));
                    if (!inScope)
                    {
                        continue;
                    }
                }

                run.Rules.TryGetValue(result.RuleId, out var rule);
                var severity = MapSeverity(result, rule);
                var disposition = severity >= failThreshold
                    ? SecurityFindingDisposition.AgentLoopback
                    : SecurityFindingDisposition.Advisory;

                var title = !string.IsNullOrWhiteSpace(rule?.ShortDescription)
                    ? rule.ShortDescription!
                    : (!string.IsNullOrWhiteSpace(rule?.Name) ? rule.Name! : result.RuleId);

                var recommendation = !string.IsNullOrWhiteSpace(rule?.HelpText)
                    ? rule.HelpText
                    : (!string.IsNullOrWhiteSpace(rule?.HelpMarkdown)
                        ? rule.HelpMarkdown
                        : (!string.IsNullOrWhiteSpace(rule?.FullDescription)
                            ? rule.FullDescription
                            : (!string.IsNullOrWhiteSpace(rule?.HelpUri) ? $"See {rule.HelpUri}" : null)));

                findings.Add(new SecurityFinding
                {
                    Source = SecurityFindingSource.DevSkimSast,
                    RuleId = result.RuleId,
                    Title = title,
                    Category = SecurityFindingCategory.SecurityVulnerability,
                    Severity = severity,
                    Disposition = disposition,
                    FilePath = normalizedFile,
                    StartLine = result.StartLine,
                    EndLine = result.EndLine,
                    StartColumn = result.StartColumn,
                    Message = string.IsNullOrWhiteSpace(result.Message) ? title : result.Message,
                    Snippet = result.Snippet,
                    Recommendation = recommendation,
                    AllowlistTarget = string.IsNullOrWhiteSpace(result.RuleId) ? null : result.RuleId
                });
            }
        }

        return SecurityFindingOrdering.Order(findings).ToList();
    }

    private static SecurityFindingSeverity MapSeverity(SarifResult result, SarifRuleMetadata? rule)
    {
        if (TryMapFromProperties(result.Properties, out var severity) ||
            (rule != null && TryMapFromProperties(rule.Properties, out severity)) ||
            TryMapFromTags(result.Tags, out severity) ||
            (rule != null && TryMapFromTags(rule.Tags, out severity)))
        {
            return severity;
        }

        return result.Level?.Trim().ToLowerInvariant() switch
        {
            "error" => SecurityFindingSeverity.High,
            "warning" => SecurityFindingSeverity.Medium,
            "note" => SecurityFindingSeverity.Info,
            "none" => SecurityFindingSeverity.Info,
            _ => SecurityFindingSeverity.Info
        };
    }

    private static bool TryMapFromProperties(IReadOnlyDictionary<string, string> properties, out SecurityFindingSeverity severity)
    {
        if (properties.TryGetValue(DevSkimSeverityProperty, out var devSkimSeverity) &&
            SecuritySeverityParser.TryParse(devSkimSeverity, out severity))
        {
            return true;
        }

        if (properties.TryGetValue(GenericSeverityProperty, out var genericSeverity) &&
            SecuritySeverityParser.TryParse(genericSeverity, out severity))
        {
            return true;
        }

        severity = default;
        return false;
    }

    private static bool TryMapFromTags(IReadOnlyList<string> tags, out SecurityFindingSeverity severity)
    {
        foreach (var rawTag in tags)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                continue;
            }

            var tag = rawTag.Trim();
            if (!tag.Contains('.', StringComparison.Ordinal) &&
                !tag.Contains(':', StringComparison.Ordinal) &&
                SecuritySeverityParser.TryParse(tag, out severity))
            {
                return true;
            }

            foreach (var prefix in ExplicitSeverityTagPrefixes)
            {
                if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = tag[prefix.Length..];
                    if (SecuritySeverityParser.TryParse(suffix, out severity))
                    {
                        return true;
                    }
                }
            }
        }

        severity = default;
        return false;
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }
}
