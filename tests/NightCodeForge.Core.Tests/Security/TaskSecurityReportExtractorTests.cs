using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class TaskSecurityReportExtractorTests
{
    [Fact]
    public void Extract_ReturnsNoExecutionPassed_WhenDataBagHasNoReports()
    {
        var task = new ForgeTask { Id = 1 };
        var report = TaskSecurityReportExtractor.Extract(task);

        Assert.False(report.HasAnyExecution);
        Assert.False(report.HasHumanReviewBlockers);
        Assert.False(report.HasUnresolvedAgentBlockers);
        Assert.False(report.AutoMergeDowngraded);
        Assert.Equal(SecurityScanStatus.Passed, report.OverallStatus);
        Assert.Empty(report.AllFindings);
    }

    [Fact]
    public void Extract_CombinesAndOrdersFindingsAndComputesOverallStatus()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Failed,
            StageId = StandardStageIds.PostReviewVerification,
            BlockingCount = 1,
            AdvisoryCount = 1,
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DevSkimSast,
                    RuleId = "DS100",
                    Severity = SecurityFindingSeverity.Low,
                    Disposition = SecurityFindingDisposition.Advisory,
                    FilePath = "src/A.cs",
                    StartLine = 5,
                    Message = "Advisory"
                },
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DevSkimSast,
                    RuleId = "DS126858",
                    Severity = SecurityFindingSeverity.High,
                    Disposition = SecurityFindingDisposition.AgentLoopback,
                    FilePath = "src/B.cs",
                    StartLine = 10,
                    Message = "MD5"
                }
            ]
        });

        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = "DiffGuard",
            Status = SecurityScanStatus.Failed,
            StageId = StandardStageIds.PostReviewVerification,
            BlockingCount = 1,
            AutoMergeDowngraded = true,
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    RuleId = "NET-URL-001",
                    Category = SecurityFindingCategory.HardcodedNetworkEndpoint,
                    Severity = SecurityFindingSeverity.Medium,
                    Disposition = SecurityFindingDisposition.HumanReviewRequired,
                    FilePath = "src/C.cs",
                    StartLine = 22,
                    Message = "External URL",
                    AllowlistTarget = "evil.example"
                }
            ]
        });

        var task = new ForgeTask { Id = 42, PipelineDataJson = bag.ToJson() };
        var report = TaskSecurityReportExtractor.Extract(task);

        Assert.True(report.HasAnyExecution);
        Assert.True(report.HasHumanReviewBlockers);
        Assert.True(report.HasUnresolvedAgentBlockers);
        Assert.True(report.AutoMergeDowngraded);
        Assert.Equal(SecurityScanStatus.Failed, report.OverallStatus);
        Assert.Equal(3, report.AllFindings.Count);
        Assert.Single(report.HumanReviewFindings);
        Assert.Single(report.UnresolvedAgentBlockers);
        Assert.Single(report.AdvisoryFindings);

        // HumanReviewRequired > AgentLoopback > Advisory
        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, report.AllFindings[0].Disposition);
        Assert.Equal(SecurityFindingDisposition.AgentLoopback, report.AllFindings[1].Disposition);
        Assert.Equal(SecurityFindingDisposition.Advisory, report.AllFindings[2].Disposition);
    }

    [Fact]
    public void Extract_DistinguishesDisabledFromSkippedAndAdvisoryWarning()
    {
        var disabledBag = new PipelineDataBag();
        disabledBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            Status = SecurityScanStatus.Disabled
        });

        var disabledReport = TaskSecurityReportExtractor.Extract(disabledBag);
        Assert.True(disabledReport.HasAnyExecution);
        Assert.Equal(SecurityScanStatus.Disabled, disabledReport.OverallStatus);

        var skippedBag = new PipelineDataBag();
        skippedBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            Status = SecurityScanStatus.Skipped,
            Notice = "CLI unavailable"
        });

        var skippedReport = TaskSecurityReportExtractor.Extract(skippedBag);
        Assert.Equal(SecurityScanStatus.Warning, skippedReport.OverallStatus);
    }
}
