using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Maps parsed SARIF 2.1.0 documents produced by <c>diffguard</c> (<c>Pmad.DiffGuard</c>)
/// into canonical <see cref="SecurityFinding"/> and <see cref="SecurityScannerReport"/> instances.
/// </summary>
public static partial class DiffGuardSarifMapper
{
    private const string DiffGuardSeverityProperty = "DiffGuardSeverity";
    private const string GenericSeverityProperty = "Severity";

    private static readonly HashSet<string> CriticalRuleIds = new(StringComparer.OrdinalIgnoreCase)
    {
        SecurityConstants.DiffGuardExfiltrationDomainRuleId,
        "NET-IP-002",
        "BD-CONFIG-001",
        "DEP-SRC-001",
        "PAY-SEC-001",
        "PAY-UNI-001",
        "PAY-BIN-002"
    };

    private static readonly HashSet<string> NonDomainExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "ts", "tsx", "js", "jsx", "mjs", "cjs", "json", "xml", "csproj", "sln", "vb", "fs",
        "py", "go", "rs", "rb", "java", "kt", "c", "h", "cpp", "hpp", "md", "markdown", "txt",
        "yml", "yaml", "toml", "ini", "cfg", "conf", "config", "html", "htm", "css", "scss",
        "razor", "cshtml", "sh", "bash", "ps1", "bat", "cmd", "dll", "exe", "pdb", "png", "jpg",
        "jpeg", "gif", "svg", "ico", "webp", "pdf", "zip", "tar", "gz", "lock", "log", "sql",
        "db", "sqlite"
    };

    private static readonly HashSet<string> PackageMentionStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "added", "detected", "found", "introduced", "is", "was", "are", "were", "in", "for",
        "from", "to", "of", "with", "reference", "references", "version", "versions",
        "unverified", "new", "unknown", "downgraded", "upgraded", "installed", "removed",
        "updated", "file", "name", "id"
    };

    [GeneratedRegex(@"(?:https?|wss?)://[^\s'""<>\]\)]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"\b(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\b", RegexOptions.IgnoreCase)]
    private static partial Regex DomainHostRegex();

    [GeneratedRegex(@"[`'""]([^`'""\r\n]+)[`'""]")]
    private static partial Regex QuotedSegmentRegex();

    [GeneratedRegex(@"PackageReference\s+Include\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex PackageReferenceIncludeRegex();

    [GeneratedRegex(@"(?:package|dependency)(?:\s+[A-Za-z]+){0,2}\s*[:=]?\s*[`'""]((?:@[A-Za-z0-9_.-]+/)?[A-Za-z0-9][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_.-]+)*)[`'""]", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedPackageMentionRegex();

    [GeneratedRegex(@"(?:package|dependency)\s+((?:@[A-Za-z0-9_.-]+/)?[A-Za-z0-9][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_.-]+)*)", RegexOptions.IgnoreCase)]
    private static partial Regex PackageMentionRegex();

    [GeneratedRegex(@"[`'""]((?:@[A-Za-z0-9_.-]+/)?[A-Za-z0-9][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_.-]+)*)[`'""]")]
    private static partial Regex QuotedTokenRegex();

    /// <summary>
    /// Maps all non-suppressed SARIF results emitted by <c>diffguard</c> into ordered <see cref="SecurityFinding"/> items.
    /// </summary>
    public static List<SecurityFinding> Map(
        SarifDocument document,
        SecurityGuardrailOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);

        var findings = new List<SecurityFinding>();

        foreach (var run in document.Runs)
        {
            foreach (var result in run.Results)
            {
                var ruleId = result.RuleId?.Trim() ?? string.Empty;
                run.Rules.TryGetValue(ruleId, out var rule);
                var severity = MapSeverity(result, rule, ruleId);
                var disposition = severity >= options.MinimumRiskSeverity
                    ? SecurityFindingDisposition.HumanReviewRequired
                    : SecurityFindingDisposition.Advisory;

                var title = !string.IsNullOrWhiteSpace(rule?.ShortDescription)
                    ? rule.ShortDescription!
                    : (!string.IsNullOrWhiteSpace(rule?.Name) ? rule.Name! : ruleId);

                var recommendation = !string.IsNullOrWhiteSpace(rule?.HelpText)
                    ? rule.HelpText
                    : (!string.IsNullOrWhiteSpace(rule?.HelpMarkdown)
                        ? rule.HelpMarkdown
                        : (!string.IsNullOrWhiteSpace(rule?.FullDescription)
                            ? rule.FullDescription
                            : (!string.IsNullOrWhiteSpace(rule?.HelpUri) ? $"See {rule.HelpUri}" : null)));

                findings.Add(new SecurityFinding
                {
                    Source = MapSource(ruleId),
                    RuleId = ruleId,
                    Title = title,
                    Category = MapCategory(ruleId),
                    Severity = severity,
                    Disposition = disposition,
                    FilePath = NormalizeRelativePath(result.FilePath),
                    StartLine = result.StartLine,
                    EndLine = result.EndLine,
                    StartColumn = result.StartColumn,
                    Message = string.IsNullOrWhiteSpace(result.Message) ? title : result.Message,
                    Snippet = result.Snippet,
                    Recommendation = recommendation,
                    AllowlistTarget = ExtractAllowlistTarget(ruleId, result)
                });
            }
        }

        return SecurityFindingOrdering.Order(findings).ToList();
    }

    /// <summary>
    /// Builds a normalized <see cref="SecurityScannerReport"/> from mapped <see cref="SecurityFinding"/> items,
    /// preserving full blocking/advisory counts before capping persisted findings.
    /// </summary>
    public static SecurityScannerReport BuildReport(
        IReadOnlyList<SecurityFinding> allFindings,
        string stageId,
        int scannedFilesCount,
        int addedLinesCount,
        int deletedLinesCount,
        double codebaseImpactPercent,
        double durationMs,
        string? judgeModelId,
        string markdownSummary,
        string? notice = null)
    {
        ArgumentNullException.ThrowIfNull(allFindings);
        ArgumentException.ThrowIfNullOrWhiteSpace(stageId);

        var blockingCount = allFindings.Count(f => f.Disposition == SecurityFindingDisposition.HumanReviewRequired);
        var advisoryCount = allFindings.Count(f => f.Disposition == SecurityFindingDisposition.Advisory);
        var persistedFindings = SecurityFindingOrdering.OrderAndCap(allFindings);

        var status = blockingCount > 0
            ? SecurityScanStatus.Failed
            : (advisoryCount > 0 ? SecurityScanStatus.Warning : SecurityScanStatus.Passed);

        return new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = status,
            StageId = stageId,
            BlockingCount = blockingCount,
            AdvisoryCount = advisoryCount,
            ScannedFilesCount = scannedFilesCount,
            AddedLinesCount = addedLinesCount,
            DeletedLinesCount = deletedLinesCount,
            CodebaseImpactPercent = codebaseImpactPercent,
            DurationMs = durationMs,
            JudgeModelId = string.IsNullOrWhiteSpace(judgeModelId) ? null : judgeModelId.Trim(),
            Findings = persistedFindings,
            MarkdownSummary = markdownSummary ?? string.Empty,
            Notice = string.IsNullOrWhiteSpace(notice) ? null : notice.Trim()
        };
    }

    public static SecurityFindingSource MapSource(string? ruleId)
    {
        if (!string.IsNullOrWhiteSpace(ruleId) &&
            ruleId.Trim().StartsWith("LLM-", StringComparison.OrdinalIgnoreCase))
        {
            return SecurityFindingSource.DiffGuardLlmJudge;
        }

        return SecurityFindingSource.DiffGuardStatic;
    }

    public static SecurityFindingCategory MapCategory(string? ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return SecurityFindingCategory.SecurityVulnerability;
        }

        var normalized = ruleId.Trim().ToUpperInvariant();
        if (normalized.StartsWith("NET-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.HardcodedNetworkEndpoint;
        }

        if (normalized.StartsWith("BD-", StringComparison.Ordinal) ||
            normalized.StartsWith("LLM-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.BackdoorPattern;
        }

        if (normalized.StartsWith("PAY-BIN-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.BinaryArtifact;
        }

        if (normalized.StartsWith("PAY-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.SuspiciousPayload;
        }

        if (normalized.StartsWith("DEP-NEW-", StringComparison.Ordinal) ||
            normalized.StartsWith("DEP-SRC-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.UnverifiedDependency;
        }

        if (normalized.StartsWith("DEP-DOWN-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.DependencyDowngrade;
        }

        if (normalized.StartsWith("SCOPE-", StringComparison.Ordinal))
        {
            return SecurityFindingCategory.ExcessiveBlastRadius;
        }

        return SecurityFindingCategory.SecurityVulnerability;
    }

    private static SecurityFindingSeverity MapSeverity(
        SarifResult result,
        SarifRuleMetadata? rule,
        string ruleId)
    {
        if (TryMapFromProperties(result.Properties, out var explicitSeverity) ||
            (rule != null && TryMapFromProperties(rule.Properties, out explicitSeverity)))
        {
            return explicitSeverity;
        }

        return result.Level?.Trim().ToLowerInvariant() switch
        {
            "error" => CriticalRuleIds.Contains(ruleId)
                ? SecurityFindingSeverity.Critical
                : SecurityFindingSeverity.High,
            "warning" => SecurityFindingSeverity.Medium,
            "note" => SecurityFindingSeverity.Low,
            "none" => SecurityFindingSeverity.Info,
            _ => SecurityFindingSeverity.Medium
        };
    }

    private static bool TryMapFromProperties(IReadOnlyDictionary<string, string> properties, out SecurityFindingSeverity severity)
    {
        if (TryGetNonEmptyProperty(properties, DiffGuardSeverityProperty, out var dgSeverity) &&
            SecuritySeverityParser.TryParse(dgSeverity, out severity))
        {
            return true;
        }

        if (TryGetNonEmptyProperty(properties, GenericSeverityProperty, out var genericSeverity) &&
            SecuritySeverityParser.TryParse(genericSeverity, out severity))
        {
            return true;
        }

        severity = default;
        return false;
    }

    public static string? ExtractAllowlistTarget(string? ruleId, SarifResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var normalizedRule = ruleId?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalizedRule.Equals(SecurityConstants.DiffGuardExfiltrationDomainRuleId, StringComparison.Ordinal))
        {
            return null;
        }

        if (TryGetNonEmptyProperty(result.Properties, "allowlistTarget", out var explicitTarget))
        {
            return explicitTarget;
        }

        if (normalizedRule.StartsWith("NET-URL-", StringComparison.Ordinal))
        {
            return ExtractDomainTarget(result);
        }

        if (normalizedRule.StartsWith("DEP-NEW-", StringComparison.Ordinal))
        {
            return ExtractPackageTarget(result);
        }

        return null;
    }

    private static string? ExtractDomainTarget(SarifResult result)
    {
        if (TryGetNonEmptyProperty(result.Properties, "domain", out var domainProp))
        {
            return NormalizeDomain(domainProp);
        }

        if (TryGetNonEmptyProperty(result.Properties, "host", out var hostProp))
        {
            return NormalizeDomain(hostProp);
        }

        if (TryGetNonEmptyProperty(result.Properties, "url", out var urlProp))
        {
            var normalizedFromProp = NormalizeDomain(urlProp);
            if (!string.IsNullOrWhiteSpace(normalizedFromProp))
            {
                return normalizedFromProp;
            }
        }

        // Prefer explicit http(s) URLs across both Snippet and Message before falling back to bare hostnames.
        foreach (var text in new[] { result.Snippet, result.Message })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var urlMatch = HttpUrlRegex().Match(text);
            if (urlMatch.Success)
            {
                var normalized = NormalizeDomain(urlMatch.Value);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    return normalized;
                }
            }
        }

        // Bare domain fallback: check Message directly (skipping file/code extensions),
        // and only inspect quoted literals within Snippet to avoid matching obj.Method expressions.
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            var matched = FindFirstValidBareDomain(result.Message);
            if (matched != null)
            {
                return matched;
            }
        }

        if (!string.IsNullOrWhiteSpace(result.Snippet))
        {
            foreach (Match quoted in QuotedSegmentRegex().Matches(result.Snippet))
            {
                var matched = FindFirstValidBareDomain(quoted.Groups[1].Value);
                if (matched != null)
                {
                    return matched;
                }
            }
        }

        return null;
    }

    private static string? FindFirstValidBareDomain(string text)
    {
        foreach (Match hostMatch in DomainHostRegex().Matches(text))
        {
            var normalized = NormalizeDomain(hostMatch.Value);
            if (string.IsNullOrWhiteSpace(normalized) || HasNonDomainExtension(normalized))
            {
                continue;
            }

            return normalized;
        }

        return null;
    }

    private static bool HasNonDomainExtension(string domain)
    {
        var lastDot = domain.LastIndexOf('.');
        if (lastDot < 0 || lastDot + 1 >= domain.Length)
        {
            return false;
        }

        var tld = domain[(lastDot + 1)..];
        return NonDomainExtensions.Contains(tld);
    }

    private static string? NormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim().Trim('`', '\'', '"', '.', ',', ';', ')');
        var hasWildcardPrefix = candidate.StartsWith("*.", StringComparison.Ordinal);
        if (hasWildcardPrefix)
        {
            candidate = candidate[2..];
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }
        }

        if (!hasWildcardPrefix && candidate.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host.TrimEnd('.').ToLowerInvariant();
            }
        }

        if (Uri.TryCreate($"https://{candidate}", UriKind.Absolute, out var fallbackUri) &&
            !string.IsNullOrWhiteSpace(fallbackUri.Host))
        {
            var normalizedHost = fallbackUri.Host.TrimEnd('.').ToLowerInvariant();
            return hasWildcardPrefix ? $"*.{normalizedHost}" : normalizedHost;
        }

        return null;
    }

    private static string? ExtractPackageTarget(SarifResult result)
    {
        if (TryGetNonEmptyProperty(result.Properties, "package", out var pkgProp) ||
            TryGetNonEmptyProperty(result.Properties, "packageName", out pkgProp) ||
            TryGetNonEmptyProperty(result.Properties, "packageId", out pkgProp))
        {
            return pkgProp;
        }

        var sources = new[] { result.Snippet, result.Message };
        foreach (var text in sources)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var xmlMatch = PackageReferenceIncludeRegex().Match(text);
            if (xmlMatch.Success)
            {
                return xmlMatch.Groups[1].Value.Trim();
            }
        }

        foreach (var text in sources)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var quotedMentionMatch = QuotedPackageMentionRegex().Match(text);
            if (quotedMentionMatch.Success)
            {
                return quotedMentionMatch.Groups[1].Value.Trim();
            }
        }

        foreach (var text in sources)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var quotedMatch = QuotedTokenRegex().Match(text);
            if (quotedMatch.Success)
            {
                return quotedMatch.Groups[1].Value.Trim();
            }
        }

        foreach (var text in sources)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            foreach (Match mentionMatch in PackageMentionRegex().Matches(text))
            {
                var candidate = mentionMatch.Groups[1].Value.Trim();
                if (!PackageMentionStopWords.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool TryGetNonEmptyProperty(
        IReadOnlyDictionary<string, string> properties,
        string key,
        out string value)
    {
        if (properties.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }

        foreach (var kvp in properties)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string? NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/');
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }
}
