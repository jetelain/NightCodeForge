using System.Text.Json;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Normalized severity levels shared across DevSkim SAST, DiffGuard Guardrail, and the Web UI.
/// </summary>
public enum SecurityFindingSeverity
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

/// <summary>
/// Origin scanner or analyzer that emitted a <see cref="SecurityFinding"/>.
/// </summary>
public enum SecurityFindingSource
{
    DevSkimSast = 0,
    CustomSast = 1,
    DiffGuardStatic = 2,
    DiffGuardLlmJudge = 3
}

/// <summary>
/// Enforcement disposition governing pipeline routing and Review Room presentation.
/// </summary>
public enum SecurityFindingDisposition
{
    Advisory = 0,
    AgentLoopback = 1,
    HumanReviewRequired = 2
}

/// <summary>
/// Canonical security finding category shared across SAST and DiffGuard scanners.
/// </summary>
public enum SecurityFindingCategory
{
    SecurityVulnerability = 0,
    HardcodedNetworkEndpoint = 1,
    BackdoorPattern = 2,
    SuspiciousPayload = 3,
    BinaryArtifact = 4,
    UnverifiedDependency = 5,
    DependencyDowngrade = 6,
    ExcessiveBlastRadius = 7
}

/// <summary>
/// Overall execution status of a security scanner or aggregated task security report.
/// </summary>
public enum SecurityScanStatus
{
    Passed = 0,
    Failed = 1,
    Warning = 2,
    Skipped = 3,
    Disabled = 4
}

/// <summary>
/// Parses canonical severity names and DevSkim severity aliases into <see cref="SecurityFindingSeverity"/>.
/// </summary>
public static class SecuritySeverityParser
{
    private const string ValidSeverityValuesDescription =
        "Critical, High (or Important), Medium (or Moderate), Low (or BestPractice), Info (or Informational, ManualReview)";

    /// <summary>
    /// Attempts to parse a severity string or DevSkim alias case-insensitively.
    /// </summary>
    public static bool TryParse(string? value, out SecurityFindingSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            severity = default;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "critical":
                severity = SecurityFindingSeverity.Critical;
                return true;
            case "high":
            case "important":
                severity = SecurityFindingSeverity.High;
                return true;
            case "medium":
            case "moderate":
                severity = SecurityFindingSeverity.Medium;
                return true;
            case "low":
            case "bestpractice":
            case "best-practice":
            case "best_practice":
                severity = SecurityFindingSeverity.Low;
                return true;
            case "info":
            case "informational":
            case "manualreview":
            case "manual-review":
            case "manual_review":
                severity = SecurityFindingSeverity.Info;
                return true;
            default:
                severity = default;
                return false;
        }
    }

    /// <summary>
    /// Parses a severity string or throws <see cref="SecurityConfigurationException"/> when unrecognized.
    /// </summary>
    public static SecurityFindingSeverity ParseOrThrow(string? value, string settingName)
    {
        if (TryParse(value, out var severity))
        {
            return severity;
        }

        throw new SecurityConfigurationException(
            $"Invalid security severity '{value}' for setting '{settingName}'. Accepted values: {ValidSeverityValuesDescription}.");
    }
}

/// <summary>
/// Canonical security finding emitted by SAST or post-review guardrail scanners.
/// </summary>
public record SecurityFinding
{
    public SecurityFindingSource Source { get; init; }
    public string RuleId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public SecurityFindingCategory Category { get; init; }
    public SecurityFindingSeverity Severity { get; init; }
    public SecurityFindingDisposition Disposition { get; init; }
    public string? FilePath { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public int? StartColumn { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Snippet { get; init; }
    public string? Recommendation { get; init; }
    public string? AllowlistTarget { get; init; }
}

/// <summary>
/// Normalized report emitted by a single security scanner run and persisted in <c>PipelineDataBag</c> and turn metadata.
/// </summary>
public record SecurityScannerReport
{
    public SecurityFindingSource Source { get; init; }
    public string ScannerName { get; init; } = string.Empty;
    public SecurityScanStatus Status { get; init; }
    public string StageId { get; init; } = string.Empty;
    public int BlockingCount { get; init; }
    public int AdvisoryCount { get; init; }
    public int ScannedFilesCount { get; init; }
    public double DurationMs { get; init; }
    public List<SecurityFinding> Findings { get; init; } = new();
    public string MarkdownSummary { get; init; } = string.Empty;
    public string? JudgeModelId { get; init; }
    public int AddedLinesCount { get; init; }
    public int DeletedLinesCount { get; init; }
    public double CodebaseImpactPercent { get; init; }
    public bool AutoMergeDowngraded { get; init; }
    public string? Notice { get; init; }
}

/// <summary>
/// JSON metadata envelope persisted on <c>StageTurnRole.ToolResult</c> turns to isolate security reports from other turn metadata.
/// </summary>
public sealed record SecurityTurnMetadataEnvelope(SecurityScannerReport SecurityReport);

/// <summary>
/// Serializes and deserializes <see cref="SecurityTurnMetadataEnvelope"/> for conversation turn <c>MetadataJson</c>.
/// </summary>
public static class SecurityTurnMetadataSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string Serialize(SecurityScannerReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(new SecurityTurnMetadataEnvelope(report));
    }

    public static SecurityScannerReport? TryDeserialize(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, SecurityConstants.SecurityReportMetadataEnvelopeProperty, StringComparison.OrdinalIgnoreCase))
                {
                    return prop.Value.Deserialize<SecurityScannerReport>(SerializerOptions);
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }
}

/// <summary>
/// Deterministic ordering and capping helpers for persisted <see cref="SecurityFinding"/> collections.
/// </summary>
public static class SecurityFindingOrdering
{
    public static IEnumerable<SecurityFinding> Order(IEnumerable<SecurityFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings
            .OrderByDescending(f => f.Disposition)
            .ThenByDescending(f => f.Severity)
            .ThenBy(f => f.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.StartLine ?? int.MaxValue)
            .ThenBy(f => f.RuleId, StringComparer.OrdinalIgnoreCase);
    }

    public static List<SecurityFinding> OrderAndCap(
        IEnumerable<SecurityFinding> findings,
        int maxCount = SecurityConstants.MaxPersistedFindingsPerReport)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Maximum persisted findings count must be non-negative.");
        }

        return Order(findings).Take(maxCount).ToList();
    }
}

/// <summary>
/// Aggregated task-level security view combining DevSkim SAST and DiffGuard Guardrail reports.
/// </summary>
public record TaskSecurityReport
{
    public SecurityScannerReport? SastReport { get; init; }
    public SecurityScannerReport? GuardrailReport { get; init; }
    public IReadOnlyList<SecurityFinding> AllFindings { get; init; } = Array.Empty<SecurityFinding>();
    public IReadOnlyList<SecurityFinding> HumanReviewFindings { get; init; } = Array.Empty<SecurityFinding>();
    public IReadOnlyList<SecurityFinding> UnresolvedAgentBlockers { get; init; } = Array.Empty<SecurityFinding>();
    public IReadOnlyList<SecurityFinding> AdvisoryFindings { get; init; } = Array.Empty<SecurityFinding>();

    public bool HasAnyExecution => SastReport != null || GuardrailReport != null;
    public bool HasHumanReviewBlockers => HumanReviewFindings.Count > 0 || (GuardrailReport?.BlockingCount > 0);
    public bool HasUnresolvedAgentBlockers => UnresolvedAgentBlockers.Count > 0 || (SastReport?.BlockingCount > 0);
    public bool AutoMergeDowngraded => GuardrailReport?.AutoMergeDowngraded == true || SastReport?.AutoMergeDowngraded == true;
    public SecurityScanStatus OverallStatus { get; init; }
}
