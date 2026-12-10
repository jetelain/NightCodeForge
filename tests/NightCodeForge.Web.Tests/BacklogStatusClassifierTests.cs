using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class BacklogStatusClassifierTests
{
    [Fact]
    public void GetColumn_WhenOpenAndNotExecuted_ReturnsOpen_EvenWithCurrentStageId()
    {
        var task = new ForgeTask
        {
            Id = 4,
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false,
            CurrentStageId = "task-review"
        };

        var col = BacklogStatusClassifier.GetColumn(task);

        Assert.Equal(BacklogKanbanColumn.Open, col);
        Assert.True(BacklogStatusClassifier.IsOpenBacklog(task));
        Assert.False(BacklogStatusClassifier.IsInFlight(task));
    }

    [Fact]
    public void GetColumn_WhenOpenAndMatchesActiveTaskId_ReturnsInFlight()
    {
        var task = new ForgeTask
        {
            Id = 5,
            Status = TaskOverallStatus.Open,
            HasExecutionRun = false
        };

        var col = BacklogStatusClassifier.GetColumn(task, activeTaskId: 5);

        Assert.Equal(BacklogKanbanColumn.InFlight, col);
        Assert.True(BacklogStatusClassifier.IsInFlight(task, activeTaskId: 5));
        Assert.False(BacklogStatusClassifier.IsOpenBacklog(task, activeTaskId: 5));
    }

    [Fact]
    public void GetColumn_WhenOpenAndHasExecutionRun_ReturnsInFlight()
    {
        var task = new ForgeTask
        {
            Id = 4,
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            CurrentStageId = "task-review"
        };

        var col = BacklogStatusClassifier.GetColumn(task);

        Assert.Equal(BacklogKanbanColumn.InFlight, col);
        Assert.True(BacklogStatusClassifier.IsInFlight(task));
        Assert.False(BacklogStatusClassifier.IsOpenBacklog(task));
    }

    [Fact]
    public void GetColumn_WhenReviewedOrImplemented_ReturnsInFlight()
    {
        var reviewedTask = new ForgeTask { Id = 1, Status = TaskOverallStatus.Reviewed };
        var implementedTask = new ForgeTask { Id = 2, Status = TaskOverallStatus.Implemented };

        Assert.Equal(BacklogKanbanColumn.InFlight, BacklogStatusClassifier.GetColumn(reviewedTask));
        Assert.Equal(BacklogKanbanColumn.InFlight, BacklogStatusClassifier.GetColumn(implementedTask));
    }

    [Fact]
    public void GetColumn_WhenSuggested_ReturnsSuggested()
    {
        var task = new ForgeTask { Id = 3, Status = TaskOverallStatus.Suggested };

        Assert.Equal(BacklogKanbanColumn.Suggested, BacklogStatusClassifier.GetColumn(task));
    }

    [Fact]
    public void GetColumn_WhenReady_ReturnsReadyForReview()
    {
        var task = new ForgeTask { Id = 5, Status = TaskOverallStatus.Ready };

        Assert.Equal(BacklogKanbanColumn.ReadyForReview, BacklogStatusClassifier.GetColumn(task));
    }

    [Fact]
    public void GetColumn_WhenClosedOrRejectedOrFailedOrCancelled_ReturnsClosed()
    {
        var closed = new ForgeTask { Id = 6, Status = TaskOverallStatus.Closed };
        var rejected = new ForgeTask { Id = 7, Status = TaskOverallStatus.Rejected };
        var failed = new ForgeTask { Id = 8, Status = TaskOverallStatus.Failed };
        var cancelled = new ForgeTask { Id = 9, Status = TaskOverallStatus.Cancelled };

        Assert.Equal(BacklogKanbanColumn.Closed, BacklogStatusClassifier.GetColumn(closed));
        Assert.Equal(BacklogKanbanColumn.Closed, BacklogStatusClassifier.GetColumn(rejected));
        Assert.Equal(BacklogKanbanColumn.Closed, BacklogStatusClassifier.GetColumn(failed));
        Assert.Equal(BacklogKanbanColumn.Closed, BacklogStatusClassifier.GetColumn(cancelled));
        Assert.False(BacklogStatusClassifier.IsOpenBacklog(cancelled));
        Assert.False(BacklogStatusClassifier.IsInFlight(cancelled));
    }

    [Fact]
    public void GetColumn_ActiveOpenTask_IsInFlight()
    {
        var task = new ForgeTask { Id = 10, Status = TaskOverallStatus.Open };

        Assert.Equal(BacklogKanbanColumn.InFlight, BacklogStatusClassifier.GetColumn(task, activeTaskId: 10));
        Assert.Equal(BacklogKanbanColumn.Open, BacklogStatusClassifier.GetColumn(task, activeTaskId: 11));
    }

    [Theory]
    [InlineData(TaskOverallStatus.Closed, BacklogKanbanColumn.Closed)]
    [InlineData(TaskOverallStatus.Failed, BacklogKanbanColumn.Closed)]
    [InlineData(TaskOverallStatus.Ready, BacklogKanbanColumn.ReadyForReview)]
    [InlineData(TaskOverallStatus.Suggested, BacklogKanbanColumn.Suggested)]
    public void GetColumn_StaleActiveId_DoesNotOverrideTerminalOrReviewStates(TaskOverallStatus status, BacklogKanbanColumn expected)
    {
        var task = new ForgeTask { Id = 12, Status = status };

        Assert.Equal(expected, BacklogStatusClassifier.GetColumn(task, activeTaskId: 12));
    }

    [Fact]
    public void GetColumn_WhenMultipleTasksRunning_ClassifiesEachRunningTaskAsInFlight()
    {
        var taskA = new ForgeTask { Id = 10, Status = TaskOverallStatus.Open };
        var taskB = new ForgeTask { Id = 20, Status = TaskOverallStatus.Open };
        var taskC = new ForgeTask { Id = 30, Status = TaskOverallStatus.Open };

        var runningIds = new HashSet<int> { 10, 20 };

        Assert.Equal(BacklogKanbanColumn.InFlight, BacklogStatusClassifier.GetColumn(taskA, runningTaskIds: runningIds));
        Assert.Equal(BacklogKanbanColumn.InFlight, BacklogStatusClassifier.GetColumn(taskB, runningTaskIds: runningIds));
        Assert.Equal(BacklogKanbanColumn.Open, BacklogStatusClassifier.GetColumn(taskC, runningTaskIds: runningIds));

        Assert.True(BacklogStatusClassifier.IsInFlight(taskA, runningTaskIds: runningIds));
        Assert.True(BacklogStatusClassifier.IsInFlight(taskB, runningTaskIds: runningIds));
        Assert.False(BacklogStatusClassifier.IsInFlight(taskC, runningTaskIds: runningIds));

        Assert.False(BacklogStatusClassifier.IsOpenBacklog(taskA, runningTaskIds: runningIds));
        Assert.False(BacklogStatusClassifier.IsOpenBacklog(taskB, runningTaskIds: runningIds));
        Assert.True(BacklogStatusClassifier.IsOpenBacklog(taskC, runningTaskIds: runningIds));
    }

    [Theory]
    [InlineData(TaskOverallStatus.Closed)]
    [InlineData(TaskOverallStatus.Failed)]
    [InlineData(TaskOverallStatus.Rejected)]
    [InlineData(TaskOverallStatus.Cancelled)]
    [InlineData(TaskOverallStatus.Ready)]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Draft)]
    public void IsRunning_WhenTaskInTerminalReviewOrTriageState_ReturnsFalseEvenWithStaleRunningIds(TaskOverallStatus status)
    {
        var task = new ForgeTask { Id = 42, Status = status };
        var runningIds = new HashSet<int> { 42 };

        Assert.False(BacklogStatusClassifier.IsRunning(task, activeTaskId: 42));
        Assert.False(BacklogStatusClassifier.IsRunning(task, runningTaskIds: runningIds));
    }

    [Fact]
    public void IsRunning_WhenTaskIsWaitingForHuman_ReturnsFalseEvenWithRunningId()
    {
        var task = new ForgeTask { Id = 42, Status = TaskOverallStatus.Open, IsWaitingForHuman = true };

        Assert.False(BacklogStatusClassifier.IsRunning(task, activeTaskId: 42));
        Assert.False(BacklogStatusClassifier.IsRunning(task, runningTaskIds: new[] { 42 }));
    }

    [Fact]
    public void GetColumn_And_IsNonBacklog_WhenDraft_ExcludesFromBacklog()
    {
        var draftTask = new ForgeTask { Id = 99, Status = TaskOverallStatus.Draft };

        Assert.True(BacklogStatusClassifier.IsNonBacklog(draftTask));
        Assert.Equal(BacklogKanbanColumn.NonBacklog, BacklogStatusClassifier.GetColumn(draftTask));
        Assert.False(BacklogStatusClassifier.IsEligibleToRun(draftTask));
    }
}
