using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class EpicPresentationAndLayoutTests
{
    [Fact]
    public void EpicProgress_ExcludesRejectedAndCancelledFromDenominator()
    {
        var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Auth Revamp", Status = TaskOverallStatus.Open };
        var children = new List<ForgeTask>
        {
            new() { Id = 101, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Closed },
            new() { Id = 102, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Ready },
            new() { Id = 103, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Implemented },
            new() { Id = 104, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Open },
            new() { Id = 105, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Suggested },
            new() { Id = 106, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Rejected },
            new() { Id = 107, WorkspaceId = 1, ParentTaskId = 100, Status = TaskOverallStatus.Cancelled }
        };

        var all = children.Append(epic).ToList();
        var progress = EpicPresentationHelper.ComputeChildProgress(children, all);

        Assert.Equal(5, progress.TotalActive);
        Assert.Equal(1, progress.Closed);
        Assert.Equal(1, progress.Ready);
        Assert.Equal(1, progress.InFlight);
        Assert.Equal(1, progress.Open);
        Assert.Equal(1, progress.Suggested);
        Assert.Equal(2, progress.ExcludedTerminal);
        Assert.Equal(20.0, progress.Percent(progress.Closed));
        Assert.Equal("width: 20%;", progress.FormatWidthStyle(progress.Closed));
    }

    [Fact]
    public void EpicOverviewItem_DerivesAllLifecycleStatesAndParsesRounds()
    {
        // Maturing (Suggested Epic)
        var maturingEpic = new ForgeTask { Id = 1, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Suggested };
        Assert.Equal(EpicLifecycleState.Maturing, EpicPresentationHelper.BuildEpicOverviewItem(maturingEpic, [maturingEpic]).LifecycleState);

        // Maturing (Open Epic with only Suggested children)
        var openMaturing = new ForgeTask { Id = 2, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open };
        var suggestedChild = new ForgeTask { Id = 21, WorkspaceId = 1, ParentTaskId = 2, Status = TaskOverallStatus.Suggested };
        Assert.Equal(EpicLifecycleState.Maturing, EpicPresentationHelper.BuildEpicOverviewItem(openMaturing, [openMaturing, suggestedChild]).LifecycleState);

        // InDelivery (x/y Closed)
        var delivering = new ForgeTask { Id = 3, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open };
        var d1 = new ForgeTask { Id = 31, WorkspaceId = 1, ParentTaskId = 3, Status = TaskOverallStatus.Closed };
        var d2 = new ForgeTask { Id = 32, WorkspaceId = 1, ParentTaskId = 3, Status = TaskOverallStatus.Open };
        var deliveringItem = EpicPresentationHelper.BuildEpicOverviewItem(delivering, [delivering, d1, d2]);
        Assert.Equal(EpicLifecycleState.InDelivery, deliveringItem.LifecycleState);
        Assert.Contains("1/2 Closed", deliveringItem.LifecycleLabel);

        // Verifying (Epic actively running)
        var verifyingItem = EpicPresentationHelper.BuildEpicOverviewItem(delivering, [delivering, d1, d2], activeTaskId: 3);
        Assert.Equal(EpicLifecycleState.Verifying, verifyingItem.LifecycleState);

        // GapsFound (round record with GapsFound verdict)
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.EpicVerificationRound, 2);
        bag.Set(PipelineDataBagKeys.EpicVerificationRounds, new List<EpicVerificationRoundRecord>
        {
            new(1, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), "epic-verify", "qwen3", true, 10, 10, 0, "ok", EpicVerificationVerdict.GapsFound, "Missing edge-case test", [42])
        });
        var gapsEpic = new ForgeTask { Id = 4, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Open, PipelineDataJson = bag.ToJson() };
        var followUp = new ForgeTask { Id = 42, WorkspaceId = 1, ParentTaskId = 4, Status = TaskOverallStatus.Suggested };
        var gapsItem = EpicPresentationHelper.BuildEpicOverviewItem(gapsEpic, [gapsEpic, followUp]);
        Assert.Equal(EpicLifecycleState.GapsFound, gapsItem.LifecycleState);
        Assert.Single(gapsItem.VerificationRounds);
        Assert.Equal(2, gapsItem.CurrentRoundNumber);
        Assert.Contains("Round 1", gapsItem.LifecycleLabel);

        // ReadyForSignOff
        var readyEpic = new ForgeTask { Id = 5, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Ready };
        var readyItem = EpicPresentationHelper.BuildEpicOverviewItem(readyEpic, [readyEpic]);
        Assert.Equal(EpicLifecycleState.ReadyForSignOff, readyItem.LifecycleState);
        Assert.Equal("Ready for Sign-Off", readyItem.LifecycleLabel);

        // Closed
        var closedEpic = new ForgeTask { Id = 6, WorkspaceId = 1, Kind = TaskKind.Epic, Status = TaskOverallStatus.Closed };
        Assert.Equal(EpicLifecycleState.Closed, EpicPresentationHelper.BuildEpicOverviewItem(closedEpic, [closedEpic]).LifecycleState);
    }

    [Fact]
    public void KanbanFilteringAndSwimlanes_ExcludeEpicsAndGroupByParent()
    {
        var epic1 = new ForgeTask { Id = 10, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Epic A", Priority = 1 };
        var epic2 = new ForgeTask { Id = 20, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Epic B", Priority = 2 };
        var c1 = new ForgeTask { Id = 11, WorkspaceId = 1, ParentTaskId = 10, Title = "Child 1" };
        var c2 = new ForgeTask { Id = 21, WorkspaceId = 1, ParentTaskId = 20, Title = "Child 2" };
        var standalone = new ForgeTask { Id = 30, WorkspaceId = 1, Title = "Standalone" };
        var all = new List<ForgeTask> { epic1, epic2, c1, c2, standalone };

        var allWork = EpicPresentationHelper.FilterTasksForKanban(all, EpicScopeMode.AllWork, null);
        Assert.DoesNotContain(allWork, t => t.Kind == TaskKind.Epic);
        Assert.Equal(3, allWork.Count);

        var standaloneOnly = EpicPresentationHelper.FilterTasksForKanban(all, EpicScopeMode.Standalone, null);
        Assert.Single(standaloneOnly);
        Assert.Equal(30, standaloneOnly[0].Id);

        var scoped = EpicPresentationHelper.FilterTasksForKanban(all, EpicScopeMode.SpecificEpic, 10);
        Assert.Single(scoped);
        Assert.Equal(11, scoped[0].Id);

        var swimlanes = EpicPresentationHelper.GroupTasksByEpicSwimlanes(allWork, all);
        Assert.Equal(3, swimlanes.Count);
        Assert.Equal(10, swimlanes[0].EpicId);
        Assert.Equal(20, swimlanes[1].EpicId);
        Assert.True(swimlanes[2].IsStandalone);
    }

    [Fact]
    public void WorkspaceUrlHelper_ParsesEpicRoutesAndSwitchesWorkspace()
    {
        Assert.True(WorkspaceUrlHelper.TryExtractEpicRoute("/epics/42", out var id1));
        Assert.Equal(42, id1);

        Assert.True(WorkspaceUrlHelper.TryExtractEpicRoute("/w/7/epics/99?view=dag", out var id2));
        Assert.Equal(99, id2);

        Assert.False(WorkspaceUrlHelper.TryExtractEpicRoute("/tasks/99", out _));
        Assert.Equal("/w/5/backlog", WorkspaceUrlHelper.GetTargetUrlForWorkspaceSwitch("/w/2/epics/99", 5));
        Assert.Equal("Epics", WorkspaceUrlHelper.GetSectionDisplayName("/w/2/epics/99"));
    }

    [Fact]
    public void DagLayoutEngine_ComputeEpicScopedLayout_RendersGhostNodesSinkAndCultureInvariantCoordinates()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            var epic = new ForgeTask { Id = 100, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Payments", Status = TaskOverallStatus.Open };
            var externalPrereq = new ForgeTask { Id = 50, WorkspaceId = 1, ParentTaskId = 90, Title = "External Auth", Status = TaskOverallStatus.Open };
            var childA = new ForgeTask { Id = 101, WorkspaceId = 1, ParentTaskId = 100, Title = "Ledger", Status = TaskOverallStatus.Closed };
            var childB = new ForgeTask { Id = 102, WorkspaceId = 1, ParentTaskId = 100, Title = "Checkout", Status = TaskOverallStatus.Open };
            var childC = new ForgeTask { Id = 103, WorkspaceId = 1, ParentTaskId = 100, Title = "Receipts", Status = TaskOverallStatus.Open };

            var allTasks = new List<ForgeTask> { epic, externalPrereq, childA, childB, childC };
            var deps = new List<(int TaskId, int DependsOnTaskId)>
            {
                (101, 50),  // external prerequisite ghost -> childA
                (102, 101), // intra-epic: childA -> childB
                // Deliberate cycle between 102 and 103 should not infinite-loop
                (103, 102),
                (102, 103)
            };

            var engine = new DagLayoutEngine();
            var layout = engine.ComputeEpicScopedLayout(epic, [childA, childB, childC], deps, allTasks);

            var ghost = Assert.Single(layout.Nodes, n => n.NodeKind == DagNodeKind.ExternalPrerequisiteGhost);
            Assert.Equal(50, ghost.Task.Id);
            Assert.Equal(90, ghost.ExternalParentEpicId);
            Assert.Equal(-1, ghost.Rank);

            var sink = Assert.Single(layout.Nodes, n => n.NodeKind == DagNodeKind.EpicVerificationSink);
            Assert.Equal(100, sink.Task.Id);
            Assert.Contains("Blocked on", sink.SinkStateLabel);

            Assert.Contains(layout.Edges, e => e.EdgeKind == DagEdgeKind.ExternalPrerequisite && e.SourceTaskId == 50 && e.TargetTaskId == 101);
            // Minor #1: even with cyclic children (102 <-> 103), sink must still receive convergence edge(s) from highest-rank child node(s).
            Assert.Contains(layout.Edges, e => e.EdgeKind == DagEdgeKind.EpicConvergence && e.TargetTaskId == 100);
            // Culture invariance: fr-FR uses commas for decimals; SVG viewBox/path must not contain unexpected decimal commas.
            Assert.DoesNotMatch(@"\d,\d", layout.ViewBox);
            Assert.DoesNotMatch(@"\d,\d", sink.Transform);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void DagLayoutEngine_ComputeEpicScopedLayout_ConnectsAllLeafChildrenToSink()
    {
        var epic = new ForgeTask { Id = 200, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Search", Status = TaskOverallStatus.Ready };
        var c1 = new ForgeTask { Id = 201, WorkspaceId = 1, ParentTaskId = 200, Title = "Indexer", Status = TaskOverallStatus.Closed };
        var c2 = new ForgeTask { Id = 202, WorkspaceId = 1, ParentTaskId = 200, Title = "Ranker", Status = TaskOverallStatus.Closed };
        var c3 = new ForgeTask { Id = 203, WorkspaceId = 1, ParentTaskId = 200, Title = "Query API", Status = TaskOverallStatus.Closed };

        var deps = new List<(int TaskId, int DependsOnTaskId)>
        {
            (202, 201) // c1 -> c2; leaves are c2 and c3
        };

        var layout = new DagLayoutEngine().ComputeEpicScopedLayout(epic, [c1, c2, c3], deps, [epic, c1, c2, c3]);

        var convergenceEdges = layout.Edges.Where(e => e.EdgeKind == DagEdgeKind.EpicConvergence).ToList();
        Assert.Equal(2, convergenceEdges.Count);
        Assert.Contains(convergenceEdges, e => e.SourceTaskId == 202 && e.TargetTaskId == 200);
        Assert.Contains(convergenceEdges, e => e.SourceTaskId == 203 && e.TargetTaskId == 200);
        Assert.DoesNotContain(convergenceEdges, e => e.SourceTaskId == 201);

        var sink = Assert.Single(layout.Nodes, n => n.NodeKind == DagNodeKind.EpicVerificationSink);
        Assert.Contains("Ready for Sign-Off", sink.SinkStateLabel);
    }

    [Fact]
    public void TaskWorkflowAndInspectorHelpers_EnforceEpicRules()
    {
        var standardWf = new WorkflowDefinition { Id = 1, Code = StandardWorkflowDefinitions.Standard3AgentCode, ExecutionMode = WorkflowExecutionMode.BranchAndMerge, IsDefault = true };
        var docsWf = new WorkflowDefinition { Id = 2, Code = StandardWorkflowDefinitions.DocsAndSkillsCode, ExecutionMode = WorkflowExecutionMode.BranchAndMerge };
        var epicWf = new WorkflowDefinition { Id = 3, Code = StandardWorkflowDefinitions.EpicVerificationCode, ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch };
        var all = new[] { standardWf, docsWf, epicWf };

        Assert.Equal("badge-purple", TaskWorkflowPresentationHelper.GetBadgeCssClass(epicWf));
        Assert.Equal("badge-info", TaskWorkflowPresentationHelper.GetBadgeCssClass(docsWf));
        Assert.Equal([1, 2], TaskWorkflowPresentationHelper.FilterCompatibleWorkflows(all, TaskKind.Task).Select(w => w.Id));
        Assert.Equal([3], TaskWorkflowPresentationHelper.FilterCompatibleWorkflows(all, TaskKind.Epic).Select(w => w.Id));

        var epic = new ForgeTask { Id = 99, Kind = TaskKind.Epic, Status = TaskOverallStatus.Ready };
        Assert.True(TaskInspectorPresentationHelper.IsEpic(epic));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowGitDiffTab(epic));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowBranchAndMergeMetadata(epic));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(epic));
    }

    [Fact]
    public async Task TaskCreationUiService_DefaultsEpicWorkflow_AndValidatesParentHierarchy()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var wfRepo = new InMemoryWorkflowRepository();
        var prService = Mock.Of<IGitHubPullRequestDeliveryService>();
        var queue = new Mock<ITaskJobQueue>();

        var ws = await wsRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = "C:\\nonexistent" });
        var standardWf = await wfRepo.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.Standard3AgentCode, Name = "Std", ExecutionMode = WorkflowExecutionMode.BranchAndMerge, IsDefault = true });
        var epicWf = await wfRepo.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.EpicVerificationCode, Name = "Epic Verify", ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch });

        var service = new TaskCreationUiService(
            taskRepo,
            wsRepo,
            wfRepo,
            new MockTaskMarkdownSyncService(),
            Mock.Of<IGitHubTaskMirrorService>(),
            prService,
            queue.Object,
            new Mock<ITaskAttachmentRepository>().Object,
            Options.Create(new SecurityOptions()),
            NullLogger<TaskCreationUiService>.Instance);

        Assert.Equal(epicWf.Id, service.ResolveDefaultWorkflowIdForKind([standardWf, epicWf], TaskKind.Epic, standardWf.Id));

        var epicResult = await service.CreateTaskAsync(new TaskCreationRequest(
            WorkspaceId: ws.Id,
            Workspace: ws,
            RepositoryPath: null,
            Title: "My Epic",
            Description: "Objective",
            WorkflowId: null,
            Priority: TaskPriority.High,
            MergeMode: MergeMode.ManualReviewRequired,
            BaseBranch: "main",
            FeatureBranch: null,
            InitialStatus: TaskOverallStatus.Open,
            PrerequisiteIds: null,
            LaunchImmediately: true,
            AuditReason: "test",
            Kind: TaskKind.Epic));

        Assert.Equal(TaskKind.Epic, epicResult.Task.Kind);
        Assert.Equal(epicWf.Id, epicResult.Task.WorkflowId);
        Assert.False(epicResult.WasDispatched);
        queue.Verify(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>()), Times.Never);

        // Creating an Epic with a parent must throw TaskHierarchyValidationException.
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() => service.CreateTaskAsync(new TaskCreationRequest(
            WorkspaceId: ws.Id,
            Workspace: ws,
            RepositoryPath: null,
            Title: "Nested Epic",
            Description: "Invalid",
            WorkflowId: null,
            Priority: TaskPriority.Normal,
            MergeMode: MergeMode.ManualReviewRequired,
            BaseBranch: "main",
            FeatureBranch: null,
            InitialStatus: TaskOverallStatus.Open,
            PrerequisiteIds: null,
            LaunchImmediately: false,
            AuditReason: "test",
            Kind: TaskKind.Epic,
            ParentTaskId: epicResult.Task.Id)));

        // Creating a child task under the Epic succeeds.
        var childResult = await service.CreateTaskAsync(new TaskCreationRequest(
            WorkspaceId: ws.Id,
            Workspace: ws,
            RepositoryPath: null,
            Title: "Child Task",
            Description: "Impl",
            WorkflowId: null,
            Priority: TaskPriority.Normal,
            MergeMode: MergeMode.ManualReviewRequired,
            BaseBranch: "main",
            FeatureBranch: null,
            InitialStatus: TaskOverallStatus.Suggested,
            PrerequisiteIds: null,
            LaunchImmediately: false,
            AuditReason: "test",
            Kind: TaskKind.Task,
            ParentTaskId: epicResult.Task.Id));

        Assert.Equal(epicResult.Task.Id, childResult.Task.ParentTaskId);
        Assert.Equal(standardWf.Id, childResult.Task.WorkflowId);
    }

    [Fact]
    public async Task TaskMutationService_PromoteEpicWithChildren_ValidatesAtomically_AndGuardsWorkflowKind()
    {
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var wfRepo = new InMemoryWorkflowRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var orchestrator = new Mock<ITaskOrchestrator>();
        var telemetry = new Mock<IOperationsTelemetryService>();
        var coordinator = new Mock<IIdeationConversationCoordinator>();

        var ws = await wsRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = "C:\\nonexistent" });
        var standardWf = await wfRepo.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.Standard3AgentCode, Name = "Std", ExecutionMode = WorkflowExecutionMode.BranchAndMerge, IsDefault = true });
        var epicWf = await wfRepo.CreateWorkflowAsync(new WorkflowDefinition { WorkspaceId = ws.Id, Code = StandardWorkflowDefinitions.EpicVerificationCode, Name = "Epic", ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch });

        var epic = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Epic, Title = "Epic", Status = TaskOverallStatus.Suggested, WorkflowId = epicWf.Id });
        var childSuggested = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Task, ParentTaskId = epic.Id, Title = "C1", Status = TaskOverallStatus.Suggested, WorkflowId = standardWf.Id });
        var childOpen = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Kind = TaskKind.Task, ParentTaskId = epic.Id, Title = "C2", Status = TaskOverallStatus.Open, WorkflowId = standardWf.Id });

        var service = new TaskMutationService(
            taskRepo,
            wsRepo,
            wfRepo,
            depStore,
            new MockTaskMarkdownSyncService(),
            orchestrator.Object,
            telemetry.Object,
            coordinator.Object,
            NullLogger<TaskMutationService>.Instance);

        // Kind / ExecutionMode guard on UpdateWorkflowAsync
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() => service.UpdateWorkflowAsync(epic, standardWf.Id));

        // Atomic validation rejects batch if any child is not Suggested, without mutating Epic.
        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() =>
            service.PromoteEpicWithChildrenAsync(epic.Id, TaskPriority.High, MergeMode.Automatic, "main", TaskDifficulty.Standard, [childSuggested.Id, childOpen.Id]));
        orchestrator.Verify(o => o.PromoteSuggestedBatchAsync(
            It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<MergeMode>(), It.IsAny<string?>(), It.IsAny<TaskDifficulty?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Valid batch delegates atomically to PromoteSuggestedBatchAsync with children BEFORE the Epic.
        orchestrator.Setup(o => o.PromoteSuggestedBatchAsync(
                It.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(new[] { childSuggested.Id, epic.Id })),
                TaskPriority.High,
                MergeMode.Automatic,
                "main",
                TaskDifficulty.Standard,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([childSuggested.Id, epic.Id]);

        var promoted = await service.PromoteEpicWithChildrenAsync(epic.Id, TaskPriority.High, MergeMode.Automatic, "main", TaskDifficulty.Standard, [childSuggested.Id]);
        Assert.Equal([childSuggested.Id, epic.Id], promoted);
        orchestrator.Verify(o => o.PromoteSuggestedBatchAsync(
            It.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(new[] { childSuggested.Id, epic.Id })),
            TaskPriority.High,
            MergeMode.Automatic,
            "main",
            TaskDifficulty.Standard,
            It.IsAny<CancellationToken>()),
            Times.Once);

        // ApproveAndCloseEpicAsync delegates to orchestrator.
        orchestrator.Setup(o => o.ApproveAndCloseEpicAsync(epic.Id, "Looks great", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompleteTaskResult(CompleteTaskStatus.Completed, "Closed"));
        var closeResult = await service.ApproveAndCloseEpicAsync(epic.Id, "Looks great");
        Assert.Equal(CompleteTaskStatus.Completed, closeResult.Status);
    }

    [Fact]
    public async Task IdeationSessionState_InvalidOrNonEpicId_ClearsActiveEpicTaskId_BeforeFallbackSessionLoad()
    {
        var ws = new Workspace { Id = 1, Name = "WS", RepositoryPath = "C:\\repo" };
        var regularTask = new ForgeTask { Id = 77, WorkspaceId = ws.Id, Kind = TaskKind.Task, Title = "Not an Epic", Status = TaskOverallStatus.Open };

        var proposalService = new Mock<IIdeationProposalService>();
        proposalService.Setup(p => p.GetWorkspaceTasksAsync(ws.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([regularTask]);

        var coordinator = new Mock<IIdeationConversationCoordinator>();
        var conv = new Conversation { Id = 5, WorkspaceId = ws.Id, Title = "Global", TaskId = null };
        coordinator.Setup(c => c.GetWorkspaceConversationsAsync(ws.Id, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync([conv]);
        coordinator.Setup(c => c.GetWorkspaceConversationTurnCountsAsync(ws.Id, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new Dictionary<int, int>());
        coordinator.Setup(c => c.GetOrCreateActiveConversationAsync(ws.Id, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new IdeationSessionHandle(conv, null));
        coordinator.Setup(c => c.LoadConversationAsync(ws.Id, conv.Id, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IdeationSessionHandle(conv, null));
        coordinator.Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns(new IdeationStreamSubscription(null, () => { }));

        var attachmentUi = new Mock<IAttachmentUiService>();
        attachmentUi.Setup(a => a.LoadWorkspaceAttachmentsAsync(ws.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TaskAttachment>());

        var modelCatalog = new Mock<ILlmModelCatalogService>();
        modelCatalog.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AvailableModelInfo>());

        using var state = new IdeationSessionState(
            coordinator.Object,
            proposalService.Object,
            new IdeationRefinementService(new InMemoryTaskRepository()),
            Mock.Of<ICompanionTriageDraftStore>(),
            attachmentUi.Object,
            modelCatalog.Object,
            NullLogger<IdeationSessionState>.Instance);

        await state.ReloadWorkspaceContextAsync(ws, taskId: null, draftId: null, epicId: regularTask.Id);

        Assert.Null(state.ActiveEpicTaskId);
        coordinator.Verify(c => c.GetOrCreateActiveConversationAsync(ws.Id, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>(), regularTask.Id), Times.Never);
        coordinator.Verify(c => c.GetWorkspaceConversationsAsync(ws.Id, It.IsAny<CancellationToken>(), regularTask.Id), Times.Never);
        coordinator.Verify(c => c.GetOrCreateActiveConversationAsync(ws.Id, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>(), null), Times.Once);
    }

    [Fact]
    public async Task TaskLifecycleMutationCoordinator_PromoteSuggestedBatch_RollsBackOnFailureAndNeverEnqueues()
    {
        var child = new ForgeTask { Id = 10, WorkspaceId = 1, Kind = TaskKind.Task, ParentTaskId = 20, Title = "Child", Status = TaskOverallStatus.Suggested, BaseBranch = "main" };
        var epic = new ForgeTask { Id = 20, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Epic", Status = TaskOverallStatus.Suggested, BaseBranch = "main" };

        var taskRepo = new Mock<ITaskRepository>();
        var currentStatus = new Dictionary<int, TaskOverallStatus> { [10] = TaskOverallStatus.Suggested, [20] = TaskOverallStatus.Suggested };

        taskRepo.Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([child, epic]);
        taskRepo.Setup(r => r.GetByIdAsync(10, It.IsAny<CancellationToken>())).ReturnsAsync(child);
        taskRepo.Setup(r => r.GetByIdAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync(epic);

        taskRepo.Setup(r => r.UpdateWithHistoryAsync(It.IsAny<ForgeTask>(), It.IsAny<IEnumerable<int>?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((ForgeTask t, IEnumerable<int>? _, string _, string? reason, CancellationToken _) =>
            {
                if (t.Id == 20 && reason != null && reason.Contains("Batch-promoted", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated DB write failure on Epic");
                }
                currentStatus[t.Id] = t.Status;
                return Task.CompletedTask;
            });

        var preparer = new Mock<ITaskWorkspacePreparer>();
        preparer.Setup(p => p.AcquireTaskLockAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoOpDisposable());

        var jobQueue = new Mock<ITaskJobQueue>();

        var coordinator = new TaskLifecycleMutationCoordinator(
            taskRepo.Object,
            preparer.Object,
            Mock.Of<ITaskMergeAndCascadeCoordinator>(),
            Mock.Of<IWorkflowPipelineProvider>(),
            jobQueue.Object,
            Mock.Of<ITaskCancellationManager>(),
            Mock.Of<NightCodeForge.Core.Streaming.IAgentActivityStreamer>(),
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<NightCodeForge.Core.Services.IEnvironmentRemediationService>(),
            NullLogger<TaskLifecycleMutationCoordinator>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.PromoteSuggestedBatchAsync([10, 20], TaskPriority.High, MergeMode.Automatic, "main", TaskDifficulty.Standard));

        // Child #10 was rolled back to Suggested and NO Hangfire jobs were enqueued.
        Assert.Equal(TaskOverallStatus.Suggested, currentStatus[10]);
        Assert.Equal(TaskOverallStatus.Suggested, currentStatus[20]);
        jobQueue.Verify(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>()), Times.Never);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
