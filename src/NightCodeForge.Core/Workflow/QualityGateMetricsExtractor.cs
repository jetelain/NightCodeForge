using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Detailed quality-gate metrics preserving exact unrounded line rates alongside formatted percentages,
/// test/warning deltas, SAST summary, and all pipeline failure reasons.
/// </summary>
public sealed record DetailedQualityGateMetrics(
    CoverageGateDetails Coverage,
    TestGateDetails Tests,
    WarningGateDetails Warnings,
    SastGateDetails Sast,
    QualityGateFailureReasons FailureReasons);

public sealed record CoverageGateDetails(
    double? BaselineLineRate,
    double? CurrentLineRate,
    double? Delta,
    double BaselinePercent,
    double CurrentPercent,
    double DeltaPercent);

public sealed record TestGateDetails(
    int? BaselineTotal,
    int CurrentTotal,
    int Passed,
    int Failed,
    int DurationMs);

public sealed record WarningGateDetails(
    int Baseline,
    int Current,
    int Delta);

public sealed record SastGateDetails(
    string? GateStatus,
    string? FindingsSummary,
    string OverallStatus,
    int BlockingCount,
    int AdvisoryCount);

public sealed record QualityGateFailureReasons(
    string? Coverage,
    string? Test,
    string? Build,
    string? Format,
    string? Sast,
    string? Ratchet);

/// <summary>
/// Shared helper that extracts <see cref="QualityGateMetrics"/> and <see cref="DetailedQualityGateMetrics"/>
/// from a <see cref="ForgeTask"/>'s pipeline data bag.
/// </summary>
public static class QualityGateMetricsExtractor
{
    private const int CoveragePercentageDecimals = 2;
    private const double ZeroValue = 0.0;

    public static QualityGateMetrics Extract(ForgeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return Extract(PipelineDataBag.FromJson(task.PipelineDataJson));
    }

    public static QualityGateMetrics Extract(PipelineDataBag bag)
    {
        ArgumentNullException.ThrowIfNull(bag);

        double currentCov = 0.0;
        if (bag.TryGet<double>(PipelineDataBagKeys.CoverageCurrentLineRate, out var cRate))
        {
            currentCov = cRate <= 1.0 ? cRate * 100.0 : cRate;
        }
        else if (bag.TryGet<double>(PipelineDataBagKeys.CoverageCurrent, out var cVal))
        {
            currentCov = cVal;
        }

        double baseCov = currentCov;
        if (bag.TryGet<double>(PipelineDataBagKeys.CoverageBaselineLineRate, out var bRate))
        {
            baseCov = bRate <= 1.0 ? bRate * 100.0 : bRate;
        }
        else if (bag.TryGet<double>(PipelineDataBagKeys.CoverageBaseline, out var bVal))
        {
            baseCov = bVal;
        }

        double covDelta = currentCov - baseCov;
        if (bag.TryGet<double>(PipelineDataBagKeys.CoverageDelta, out var explicitCovDelta))
        {
            covDelta = explicitCovDelta <= 1.0 && explicitCovDelta >= -1.0 ? explicitCovDelta * 100.0 : explicitCovDelta;
        }

        int currentWarns = bag.TryGet<int>(PipelineDataBagKeys.WarningsCurrentTotal, out var cw) ? cw :
            (bag.TryGet<int>(PipelineDataBagKeys.WarningsCurrentCount, out cw) ? cw : 0);
        int baseWarns = bag.TryGet<int>(PipelineDataBagKeys.WarningsBaselineTotal, out var bw) ? bw :
            (bag.TryGet<int>(PipelineDataBagKeys.WarningsBaselineCount, out bw) ? bw : currentWarns);
        int warnDelta = bag.TryGet<int>(PipelineDataBagKeys.WarningsDelta, out var wd) ? wd : (currentWarns - baseWarns);

        int totalTests = bag.TryGet<int>(PipelineDataBagKeys.TestsCurrentTotal, out var tt) ? tt :
            (bag.TryGet<int>(PipelineDataBagKeys.TestsTotal, out tt) ? tt : 0);
        int failedTests = bag.TryGet<int>(PipelineDataBagKeys.TestsCurrentFailed, out var ft) ? ft :
            (bag.TryGet<int>(PipelineDataBagKeys.TestsFailed, out ft) ? ft : 0);
        int passedTests = bag.TryGet<int>(PipelineDataBagKeys.TestsCurrentPassed, out var pt) ? pt :
            (bag.TryGet<int>(PipelineDataBagKeys.TestsPassed, out pt) ? pt : Math.Max(0, totalTests - failedTests));
        int durationMs = bag.TryGet<int>(PipelineDataBagKeys.TestsCurrentDurationMs, out var dm) ? dm :
            (bag.TryGet<int>(PipelineDataBagKeys.TestsDurationMs, out dm) ? dm : 0);

        return new QualityGateMetrics(
            BaselineCoverage: RoundPercentage(baseCov),
            CurrentCoverage: RoundPercentage(currentCov),
            CoverageDelta: RoundPercentage(covDelta),
            BaselineWarnings: baseWarns,
            CurrentWarnings: currentWarns,
            WarningDelta: warnDelta,
            TotalTests: totalTests,
            PassedTests: passedTests,
            FailedTests: failedTests,
            DurationMs: durationMs);
    }

    /// <summary>
    /// Extracts detailed quality-gate metrics preserving exact unrounded floating-point values from <see cref="PipelineDataBag"/>.
    /// </summary>
    public static DetailedQualityGateMetrics ExtractDetailed(ForgeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return ExtractDetailed(PipelineDataBag.FromJson(task.PipelineDataJson));
    }

    /// <summary>
    /// Extracts detailed quality-gate metrics preserving exact unrounded floating-point values from <paramref name="bag"/>.
    /// </summary>
    public static DetailedQualityGateMetrics ExtractDetailed(PipelineDataBag bag)
    {
        ArgumentNullException.ThrowIfNull(bag);

        var summary = Extract(bag);

        // Keep *LineRate strictly sourced from the 0..1 line_rate keys so legacy 0..100 percentage keys never mix units.
        double? rawBaseLineRate = TryGetDouble(bag, PipelineDataBagKeys.CoverageBaselineLineRate);
        double? rawCurrentLineRate = TryGetDouble(bag, PipelineDataBagKeys.CoverageCurrentLineRate);
        double? rawDelta = (rawCurrentLineRate.HasValue || rawBaseLineRate.HasValue)
            ? TryGetDouble(bag, PipelineDataBagKeys.CoverageDelta)
            : null;
        if (!rawDelta.HasValue && rawCurrentLineRate.HasValue && rawBaseLineRate.HasValue)
        {
            rawDelta = rawCurrentLineRate.Value - rawBaseLineRate.Value;
        }

        int? baselineTotalTests = TryGetInt(bag, PipelineDataBagKeys.TestsBaselineTotal);

        var securityReport = TaskSecurityReportExtractor.Extract(bag);
        var sastGateStatus = TryGetNonEmptyString(bag, PipelineDataBagKeys.SastGateStatus);
        var sastFindingsSummary = TryGetNonEmptyString(bag, PipelineDataBagKeys.SastFindingsSummary);
        var blockingCount = securityReport.UnresolvedAgentBlockers.Count + securityReport.HumanReviewFindings.Count;
        var advisoryCount = securityReport.AdvisoryFindings.Count;

        var failureReasons = new QualityGateFailureReasons(
            Coverage: TryGetNonEmptyString(bag, PipelineDataBagKeys.CoverageFailureReason),
            Test: TryGetNonEmptyString(bag, PipelineDataBagKeys.TestFailureReason),
            Build: TryGetNonEmptyString(bag, PipelineDataBagKeys.BuildFailureReason),
            Format: TryGetNonEmptyString(bag, PipelineDataBagKeys.FormatFailureReason),
            Sast: TryGetNonEmptyString(bag, PipelineDataBagKeys.SastFailureReason),
            Ratchet: TryGetNonEmptyString(bag, PipelineDataBagKeys.RatchetFailureReason));

        return new DetailedQualityGateMetrics(
            Coverage: new CoverageGateDetails(
                BaselineLineRate: rawBaseLineRate,
                CurrentLineRate: rawCurrentLineRate,
                Delta: rawDelta,
                BaselinePercent: summary.BaselineCoverage,
                CurrentPercent: summary.CurrentCoverage,
                DeltaPercent: summary.CoverageDelta),
            Tests: new TestGateDetails(
                BaselineTotal: baselineTotalTests,
                CurrentTotal: summary.TotalTests,
                Passed: summary.PassedTests,
                Failed: summary.FailedTests,
                DurationMs: summary.DurationMs),
            Warnings: new WarningGateDetails(
                Baseline: summary.BaselineWarnings,
                Current: summary.CurrentWarnings,
                Delta: summary.WarningDelta),
            Sast: new SastGateDetails(
                GateStatus: sastGateStatus,
                FindingsSummary: sastFindingsSummary,
                OverallStatus: securityReport.OverallStatus.ToString(),
                BlockingCount: blockingCount,
                AdvisoryCount: advisoryCount),
            FailureReasons: failureReasons);
    }

    private static double RoundPercentage(double value)
    {
        var rounded = Math.Round(value, CoveragePercentageDecimals);
        return rounded == ZeroValue ? ZeroValue : rounded;
    }

    private static double? TryGetDouble(PipelineDataBag bag, string key) =>
        bag.TryGet<double>(key, out var val) ? val : null;

    private static int? TryGetInt(PipelineDataBag bag, string key) =>
        bag.TryGet<int>(key, out var val) ? val : null;

    private static string? TryGetNonEmptyString(PipelineDataBag bag, string key) =>
        bag.TryGet<string>(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;
}

