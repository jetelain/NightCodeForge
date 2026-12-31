using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Tests.Fixtures;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;

namespace NightCodeForge.Core.Tests;

public class Step1254AWorkflowGeneralizationAndPathScopeTests
{
    [Fact]
    public void StandardWorkflowDefinitions_DocsAndSkills_IsValidAndUsesContiguousQueueTiers()
    {
        var workflow = StandardWorkflowDefinitions.CreateDocsAndSkillsWorkflow();

        WorkflowDefinitionValidator.Validate(workflow);

        Assert.Equal(StandardWorkflowDefinitions.DocsAndSkillsCode, workflow.Code);
        Assert.False(workflow.IsDefault);
        Assert.Null(workflow.WorkspaceId);
        Assert.Equal(WorkflowExecutionMode.BranchAndMerge, workflow.ExecutionMode);

        var stages = workflow.Stages.OrderBy(s => s.SequenceOrder).ToList();
        Assert.Equal(4, stages.Count);
        Assert.Equal(StandardStageIds.Implementation, stages[0].StageId);
        Assert.True(stages[0].IsConflictResolutionTarget);
        Assert.True(stages[0].RequiresNonEmptyDiff);
        Assert.Equal(StageQueueTier.Implementation, stages[0].QueueTier);

        Assert.Equal(StandardWorkflowDefinitions.ScopeGuardStageId, stages[1].StageId);
        Assert.Equal(StageImplementationTypes.DeterministicPathScope, stages[1].CsharpImplementationType);
        Assert.Equal(StageQueueTier.Implementation, stages[1].QueueTier);

        Assert.Equal(StandardStageIds.CodeReviewAndFix, stages[2].StageId);
        Assert.Equal(StageQueueTier.CodeReview, stages[2].QueueTier);

        Assert.Equal(StandardWorkflowDefinitions.PostReviewGuardStageId, stages[3].StageId);
        Assert.Equal(StageImplementationTypes.DeterministicComposite, stages[3].CsharpImplementationType);
        Assert.Equal(StageQueueTier.CodeReview, stages[3].QueueTier);
        Assert.Contains("path-scope,security-guardrail", stages[3].ConfigurationJson);
        Assert.Contains("AllowPatterns", stages[3].ConfigurationJson);
        Assert.Contains("DenyPatterns", stages[3].ConfigurationJson);
    }

    [Fact]
    public void StandardWorkflowDefinitions_Standard3Agent_MarksImplementationCapabilities()
    {
        var workflow = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();

        WorkflowDefinitionValidator.Validate(workflow);

        var impl = workflow.Stages.Single(s => s.StageId == StandardStageIds.Implementation);
        Assert.True(impl.IsConflictResolutionTarget);
        Assert.True(impl.RequiresNonEmptyDiff);
        Assert.Equal(WorkflowExecutionMode.BranchAndMerge, workflow.ExecutionMode);
    }

    [Fact]
    public async Task WorkflowPipelineEngine_CustomStageIdsWithoutTaskReview_AdvancesAndTransitionsToReadyAtTerminalStage()
    {
        var step1 = CreateStubAgenticStage("custom-author", StageQueueTier.Implementation, AgentMode.Full);
        var step2 = CreateStubAgenticStage("custom-final-check", StageQueueTier.CodeReview, AgentMode.Review);
        var pipeline = new WorkflowPipeline([step1, step2], WorkflowExecutionMode.BranchAndMerge);
        var task = new ForgeTask { Id = 1, Title = "Docs update", Status = TaskOverallStatus.Open };
        var ctx = new PipelineContext(task, new Workspace { Id = 1, Name = "Repo", RepositoryPath = "." });
        var engine = new WorkflowPipelineEngine();

        var r1 = await engine.ExecuteStepAsync(pipeline, ctx);
        Assert.True(r1.IsSuccess);
        Assert.Equal("custom-final-check", task.CurrentStageId);
        Assert.Equal(TaskOverallStatus.Open, task.Status);

        var r2 = await engine.ExecuteStepAsync(pipeline, ctx);
        Assert.True(r2.IsSuccess);
        Assert.Equal(TaskOverallStatus.Ready, task.Status);
    }

    [Fact]
    public void ResolveConflictResolutionTargetStage_ResolvesExplicitFallbackAndFailsFastOnInvalidConfigs()
    {
        // Explicit target wins even when multiple Full stages exist
        var fullA = CreateStubAgenticStage("author-a", StageQueueTier.Implementation, AgentMode.Full, isConflictTarget: false);
        var fullB = CreateStubAgenticStage("author-b", StageQueueTier.Implementation, AgentMode.Full, isConflictTarget: true);
        Assert.Equal("author-b", new WorkflowPipeline([fullA, fullB]).ResolveConflictResolutionTargetStage().StageId);

        // Single Full agentic fallback when none explicitly marked
        var reviewOnly = CreateStubAgenticStage("review", StageQueueTier.CodeReview, AgentMode.Review);
        Assert.Equal("author-a", new WorkflowPipeline([fullA, reviewOnly]).ResolveConflictResolutionTargetStage().StageId);

        // Ambiguous multiple Full stages throws
        var fullC = CreateStubAgenticStage("author-c", StageQueueTier.Implementation, AgentMode.Full);
        Assert.Throws<WorkflowValidationException>(() =>
            new WorkflowPipeline([fullA, fullC]).ResolveConflictResolutionTargetStage());

        // Zero targets throws
        Assert.Throws<WorkflowValidationException>(() =>
            new WorkflowPipeline([reviewOnly]).ResolveConflictResolutionTargetStage());

        // Multiple explicit targets throws
        var explicitA = CreateStubAgenticStage("e-a", StageQueueTier.Implementation, AgentMode.Full, isConflictTarget: true);
        var explicitB = CreateStubAgenticStage("e-b", StageQueueTier.Implementation, AgentMode.Full, isConflictTarget: true);
        Assert.Throws<WorkflowValidationException>(() =>
            new WorkflowPipeline([explicitA, explicitB]).ResolveConflictResolutionTargetStage());

        // VerifyOnBaseBranch mode throws
        Assert.Throws<WorkflowValidationException>(() =>
            new WorkflowPipeline([explicitA], WorkflowExecutionMode.VerifyOnBaseBranch).ResolveConflictResolutionTargetStage());
    }

    [Fact]
    public async Task DeterministicPathScopeStage_AllowsDocsAndSkillsPaths_AndEmitsTelemetry()
    {
        var diffOut = "M\tdocs/guide.md\nA\tskills/my-skill/SKILL.md\nD\tdocs/old.md\n";
        var statusOut = "?? AGENTS.md\n";
        var (stage, ctx, events) = CreatePathScopeStage(
            StandardWorkflowDefinitions.DefaultDocsAndSkillsAllowPatterns,
            StandardWorkflowDefinitions.DefaultDocsAndSkillsDenyPatterns,
            diffOut,
            statusOut);

        ctx.DataBag.Set(PipelineDataBagKeys.PathScopeViolations, new List<string> { "src/stale.cs" });
        ctx.DataBag.Set(PipelineDataBagKeys.PathScopeRemediationFeedback, "stale feedback");

        var result = await stage.ExecuteAsync(ctx);

        Assert.True(result.IsSuccess);
        var report = ctx.DataBag.Get<PathScopeReport>(PipelineDataBagKeys.PathScopeReport);
        Assert.NotNull(report);
        Assert.True(report!.Passed);
        Assert.Empty(report.Violations);
        Assert.Equal(4, report.CheckedPaths.Count);
        Assert.Null(ctx.DataBag.Get<List<string>>(PipelineDataBagKeys.PathScopeViolations));
        Assert.Null(ctx.DataBag.Get<string>(PipelineDataBagKeys.PathScopeRemediationFeedback));
        Assert.Contains(events, e => e.Kind == AgentActivityKind.DeterministicGateResult &&
                                       Equals(e.Metadata?[AgentActivityMetadataKeys.GateName], DeterministicStageConstants.PathScopeSubStage) &&
                                       Equals(e.Metadata?[AgentActivityMetadataKeys.GatePassed], true));
    }

    [Theory]
    [InlineData("M\tsrc/Program.cs\n", "")]
    [InlineData("A\tsrc/NightCodeForge.Core/New.csproj\n", "")]
    [InlineData("M\tsrc/NightCodeForge.Web/App.razor\n", "")]
    [InlineData("M\tsrc/NightCodeForge.Web/wwwroot/css/theme.css\n", "")]
    [InlineData("M\tsrc/NightCodeForge.Web/wwwroot/app.js\n", "")]
    [InlineData("M\tscripts/deploy.ps1\n", "")]
    [InlineData("M\tscripts/build.sh\n", "")]
    [InlineData("M\t.github/workflows/ci.yml\n", "")]
    [InlineData("M\tDirectory.Build.props\n", "")]
    [InlineData("R100\tsrc/Secret.cs\tdocs/secret.md\n", "")]
    [InlineData("", "?? src/Untracked.cs\n")]
    public async Task DeterministicPathScopeStage_DeniedOrOutOfScopePaths_FailsAndLoopsBack(string diffOut, string statusOut)
    {
        var (stage, ctx, events) = CreatePathScopeStage(
            StandardWorkflowDefinitions.DefaultDocsAndSkillsAllowPatterns,
            StandardWorkflowDefinitions.DefaultDocsAndSkillsDenyPatterns,
            diffOut,
            statusOut);

        var result = await stage.ExecuteAsync(ctx);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);

        var report = ctx.DataBag.Get<PathScopeReport>(PipelineDataBagKeys.PathScopeReport);
        Assert.NotNull(report);
        Assert.False(report!.Passed);
        Assert.NotEmpty(report.Violations);
        Assert.NotNull(report.RemediationFeedback);
        Assert.NotEmpty(report.RemediationFeedback!);
        Assert.NotEmpty(ctx.DataBag.Get<List<string>>(PipelineDataBagKeys.PathScopeViolations) ?? []);
        Assert.Contains(events, e => e.Kind == AgentActivityKind.DeterministicGateResult &&
                                       Equals(e.Metadata?[AgentActivityMetadataKeys.GatePassed], false));
    }

    [Fact]
    public async Task DeterministicPathScopeStage_DenyPatternsTakePrecedenceOverBroadAllowlist()
    {
        var (stage, ctx, _) = CreatePathScopeStage(
            allowPatterns: "**/*",
            denyPatterns: "**/*.cs,**/*.ps1",
            diffOutput: "M\tdocs/readme.md\nM\tsrc/Foo.cs\n",
            statusOutput: "");

        var result = await stage.ExecuteAsync(ctx);

        Assert.False(result.IsSuccess);
        var violations = ctx.DataBag.Get<List<string>>(PipelineDataBagKeys.PathScopeViolations);
        Assert.NotNull(violations);
        Assert.Single(violations!);
        Assert.Equal("src/Foo.cs", violations[0]);
    }

    [Fact]
    public async Task DeterministicPathScopeStage_MissingAllowPatterns_ThrowsWorkflowValidationException()
    {
        var (stage, ctx, _) = CreatePathScopeStage(
            allowPatterns: "",
            denyPatterns: "**/*.cs",
            diffOutput: "",
            statusOutput: "");

        await Assert.ThrowsAsync<WorkflowValidationException>(() => stage.ExecuteAsync(ctx));
    }

    [Fact]
    public async Task CompositeDeterministicStage_PropagatesAllowAndDenyPatternsToPathScopeSubStage()
    {
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("diff --name-status")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "M\tsrc/Bad.cs\n", "", TimeSpan.FromMilliseconds(5)));
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("status --porcelain")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "", "", TimeSpan.FromMilliseconds(5)));

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(envProviderMock.Object);
        services.AddSingleton<IAgentActivityStreamer>(Mock.Of<IAgentActivityStreamer>());
        services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<DeterministicPathScopeStage>>(NullLogger<DeterministicPathScopeStage>.Instance);
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<CompositeDeterministicStage>>(NullLogger<CompositeDeterministicStage>.Instance);
        var sp = services.BuildServiceProvider();

        var registry = new WorkflowStageRegistry();
        var pathResolver = Mock.Of<IWorkspacePathResolver>();
        var compositeDef = new StageDefinition
        {
            StageId = StandardWorkflowDefinitions.PostReviewGuardStageId,
            DisplayName = "Post-Review Scope & Security Guard",
            Kind = WorkflowStageKind.Deterministic,
            CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
            ConfigurationJson = """{"Action":"CompositeVerification","LoopBackStageId":"implementation","FailOnError":true,"TimeoutSeconds":120,"ExtraParameters":{"Stages":"path-scope","AllowPatterns":"docs/**,**/*.md","DenyPatterns":"**/*.cs"}}"""
        };

        var composite = new CompositeDeterministicStage(compositeDef, sp, registry, pathResolver);
        var ctx = new PipelineContext(
            new ForgeTask { Id = 7, Title = "Docs", BaseBranch = "main" },
            new Workspace { Id = 1, Name = "Repo", RepositoryPath = "." });

        var result = await composite.ExecuteAsync(ctx);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Contains("src/Bad.cs", ctx.DataBag.Get<List<string>>(PipelineDataBagKeys.PathScopeViolations) ?? []);
    }

    [Fact]
    public void DefaultBootstrapPromptBuilder_InjectsPathScopeFeedbackOnLoopBack()
    {
        var workflow = StandardWorkflowDefinitions.CreateDocsAndSkillsWorkflow();
        var implDef = workflow.Stages.Single(s => s.StageId == StandardStageIds.Implementation);
        var config = System.Text.Json.JsonSerializer.Deserialize<AgenticStageConfig>(implDef.ConfigurationJson)!;
        var stage = new GenericAgenticStage(implDef.StageId, implDef.DisplayName, config, new ScribanPromptTemplateRenderer(), TimeProvider.System);
        var task = new ForgeTask { Id = 12, Title = "Update skill", BaseBranch = "main", FeatureBranch = "feature/task-12" };
        var ctx = new PipelineContext(task, new Workspace { Id = 1, Name = "Repo", RepositoryPath = "." });
        ctx.DataBag.Set(PipelineDataBagKeys.PathScopeViolations, new List<string> { "src/Bad.cs" });
        ctx.DataBag.Set(PipelineDataBagKeys.PathScopeRemediationFeedback, "Revert src/Bad.cs back to main.");

        var rendered = DefaultBootstrapPromptBuilder.Build(stage, task, ctx);

        Assert.Contains("Revert src/Bad.cs back to main.", rendered);
    }

    [Fact]
    public async Task TaskOrchestrator_DocsAndSkills_InjectedCsEditLoopsBackAndPassesAfterRevert()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DocsRepo",
            RepositoryPath = Path.GetTempPath(),
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile { Id = StandardStageIds.Implementation, HarnessId = "fake", Mode = AgentMode.Full },
                new AgentProfile { Id = StandardStageIds.CodeReviewAndFix, HarnessId = "fake", Mode = AgentMode.Review }
            ]
        });

        var implCalls = 0;
        var sawRemediationFeedback = false;
        var implStage = new GenericAgenticStage(
            StandardStageIds.Implementation,
            "Implementation",
            new AgenticStageConfig { RequiredMode = AgentMode.Full, PromptTemplate = "Run {{ stage.id }}" },
            new ScribanPromptTemplateRenderer(),
            TimeProvider.System)
        {
            QueueTier = StageQueueTier.Implementation,
            IsConflictResolutionTarget = true,
            RequiresNonEmptyDiff = false,
            Handler = (ctx, _) =>
            {
                implCalls++;
                if (implCalls == 2)
                {
                    sawRemediationFeedback = !string.IsNullOrWhiteSpace(ctx.DataBag.Get<string>(PipelineDataBagKeys.PathScopeRemediationFeedback));
                }
                return Task.FromResult(StageExecutionResult.Success());
            }
        };

        var guardCall = 0;
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("diff --name-status")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                guardCall++;
                var output = guardCall == 1 ? "M\tsrc/Oops.cs\nM\tdocs/guide.md\n" : "M\tdocs/guide.md\n";
                return new CommandResult(0, output, "", TimeSpan.FromMilliseconds(5));
            });
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("status --porcelain")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "", "", TimeSpan.FromMilliseconds(5)));

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var scopeGuard = new DeterministicPathScopeStage(
            envProviderMock.Object,
            Mock.Of<IAgentActivityStreamer>(),
            NullLogger<DeterministicPathScopeStage>.Instance,
            new DeterministicStageConfig
            {
                Action = "PathScope",
                LoopBackStageId = StandardStageIds.Implementation,
                FailOnError = true,
                TimeoutSeconds = 60,
                ExtraParameters = new Dictionary<string, string>
                {
                    [DeterministicPathScopeStage.AllowPatternsParam] = StandardWorkflowDefinitions.DefaultDocsAndSkillsAllowPatterns,
                    [DeterministicPathScopeStage.DenyPatternsParam] = StandardWorkflowDefinitions.DefaultDocsAndSkillsDenyPatterns
                }
            },
            StandardWorkflowDefinitions.ScopeGuardStageId,
            "Path-Scope Guardrail")
        {
            QueueTier = StageQueueTier.Implementation
        };

        var pipeline = new WorkflowPipeline([implStage, scopeGuard], WorkflowExecutionMode.BranchAndMerge);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pipeline);

        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Update docs guide",
            Status = TaskOverallStatus.Open,
            MergeMode = MergeMode.Automatic,
            BaseBranch = "main",
            CurrentStageId = StandardStageIds.Implementation
        });
        depStore.AddTask(task.Id, ws.Id, TaskOverallStatus.Open);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyEngine = new DependencyResolutionEngine(depStore),
            LockProvider = new WorkspaceLockProvider(),
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = pipelineProvider.Object,
            JobQueue = new FakeTaskJobQueue(),
            DependencyStore = depStore
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        Assert.Equal(2, implCalls);
        Assert.True(sawRemediationFeedback);
        // 1st run fails on src/Oops.cs -> loopback; 2nd run passes on docs/guide.md; 3rd run is Gate 2 re-verification after fake base sync.
        Assert.Equal(3, guardCall);
    }

    [Fact]
    public async Task TaskOrchestrator_FailingPathScopeReportAtReady_DowngradesAutomaticMergeMode()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DocsRepo",
            RepositoryPath = Path.GetTempPath(),
            DefaultBaseBranch = "main"
        });

        var finalStage = new GenericAgenticStage(
            "final-guard",
            "Final Guard",
            new AgenticStageConfig { RequiredMode = AgentMode.Review, PromptTemplate = "Run {{ stage.id }}" },
            new ScribanPromptTemplateRenderer(),
            TimeProvider.System)
        {
            QueueTier = StageQueueTier.CodeReview,
            Handler = (ctx, _) =>
            {
                ctx.DataBag.Set(PipelineDataBagKeys.PathScopeReport, new PathScopeReport
                {
                    StageId = "final-guard",
                    Passed = false,
                    Violations = [new PathScopeViolation("src/Oops.cs", "Matched deny pattern '**/*.cs'.")],
                    Summary = "1 violation"
                });
                return Task.FromResult(StageExecutionResult.Success());
            }
        };

        var pipeline = new WorkflowPipeline([finalStage], WorkflowExecutionMode.BranchAndMerge);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pipeline);

        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Update docs guide",
            Status = TaskOverallStatus.Open,
            MergeMode = MergeMode.Automatic,
            BaseBranch = "main",
            CurrentStageId = "final-guard"
        });
        depStore.AddTask(task.Id, ws.Id, TaskOverallStatus.Open);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyEngine = new DependencyResolutionEngine(depStore),
            LockProvider = new WorkspaceLockProvider(),
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = pipelineProvider.Object,
            JobQueue = new FakeTaskJobQueue(),
            DependencyStore = depStore
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Ready, persisted!.Status);
        Assert.Equal(MergeMode.ManualReviewRequired, persisted.MergeMode);

        Assert.Contains(persisted.ExecutionLogs, l => l.Message.Contains("Path-scope guardrail recorded 1 violating file(s)"));
        var history = await taskRepo.GetHistoryAsync(task.Id);
        Assert.Contains(history, h => h.ChangeReason != null && h.ChangeReason.Contains("Path-scope guardrail"));
    }

    [Fact]
    public async Task TaskOrchestrator_NonTaskReviewInitialStage_ClaimsGitHubIssueAndAllowsEmptyDiffWhenOptedOut()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DocsRepo",
            RepositoryPath = Path.GetTempPath(),
            DefaultBaseBranch = "main",
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                TaskMirroringEnabled = true,
                CreateGitHubIssuesForLocalTasks = true
            }
        });

        var mirrorMock = new Mock<IGitHubTaskMirrorService>();
        mirrorMock
            .Setup(m => m.TryClaimIssueForExecutionAsync(It.IsAny<ForgeTask>(), It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var initialImpl = new GenericAgenticStage(
            StandardStageIds.Implementation,
            "Implementation",
            new AgenticStageConfig { RequiredMode = AgentMode.Full, PromptTemplate = "Run {{ stage.id }}" },
            new ScribanPromptTemplateRenderer(),
            TimeProvider.System)
        {
            QueueTier = StageQueueTier.Implementation,
            IsConflictResolutionTarget = true,
            RequiresNonEmptyDiff = false,
            Handler = (_, _) => Task.FromResult(StageExecutionResult.Success())
        };

        var pipeline = new WorkflowPipeline([initialImpl], WorkflowExecutionMode.BranchAndMerge);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(It.IsAny<ForgeTask>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pipeline);

        var gitMock = new FakeGitWorkspaceManager { GeneratedDiffStat = "" };
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Empty diff allowed task",
            Status = TaskOverallStatus.Open,
            MergeMode = MergeMode.ManualReviewRequired,
            BaseBranch = "main",
            CurrentStageId = StandardStageIds.Implementation,
            HasExecutionRun = false
        });
        depStore.AddTask(task.Id, ws.Id, TaskOverallStatus.Open);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyEngine = new DependencyResolutionEngine(depStore),
            LockProvider = new WorkspaceLockProvider(),
            GitWorkspaceManager = gitMock,
            PipelineProvider = pipelineProvider.Object,
            JobQueue = new FakeTaskJobQueue(),
            DependencyStore = depStore,
            GitHubTaskMirrorService = mirrorMock.Object
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        mirrorMock.Verify(
            m => m.TryClaimIssueForExecutionAsync(It.Is<ForgeTask>(t => t.Id == task.Id), It.Is<Workspace>(w => w.Id == ws.Id), It.IsAny<CancellationToken>()),
            Times.Once);

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Ready, persisted!.Status);
    }

    private static (DeterministicPathScopeStage Stage, PipelineContext Context, List<AgentActivityEvent> Events) CreatePathScopeStage(
        string allowPatterns,
        string denyPatterns,
        string diffOutput,
        string statusOutput)
    {
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("diff --name-status")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, diffOutput, "", TimeSpan.FromMilliseconds(10)));
        envMock.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.Contains("status --porcelain")), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, statusOutput, "", TimeSpan.FromMilliseconds(10)));

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var events = new List<AgentActivityEvent>();
        var streamerMock = new Mock<IAgentActivityStreamer>();
        streamerMock.Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((ev, _) => events.Add(ev))
            .Returns(Task.CompletedTask);

        var config = new DeterministicStageConfig
        {
            Action = "PathScope",
            LoopBackStageId = StandardStageIds.Implementation,
            FailOnError = true,
            TimeoutSeconds = 120,
            ExtraParameters = new Dictionary<string, string>
            {
                [DeterministicPathScopeStage.AllowPatternsParam] = allowPatterns,
                [DeterministicPathScopeStage.DenyPatternsParam] = denyPatterns
            }
        };

        var stage = new DeterministicPathScopeStage(
            envProviderMock.Object,
            streamerMock.Object,
            NullLogger<DeterministicPathScopeStage>.Instance,
            config,
            StandardWorkflowDefinitions.ScopeGuardStageId,
            "Path-Scope Guardrail");

        var ctx = new PipelineContext(
            new ForgeTask { Id = 42, Title = "Docs task", BaseBranch = "main" },
            new Workspace { Id = 1, Name = "Repo", RepositoryPath = "." });

        return (stage, ctx, events);
    }

    [Theory]
    [InlineData("feature/$(id)", "git -c core.quotepath=false diff --name-status 'feature/$(id)...HEAD'")]
    [InlineData("feature/`whoami`", "git -c core.quotepath=false diff --name-status 'feature/`whoami`...HEAD'")]
    [InlineData("feature/$VAR", "git -c core.quotepath=false diff --name-status 'feature/$VAR...HEAD'")]
    [InlineData("feature/it's", "git -c core.quotepath=false diff --name-status 'feature/it'\\''s...HEAD'")]
    public void DeterministicPathScopeStage_BuildDiffCommand_PosixQuotesShellMetacharacters(
        string baseBranch,
        string expectedCommand)
    {
        var command = DeterministicPathScopeStage.BuildDiffCommand(baseBranch);
        Assert.Equal(expectedCommand, command);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-c")]
    [InlineData("--output=/tmp/pwn")]
    [InlineData("main\nrm -rf /")]
    [InlineData("main\tevil")]
    [InlineData("main foo")]
    [InlineData("branch\\")]
    [InlineData("a..b")]
    [InlineData("main@{0}")]
    [InlineData("/refs/heads/main")]
    [InlineData("main/")]
    [InlineData("main.")]
    [InlineData("main.lock")]
    public void DeterministicPathScopeStage_BuildDiffCommand_RejectsMalformedOrOptionInjectingRefs(string invalidRef)
    {
        Assert.Throws<WorkflowValidationException>(() => DeterministicPathScopeStage.BuildDiffCommand(invalidRef));
    }

    [Fact]
    public async Task DeterministicPathScopeStage_ExecuteAsync_RejectsInjectedBaseBranchBeforeExecuting()
    {
        var executed = false;
        var envMock = new Mock<IExecutionEnvironment>();
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => executed = true)
            .ReturnsAsync(new CommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5)));

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var config = new DeterministicStageConfig
        {
            Action = "PathScope",
            LoopBackStageId = StandardStageIds.Implementation,
            FailOnError = true,
            TimeoutSeconds = 120,
            ExtraParameters = new Dictionary<string, string>
            {
                [DeterministicPathScopeStage.AllowPatternsParam] = "docs/**"
            }
        };

        var stage = new DeterministicPathScopeStage(
            envProviderMock.Object,
            Mock.Of<IAgentActivityStreamer>(),
            NullLogger<DeterministicPathScopeStage>.Instance,
            config,
            StandardWorkflowDefinitions.ScopeGuardStageId,
            "Path-Scope Guardrail");

        var ctx = new PipelineContext(
            new ForgeTask { Id = 99, Title = "Bad ref", BaseBranch = "--output=/tmp/evil" },
            new Workspace { Id = 1, Name = "Repo", RepositoryPath = "." });

        await Assert.ThrowsAsync<WorkflowValidationException>(() => stage.ExecuteAsync(ctx));
        Assert.False(executed);
    }

    private static GenericAgenticStage CreateStubAgenticStage(
        string stageId,
        StageQueueTier tier,
        AgentMode mode,
        bool isConflictTarget = false)
    {
        return new GenericAgenticStage(
            stageId,
            stageId,
            new AgenticStageConfig { RequiredMode = mode, PromptTemplate = "Run {{ stage.id }}" },
            new ScribanPromptTemplateRenderer(),
            TimeProvider.System)
        {
            QueueTier = tier,
            IsConflictResolutionTarget = isConflictTarget,
            Handler = (_, _) => Task.FromResult(StageExecutionResult.Success())
        };
    }
}
