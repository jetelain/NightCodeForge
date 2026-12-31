using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;

namespace NightCodeForge.Core.Tests;

public class Step1254CEpicVerificationTests
{
    [Fact]
    public void EpicVerificationContextBuilder_SummarizeCommitDiffStat_AndRoundRecord_SerializeCleanly()
    {
        const string sampleDiff = """
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            +var x = 1;
            +var y = 2;
            -var old = 0;
            diff --git a/tests/FooTests.cs b/tests/FooTests.cs
            --- a/tests/FooTests.cs
            +++ b/tests/FooTests.cs
            +Assert.True(true);
            """;

        var stat = EpicVerificationContextBuilder.SummarizeCommitDiffStat(sampleDiff);
        Assert.Contains("2 file(s):", stat);
        Assert.Contains("src/Foo.cs (+2/-1)", stat);
        Assert.Contains("tests/FooTests.cs (+1/-0)", stat);

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.EpicVerificationRound, 2);
        bag.Set(PipelineDataBagKeys.TestsCurrentTotal, 42);
        bag.Set(PipelineDataBagKeys.TestsCurrentPassed, 40);
        bag.Set(PipelineDataBagKeys.TestsCurrentFailed, 2);
        bag.Set(PipelineDataBagKeys.EpicBaselineBuildSucceeded, true);
        bag.Set(PipelineDataBagKeys.EpicBaselineSummary, "Build: Succeeded | Tests: 40/42");

        var record = EpicVerificationContextBuilder.BuildRoundRecord(
            bag,
            StandardStageIds.EpicGoalAudit,
            "qwen3:32b",
            "Missing wiring in FooService.",
            new[] { 101, 102 });

        Assert.Equal(2, record.RoundIndex);
        Assert.Equal(EpicVerificationVerdict.GapsFound, record.Verdict);
        Assert.True(record.BuildSucceeded);
        Assert.Equal(42, record.TestsTotal);
        Assert.Equal(40, record.TestsPassed);
        Assert.Equal(2, record.TestsFailed);
        Assert.Equal(new[] { 101, 102 }, record.ProposedTaskIds);

        bag.Set(PipelineDataBagKeys.EpicVerificationRounds, new List<EpicVerificationRoundRecord> { record });
        var roundTripped = PipelineDataBag.FromJson(bag.ToJson())
            .Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds);

        Assert.NotNull(roundTripped);
        var single = Assert.Single(roundTripped!);
        Assert.Equal(record.RoundIndex, single.RoundIndex);
        Assert.Equal(record.Verdict, single.Verdict);
        Assert.Equal(record.ProposedTaskIds, single.ProposedTaskIds);
        Assert.Equal(record.ReportBody, single.ReportBody);
    }

    [Fact]
    public void DefaultBootstrapPromptBuilder_EpicGoalAudit_InjectsLedgerBaselineAndPriorRounds_WithoutFeatureBranch()
    {
        var epicWorkflow = StandardWorkflowDefinitions.CreateEpicVerificationWorkflow();
        var auditDef = epicWorkflow.Stages.Single(s => s.StageId == StandardStageIds.EpicGoalAudit);
        var auditConfig = System.Text.Json.JsonSerializer.Deserialize<AgenticStageConfig>(
            auditDef.ConfigurationJson,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var auditStage = new GenericAgenticStage(
            auditDef.StageId,
            auditDef.DisplayName,
            auditConfig,
            new ScribanPromptTemplateRenderer(),
            TimeProvider.System);

        var epic = new ForgeTask
        {
            Id = 100,
            Title = "Ship Billing V2",
            Description = "Customers can view invoices and pay online.",
            Kind = TaskKind.Epic,
            BaseBranch = "main",
            FeatureBranch = string.Empty
        };

        var workspace = new Workspace { Id = 1, Name = "Main", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" };
        var pipelineMock = new Mock<IWorkflowPipeline>();
        pipelineMock.SetupGet(p => p.ExecutionMode).Returns(WorkflowExecutionMode.VerifyOnBaseBranch);
        var context = new PipelineContext(epic, workspace)
        {
            Pipeline = pipelineMock.Object
        };

        context.DataBag.Set(PipelineDataBagKeys.EpicVerificationRound, 2);
        context.DataBag.Set(PipelineDataBagKeys.EpicChildLedger, new List<EpicChildTaskLedgerEntry>
        {
            new(101, "Invoice API", TaskOverallStatus.Closed, MergeMode.Automatic, "abcdef1234567890", "Added REST endpoints.", "2 file(s): src/Billing.cs (+10/-0)")
        });
        context.DataBag.Set(PipelineDataBagKeys.EpicBaselineSummary, "- Build: Succeeded\n- Tests: Total=12, Passed=12, Failed=0");
        context.DataBag.Set(PipelineDataBagKeys.EpicVerificationRounds, new List<EpicVerificationRoundRecord>
        {
            new(1, DateTime.UtcNow, StandardStageIds.EpicGoalAudit, "model-a", true, 10, 9, 1, "Build ok", EpicVerificationVerdict.GapsFound, "Missing payment webhook.", new[] { 102 })
        });

        var rendered = DefaultBootstrapPromptBuilder.Build(auditStage, epic, context, stageDirective: auditStage.StageDirective);

        Assert.Contains("round #2", rendered);
        Assert.Contains("Ship Billing V2", rendered);
        Assert.Contains("Customers can view invoices", rendered);
        Assert.Contains("#101", rendered);
        Assert.Contains("Invoice API", rendered);
        Assert.Contains("abcdef1234", rendered);
        Assert.Contains("Total=12, Passed=12, Failed=0", rendered);
        Assert.Contains("Missing payment webhook.", rendered);
        Assert.DoesNotContain("feature/task-100", rendered);
    }

    [Fact]
    public async Task CompositeDeterministicStage_WhenFailOnErrorFalseAndBuildFails_SkipsTestSubStage()
    {
        var taskRepo = new InMemoryTaskRepository();
        var task = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Epic", Kind = TaskKind.Epic, Status = TaskOverallStatus.Open });
        var workspace = new Workspace { Id = 1, Name = "Test", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" };

        var testSubStageExecuted = false;
        var buildStageMock = new Mock<IWorkflowStage>();
        buildStageMock.SetupGet(s => s.StageId).Returns("epic-integrated-baseline-build");
        buildStageMock.SetupGet(s => s.DisplayName).Returns("Build");
        buildStageMock.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        buildStageMock.Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .Callback<PipelineContext, CancellationToken>((ctx, _) =>
            {
                ctx.DataBag.Set(PipelineDataBagKeys.BuildFailureReason, "CS1002: ; expected");
                ctx.DataBag.Set(PipelineDataBagKeys.StageOutput("epic-integrated-baseline-build"), "Build failed.");
            })
            .ReturnsAsync(StageExecutionResult.Failure("Build failed."));

        var testStageMock = new Mock<IWorkflowStage>();
        testStageMock.SetupGet(s => s.StageId).Returns("epic-integrated-baseline-test");
        testStageMock.SetupGet(s => s.DisplayName).Returns("Test");
        testStageMock.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        testStageMock.Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => testSubStageExecuted = true)
            .ReturnsAsync(StageExecutionResult.Success());

        var registry = new WorkflowStageRegistry();
        registry.RegisterHandler("deterministic-build", (_, _) => buildStageMock.Object);
        registry.RegisterHandler("deterministic-test", (_, _) => testStageMock.Object);

        var services = new ServiceCollection()
            .AddSingleton<ITaskRepository>(taskRepo)
            .AddSingleton(Mock.Of<IAgentActivityStreamer>())
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<CompositeDeterministicStage>>(NullLogger<CompositeDeterministicStage>.Instance)
            .BuildServiceProvider();

        var config = new DeterministicStageConfig
        {
            FailOnError = false,
            ExtraParameters = new Dictionary<string, string> { ["Stages"] = "build,test" }
        };

        var composite = new CompositeDeterministicStage(
            StandardStageIds.EpicIntegratedBaseline,
            "Integrated Baseline",
            config,
            services,
            registry,
            Mock.Of<IWorkspacePathResolver>());

        var context = new PipelineContext(task, workspace);
        var result = await composite.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.False(testSubStageExecuted);
        Assert.Equal("Skipped because build failed.", context.DataBag.Get<string>(PipelineDataBagKeys.TestFailureReason));
        var commands = context.DataBag.Get<List<StageCommandExecution>>(PipelineDataBagKeys.StageCommands(StandardStageIds.EpicIntegratedBaseline));
        Assert.NotNull(commands);
        Assert.Equal(2, commands!.Count);
        Assert.Contains("Skipped because build failed.", commands[1].Output);
    }

    [Fact]
    public async Task InMemoryTaskRepository_EpicLinkedIdeation_IsIsolatedFromStageRunQueries_AndRejectsNonEpic()
    {
        var repo = new InMemoryTaskRepository();
        var epic = await repo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Epic", Kind = TaskKind.Epic, Status = TaskOverallStatus.Open });
        var normalTask = await repo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Task", Kind = TaskKind.Task, Status = TaskOverallStatus.Open });

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            repo.StartIdeationConversationAsync(1, title: "Bad Link", taskId: normalTask.Id));

        await Assert.ThrowsAsync<TaskNotFoundException>(() =>
            repo.StartIdeationConversationAsync(999, title: "Cross Workspace", taskId: epic.Id));

        var ideation = await repo.StartIdeationConversationAsync(1, title: "Epic Maturation", taskId: epic.Id);
        var stageRun = await repo.StartConversationAsync(epic.Id, StandardStageIds.EpicGoalAudit, WorkflowStageKind.Agentic, 1, workspaceId: 1);

        var taskConvs = await repo.GetConversationsAsync(epic.Id);
        Assert.Single(taskConvs);
        Assert.Equal(stageRun.Id, taskConvs[0].Id);
        Assert.DoesNotContain(taskConvs, c => c.Id == ideation.Id);

        // InMemoryTaskRepository parity: loadedEpic.Conversations MUST exclude Ideation sessions.
        var loadedEpic = await repo.GetByIdAsync(epic.Id);
        Assert.NotNull(loadedEpic);
        Assert.Single(loadedEpic!.Conversations);
        Assert.Equal(stageRun.Id, loadedEpic.Conversations.Single().Id);

        // Global Ideation queries (taskId: null) MUST NOT leak Epic-linked sessions.
        Assert.Empty(await repo.GetIdeationConversationsAsync(1, taskId: null));
        Assert.Null(await repo.GetActiveIdeationConversationAsync(1, taskId: null));
        Assert.Empty(await repo.GetIdeationConversationTurnCountsAsync(1, taskId: null));

        var epicIdeations = await repo.GetIdeationConversationsAsync(1, taskId: epic.Id);
        Assert.Single(epicIdeations);
        Assert.Equal(ideation.Id, epicIdeations[0].Id);

        var activeEpicIdeation = await repo.GetActiveIdeationConversationAsync(1, taskId: epic.Id);
        Assert.NotNull(activeEpicIdeation);
        Assert.Equal(ideation.Id, activeEpicIdeation!.Id);

        await repo.AddConversationTurnAsync(ideation.Id, StageTurnRole.User, "Refine scope");
        var counts = await repo.GetIdeationConversationTurnCountsAsync(1, taskId: epic.Id);
        Assert.Equal(1, counts[ideation.Id]);
    }

    [Fact]
    public async Task VerifyOnBaseBranch_Round1GapsFound_CreatesSuggestedChildAndRegates_ThenRound2PassesAndApproves()
    {
        var harness = new EpicVerificationTestHarness();
        await harness.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);

        // Seed transient keys across all verification round slots to confirm full reset on GapsFound.
        var seededBag = PipelineDataBag.FromJson(harness.Epic.PipelineDataJson);
        seededBag.Set(PipelineDataBagKeys.RetryCount, 3);
        seededBag.Set(PipelineDataBagKeys.StageRetries, new Dictionary<string, int> { [StandardStageIds.EpicGoalAudit] = 2 });
        seededBag.Set(PipelineDataBagKeys.LoopBackId, "some-stage");
        seededBag.Set(PipelineDataBagKeys.LastHumanAnswer, "stale answer");
        seededBag.Set(PipelineDataBagKeys.LastHumanAnswerJson, "{}");
        seededBag.Set(PipelineDataBagKeys.ReviewerFeedback, "stale feedback");
        seededBag.Set(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicIntegratedBaseline), "dotnet test");
        seededBag.Set(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicIntegratedBaseline), "stale output");
        seededBag.Set(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicIntegratedBaseline), "{}");
        seededBag.Set(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicGoalAudit), "read");
        seededBag.Set(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicGoalAudit), "stale audit out");
        seededBag.Set(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicGoalAudit), "{}");
        harness.Epic.PipelineDataJson = seededBag.ToJson();
        await harness.TaskRepo.UpdateAsync(harness.Epic);

        // Round 1: epic-goal-audit proposes 2 follow-up tasks (proposal 0 has a FORWARD dependency on proposal 1 by title!).
        harness.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Gap detected: missing integration wiring.",
            proposals: new List<TaskProposal>
            {
                new(
                    title: "Wire billing webhook",
                    description: "Connect webhook to InvoiceService",
                    dependsOnIds: new[] { harness.InitialChild.Id },
                    dependsOnTitles: new[] { "Add webhook validator" },
                    workflow: StandardWorkflowDefinitions.Standard3AgentCode),
                new(
                    title: "Add webhook validator",
                    description: "Validate HMAC signature",
                    workflow: StandardWorkflowDefinitions.Standard3AgentCode)
            });

        // Cohort 1: epic-integrated-baseline (Implementation tier) -> advances to epic-goal-audit.
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id);
        var epicAfterStage1 = await harness.TaskRepo.GetByIdAsync(harness.Epic.Id);
        Assert.Equal(StandardStageIds.EpicGoalAudit, epicAfterStage1!.CurrentStageId);

        // Cohort 2: epic-goal-audit (CodeReview tier) -> proposes follow-up & re-gates in Open.
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id);

        Assert.NotNull(harness.LastCapturedAgentContext);
        Assert.Equal(AgentMode.ReadOnly, harness.LastCapturedAgentContext!.RequiredMode);
        Assert.Contains($"#{harness.InitialChild.Id}", harness.LastCapturedAgentContext.BootstrapPrompt);
        Assert.Contains("Billing Core", harness.LastCapturedAgentContext.BootstrapPrompt);
        Assert.Contains("deadbeef12", harness.LastCapturedAgentContext.BootstrapPrompt);

        // Assert detached verification checkout used, no feature branch/WIP checkpoint/merge/delete-branch called.
        Assert.NotEmpty(harness.GitManager.VerificationWorktrees);
        Assert.Empty(harness.GitManager.CheckedOutBranches);
        Assert.Empty(harness.GitManager.DeletedTaskBranches);
        Assert.Contains("remove-worktree", harness.WorkspacePreparerEvents);
        Assert.DoesNotContain("delete-branch", harness.WorkspacePreparerEvents);
        Assert.DoesNotContain("sync-and-mirror", harness.WorkspacePreparerEvents);

        // Epic resets to Open at Round 2 with GapsFound round record persisted and transient keys cleared.
        var epicAfterRound1 = await harness.TaskRepo.GetByIdAsync(harness.Epic.Id);
        Assert.NotNull(epicAfterRound1);
        Assert.Equal(TaskOverallStatus.Open, epicAfterRound1!.Status);
        Assert.Equal(StandardStageIds.EpicIntegratedBaseline, epicAfterRound1.CurrentStageId);
        Assert.False(epicAfterRound1.HasExecutionRun);
        Assert.Equal(0, epicAfterRound1.MaxExecutedStageOrder);

        var bagAfterRound1 = PipelineDataBag.FromJson(epicAfterRound1.PipelineDataJson);
        Assert.Equal(2, bagAfterRound1.Get<int>(PipelineDataBagKeys.EpicVerificationRound));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.RetryCount));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageRetries));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.LoopBackId));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.LastHumanAnswer));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.LastHumanAnswerJson));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.ReviewerFeedback));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicIntegratedBaseline)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageCommands(StandardStageIds.EpicIntegratedBaseline)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicIntegratedBaseline)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicIntegratedBaseline)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicGoalAudit)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageCommands(StandardStageIds.EpicGoalAudit)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicGoalAudit)));
        Assert.False(bagAfterRound1.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicGoalAudit)));

        var roundsAfterRound1 = bagAfterRound1.Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds)!;
        var round1 = Assert.Single(roundsAfterRound1);
        Assert.Equal(EpicVerificationVerdict.GapsFound, round1.Verdict);
        Assert.Equal(2, round1.ProposedTaskIds.Count);
        var proposedChildId = round1.ProposedTaskIds[0];
        var validatorChildId = round1.ProposedTaskIds[1];

        // Follow-up child is Suggested, parented to Epic, Origin = Ideation, existing + forward intra-batch deps resolved.
        var followUp = await harness.TaskRepo.GetByIdAsync(proposedChildId);
        Assert.NotNull(followUp);
        Assert.Equal(TaskOverallStatus.Suggested, followUp!.Status);
        Assert.Equal(harness.Epic.Id, followUp.ParentTaskId);
        Assert.Equal(TaskOrigin.Ideation, followUp.Origin);
        Assert.Equal(harness.StandardWorkflow.Id, followUp.WorkflowId);
        var followUpDeps = await harness.TaskRepo.GetDependenciesAsync(followUp.Id);
        Assert.Contains(harness.InitialChild.Id, followUpDeps);
        Assert.Contains(validatorChildId, followUpDeps);

        var validatorChild = await harness.TaskRepo.GetByIdAsync(validatorChildId);
        Assert.NotNull(validatorChild);
        validatorChild!.Status = TaskOverallStatus.Closed;
        await harness.TaskRepo.UpdateAsync(validatorChild);
        await harness.DependencyStore.UpdateTaskStatusAsync(validatorChild.Id, TaskOverallStatus.Closed);

        // Link an Ideation conversation to verify ApproveAndCloseEpicAsync never touches it.
        var ideationConv = await harness.TaskRepo.StartIdeationConversationAsync(harness.Workspace.Id, "Epic Chat", taskId: harness.Epic.Id);

        // Close the follow-up child so Round 2 can proceed.
        followUp.Status = TaskOverallStatus.Closed;
        await harness.TaskRepo.UpdateAsync(followUp);
        await harness.DependencyStore.UpdateTaskStatusAsync(followUp.Id, TaskOverallStatus.Closed);

        // Round 2: audit passes with 0 proposals -> ManualReviewRequired pauses at Ready.
        harness.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "All criteria verified on base branch.");
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id); // Stage 1 baseline
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id); // Stage 2 audit

        var epicReady = await harness.TaskRepo.GetByIdAsync(harness.Epic.Id);
        Assert.Equal(TaskOverallStatus.Ready, epicReady!.Status);
        var roundsAfterRound2 = PipelineDataBag.FromJson(epicReady.PipelineDataJson)
            .Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds)!;
        Assert.Equal(2, roundsAfterRound2.Count);
        Assert.Equal(EpicVerificationVerdict.Passed, roundsAfterRound2[1].Verdict);
        Assert.Empty(roundsAfterRound2[1].ProposedTaskIds);

        // ApproveAndCloseEpicAsync transitions Ready -> Closed and leaves Ideation conversation Running.
        var approveResult = await harness.Orchestrator.ApproveAndCloseEpicAsync(harness.Epic.Id, "LGTM");
        Assert.Equal(CompleteTaskStatus.Completed, approveResult.Status);

        var closedEpic = await harness.TaskRepo.GetByIdAsync(harness.Epic.Id);
        Assert.Equal(TaskOverallStatus.Closed, closedEpic!.Status);

        var reloadedIdeation = await harness.TaskRepo.GetConversationWithTurnsAsync(ideationConv.Id);
        Assert.Equal(StageExecutionStatus.Running, reloadedIdeation!.Status);
    }

    [Fact]
    public async Task VerifyOnBaseBranch_AutomaticMode_ClosesDirectlyWithoutGitMerge()
    {
        var harness = new EpicVerificationTestHarness();
        await harness.SeedEpicAndChildAsync(MergeMode.Automatic);

        harness.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Business objective fully achieved.");

        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id); // Stage 1 baseline
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id); // Stage 2 audit

        var closedEpic = await harness.TaskRepo.GetByIdAsync(harness.Epic.Id);
        Assert.Equal(TaskOverallStatus.Closed, closedEpic!.Status);
        Assert.Empty(harness.GitManager.SquashMerges);
        Assert.Empty(harness.GitManager.DeletedTaskBranches);
        Assert.NotEmpty(harness.GitManager.VerificationWorktrees);
    }

    [Fact]
    public async Task ApproveAndCloseEpicAsync_FailFastGuards()
    {
        var harness = new EpicVerificationTestHarness();
        await harness.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);

        await Assert.ThrowsAsync<TaskNotFoundException>(() =>
            harness.Orchestrator.ApproveAndCloseEpicAsync(99999));

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            harness.Orchestrator.ApproveAndCloseEpicAsync(harness.InitialChild.Id));

        // Epic is Open, not Ready.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Orchestrator.ApproveAndCloseEpicAsync(harness.Epic.Id));

        // Epic using BranchAndMerge workflow rejected.
        var branchEpic = await harness.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = harness.Workspace.Id,
            Title = "Misconfigured Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Ready,
            WorkflowId = harness.StandardWorkflow.Id
        });
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            harness.Orchestrator.ApproveAndCloseEpicAsync(branchEpic.Id));
    }

    [Fact]
    public async Task VerifyOnBaseBranch_ProposalDependingOnParentEpic_FailsFastWithZeroPartialWrites()
    {
        var harness = new EpicVerificationTestHarness();
        await harness.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);

        // Advance Stage 1 -> Stage 2.
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id);

        harness.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Bad self-cycle proposal.",
            proposals: new List<TaskProposal>
            {
                new("Valid sibling", "Should not persist if batch fails", workflow: StandardWorkflowDefinitions.Standard3AgentCode),
                new("Deadlock child", "Depends on its own parent Epic", dependsOnIds: new[] { harness.Epic.Id }, workflow: StandardWorkflowDefinitions.Standard3AgentCode)
            });

        await Assert.ThrowsAsync<CircularDependencyException>(() =>
            harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id));

        // Verify zero partial child tasks were written!
        var wsTasks = await harness.TaskRepo.GetByWorkspaceIdAsync(harness.Workspace.Id);
        Assert.Equal(2, wsTasks.Count); // Only Epic + InitialChild
    }

    [Fact]
    public async Task VerifyOnBaseBranch_ChildProposalRequestingEpicVerificationWorkflow_FailsFastWithZeroPartialWrites()
    {
        var harness = new EpicVerificationTestHarness();
        await harness.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);

        // Advance Stage 1 -> Stage 2.
        await harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id);

        harness.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Bad workflow mismatch proposal.",
            proposals: new List<TaskProposal>
            {
                new("Invalid task", "Task cannot use VerifyOnBaseBranch workflow", workflow: StandardWorkflowDefinitions.EpicVerificationCode)
            });

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            harness.Orchestrator.ProcessTaskAsync(harness.Epic.Id));

        var wsTasks = await harness.TaskRepo.GetByWorkspaceIdAsync(harness.Workspace.Id);
        Assert.Equal(2, wsTasks.Count); // Only Epic + InitialChild
    }

    [Fact]
    public async Task VerifyOnBaseBranch_NonNumericParentTitleDep_AndIntraBatchCycle_FailFastWithZeroPartialWrites()
    {
        // Case A: Non-numeric DependsOnTitles matching parent Epic title.
        var harnessA = new EpicVerificationTestHarness();
        await harnessA.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);
        await harnessA.Orchestrator.ProcessTaskAsync(harnessA.Epic.Id);
        harnessA.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Bad title dep on parent Epic.",
            proposals: new List<TaskProposal>
            {
                new("Valid sibling", "Must not persist", workflow: StandardWorkflowDefinitions.Standard3AgentCode),
                new("Cyclic child", "Depends on parent by title", dependsOnTitles: new[] { harnessA.Epic.Title }, workflow: StandardWorkflowDefinitions.Standard3AgentCode)
            });

        await Assert.ThrowsAsync<CircularDependencyException>(() =>
            harnessA.Orchestrator.ProcessTaskAsync(harnessA.Epic.Id));
        Assert.Equal(2, (await harnessA.TaskRepo.GetByWorkspaceIdAsync(harnessA.Workspace.Id)).Count);

        // Case B: Intra-batch cycle A -> B -> A by title.
        var harnessB = new EpicVerificationTestHarness();
        await harnessB.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);
        await harnessB.Orchestrator.ProcessTaskAsync(harnessB.Epic.Id);
        harnessB.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Intra-batch cycle.",
            proposals: new List<TaskProposal>
            {
                new("Task A", "Depends on B", dependsOnTitles: new[] { "Task B" }, workflow: StandardWorkflowDefinitions.Standard3AgentCode),
                new("Task B", "Depends on A", dependsOnTitles: new[] { "Task A" }, workflow: StandardWorkflowDefinitions.Standard3AgentCode)
            });

        await Assert.ThrowsAsync<CircularDependencyException>(() =>
            harnessB.Orchestrator.ProcessTaskAsync(harnessB.Epic.Id));
        Assert.Equal(2, (await harnessB.TaskRepo.GetByWorkspaceIdAsync(harnessB.Workspace.Id)).Count);

        // Case C: Date-prefixed .md dependency title matching parent Epic.
        var harnessC = new EpicVerificationTestHarness();
        await harnessC.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);
        await harnessC.Orchestrator.ProcessTaskAsync(harnessC.Epic.Id);
        var epicSlug = TaskMarkdownSyncService.GenerateSlug(harnessC.Epic.Title);
        harnessC.NextAuditRunResult = AgentRunResult.Completed(
            new AgentRunMetrics(),
            summary: "Date-prefixed .md dep on parent Epic.",
            proposals: new List<TaskProposal>
            {
                new("Valid sibling", "Must not persist", workflow: StandardWorkflowDefinitions.Standard3AgentCode),
                new("Cyclic md child", "Depends on parent by date-prefixed .md", dependsOnTitles: new[] { $"2026-12-31-{epicSlug}.md" }, workflow: StandardWorkflowDefinitions.Standard3AgentCode)
            });

        await Assert.ThrowsAsync<CircularDependencyException>(() =>
            harnessC.Orchestrator.ProcessTaskAsync(harnessC.Epic.Id));
        Assert.Equal(2, (await harnessC.TaskRepo.GetByWorkspaceIdAsync(harnessC.Workspace.Id)).Count);
    }

    [Fact]
    public async Task VerifyOnBaseBranch_NeedsClarification_AndTerminalFailure_AvoidWipCheckpointAndMirrorSync()
    {
        // Case A: NeedsClarification pause.
        var harnessPause = new EpicVerificationTestHarness();
        await harnessPause.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);
        await harnessPause.Orchestrator.ProcessTaskAsync(harnessPause.Epic.Id);
        harnessPause.NextAuditRunResult = AgentRunResult.WaitingForHuman(
            new[] { new Question { Prompt = "Clarify acceptance criterion?", QuestionType = QuestionType.FreeText } },
            new AgentRunMetrics());

        await harnessPause.Orchestrator.ProcessTaskAsync(harnessPause.Epic.Id);

        var pausedEpic = await harnessPause.TaskRepo.GetByIdAsync(harnessPause.Epic.Id);
        Assert.True(pausedEpic!.IsWaitingForHuman);
        Assert.DoesNotContain("wip-checkpoint", harnessPause.WorkspacePreparerEvents);
        Assert.DoesNotContain("sync-and-mirror", harnessPause.WorkspacePreparerEvents);

        // Case B: Terminal stage failure.
        var harnessFail = new EpicVerificationTestHarness();
        await harnessFail.SeedEpicAndChildAsync(MergeMode.ManualReviewRequired);
        await harnessFail.Orchestrator.ProcessTaskAsync(harnessFail.Epic.Id);
        harnessFail.NextAuditRunResult = AgentRunResult.Failed("Audit crashed.", new AgentRunMetrics());

        await harnessFail.Orchestrator.ProcessTaskAsync(harnessFail.Epic.Id);

        var failedEpic = await harnessFail.TaskRepo.GetByIdAsync(harnessFail.Epic.Id);
        Assert.Equal(TaskOverallStatus.Failed, failedEpic!.Status);
        Assert.DoesNotContain("wip-checkpoint", harnessFail.WorkspacePreparerEvents);
        Assert.DoesNotContain("sync-and-mirror", harnessFail.WorkspacePreparerEvents);
    }

    private sealed class EpicVerificationTestHarness
    {
        public InMemoryTaskRepository TaskRepo { get; } = new();
        public InMemoryWorkflowRepository WorkflowRepo { get; } = new();
        public InMemoryTaskDependencyStore DependencyStore { get; } = new();
        public FakeGitWorkspaceManager GitManager { get; } = new();
        public List<string> WorkspacePreparerEvents { get; } = new();
        public Workspace Workspace { get; }
        public WorkflowDefinition StandardWorkflow { get; }
        public WorkflowDefinition EpicWorkflow { get; }
        public ForgeTask Epic { get; private set; } = null!;
        public ForgeTask InitialChild { get; private set; } = null!;
        public AgentRunResult NextAuditRunResult { get; set; } = AgentRunResult.Completed(new AgentRunMetrics(), summary: "OK");
        public AgentSessionContext? LastCapturedAgentContext { get; private set; }
        public TaskOrchestrator Orchestrator { get; }

        public EpicVerificationTestHarness()
        {
            StandardWorkflow = WorkflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateStandard3AgentWorkflow()).GetAwaiter().GetResult();
            EpicWorkflow = WorkflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateEpicVerificationWorkflow()).GetAwaiter().GetResult();

            Workspace = new Workspace
            {
                Id = 1,
                Name = "TestRepo",
                RepositoryPath = Path.GetTempPath(),
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                AgentProfiles = new List<AgentProfile>
                {
                    new()
                    {
                        Id = StandardStageIds.CodeReviewAndFix,
                        WorkspaceId = 1,
                        Name = "Reviewer",
                        HarnessId = StandardHarnessIds.Crucible,
                        ModelName = "test-model",
                        Mode = AgentMode.Review
                    }
                }
            };

            var wsRepo = new InMemoryWorkspaceRepository();
            wsRepo.CreateAsync(Workspace).GetAwaiter().GetResult();

            var stageRegistry = new WorkflowStageRegistry();
            var baselineStageMock = new Mock<IWorkflowStage>();
            baselineStageMock.SetupGet(s => s.StageId).Returns(StandardStageIds.EpicIntegratedBaseline);
            baselineStageMock.SetupGet(s => s.DisplayName).Returns("Integrated Baseline");
            baselineStageMock.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
            baselineStageMock.SetupGet(s => s.QueueTier).Returns(StageQueueTier.Implementation);
            baselineStageMock.Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(StageExecutionResult.Success());
            stageRegistry.RegisterHandler(StageImplementationTypes.DeterministicComposite, (_, _) => baselineStageMock.Object);
            stageRegistry.RegisterHandler(StageImplementationTypes.Agentic, (_, def) =>
            {
                var config = System.Text.Json.JsonSerializer.Deserialize<AgenticStageConfig>(
                    def.ConfigurationJson,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AgenticStageConfig();
                return new GenericAgenticStage(def.StageId, def.DisplayName, config, new ScribanPromptTemplateRenderer(), TimeProvider.System)
                {
                    QueueTier = def.QueueTier,
                    IsConflictResolutionTarget = def.IsConflictResolutionTarget,
                    RequiresNonEmptyDiff = def.RequiresNonEmptyDiff
                };
            });

            var sp = new ServiceCollection()
                .AddSingleton<IPromptTemplateRenderer, ScribanPromptTemplateRenderer>()
                .AddSingleton(TimeProvider.System)
                .BuildServiceProvider();
            var stageFactory = new WorkflowStageFactory(stageRegistry, sp);
            var pipelineProvider = new DatabaseWorkflowPipelineProvider(WorkflowRepo, stageFactory);
            var dependencyEngine = new DependencyResolutionEngine(DependencyStore);
            var jobQueueMock = new Mock<ITaskJobQueue>();
            jobQueueMock.Setup(q => q.EnqueueStage(It.IsAny<int>(), It.IsAny<StageQueueTier>(), It.IsAny<int>(), It.IsAny<DateTime?>())).Returns("job-1");

            var workspacePreparerMock = new Mock<ITaskWorkspacePreparer>();
            workspacePreparerMock.Setup(p => p.AcquireTaskLockAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<IDisposable>());
            workspacePreparerMock.Setup(p => p.AcquireWorkspaceLockAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<IDisposable>());
            workspacePreparerMock.Setup(p => p.GetWorkspaceAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Workspace);
            workspacePreparerMock.Setup(p => p.ResolveAgentProfileAsync(It.IsAny<Workspace>(), It.IsAny<ForgeTask>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Workspace.AgentProfiles.First());
            workspacePreparerMock.Setup(p => p.ResolveWorkspacePaths(It.IsAny<Workspace>(), It.IsAny<int>()))
                .Returns((Workspace w, int id) => new ResolvedTaskWorkspacePaths(w.RepositoryPath, w.RepositoryPath, w.RepositoryPath, w.RepositoryPath));
            workspacePreparerMock.Setup(p => p.PrepareVerificationCheckoutAsync(It.IsAny<Workspace>(), It.IsAny<ForgeTask>(), It.IsAny<Func<string, string, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                .Callback<Workspace, ForgeTask, Func<string, string, CancellationToken, Task>, CancellationToken>(async (w, t, _, ct) =>
                {
                    await GitManager.CheckoutVerificationWorktreeAsync(w, t.Id, t.BaseBranch, ct);
                })
                .Returns(Task.CompletedTask);
            workspacePreparerMock.Setup(p => p.RemoveWorktreeSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => WorkspacePreparerEvents.Add("remove-worktree"))
                .Returns(Task.CompletedTask);
            workspacePreparerMock.Setup(p => p.DeleteTaskBranchSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => WorkspacePreparerEvents.Add("delete-branch"))
                .Returns(Task.CompletedTask);
            workspacePreparerMock.Setup(p => p.SyncTaskMarkdownAndMirrorAsync(It.IsAny<ForgeTask>(), It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
                .Callback(() => WorkspacePreparerEvents.Add("sync-and-mirror"))
                .Returns(Task.CompletedTask);
            workspacePreparerMock.Setup(p => p.CreateWipCheckpointAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => WorkspacePreparerEvents.Add("wip-checkpoint"))
                .ReturnsAsync("wip-sha");
            workspacePreparerMock.Setup(p => p.CleanupTaskContainerSafeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            workspacePreparerMock.Setup(p => p.SyncPreStageMarkdownAsync(It.IsAny<Workspace>(), It.IsAny<ForgeTask>(), It.IsAny<PipelineContext>(), It.IsAny<IWorkflowStage>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PreStageMarkdownSyncOutcome(null, false));
            workspacePreparerMock.Setup(p => p.GetCommitDiffSafeAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(string.Empty);

            var mergeCoordinator = new TaskMergeAndCascadeCoordinator(
                TaskRepo,
                workspacePreparerMock.Object,
                dependencyEngine,
                DependencyStore,
                jobQueueMock.Object,
                pipelineProvider,
                Mock.Of<IConflictResolutionVerifier>(),
                Mock.Of<IAgentActivityStreamer>(),
                Mock.Of<IOperationsTelemetryService>(),
                NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

            var lifecycleMock = new Mock<ITaskLifecycleMutationCoordinator>();
            lifecycleMock.Setup(l => l.RegisterExecutionCancellation(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int _, CancellationToken ct) => CancellationTokenSource.CreateLinkedTokenSource(ct));
            lifecycleMock.Setup(l => l.CanRestoreCheckpointMemory(It.IsAny<IEnumerable<Conversation>>(), It.IsAny<StageCheckpoint?>(), It.IsAny<string>()))
                .Returns(false);
            lifecycleMock.Setup(l => l.ResolveWorkflowIdByCodeAsync(StandardWorkflowDefinitions.Standard3AgentCode, Workspace.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(StandardWorkflow.Id);
            lifecycleMock.Setup(l => l.ResolveWorkflowIdByCodeAsync(StandardWorkflowDefinitions.EpicVerificationCode, Workspace.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(EpicWorkflow.Id);

            var harnessMock = new Mock<IAgentHarness>();
            harnessMock.SetupGet(h => h.HarnessId).Returns(StandardHarnessIds.Crucible);
            harnessMock.Setup(h => h.RunStageAsync(It.IsAny<AgentSessionContext>(), It.IsAny<CancellationToken>()))
                .Callback<AgentSessionContext, CancellationToken>((ctx, _) => LastCapturedAgentContext = ctx)
                .ReturnsAsync(() => NextAuditRunResult);

            var harnessRegistryMock = new Mock<IHarnessRegistry>();
            harnessRegistryMock.Setup(r => r.GetHarness(It.IsAny<string>())).Returns(harnessMock.Object);
            IAgentHarness? outHarness = harnessMock.Object;
            harnessRegistryMock.Setup(r => r.TryGetHarness(It.IsAny<string>(), out outHarness)).Returns(true);

            Orchestrator = new TaskOrchestrator(
                TaskRepo,
                workspacePreparerMock.Object,
                mergeCoordinator,
                lifecycleMock.Object,
                harnessRegistryMock.Object,
                Mock.Of<IAgentActivityStreamer>(),
                Mock.Of<IOperationsControlService>(),
                Mock.Of<IOperationsTelemetryService>(),
                new InMemoryTaskAttachmentRepository(TaskRepo),
                NullLogger<TaskOrchestrator>.Instance);
        }

        public async Task SeedEpicAndChildAsync(MergeMode epicMergeMode)
        {
            Epic = await TaskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = Workspace.Id,
                Title = "Billing Epic",
                Description = "Deliver integrated billing.",
                Kind = TaskKind.Epic,
                Status = TaskOverallStatus.Open,
                MergeMode = epicMergeMode,
                WorkflowId = EpicWorkflow.Id,
                CurrentStageId = StandardStageIds.EpicIntegratedBaseline,
                BaseBranch = "main"
            });

            InitialChild = await TaskRepo.CreateAsync(new ForgeTask
            {
                WorkspaceId = Workspace.Id,
                Title = "Billing Core",
                Kind = TaskKind.Task,
                ParentTaskId = Epic.Id,
                Status = TaskOverallStatus.Closed,
                WorkflowId = StandardWorkflow.Id,
                SquashCommitSha = "deadbeef1234567890"
            });

            DependencyStore.AddTask(Epic.Id, Workspace.Id, Epic.Status, isWaitingForHuman: false, kind: TaskKind.Epic);
            DependencyStore.AddTask(InitialChild.Id, Workspace.Id, InitialChild.Status, isWaitingForHuman: false, kind: TaskKind.Task, parentTaskId: Epic.Id);
        }
    }
}
