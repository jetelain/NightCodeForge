using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

public sealed record DiffGuardScanRequest(
    Workspace Workspace,
    ForgeTask Task,
    string WorkingDirectory,
    SecurityGuardrailOptions Options,
    string StageId,
    Action<string>? OnOutputLine = null);

public sealed record DiffGuardScanResult(
    SecurityScannerReport Report,
    string ExecutedCommand,
    string RawOutput);

/// <summary>
/// Runs DiffGuard (<c>Pmad.DiffGuard</c>) diff-scoped security and backdoor screening against a task worktree.
/// </summary>
public interface IDiffRiskScanner
{
    Task<DiffGuardScanResult> ScanAsync(
        DiffGuardScanRequest request,
        CancellationToken cancellationToken = default);
}
