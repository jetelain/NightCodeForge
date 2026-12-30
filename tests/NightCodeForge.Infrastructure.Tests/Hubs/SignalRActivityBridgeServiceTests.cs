using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Hubs;
using NightCodeForge.Infrastructure.Telemetry;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Hubs;

public class SignalRActivityBridgeServiceTests
{
    private static SignalRActivityBridgeService CreateBridge(
        FakeHubContext fakeHubContext,
        IAgentActivityStreamer? streamer = null,
        IOperationsTelemetryService? telemetryService = null,
        IOperationsControlService? operationsControl = null)
    {
        var mockOps = new Mock<IOperationsControlService>();
        return new SignalRActivityBridgeService(
            streamer ?? new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
            fakeHubContext,
            telemetryService ?? new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance),
            operationsControl ?? mockOps.Object,
            SecretRedactor.CreatePatternOnly(),
            NullLogger<SignalRActivityBridgeService>.Instance);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_BacklogMutationNotice_BroadcastsBacklogMutationToAll()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "ideation-backlog-1",
            14,
            StandardStageIds.Ideation,
            AgentActivityKind.Notice,
            "Ideation agent edited task #14: description",
            DateTime.UtcNow,
            new Dictionary<string, object?> { [AgentActivityMetadataKeys.ToolName] = CanonicalToolNames.EditTask }));

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess",
            15,
            "impl",
            AgentActivityKind.Notice,
            "plain notice",
            DateTime.UtcNow));

        var mutation = Assert.Single(fakeHubContext.AllClient.BacklogMutations);
        Assert.Equal(14, mutation.TaskId);
        Assert.Equal(CanonicalToolNames.EditTask, mutation.ToolName);
    }

    private static AgentActivityEvent MemoryNotice(int taskId, string stageId, Dictionary<string, object?>? metadata = null) =>
        new(
            "sess",
            taskId,
            stageId,
            AgentActivityKind.Notice,
            "Ideation updated /workspace/memory/vision.md",
            DateTime.UtcNow,
            metadata ?? new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.ActionType] = AgentActivityMetadataKeys.ActionTypeMemoryUpdated,
                [AgentActivityMetadataKeys.WorkspaceId] = 3,
                [AgentActivityMetadataKeys.MemoryScope] = "Local",
                [AgentActivityMetadataKeys.MemoryRelativePath] = "/workspace/memory/vision.md",
                [AgentActivityMetadataKeys.MemoryChangeKind] = "Updated"
            });

    [Fact]
    public async Task DispatchActivityEventAsync_MemoryUpdatedNotice_BroadcastsToAllAndLogsAtInfoLevel()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        await bridge.DispatchActivityEventAsync(MemoryNotice(0, StandardStageIds.Ideation));

        var update = Assert.Single(fakeHubContext.AllClient.MemoryUpdates);
        Assert.Equal(3, update.WorkspaceId);
        Assert.Null(update.TaskId);
        Assert.Equal("Local", update.Scope);
        Assert.Equal("/workspace/memory/vision.md", update.RelativePath);
        Assert.Equal("Updated", update.ChangeKind);

        var log = Assert.Single(fakeHubContext.GetGroupClient("task-0")!.ExecutionLogs);
        Assert.Equal("Info", log.Level);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_MemoryUpdatedNoticeForTask_CarriesTaskId()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        await bridge.DispatchActivityEventAsync(MemoryNotice(42, "stage-2"));

        var update = Assert.Single(fakeHubContext.AllClient.MemoryUpdates);
        Assert.Equal(42, update.TaskId);
        Assert.Equal("stage-2", update.StageId);
        Assert.DoesNotContain(fakeHubContext.GetGroupClient("task-42")!.ExecutionLogs, l => l.Level == "Warning");
    }

    [Fact]
    public async Task DispatchActivityEventAsync_MemoryUpdatedNoticeWithoutMetadata_IsNotBroadcast()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        await bridge.DispatchActivityEventAsync(MemoryNotice(0, StandardStageIds.Ideation, new Dictionary<string, object?>
        {
            [AgentActivityMetadataKeys.ActionType] = AgentActivityMetadataKeys.ActionTypeMemoryUpdated
        }));

        Assert.Empty(fakeHubContext.AllClient.MemoryUpdates);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_TaskSuspendedNotice_ClearsActiveTaskAndBroadcastsTransitionAndBacklogMutation()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetryService = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetryService);

        telemetryService.RecordActiveTask(new ActiveTaskSummary(
            21,
            "Suspended Task",
            StandardStageIds.TaskReview,
            TaskPriority.High,
            DeterministicStageConstants.LlmInferenceQueue,
            DateTime.UtcNow,
            "Local GPU"));

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-susp-1",
            21,
            StandardStageIds.TaskReview,
            AgentActivityKind.Notice,
            $"{AgentActivityConstants.SuspendedAuditReasonPrefix} [1]",
            DateTime.UtcNow,
            new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.ActionType] = AgentActivityConstants.ActionTypeTaskSuspended,
                [AgentActivityMetadataKeys.StageKind] = WorkflowStageKind.Agentic.ToString()
            }));

        Assert.Null(telemetryService.GetActiveTask(21));
        Assert.Contains(fakeHubContext.AllClient.WorkerStatuses, ws =>
            ws.Status == WorkerStatusConstants.Idle &&
            ws.ActiveTaskId == null);

        var transition = Assert.Single(fakeHubContext.AllClient.StageTransitions);
        Assert.Equal(21, transition.TaskId);
        Assert.Equal(StandardStageIds.TaskReview, transition.StageId);
        Assert.Equal(WorkflowStageKind.Agentic.ToString(), transition.StageKind);
        Assert.Equal(AgentActivityConstants.StageStatusSuspended, transition.Status);

        var mutation = Assert.Single(fakeHubContext.AllClient.BacklogMutations);
        Assert.Equal(21, mutation.TaskId);
        Assert.Equal(AgentActivityConstants.ActionTypeTaskSuspended, mutation.ToolName);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_ThinkingDelta_RoutesToTaskGroupWithThinkingFlag()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var evt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 42,
            StageId: "impl",
            Kind: AgentActivityKind.ThinkingDelta,
            Content: "Let me check the diff...",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(evt);

        var groupClient = fakeHubContext.GetGroupClient("task-42");
        Assert.NotNull(groupClient);
        Assert.Single(groupClient.TokenDeltas);
        Assert.Equal(42, groupClient.TokenDeltas[0].TaskId);
        Assert.Equal("Let me check the diff...", groupClient.TokenDeltas[0].Token);
        Assert.True(groupClient.TokenDeltas[0].IsThinking);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_MessageDelta_RoutesToTaskGroup()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var evt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 42,
            StageId: "impl",
            Kind: AgentActivityKind.MessageDelta,
            Content: "Updated the file.",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(evt);

        var groupClient = fakeHubContext.GetGroupClient("task-42");
        Assert.NotNull(groupClient);
        Assert.Single(groupClient.TokenDeltas);
        Assert.Equal("Updated the file.", groupClient.TokenDeltas[0].Token);
        Assert.False(groupClient.TokenDeltas[0].IsThinking);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_ToolStartedAndCompleted_RoutesWithMetadata()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var startedEvt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 99,
            StageId: "impl",
            Kind: AgentActivityKind.ToolStarted,
            Content: "{\"path\":\"file.cs\"}",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?> { [AgentActivityMetadataKeys.ToolName] = "edit_file" });

        var completedEvt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 99,
            StageId: "impl",
            Kind: AgentActivityKind.ToolCompleted,
            Content: "Success",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.ToolName] = "edit_file",
                [AgentActivityMetadataKeys.DurationMs] = 142
            });

        await bridge.DispatchActivityEventAsync(startedEvt);
        await bridge.DispatchActivityEventAsync(completedEvt);

        var groupClient = fakeHubContext.GetGroupClient("task-99");
        Assert.NotNull(groupClient);
        Assert.Equal(2, groupClient.ToolExecutions.Count);

        var startCall = groupClient.ToolExecutions[0];
        Assert.Equal("edit_file", startCall.ToolName);
        Assert.Equal("Running", startCall.Status);
        Assert.Null(startCall.DurationMs);

        var endCall = groupClient.ToolExecutions[1];
        Assert.Equal("edit_file", endCall.ToolName);
        Assert.Equal("Completed", endCall.Status);
        Assert.Equal(142, endCall.DurationMs);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_StageTransitionsAndInterrupted_BroadcastsToAll()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var stageEvt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 7,
            StageId: "test-stage",
            Kind: AgentActivityKind.StageStarted,
            Content: "Stage starting",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?> { [AgentActivityMetadataKeys.StageKind] = "Deterministic" });

        var interruptedEvt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 7,
            StageId: "human-gate",
            Kind: AgentActivityKind.Interrupted,
            Content: "Need human approval",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(stageEvt);
        await bridge.DispatchActivityEventAsync(interruptedEvt);

        var allClient = fakeHubContext.AllClient;
        Assert.Equal(2, allClient.StageTransitions.Count);
        Assert.Equal("test-stage", allClient.StageTransitions[0].StageId);
        Assert.Equal("Deterministic", allClient.StageTransitions[0].StageKind);
        Assert.Equal("Running", allClient.StageTransitions[0].Status);
        Assert.Equal("human-gate", allClient.StageTransitions[1].StageId);
        Assert.Equal("WaitingForHuman", allClient.StageTransitions[1].Status);

        Assert.Equal(2, allClient.WorkerStatuses.Count);
        Assert.Equal("Running", allClient.WorkerStatuses[0].Status);
        Assert.Equal(7, allClient.WorkerStatuses[0].ActiveTaskId);
        Assert.Equal("WaitingForHuman", allClient.WorkerStatuses[1].Status);
        Assert.Equal(7, allClient.WorkerStatuses[1].ActiveTaskId);

        var groupClient = fakeHubContext.GetGroupClient("task-7");
        Assert.NotNull(groupClient);
        Assert.Single(groupClient.ToolExecutions);
        Assert.Equal(CanonicalToolNames.Ask, groupClient.ToolExecutions[0].ToolName);
        Assert.Equal(WorkerStatusConstants.WaitingForHuman, groupClient.ToolExecutions[0].Status);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_Interrupted_WhenOperationsPaused_BroadcastsInterruptedAndNoAskToolExecution()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var pauseEvt = new AgentActivityEvent(
            SessionId: "sess-2",
            TaskId: 15,
            StageId: "impl",
            Kind: AgentActivityKind.Interrupted,
            Content: "Operations paused (GPU VRAM reclaimed)",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(pauseEvt);

        var allClient = fakeHubContext.AllClient;
        Assert.Single(allClient.StageTransitions);
        Assert.Equal("impl", allClient.StageTransitions[0].StageId);
        Assert.Equal(StageExecutionStatus.Interrupted.ToString(), allClient.StageTransitions[0].Status);

        Assert.Single(allClient.WorkerStatuses);
        Assert.Equal(WorkerStatusConstants.Idle, allClient.WorkerStatuses[0].Status);

        var groupClient = fakeHubContext.GetGroupClient("task-15");
        Assert.Null(groupClient);
    }

    [Theory]
    [InlineData(TaskPriority.Critical, 1)]
    [InlineData("P2", 2)]
    [InlineData("High", 2)]
    [InlineData("Normal", 3)]
    [InlineData("P4", 4)]
    [InlineData("Lowest", 5)]
    [InlineData(null, 3)]
    public async Task DispatchActivityEventAsync_StageStarted_ParsesPriorityVariantsAccurately(object? inputPriority, int expectedPriority)
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var metadata = new Dictionary<string, object?>
        {
            [AgentActivityMetadataKeys.TaskTitle] = "Priority Test Task",
            [AgentActivityMetadataKeys.StageKind] = "Agentic",
            [AgentActivityMetadataKeys.QueueType] = "llm-inference"
        };
        if (inputPriority != null)
        {
            metadata[AgentActivityMetadataKeys.Priority] = inputPriority;
        }

        var evt = new AgentActivityEvent(
            SessionId: "sess-p",
            TaskId: 88,
            StageId: "impl",
            Kind: AgentActivityKind.StageStarted,
            Content: "Starting stage with priority",
            Timestamp: DateTime.UtcNow,
            Metadata: metadata);

        await bridge.DispatchActivityEventAsync(evt);

        var active = telemetry.GetActiveTask();
        Assert.NotNull(active);
        Assert.Equal(88, active.TaskId);
        Assert.Equal(expectedPriority, active.Priority);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_OptimizationAction_RoutesToTaskGroup()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var evt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 42,
            StageId: "impl",
            Kind: AgentActivityKind.OptimizationAction,
            Content: "ToolResultCompaction: compacted 3 tools",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.ActionType] = "ToolResultCompaction",
                [AgentActivityMetadataKeys.TokensSaved] = 1200
            });

        await bridge.DispatchActivityEventAsync(evt);

        var groupClient = fakeHubContext.GetGroupClient("task-42");
        Assert.NotNull(groupClient);
        Assert.Single(groupClient.OptimizationActions);
        Assert.Equal(42, groupClient.OptimizationActions[0].TaskId);
        Assert.Equal("impl", groupClient.OptimizationActions[0].StageId);
        Assert.Equal("ToolResultCompaction", groupClient.OptimizationActions[0].ActionType);
        Assert.Equal(1200, groupClient.OptimizationActions[0].TokensOrBytesSaved);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_ErrorEvent_RoutesExecutionLogToTaskGroup()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var now = DateTime.UtcNow;
        var errorEvt = new AgentActivityEvent(
            SessionId: "sess-1",
            TaskId: 55,
            StageId: "build",
            Kind: AgentActivityKind.Error,
            Content: "Compiler error CS0103",
            Timestamp: now);

        await bridge.DispatchActivityEventAsync(errorEvt);

        var groupClient = fakeHubContext.GetGroupClient("task-55");
        Assert.NotNull(groupClient);
        Assert.Single(groupClient.ExecutionLogs);
        Assert.Equal("Error", groupClient.ExecutionLogs[0].Level);
        Assert.Equal("Compiler error CS0103", groupClient.ExecutionLogs[0].Message);
    }

    [Fact]
    public async Task SignalRActivityBridgeService_RunsHostedExecutionLoop_AndProcessesStreamerEvents()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext, streamer: streamer);

        using var cts = new CancellationTokenSource();
        var bridgeTask = bridge.StartAsync(cts.Token);

        // Wait until bridge has subscribed to streamer
        for (int i = 0; i < 50 && streamer.ActiveSubscriptionsCount == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, streamer.ActiveSubscriptionsCount);

        // Broadcast through in-memory channel
        await streamer.BroadcastAsync(new AgentActivityEvent(
            SessionId: "session-abc",
            TaskId: 10,
            StageId: "impl",
            Kind: AgentActivityKind.MessageDelta,
            Content: "Streamed message through channel",
            Timestamp: DateTime.UtcNow));

        // Allow loop to process
        FakeOrchestratorHubClient? groupClient = null;
        for (int i = 0; i < 50; i++)
        {
            groupClient = fakeHubContext.GetGroupClient("task-10");
            if (groupClient?.TokenDeltas.Count > 0)
            {
                break;
            }
            await Task.Delay(20);
        }

        Assert.NotNull(groupClient);
        Assert.Single(groupClient.TokenDeltas);
        Assert.Equal("Streamed message through channel", groupClient.TokenDeltas[0].Token);

        await cts.CancelAsync();
        await bridge.StopAsync(CancellationToken.None);
        await bridgeTask;
    }

    [Fact]
    public async Task DispatchActivityEventAsync_StageStartedAndCompleted_RecordsAndClearsActiveTaskInTelemetry()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var startedEvt = new AgentActivityEvent(
            SessionId: "sess-telemetry",
            TaskId: 88,
            StageId: "stage-implementation",
            Kind: AgentActivityKind.StageStarted,
            Content: "Starting stage",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.StageKind] = "Agentic",
                [AgentActivityMetadataKeys.TaskTitle] = "Add In-Flight Telemetry",
                [AgentActivityMetadataKeys.Priority] = 2,
                [AgentActivityMetadataKeys.QueueType] = "llm-inference"
            });

        await bridge.DispatchActivityEventAsync(startedEvt);

        var active = telemetry.GetActiveTask();
        Assert.NotNull(active);
        Assert.Equal(88, active.TaskId);
        Assert.Equal("Add In-Flight Telemetry", active.TaskTitle);
        Assert.Equal("stage-implementation", active.CurrentStageId);
        Assert.Equal(2, active.Priority);
        Assert.Equal("llm-inference", active.QueueType);

        var intermediateCompletedEvt = new AgentActivityEvent(
            SessionId: "sess-telemetry",
            TaskId: 88,
            StageId: "stage-implementation",
            Kind: AgentActivityKind.StageCompleted,
            Content: "Stage complete",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(intermediateCompletedEvt);

        // Intermediate stage completion preserves active task in telemetry
        Assert.NotNull(telemetry.GetActiveTask());
        Assert.Equal(88, telemetry.GetActiveTask()!.TaskId);

        // Terminal stage completion clears active task and transitions worker to Idle
        var terminalCompletedEvt = new AgentActivityEvent(
            SessionId: "sess-telemetry",
            TaskId: 88,
            StageId: StandardStageIds.Merge,
            Kind: AgentActivityKind.StageCompleted,
            Content: "Task merged and completed",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(terminalCompletedEvt);

        Assert.Null(telemetry.GetActiveTask());
    }

    [Fact]
    public async Task DispatchActivityEventAsync_PostReviewVerificationCompleted_ClearsActiveTaskAndTransitionsToIdle()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var startedEvt = new AgentActivityEvent(
            SessionId: "sess-pvr",
            TaskId: 91,
            StageId: StandardStageIds.PostReviewVerification,
            Kind: AgentActivityKind.StageStarted,
            Content: "Starting post review verification",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.StageKind] = "Deterministic",
                [AgentActivityMetadataKeys.TaskTitle] = "Post-Review Task",
                [AgentActivityMetadataKeys.Priority] = 1,
                [AgentActivityMetadataKeys.QueueType] = "cpu-deterministic"
            });

        await bridge.DispatchActivityEventAsync(startedEvt);
        Assert.NotNull(telemetry.GetActiveTask());
        Assert.Equal(91, telemetry.GetActiveTask()!.TaskId);

        var completedEvt = new AgentActivityEvent(
            SessionId: "sess-pvr",
            TaskId: 91,
            StageId: StandardStageIds.PostReviewVerification,
            Kind: AgentActivityKind.StageCompleted,
            Content: "Post-review verification succeeded",
            Timestamp: DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(completedEvt);

        Assert.Null(telemetry.GetActiveTask());
        Assert.Contains(fakeHubContext.AllClient.WorkerStatuses, ws => ws.Status == WorkerStatusConstants.Idle && ws.ActiveTaskId == null);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_SecondStageOfSameTask_PreservesStartedAt()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var firstStart = DateTime.UtcNow.AddMinutes(-10);
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 7, "stage-a", AgentActivityKind.StageStarted, "go", firstStart));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 7, "stage-b", AgentActivityKind.StageStarted, "go", DateTime.UtcNow));

        var active = telemetry.GetActiveTask();
        Assert.NotNull(active);
        Assert.Equal("stage-b", active.CurrentStageId);
        Assert.Equal(firstStart, active.StartedAt);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_ErrorAndInterrupted_ClearActiveTask()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 8, "stage-a", AgentActivityKind.StageStarted, "go", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 8, "stage-a", AgentActivityKind.Error, "boom", DateTime.UtcNow));
        Assert.Null(telemetry.GetActiveTask());

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 9, "stage-a", AgentActivityKind.StageStarted, "go", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s", 9, "stage-a", AgentActivityKind.Interrupted, "ask", DateTime.UtcNow));
        Assert.Null(telemetry.GetActiveTask());
    }

    [Fact]
    public async Task DispatchActivityEventAsync_MergeCompleted_WhenOtherTaskActiveInTelemetry_BroadcastsRunningForOtherTask()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        // Task 8 is actively running in telemetry
        telemetry.RecordActiveTask(new ActiveTaskSummary(8, "Task 8", "impl", 3, "default", DateTime.UtcNow, "Local GPU"));

        // Task 10 merge completes
        var mergeEvt = new AgentActivityEvent(
            "sess-1",
            10,
            StandardStageIds.Merge,
            AgentActivityKind.StageCompleted,
            "Task 10 merged",
            DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(mergeEvt);

        Assert.NotNull(telemetry.GetActiveTask());
        Assert.Equal(8, telemetry.GetActiveTask()!.TaskId);

        var lastStatus = fakeHubContext.AllClient.WorkerStatuses.LastOrDefault();
        Assert.Equal(WorkerStatusConstants.Running, lastStatus.Status);
        Assert.Equal(8, lastStatus.ActiveTaskId);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_InterruptedAndError_WhenOtherAutonomousTaskRemainsActive_BroadcastsRunningForRemainingTask()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var t0 = DateTime.UtcNow;
        telemetry.RecordActiveTask(new ActiveTaskSummary(11, "Task 11", "impl", 2, "llm-implementation", t0, "Local GPU"));
        telemetry.RecordActiveTask(new ActiveTaskSummary(12, "Task 12", "task-review", 2, "llm-task-review", t0.AddSeconds(5), "Local GPU"));
        telemetry.RecordActiveTask(new ActiveTaskSummary(13, "Task 13", "code-review-fix", 1, "llm-code-review", t0.AddSeconds(10), "Local GPU"));

        // Task 12 interrupts with ask while Task 11 and Task 13 remain running
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-12",
            12,
            "task-review",
            AgentActivityKind.Interrupted,
            "Need clarification",
            DateTime.UtcNow));

        Assert.Equal(new[] { 11, 13 }, telemetry.GetActiveTasks().Select(t => t.TaskId));
        var statusAfterInterrupt = fakeHubContext.AllClient.WorkerStatuses.Last();
        Assert.Equal(WorkerStatusConstants.Running, statusAfterInterrupt.Status);
        Assert.Equal(13, statusAfterInterrupt.ActiveTaskId);

        // Task 13 errors while Task 11 remains running
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-13",
            13,
            "code-review-fix",
            AgentActivityKind.Error,
            "Failed gate",
            DateTime.UtcNow));

        Assert.Equal(new[] { 11 }, telemetry.GetActiveTasks().Select(t => t.TaskId));
        var statusAfterError = fakeHubContext.AllClient.WorkerStatuses.Last();
        Assert.Equal(WorkerStatusConstants.Running, statusAfterError.Status);
        Assert.Equal(11, statusAfterError.ActiveTaskId);
    }

    [Fact]
    public async Task HandleOperationsStateChanged_WhenTriggered_BroadcastsReceiveOperationsStatusChanged()
    {
        var fakeHubContext = new FakeHubContext();
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Evicted);
        opsMock.SetupGet(o => o.LastReclaimError).Returns((string?)null);

        var bridge = CreateBridge(fakeHubContext, operationsControl: opsMock.Object);

        opsMock.Raise(o => o.OnOperationsStateChanged += null, true);

        await Task.Yield();

        var allClient = fakeHubContext.AllClient;
        Assert.Single(allClient.OperationsStatusChanges);
        Assert.True(allClient.OperationsStatusChanges[0].IsPaused);
        Assert.Equal("Evicted", allClient.OperationsStatusChanges[0].ReclaimStatus);
        Assert.Null(allClient.OperationsStatusChanges[0].LastReclaimError);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_WhenTaskInFlight_IdeationStageEvents_DoNotClobberActiveTaskOrBroadcastWorkerStatus()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var task42 = new ActiveTaskSummary(42, "Refactor Parser", "stage-implementation", 1, "default", DateTime.UtcNow.AddMinutes(-5), "Local GPU");
        telemetry.RecordActiveTask(task42);

        var ideationStart = new AgentActivityEvent(
            "ideation-sess-1",
            0,
            StandardStageIds.Ideation,
            AgentActivityKind.StageStarted,
            "Starting ideation discovery",
            DateTime.UtcNow);

        var ideationInterrupted = new AgentActivityEvent(
            "ideation-sess-1",
            0,
            StandardStageIds.Ideation,
            AgentActivityKind.Interrupted,
            "Question for user",
            DateTime.UtcNow);

        var ideationCompleted = new AgentActivityEvent(
            "ideation-sess-1",
            0,
            StandardStageIds.Ideation,
            AgentActivityKind.StageCompleted,
            "Ideation complete",
            DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(ideationStart);
        await bridge.DispatchActivityEventAsync(ideationInterrupted);
        await bridge.DispatchActivityEventAsync(ideationCompleted);

        var currentActive = telemetry.GetActiveTask();
        Assert.NotNull(currentActive);
        Assert.Equal(42, currentActive.TaskId);
        Assert.Equal("Refactor Parser", currentActive.TaskTitle);

        Assert.DoesNotContain(fakeHubContext.AllClient.WorkerStatuses, ws => ws.ActiveTaskId == 0);
        Assert.DoesNotContain(fakeHubContext.AllClient.StageTransitions, st => st.TaskId == 0);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_WhenIdle_IdeationStageEvents_DoNotCreateActiveTask()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        var ideationStart = new AgentActivityEvent(
            "ideation-sess-1",
            0,
            StandardStageIds.Ideation,
            AgentActivityKind.StageStarted,
            "Starting ideation discovery",
            DateTime.UtcNow);

        await bridge.DispatchActivityEventAsync(ideationStart);

        Assert.Null(telemetry.GetActiveTask());
        Assert.DoesNotContain(fakeHubContext.AllClient.WorkerStatuses, ws => ws.ActiveTaskId == 0);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_StageStarted_PreservesAntigravityAcpHardwareTargetUntilCrucibleOrDeterministic()
    {
        var fakeHubContext = new FakeHubContext();
        var telemetry = new OperationsTelemetryService(fakeHubContext, NullLogger<OperationsTelemetryService>.Instance);
        var bridge = CreateBridge(fakeHubContext, telemetryService: telemetry);

        // 1. Orchestrator StageStarted with HarnessId = acp -> Antigravity ACP
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-acp-1",
            88,
            StandardStageIds.Implementation,
            AgentActivityKind.StageStarted,
            "Starting implementation on ACP",
            DateTime.UtcNow,
            new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.StageKind] = "Agentic",
                [AgentActivityMetadataKeys.HarnessId] = StandardHarnessIds.Acp
            }));

        Assert.Equal(SignalRActivityBridgeService.AntigravityAcpHardwareTarget, telemetry.GetActiveTask(88)?.HardwareTarget);
        Assert.Equal(SignalRActivityBridgeService.AntigravityAcpHardwareTarget, fakeHubContext.AllClient.WorkerStatuses[^1].HardwareTarget);

        // 2. Secondary StageStarted for same task without HarnessId metadata -> preserves Antigravity ACP
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-acp-1",
            88,
            StandardStageIds.Implementation,
            AgentActivityKind.StageStarted,
            "Harness started",
            DateTime.UtcNow));

        Assert.Equal(SignalRActivityBridgeService.AntigravityAcpHardwareTarget, telemetry.GetActiveTask(88)?.HardwareTarget);
        Assert.Equal(SignalRActivityBridgeService.AntigravityAcpHardwareTarget, fakeHubContext.AllClient.WorkerStatuses[^1].HardwareTarget);

        // 3. Explicit Crucible stage -> switches to Local GPU
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-crucible-2",
            88,
            StandardStageIds.CodeReviewAndFix,
            AgentActivityKind.StageStarted,
            "Starting Crucible review",
            DateTime.UtcNow,
            new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.StageKind] = "Agentic",
                [AgentActivityMetadataKeys.HarnessId] = StandardHarnessIds.Crucible
            }));

        Assert.Equal(SignalRActivityBridgeService.LocalGpuHardwareTarget, telemetry.GetActiveTask(88)?.HardwareTarget);
        Assert.Equal(SignalRActivityBridgeService.LocalGpuHardwareTarget, fakeHubContext.AllClient.WorkerStatuses[^1].HardwareTarget);

        // 4. Deterministic stage -> Deterministic CPU
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "sess-det-3",
            88,
            StandardStageIds.PostImplementationGates,
            AgentActivityKind.StageStarted,
            "Running build",
            DateTime.UtcNow,
            new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.StageKind] = "Deterministic"
            }));

        Assert.Equal(SignalRActivityBridgeService.DeterministicCpuHardwareTarget, telemetry.GetActiveTask(88)?.HardwareTarget);
    }

    [Fact]
    public async Task DispatchActivityEventAsync_DeterministicGateResult_RoutesToTaskGroup()
    {
        var fakeHubContext = new FakeHubContext();
        var bridge = CreateBridge(fakeHubContext);

        var evt = new AgentActivityEvent(
            SessionId: "sess-sast",
            TaskId: 64,
            StageId: StandardStageIds.PostImplementationGates,
            Kind: AgentActivityKind.DeterministicGateResult,
            Content: "1 blocking, 2 advisory across 3 file(s)",
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.GateName] = SecurityConstants.SastGateName,
                [AgentActivityMetadataKeys.GatePassed] = false,
                [AgentActivityMetadataKeys.MetricsSummary] = "1 blocking, 2 advisory across 3 file(s)"
            });

        await bridge.DispatchActivityEventAsync(evt);

        var groupClient = fakeHubContext.GetGroupClient("task-64");
        Assert.NotNull(groupClient);
        var gateResult = Assert.Single(groupClient.GateResults);
        Assert.Equal(64, gateResult.TaskId);
        Assert.Equal("sast", gateResult.GateName);
        Assert.False(gateResult.Passed);
        Assert.Equal("1 blocking, 2 advisory across 3 file(s)", gateResult.MetricsSummary);
    }

    private class FakeHubContext : IHubContext<OrchestratorHub, IOrchestratorHubClient>
    {
        private readonly FakeHubClients _clients = new();

        public IHubClients<IOrchestratorHubClient> Clients => _clients;
        public IGroupManager Groups => throw new NotImplementedException();

        public FakeOrchestratorHubClient AllClient => _clients.AllRecorded;
        public FakeOrchestratorHubClient? GetGroupClient(string groupName) =>
            _clients.GroupClients.TryGetValue(groupName, out var client) ? client : null;
    }

    private class FakeHubClients : IHubClients<IOrchestratorHubClient>
    {
        public FakeOrchestratorHubClient AllRecorded { get; } = new();
        public Dictionary<string, FakeOrchestratorHubClient> GroupClients { get; } = new();

        public IOrchestratorHubClient All => AllRecorded;

        public IOrchestratorHubClient Group(string groupName)
        {
            if (!GroupClients.TryGetValue(groupName, out var client))
            {
                client = new FakeOrchestratorHubClient();
                GroupClients[groupName] = client;
            }
            return client;
        }

        public IOrchestratorHubClient Client(string connectionId) => throw new NotImplementedException();
        public IOrchestratorHubClient User(string userId) => throw new NotImplementedException();
        public IOrchestratorHubClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
        public IOrchestratorHubClient Clients(IReadOnlyList<string> connectionIds) => throw new NotImplementedException();
        public IOrchestratorHubClient Groups(IReadOnlyList<string> groupNames) => throw new NotImplementedException();
        public IOrchestratorHubClient Users(IReadOnlyList<string> userIds) => throw new NotImplementedException();
        public IOrchestratorHubClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    }

    private class FakeOrchestratorHubClient : IOrchestratorHubClient
    {
        public List<(int TaskId, string Token, bool IsThinking)> TokenDeltas { get; } = new();
        public List<(int TaskId, string ToolName, string Arguments, string Status, int? DurationMs)> ToolExecutions { get; } = new();
        public List<(int TaskId, string Operation, string Message)> GitProgress { get; } = new();
        public List<(string Status, int? ActiveTaskId, string? StageId, string HardwareTarget)> WorkerStatuses { get; } = new();
        public List<(int TaskId, string StageId, string StageKind, string Status)> StageTransitions { get; } = new();
        public List<(int TaskId, string GateName, bool Passed, string MetricsSummary)> GateResults { get; } = new();
        public List<(int TaskId, string BranchName)> HostDirtyAlerts { get; } = new();
        public List<(int TaskId, string StageId, string Level, string Message, DateTime Timestamp)> ExecutionLogs { get; } = new();
        public List<(int TaskId, string StageId, string ActionType, string Description, int TokensOrBytesSaved, DateTime Timestamp)> OptimizationActions { get; } = new();

        public Task ReceiveOptimizationAction(int taskId, string stageId, string actionType, string description, int tokensOrBytesSaved, DateTime timestamp)
        {
            OptimizationActions.Add((taskId, stageId, actionType, description, tokensOrBytesSaved, timestamp));
            return Task.CompletedTask;
        }

        public Task ReceiveTokenDelta(int taskId, string token, bool isThinking)
        {
            TokenDeltas.Add((taskId, token, isThinking));
            return Task.CompletedTask;
        }

        public Task ReceiveToolExecution(int taskId, string toolName, string arguments, string status, int? durationMs)
        {
            ToolExecutions.Add((taskId, toolName, arguments, status, durationMs));
            return Task.CompletedTask;
        }

        public Task ReceiveGitProgress(int taskId, string operation, string message)
        {
            GitProgress.Add((taskId, operation, message));
            return Task.CompletedTask;
        }

        public Task ReceiveWorkerStatus(string status, int? activeTaskId, string? stageId, string hardwareTarget)
        {
            WorkerStatuses.Add((status, activeTaskId, stageId, hardwareTarget));
            return Task.CompletedTask;
        }

        public Task ReceiveStageTransition(int taskId, string stageId, string stageKind, string status)
        {
            StageTransitions.Add((taskId, stageId, stageKind, status));
            return Task.CompletedTask;
        }

        public Task ReceiveDeterministicGateResult(int taskId, string gateName, bool passed, string metricsSummary)
        {
            GateResults.Add((taskId, gateName, passed, metricsSummary));
            return Task.CompletedTask;
        }

        public Task ReceiveHostDirtyAlert(int taskId, string branchName)
        {
            HostDirtyAlerts.Add((taskId, branchName));
            return Task.CompletedTask;
        }

        public Task ReceiveExecutionLog(int taskId, string stageId, string level, string message, DateTime timestamp)
        {
            ExecutionLogs.Add((taskId, stageId, level, message, timestamp));
            return Task.CompletedTask;
        }

        public List<(int TaskId, string ToolName, string Message)> BacklogMutations { get; } = new();

        public List<(int WorkspaceId, int? TaskId, string StageId, string Scope, string RelativePath, string ChangeKind, string Summary)> MemoryUpdates { get; } = new();

        public Task ReceiveMemoryUpdated(int workspaceId, int? taskId, string stageId, string memoryScope, string relativePath, string changeKind, string summary)
        {
            MemoryUpdates.Add((workspaceId, taskId, stageId, memoryScope, relativePath, changeKind, summary));
            return Task.CompletedTask;
        }

        public Task ReceiveBacklogMutation(int taskId, string toolName, string message)
        {
            BacklogMutations.Add((taskId, toolName, message));
            return Task.CompletedTask;
        }

        public Task ReceiveLlmCallStarted(NightCodeForge.Core.Workflow.LlmCallRecord call) => Task.CompletedTask;
        public Task ReceiveLlmCallProgress(string callId, int completionTokens, double durationMs, double tokensPerSecond, int reasoningTokens) => Task.CompletedTask;
        public Task ReceiveLlmCallCompleted(NightCodeForge.Core.Workflow.LlmCallRecord call) => Task.CompletedTask;
        public Task ReceiveShellCommandStarted(NightCodeForge.Core.Workflow.ShellCommandRecord command) => Task.CompletedTask;
        public Task ReceiveShellCommandOutput(string commandId, string outputChunk, bool isError) => Task.CompletedTask;
        public Task ReceiveShellCommandCompleted(NightCodeForge.Core.Workflow.ShellCommandRecord command) => Task.CompletedTask;
        public List<(bool IsPaused, string? ReclaimStatus, string? LastReclaimError)> OperationsStatusChanges { get; } = new();
        public List<NightCodeForge.Core.Workflow.ActiveTaskSummary?> ActiveTasks { get; } = new();
        public List<(int PendingQuestionCount, int PendingReviewCount)> PendingCounts { get; } = new();

        public List<NightCodeForge.Core.Security.EgressBlockedEvent> EgressBlockedEvents { get; } = new();

        public Task ReceiveEgressBlocked(NightCodeForge.Core.Security.EgressBlockedEvent blockedEvent)
        {
            EgressBlockedEvents.Add(blockedEvent);
            return Task.CompletedTask;
        }

        public Task ReceivePendingCounts(int pendingQuestionCount, int pendingReviewCount)
        {
            PendingCounts.Add((pendingQuestionCount, pendingReviewCount));
            return Task.CompletedTask;
        }

        public Task ReceiveActiveTask(NightCodeForge.Core.Workflow.ActiveTaskSummary? activeTask)
        {
            ActiveTasks.Add(activeTask);
            return Task.CompletedTask;
        }

        public Task ReceiveOperationsStatusChanged(bool isPaused, string? reclaimStatus, string? lastReclaimError)
        {
            OperationsStatusChanges.Add((isPaused, reclaimStatus, lastReclaimError));
            return Task.CompletedTask;
        }
    }
}
