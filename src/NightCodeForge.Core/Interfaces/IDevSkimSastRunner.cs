using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

public sealed record DevSkimScanRequest(
    Workspace Workspace,
    ForgeTask Task,
    string WorkingDirectory,
    SecuritySastOptions Options,
    string StageId);

public sealed record DevSkimScanResult(
    SecurityScanStatus Status,
    string ExecutedCommand,
    int ScannedFilesCount,
    double DurationMs,
    IReadOnlyList<SecurityFinding> Findings,
    int TotalBlockingCount,
    int TotalAdvisoryCount,
    string? RawOutput,
    string? Notice = null);

/// <summary>
/// Runs diff-scoped Microsoft DevSkim CLI static security analysis against a task worktree.
/// </summary>
public interface IDevSkimSastRunner
{
    Task<DevSkimScanResult> RunAsync(DevSkimScanRequest request, CancellationToken cancellationToken = default);
}
