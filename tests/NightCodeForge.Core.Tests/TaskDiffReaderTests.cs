using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Tests;

public sealed class TaskDiffReaderTests
{
    private const string SampleDiff = """
        diff --git a/src/Foo.cs b/src/Foo.cs
        index 1111111..2222222 100644
        --- a/src/Foo.cs
        +++ b/src/Foo.cs
        @@ -1,2 +1,3 @@
         public class Foo
         {
        +    public int X => 42;
         }
        """;

    [Fact]
    public async Task LoadTaskDiffAsync_ReturnsPipelineSnapshot_WhenReviewFilesPresent()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var gitMock = new Mock<IGitWorkspaceManager>(MockBehavior.Strict);
        var reader = new TaskDiffReader(taskRepo, wsRepo, gitMock.Object, NullLogger<TaskDiffReader>.Instance);

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("a.cs", FileChangeType.Modified, 3, 1, "old", "new")
        });

        var task = new ForgeTask
        {
            Id = 1,
            WorkspaceId = 1,
            BaseBranch = "main",
            PipelineDataJson = bag.ToJson()
        };

        var result = await reader.LoadTaskDiffAsync(task, "main", strict: true);

        Assert.Equal(DiffProvenance.PipelineSnapshot, result.Provenance);
        Assert.Equal("main", result.BaseBranch);
        Assert.Single(result.Files);
        Assert.Equal("a.cs", result.Files[0].Path);
        gitMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoadTaskDiffAsync_MissingWorkspaceOrPaths_LenientReturnsEmpty_StrictThrows()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var gitMock = new Mock<IGitWorkspaceManager>(MockBehavior.Strict);
        var reader = new TaskDiffReader(taskRepo, wsRepo, gitMock.Object, NullLogger<TaskDiffReader>.Instance);

        var task = new ForgeTask { Id = 10, WorkspaceId = 999, BaseBranch = "main", Status = TaskOverallStatus.Open };

        var lenient = await reader.LoadTaskDiffAsync(task, "main", strict: false);
        Assert.Empty(lenient.Files);
        Assert.Equal(DiffProvenance.BranchHeadFallback, lenient.Provenance);

        var ex = await Assert.ThrowsAsync<TaskDiffUnavailableException>(() =>
            reader.LoadTaskDiffAsync(task, "main", strict: true));
        Assert.Equal(10, ex.TaskId);
    }

    [Fact]
    public async Task LoadTaskDiffAsync_ClosedWithSquashCommit_LenientSwallows_StrictThrows()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace { Name = "Demo", RepositoryPath = "/repo" });

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.GetCommitDiffAsync(ws, "deadbeef", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("object not found"));

        var reader = new TaskDiffReader(taskRepo, wsRepo, gitMock.Object, NullLogger<TaskDiffReader>.Instance);
        var task = new ForgeTask
        {
            Id = 20,
            WorkspaceId = ws.Id,
            BaseBranch = "main",
            Status = TaskOverallStatus.Closed,
            SquashCommitSha = "deadbeef"
        };

        var lenient = await reader.LoadTaskDiffAsync(task, "main", strict: false);
        Assert.Empty(lenient.Files);
        Assert.Equal(DiffProvenance.SquashCommit, lenient.Provenance);
        Assert.Equal("deadbeef", lenient.SquashCommitSha);

        var ex = await Assert.ThrowsAsync<TaskDiffUnavailableException>(() =>
            reader.LoadTaskDiffAsync(task, "main", strict: true));
        Assert.Equal(20, ex.TaskId);
        Assert.Equal(DiffProvenance.SquashCommit, ex.Provenance);
        Assert.Contains("deadbeef", ex.Message);
    }

    [Fact]
    public async Task LoadTaskDiffAsync_ActiveWorktreeMissing_FallsBackToBranchDiff_StrictWrapsFailure()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace { Name = "Demo", RepositoryPath = "/repo" });

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.GenerateLiveDiffAsync(ws, 30, "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorktreeNotFoundException(30, "/tmp/missing-worktree"));
        gitMock.Setup(g => g.GenerateDiffAsync(ws, 30, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SampleDiff);

        var reader = new TaskDiffReader(taskRepo, wsRepo, gitMock.Object, NullLogger<TaskDiffReader>.Instance);
        var task = new ForgeTask { Id = 30, WorkspaceId = ws.Id, BaseBranch = "main", Status = TaskOverallStatus.Open };

        var okFallback = await reader.LoadTaskDiffAsync(task, "main", strict: true);
        Assert.Equal(DiffProvenance.BranchHeadFallback, okFallback.Provenance);
        Assert.Single(okFallback.Files);
        Assert.Equal("src/Foo.cs", okFallback.Files[0].Path);

        gitMock.Setup(g => g.GenerateDiffAsync(ws, 30, "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("branch deleted"));

        var ex = await Assert.ThrowsAsync<TaskDiffUnavailableException>(() =>
            reader.LoadTaskDiffAsync(task, "main", strict: true));
        Assert.Equal(DiffProvenance.BranchHeadFallback, ex.Provenance);
        Assert.Contains("branch deleted", ex.Message);
    }

    [Fact]
    public async Task LoadTaskDiffAsync_RespectsCancellationToken()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace { Name = "Demo", RepositoryPath = "/repo" });

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.GenerateLiveDiffAsync(ws, 40, "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var reader = new TaskDiffReader(taskRepo, wsRepo, gitMock.Object, NullLogger<TaskDiffReader>.Instance);
        var task = new ForgeTask { Id = 40, WorkspaceId = ws.Id, BaseBranch = "main", Status = TaskOverallStatus.Open };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            reader.LoadTaskDiffAsync(task, "main", strict: true, cts.Token));
    }

    [Fact]
    public void QualityGateMetricsExtractor_ExtractDetailed_PreservesExactUnroundedValuesAndFailureReasons()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.8123456);
        bag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.8198765);
        bag.Set(PipelineDataBagKeys.TestsBaselineTotal, 100);
        bag.Set(PipelineDataBagKeys.TestsCurrentTotal, 105);
        bag.Set(PipelineDataBagKeys.TestsCurrentPassed, 103);
        bag.Set(PipelineDataBagKeys.TestsCurrentFailed, 2);
        bag.Set(PipelineDataBagKeys.TestsCurrentDurationMs, 4521);
        bag.Set(PipelineDataBagKeys.WarningsBaselineTotal, 4);
        bag.Set(PipelineDataBagKeys.WarningsCurrentTotal, 7);
        bag.Set(PipelineDataBagKeys.SastGateStatus, "Failed");
        bag.Set(PipelineDataBagKeys.SastFindingsSummary, "1 high finding");
        bag.Set(PipelineDataBagKeys.CoverageFailureReason, "cov-reason");
        bag.Set(PipelineDataBagKeys.TestFailureReason, "test-reason");
        bag.Set(PipelineDataBagKeys.BuildFailureReason, "build-reason");
        bag.Set(PipelineDataBagKeys.FormatFailureReason, "format-reason");
        bag.Set(PipelineDataBagKeys.SastFailureReason, "sast-reason");
        bag.Set(PipelineDataBagKeys.RatchetFailureReason, "ratchet-reason");
        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            ScannerName = "semgrep",
            Status = SecurityScanStatus.Failed,
            BlockingCount = 1,
            AdvisoryCount = 2,
            Findings =
            [
                new SecurityFinding
                {
                    RuleId = "R1",
                    Title = "High issue",
                    Severity = SecurityFindingSeverity.High,
                    Disposition = SecurityFindingDisposition.AgentLoopback
                },
                new SecurityFinding
                {
                    RuleId = "R2",
                    Title = "Low issue",
                    Severity = SecurityFindingSeverity.Low,
                    Disposition = SecurityFindingDisposition.Advisory
                }
            ]
        });

        var task = new ForgeTask { PipelineDataJson = bag.ToJson() };
        var detailed = QualityGateMetricsExtractor.ExtractDetailed(task);

        Assert.Equal(0.8123456, detailed.Coverage.BaselineLineRate);
        Assert.Equal(0.8198765, detailed.Coverage.CurrentLineRate);
        Assert.Equal(0.8198765 - 0.8123456, detailed.Coverage.Delta!.Value, precision: 10);
        Assert.Equal(81.23, detailed.Coverage.BaselinePercent);
        Assert.Equal(81.99, detailed.Coverage.CurrentPercent);

        Assert.Equal(100, detailed.Tests.BaselineTotal);
        Assert.Equal(105, detailed.Tests.CurrentTotal);
        Assert.Equal(103, detailed.Tests.Passed);
        Assert.Equal(2, detailed.Tests.Failed);
        Assert.Equal(4521, detailed.Tests.DurationMs);

        Assert.Equal(4, detailed.Warnings.Baseline);
        Assert.Equal(7, detailed.Warnings.Current);
        Assert.Equal(3, detailed.Warnings.Delta);

        Assert.Equal("Failed", detailed.Sast.GateStatus);
        Assert.Equal("1 high finding", detailed.Sast.FindingsSummary);
        Assert.Equal("Failed", detailed.Sast.OverallStatus);
        Assert.Equal(1, detailed.Sast.BlockingCount);
        Assert.Equal(1, detailed.Sast.AdvisoryCount);

        Assert.Equal("cov-reason", detailed.FailureReasons.Coverage);
        Assert.Equal("test-reason", detailed.FailureReasons.Test);
        Assert.Equal("build-reason", detailed.FailureReasons.Build);
        Assert.Equal("format-reason", detailed.FailureReasons.Format);
        Assert.Equal("sast-reason", detailed.FailureReasons.Sast);
        Assert.Equal("ratchet-reason", detailed.FailureReasons.Ratchet);
    }

    [Fact]
    public void QualityGateMetricsExtractor_ExtractDetailed_DoesNotMixLegacyPercentageKeysIntoLineRates()
    {
        // Legacy percentage-only keys: *LineRate and Delta must stay null; *Percent fields remain populated.
        var legacyBag = new PipelineDataBag();
        legacyBag.Set(PipelineDataBagKeys.CoverageBaseline, 81.25);
        legacyBag.Set(PipelineDataBagKeys.CoverageCurrent, 84.50);
        legacyBag.Set(PipelineDataBagKeys.CoverageDelta, 3.25);
        var legacyResult = QualityGateMetricsExtractor.ExtractDetailed(legacyBag);

        Assert.Null(legacyResult.Coverage.BaselineLineRate);
        Assert.Null(legacyResult.Coverage.CurrentLineRate);
        Assert.Null(legacyResult.Coverage.Delta);
        Assert.Equal(81.25, legacyResult.Coverage.BaselinePercent);
        Assert.Equal(84.50, legacyResult.Coverage.CurrentPercent);
        Assert.Equal(3.25, legacyResult.Coverage.DeltaPercent);

        // .line_rate-only keys: exact unrounded 0..1 values preserved.
        var lineRateBag = new PipelineDataBag();
        lineRateBag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.701234);
        lineRateBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.751234);
        var lineRateResult = QualityGateMetricsExtractor.ExtractDetailed(lineRateBag);

        Assert.Equal(0.701234, lineRateResult.Coverage.BaselineLineRate);
        Assert.Equal(0.751234, lineRateResult.Coverage.CurrentLineRate);
        Assert.Equal(0.05, lineRateResult.Coverage.Delta!.Value, precision: 10);

        // Mixed keys: BaselineLineRate stays strictly null instead of copying legacy 75.5 percentage into a 0..1 field.
        var mixedBag = new PipelineDataBag();
        mixedBag.Set(PipelineDataBagKeys.CoverageBaseline, 75.5);
        mixedBag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.8025);
        var mixedResult = QualityGateMetricsExtractor.ExtractDetailed(mixedBag);

        Assert.Null(mixedResult.Coverage.BaselineLineRate);
        Assert.Equal(0.8025, mixedResult.Coverage.CurrentLineRate);
        Assert.Null(mixedResult.Coverage.Delta);
        Assert.Equal(75.5, mixedResult.Coverage.BaselinePercent);
        Assert.Equal(80.25, mixedResult.Coverage.CurrentPercent);
    }

    [Fact]
    public async Task InMemoryTaskRepository_GetStageConversationsWithTurnsAsync_FiltersToStageRunOnly()
    {
        var repo = new InMemoryTaskRepository();
        var task = await repo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "T1" });

        var stageConv = await repo.StartConversationAsync(task.Id, "implement", WorkflowStageKind.Agentic, 1, conversationType: ConversationType.StageRun);
        await repo.AddConversationTurnAsync(stageConv.Id, StageTurnRole.User, "prompt");
        await repo.AddConversationTurnAsync(stageConv.Id, StageTurnRole.Assistant, "reply");

        var ideationConv = await repo.StartConversationAsync(task.Id, "ideation", WorkflowStageKind.Agentic, 1, conversationType: ConversationType.Ideation);
        await repo.AddConversationTurnAsync(ideationConv.Id, StageTurnRole.User, "secret idea");

        var adHocConv = await repo.StartConversationAsync(task.Id, "adhoc", WorkflowStageKind.Agentic, 1, conversationType: ConversationType.AdHoc);
        await repo.AddConversationTurnAsync(adHocConv.Id, StageTurnRole.User, "ad hoc note");

        var results = await repo.GetStageConversationsWithTurnsAsync(task.Id);

        Assert.Single(results);
        Assert.Equal(stageConv.Id, results[0].Id);
        Assert.Equal(2, results[0].Turns.Count);
        Assert.Equal(0, results[0].Turns.First().TurnIndex);
        Assert.Equal(1, results[0].Turns.Last().TurnIndex);
    }
}
