namespace NightCodeForge.Core.Security;

/// <summary>
/// Describes a single file path that violated a deterministic path-scope guardrail.
/// </summary>
public sealed record PathScopeViolation(string Path, string Reason);

/// <summary>
/// Structured outcome produced by <c>DeterministicPathScopeStage</c> for telemetry, prompt remediation, and merge guards.
/// </summary>
public sealed record PathScopeReport
{
    public string StageId { get; init; } = string.Empty;
    public bool Passed { get; init; }
    public bool AutoMergeDowngraded { get; init; }
    public IReadOnlyList<string> AllowPatterns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DenyPatterns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CheckedPaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<PathScopeViolation> Violations { get; init; } = Array.Empty<PathScopeViolation>();
    public string Summary { get; init; } = string.Empty;
    public string? RemediationFeedback { get; init; }
    public DateTime EvaluatedAt { get; init; } = DateTime.UtcNow;
}
