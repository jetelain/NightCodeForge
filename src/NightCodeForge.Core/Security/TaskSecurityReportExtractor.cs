using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Extracts and aggregates unified <see cref="TaskSecurityReport"/> snapshots from a <see cref="ForgeTask"/> or <see cref="PipelineDataBag"/>.
/// </summary>
public static class TaskSecurityReportExtractor
{
    public static TaskSecurityReport Extract(ForgeTask? task)
    {
        if (task == null)
        {
            return Extract((PipelineDataBag?)null);
        }

        return Extract(PipelineDataBag.FromJson(task.PipelineDataJson));
    }

    public static TaskSecurityReport Extract(PipelineDataBag? bag)
    {
        SecurityScannerReport? sastReport = null;
        SecurityScannerReport? guardrailReport = null;

        if (bag != null)
        {
            bag.TryGet(PipelineDataBagKeys.SastReport, out sastReport);
            bag.TryGet(PipelineDataBagKeys.SecurityGuardrailReport, out guardrailReport);
        }

        var combined = new List<SecurityFinding>();
        if (sastReport?.Findings is { Count: > 0 })
        {
            combined.AddRange(sastReport.Findings);
        }

        if (guardrailReport?.Findings is { Count: > 0 })
        {
            combined.AddRange(guardrailReport.Findings);
        }

        var ordered = SecurityFindingOrdering.Order(combined).ToList();
        var humanReview = ordered.Where(f => f.Disposition == SecurityFindingDisposition.HumanReviewRequired).ToList();
        var agentBlockers = ordered.Where(f => f.Disposition == SecurityFindingDisposition.AgentLoopback).ToList();
        var advisory = ordered.Where(f => f.Disposition == SecurityFindingDisposition.Advisory).ToList();

        var overallStatus = ComputeOverallStatus(sastReport, guardrailReport, humanReview, agentBlockers, advisory);

        return new TaskSecurityReport
        {
            SastReport = sastReport,
            GuardrailReport = guardrailReport,
            AllFindings = ordered,
            HumanReviewFindings = humanReview,
            UnresolvedAgentBlockers = agentBlockers,
            AdvisoryFindings = advisory,
            OverallStatus = overallStatus
        };
    }

    private static SecurityScanStatus ComputeOverallStatus(
        SecurityScannerReport? sastReport,
        SecurityScannerReport? guardrailReport,
        IReadOnlyList<SecurityFinding> humanReview,
        IReadOnlyList<SecurityFinding> agentBlockers,
        IReadOnlyList<SecurityFinding> advisory)
    {
        if (sastReport == null && guardrailReport == null)
        {
            return SecurityScanStatus.Passed;
        }

        if (humanReview.Count > 0 ||
            agentBlockers.Count > 0 ||
            sastReport?.BlockingCount > 0 ||
            guardrailReport?.BlockingCount > 0 ||
            sastReport?.Status == SecurityScanStatus.Failed ||
            guardrailReport?.Status == SecurityScanStatus.Failed)
        {
            return SecurityScanStatus.Failed;
        }

        if (advisory.Count > 0 ||
            sastReport?.AdvisoryCount > 0 ||
            guardrailReport?.AdvisoryCount > 0 ||
            sastReport?.Status == SecurityScanStatus.Skipped ||
            guardrailReport?.Status == SecurityScanStatus.Skipped ||
            sastReport?.Status == SecurityScanStatus.Warning ||
            guardrailReport?.Status == SecurityScanStatus.Warning)
        {
            return SecurityScanStatus.Warning;
        }

        var executedReports = new[] { sastReport, guardrailReport }.Where(r => r != null).ToList();
        if (executedReports.Count > 0 && executedReports.All(r => r!.Status == SecurityScanStatus.Disabled))
        {
            return SecurityScanStatus.Disabled;
        }

        return SecurityScanStatus.Passed;
    }
}
