using System.Globalization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Web.Services;

/// <summary>
/// View-model representing the verification status badge displayed across workspace cards and detail panels.
/// </summary>
public sealed record WorkspaceVerificationBadgeModel(
    WorkspaceVerificationStatus Status,
    string Label,
    string BadgeCssClass,
    string Icon,
    string? ShortCommitSha,
    string? TimestampText,
    bool IsStale,
    string? Summary);

/// <summary>
/// Pure presentation mapping helpers for workspace sandbox verification results and badges.
/// </summary>
public static class WorkspaceVerificationUiHelper
{
    public const int ShortShaLength = 8;

    public static WorkspaceVerificationBadgeModel BuildBadge(Workspace workspace, bool isStale = false)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return BuildBadge(
            workspace.LastVerificationStatus,
            workspace.LastVerifiedAtUtc,
            workspace.LastVerifiedCommitSha,
            workspace.LastVerificationSummary,
            isStale);
    }

    public static WorkspaceVerificationBadgeModel BuildBadge(
        WorkspaceVerificationStatus? status,
        DateTime? verifiedAtUtc,
        string? verifiedCommitSha,
        string? summary,
        bool isStale = false)
    {
        var effectiveStatus = status ?? WorkspaceVerificationStatus.Unverified;
        var (label, badgeClass, icon) = effectiveStatus switch
        {
            WorkspaceVerificationStatus.Passed => ("Verified", "badge-teal", "✓"),
            WorkspaceVerificationStatus.PassedWithWarnings => ("Warnings", "badge-amber", "⚠"),
            WorkspaceVerificationStatus.Failed => ("Failed", "badge-crimson", "✕"),
            _ => ("Unverified", "badge-gray", "○")
        };

        var shortSha = !string.IsNullOrWhiteSpace(verifiedCommitSha)
            ? verifiedCommitSha.Trim()[..Math.Min(ShortShaLength, verifiedCommitSha.Trim().Length)]
            : null;

        var timestampText = verifiedAtUtc.HasValue
            ? verifiedAtUtc.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'")
            : null;

        return new WorkspaceVerificationBadgeModel(
            Status: effectiveStatus,
            Label: label,
            BadgeCssClass: badgeClass,
            Icon: icon,
            ShortCommitSha: shortSha,
            TimestampText: timestampText,
            IsStale: isStale && effectiveStatus != WorkspaceVerificationStatus.Unverified,
            Summary: summary);
    }

    public static string GetPhaseBadgeClass(WorkspaceVerificationPhaseStatus status) => status switch
    {
        WorkspaceVerificationPhaseStatus.Passed => "badge-teal",
        WorkspaceVerificationPhaseStatus.Warning => "badge-amber",
        WorkspaceVerificationPhaseStatus.Failed => "badge-crimson",
        WorkspaceVerificationPhaseStatus.Skipped => "badge-gray",
        _ => "badge-gray"
    };

    public static string GetPhaseIcon(WorkspaceVerificationPhaseStatus status) => status switch
    {
        WorkspaceVerificationPhaseStatus.Passed => "✓",
        WorkspaceVerificationPhaseStatus.Warning => "⚠",
        WorkspaceVerificationPhaseStatus.Failed => "✕",
        WorkspaceVerificationPhaseStatus.Skipped => "—",
        _ => "○"
    };

    public static string FormatDuration(long durationMs)
    {
        if (durationMs < 0)
        {
            durationMs = 0;
        }

        if (durationMs < 1000)
        {
            return $"{durationMs}ms";
        }

        var seconds = durationMs / 1000.0;
        if (seconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{seconds:F1}s");
        }

        var minutes = (int)(seconds / 60);
        var remSeconds = (int)(seconds % 60);
        return $"{minutes}m {remSeconds}s";
    }
}

/// <summary>
/// Orchestrates workspace sandbox verification actions and detail-view staleness probes for Razor UI components.
/// </summary>
public interface IWorkspaceVerificationUiService
{
    Task<bool?> CheckIsStaleAsync(Workspace workspace, CancellationToken cancellationToken = default);
    Task<WorkspaceVerificationResult> VerifyAsync(
        int workspaceId,
        bool skipTests = false,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default);
}

public sealed class WorkspaceVerificationUiService : IWorkspaceVerificationUiService
{
    private readonly IWorkspaceVerificationService _verificationService;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly WorkspaceStateService _workspaceStateService;

    public WorkspaceVerificationUiService(
        IWorkspaceVerificationService verificationService,
        IWorkspaceRepository workspaceRepository,
        IGitWorkspaceManager gitWorkspaceManager,
        WorkspaceStateService workspaceStateService)
    {
        _verificationService = verificationService ?? throw new ArgumentNullException(nameof(verificationService));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _workspaceStateService = workspaceStateService ?? throw new ArgumentNullException(nameof(workspaceStateService));
    }

    public async Task<bool?> CheckIsStaleAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(workspace.LastVerifiedCommitSha))
        {
            return null;
        }

        var currentHeadSha = await _gitWorkspaceManager.GetBaseBranchHeadShaAsync(
            workspace,
            workspace.DefaultBaseBranch,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(currentHeadSha))
        {
            return null;
        }

        return !string.Equals(
            workspace.LastVerifiedCommitSha.Trim(),
            currentHeadSha.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    public async Task<WorkspaceVerificationResult> VerifyAsync(
        int workspaceId,
        bool skipTests = false,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _verificationService.VerifyWorkspaceAsync(
            workspaceId,
            new WorkspaceVerificationRequest(skipTests, timeoutSeconds),
            cancellationToken);

        var updated = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        if (updated != null)
        {
            _workspaceStateService.NotifyWorkspaceUpdated(updated);
        }

        return result;
    }
}
