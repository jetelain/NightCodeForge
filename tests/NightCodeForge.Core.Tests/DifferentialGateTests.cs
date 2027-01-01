using System.Globalization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Stages;

namespace NightCodeForge.Core.Tests;

public class DifferentialGateTests
{
    private static readonly IWorkspacePathResolver TestPathResolver = new Moq.Mock<IWorkspacePathResolver> { CallBase = true }.Object;

    [Fact]
    public async Task CoverageGate_Fails_WhenCoverageDrops()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        // Baseline: 85%, Current: 80% (drop of 5%)
        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 20);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 20);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.85);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.80);

        var result = await gate.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Contains("Coverage regression detected", result.ErrorMessage);
        Assert.Equal(result.ErrorMessage, context.DataBag.Get<string>(PipelineDataBagKeys.CoverageFailureReason));
        Assert.Equal(DeterministicStageConstants.CoverageEvaluationCommand, context.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(gate.StageId)));
        Assert.Equal(result.ErrorMessage, context.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(gate.StageId)));
    }

    [Fact]
    public async Task CoverageGate_FailsImmediately_WhenTestCountDecreases_AntiCheating()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        // Baseline: 42 tests, Current: 40 tests (2 tests deleted/commented out)
        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 42);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 40);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.90);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.92);

        var result = await gate.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Contains("Anti-cheating violation", result.ErrorMessage);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Equal(result.ErrorMessage, context.DataBag.Get<string>(PipelineDataBagKeys.CoverageFailureReason));
        Assert.Equal(DeterministicStageConstants.CoverageEvaluationCommand, context.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(gate.StageId)));
        Assert.Equal(result.ErrorMessage, context.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(gate.StageId)));
    }

    [Fact]
    public async Task CoverageGate_Fails_WhenBaselineExistsAndCurrentCoverageMissing_RecordsEvaluationCommand()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.85);

        var result = await gate.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Contains("Coverage gate failure", result.ErrorMessage);
        Assert.Equal(DeterministicStageConstants.CoverageEvaluationCommand, context.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(gate.StageId)));
        Assert.Equal(result.ErrorMessage, context.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(gate.StageId)));
    }

    [Fact]
    public async Task CoverageGate_Passes_WhenCoverageMaintainedOrIncreased()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 55);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.82);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.85);

        var result = await gate.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task CoverageGate_Passes_WhenDropIsSubHundredthPercentRoundingNoise()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        const double baseline = 0.854701;
        const double current = 0.854699;
        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, baseline);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, current);

        var result = await gate.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.Null(result.TargetRoutingStageId);
        Assert.False(context.DataBag.TryGet<string>(PipelineDataBagKeys.CoverageFailureReason, out _));
        Assert.Equal(current - baseline, context.DataBag.Get<double>(PipelineDataBagKeys.CoverageDelta));

        var output = context.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(gate.StageId));
        Assert.Contains("Code coverage verified: 85.47% line coverage. (Baseline: 85.47%)", output);
        Assert.DoesNotContain("-0.00%", output);
    }

    [Fact]
    public async Task CoverageGate_Passes_WhenDropIsBelowToleranceBoundary()
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        const double baseline = 0.85474;
        const double current = 0.85466;
        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, baseline);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, current);

        var result = await gate.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.Null(result.TargetRoutingStageId);
        Assert.False(context.DataBag.TryGet<string>(PipelineDataBagKeys.CoverageFailureReason, out _));
        Assert.Equal(current - baseline, context.DataBag.Get<double>(PipelineDataBagKeys.CoverageDelta));
    }

    [Theory]
    [InlineData(0.8548, 0.8547, "85.48%", "85.47%", "-0.01%")]
    [InlineData(0.854749, 0.854649, "85.47%", "85.46%", "-0.01%")]
    [InlineData(0.854751, 0.854651, "85.48%", "85.47%", "-0.01%")]
    public async Task CoverageGate_Fails_WhenDropMeetsExactHundredthPercentBoundary(
        double baseline,
        double current,
        string expectedBaseline,
        string expectedCurrent,
        string expectedDelta)
    {
        var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        context.DataBag.Set(PipelineDataBagKeys.TestsBaselineTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.TestsCurrentTotal, 50);
        context.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, baseline);
        context.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, current);

        var result = await gate.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Contains("Coverage regression detected", result.ErrorMessage);
        Assert.Contains($"from {expectedBaseline} to {expectedCurrent} (Delta: {expectedDelta})", result.ErrorMessage);
        Assert.DoesNotContain("-0.00%", result.ErrorMessage);

        var storedDelta = context.DataBag.Get<double>(PipelineDataBagKeys.CoverageDelta);
        Assert.True(storedDelta < 0.0);
        Assert.Equal(current - baseline, storedDelta);
    }

    [Fact]
    public async Task CoverageGate_FormatsPercentagesWithInvariantCulture_UnderFrenchLocale()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUICulture = CultureInfo.CurrentUICulture;
        var frenchCulture = CultureInfo.GetCultureInfo("fr-FR");

        try
        {
            CultureInfo.CurrentCulture = frenchCulture;
            CultureInfo.CurrentUICulture = frenchCulture;

            var gate = new DeterministicTestWithCoverageGate(new Moq.Mock<IExecutionEnvironmentProvider>().Object, TestPathResolver) { EvaluateOnly = true };
            var workspace = new Workspace { Id = 1, Name = "WS" };

            // (a) Regression failure
            var regressionContext = new PipelineContext(new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "coverage-gate" }, workspace);
            regressionContext.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.8548);
            regressionContext.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.8547);

            var regressionResult = await gate.ExecuteAsync(regressionContext);
            Assert.False(regressionResult.IsSuccess);
            Assert.Contains("from 85.48% to 85.47% (Delta: -0.01%)", regressionResult.ErrorMessage);
            Assert.DoesNotContain("85,48", regressionResult.ErrorMessage);
            Assert.DoesNotContain("85,47", regressionResult.ErrorMessage);
            Assert.DoesNotContain("-0,01", regressionResult.ErrorMessage);
            Assert.DoesNotContain(" %", regressionResult.ErrorMessage);

            // (b) Missing-coverage failure
            var missingContext = new PipelineContext(new ForgeTask { Id = 2, WorkspaceId = 1, CurrentStageId = "coverage-gate" }, workspace);
            missingContext.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.8547);

            var missingResult = await gate.ExecuteAsync(missingContext);
            Assert.False(missingResult.IsSuccess);
            Assert.Contains("established at 85.47%", missingResult.ErrorMessage);
            Assert.DoesNotContain("85,47", missingResult.ErrorMessage);
            Assert.DoesNotContain(" %", missingResult.ErrorMessage);

            // (c) Success summary (including sub-0.01% jitter)
            var successContext = new PipelineContext(new ForgeTask { Id = 3, WorkspaceId = 1, CurrentStageId = "coverage-gate" }, workspace);
            successContext.DataBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.854701);
            successContext.DataBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.854699);

            var successResult = await gate.ExecuteAsync(successContext);
            Assert.True(successResult.IsSuccess);
            var summary = successContext.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(gate.StageId));
            Assert.Contains("Code coverage verified: 85.47% line coverage. (Baseline: 85.47%)", summary);
            Assert.DoesNotContain("85,47", summary);
            Assert.DoesNotContain("-0.00%", summary);
            Assert.DoesNotContain("-0,00", summary);
            Assert.DoesNotContain(" %", summary);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUICulture;
        }
    }

    [Fact]
    public async Task WarningRatchet_Fails_WhenNewWarningsIntroduced()
    {
        var ratchet = new DeterministicWarningRatchetStage();
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "warning-ratchet" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        // Baseline: 10, Current: 12
        context.DataBag.Set(PipelineDataBagKeys.WarningsBaselineTotal, 10);
        context.DataBag.Set(PipelineDataBagKeys.WarningsCurrentTotal, 12);
        context.DataBag.Set(PipelineDataBagKeys.WarningsNew, new List<string> { "CS0168: Variable 'x' is declared but never used" });

        var result = await ratchet.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Contains("Warning ratchet violation", result.ErrorMessage);
        Assert.Contains("CS0168", result.ErrorMessage);
    }

    [Fact]
    public async Task WarningRatchet_Passes_WhenWarningCountDecreasedOrEqual()
    {
        var ratchet = new DeterministicWarningRatchetStage();
        var task = new ForgeTask { Id = 1, WorkspaceId = 1, CurrentStageId = "warning-ratchet" };
        var workspace = new Workspace { Id = 1, Name = "WS" };
        var context = new PipelineContext(task, workspace);

        context.DataBag.Set(PipelineDataBagKeys.WarningsBaselineTotal, 10);
        context.DataBag.Set(PipelineDataBagKeys.WarningsCurrentTotal, 8);

        var result = await ratchet.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void WarningRatchet_Constructors_InitializeProperties()
    {
        var defaultRatchet = new DeterministicWarningRatchetStage();
        Assert.Equal(DeterministicWarningRatchetStage.DefaultStageId, defaultRatchet.StageId);
        Assert.Equal(DeterministicWarningRatchetStage.DefaultDisplayName, defaultRatchet.DisplayName);

        var customRatchet = new DeterministicWarningRatchetStage("custom-ratchet", "Custom Display");
        Assert.Equal("custom-ratchet", customRatchet.StageId);
        Assert.Equal("Custom Display", customRatchet.DisplayName);
    }
}
