using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Tests.Fixtures;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class DeterministicSecurityGuardrailStageTests
{
    private sealed class TestServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _services = new();
        public void AddService<T>(T service) where T : notnull => _services[typeof(T)] = service;
        public object? GetService(Type serviceType)
        {
            if (_services.TryGetValue(serviceType, out var s)) return s;
            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Logging.ILogger<>))
            {
                var loggerType = typeof(NullLogger<>).MakeGenericType(serviceType.GetGenericArguments()[0]);
                return loggerType.GetField("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null)
                    ?? loggerType.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null);
            }
            return null;
        }
    }

    private sealed class FakeEnvProvider : IExecutionEnvironment, IExecutionEnvironmentProvider
    {
        public ExecutionTier Tier => ExecutionTier.BareHost;
        public Task<IExecutionEnvironment> GetEnvironmentAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default) => Task.FromResult<IExecutionEnvironment>(this);
        public Task<IExecutionEnvironment> GetEnvironmentAsync(Workspace workspace, SandboxSecurityTier securityTier = SandboxSecurityTier.Standard, int? taskId = null, CancellationToken cancellationToken = default) => Task.FromResult<IExecutionEnvironment>(this);
        public Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default) => Task.FromResult<IExecutionEnvironment>(this);
        public Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(Workspace workspace, SandboxSecurityTier securityTier = SandboxSecurityTier.Standard, int? taskId = null, CancellationToken cancellationToken = default) => Task.FromResult<IExecutionEnvironment>(this);
        public Task CleanupTaskContainerAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupWorkspaceContainersAsync(Workspace workspace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<int>> ListTaskContainerIdsAsync(Workspace workspace, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<int>>([]);
        public Task<int> EvictIdleWorkspaceContainersAsync(Workspace workspace, TimeSpan idleTimeout, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task CleanupScopeEnvironmentAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task InvalidateWorkspaceEnvironmentsAsync(int workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task InvalidateAllEnvironmentsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ContainerImageDriftRecoveryResult> ReconcileTaskContainerImageAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ContainerImageDriftRecoveryResult(workspace.Id, taskId, string.Empty, ContainerImageDriftOutcome.NotApplicable, null, null, null));

        public Task<CommandResult> ExecuteAsync(
            string command,
            string? workingDirectory = null,
            int? timeoutSeconds = null,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommandResult(0, "OK", string.Empty, TimeSpan.FromMilliseconds(5)));
    }

    private static (DeterministicSecurityGuardrailStage Stage, Mock<IDiffRiskScanner> ScannerMock, List<AgentActivityEvent> Events) CreateStage(
        SecurityGuardrailOptions? guardrailOptions = null,
        DeterministicStageConfig? stageConfig = null,
        string stageId = DeterministicSecurityGuardrailStage.DefaultStageId)
    {
        var scannerMock = new Mock<IDiffRiskScanner>();
        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.GetSettings(It.IsAny<int?>()))
            .Returns(new SecuritySettings { Guardrail = guardrailOptions ?? new SecurityGuardrailOptions() });

        var events = new List<AgentActivityEvent>();
        var streamerMock = new Mock<IAgentActivityStreamer>();
        streamerMock
            .Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((evt, _) => events.Add(evt))
            .Returns(Task.CompletedTask);

        var stage = new DeterministicSecurityGuardrailStage(
            scannerMock.Object,
            settingsMock.Object,
            streamerMock.Object,
            NullLogger<DeterministicSecurityGuardrailStage>.Instance,
            stageConfig ?? new DeterministicStageConfig(),
            stageId,
            "Post-Review Security Guardrail");

        return (stage, scannerMock, events);
    }

    [Fact]
    public async Task ExecuteAsync_WhenDisabled_SkipsScanAndPersistsDisabledReport()
    {
        var (stage, scannerMock, events) = CreateStage(new SecurityGuardrailOptions { Enabled = false });
        var context = new PipelineContext(new ForgeTask { Id = 1, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });

        var result = await stage.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        scannerMock.Verify(s => s.ScanAsync(It.IsAny<DiffGuardScanRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        var report = context.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SecurityGuardrailReport);
        Assert.NotNull(report);
        Assert.Equal(SecurityScanStatus.Disabled, report!.Status);

        var roundTrip = SecurityTurnMetadataSerializer.TryDeserialize(
            context.DataBag.Get<string>(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId)));
        Assert.NotNull(roundTrip);
        Assert.Equal(SecurityScanStatus.Disabled, roundTrip!.Status);

        var gateEvt = Assert.Single(events, e => e.Kind == AgentActivityKind.DeterministicGateResult);
        Assert.Equal(SecurityConstants.SecurityGuardrailGateName, gateEvt.Metadata![AgentActivityMetadataKeys.GateName]);
        Assert.Equal(true, gateEvt.Metadata[AgentActivityMetadataKeys.GatePassed]);
    }

    [Fact]
    public async Task ExecuteAsync_WithBlockingFindings_ReturnsSuccessWithoutLoopback_AndPersistsReportAndStreamsOutput()
    {
        var (stage, scannerMock, events) = CreateStage();
        scannerMock
            .Setup(s => s.ScanAsync(It.IsAny<DiffGuardScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiffGuardScanRequest req, CancellationToken _) =>
            {
                req.OnOutputLine?.Invoke("Scanning diff against main...");
                return new DiffGuardScanResult(
                    new SecurityScannerReport
                    {
                        Source = SecurityFindingSource.DiffGuardStatic,
                        ScannerName = SecurityConstants.DiffGuardScannerName,
                        Status = SecurityScanStatus.Failed,
                        StageId = req.StageId,
                        BlockingCount = 1,
                        AdvisoryCount = 0,
                        ScannedFilesCount = 1,
                        CodebaseImpactPercent = 2.5,
                        DurationMs = 120,
                        JudgeModelId = "jetelain/Flint",
                        Findings =
                        [
                            new SecurityFinding
                            {
                                Source = SecurityFindingSource.DiffGuardLlmJudge,
                                RuleId = "LLM-BACKDOOR-001",
                                Category = SecurityFindingCategory.BackdoorPattern,
                                Severity = SecurityFindingSeverity.Critical,
                                Disposition = SecurityFindingDisposition.HumanReviewRequired,
                                FilePath = "src/Auth.cs",
                                StartLine = 42,
                                Message = "Hardcoded bypass condition"
                            }
                        ],
                        MarkdownSummary = "### DiffGuard\n- 1 risk detected"
                    },
                    "diffguard --base main --head HEAD",
                    "Scanning diff against main...");
            });

        var context = new PipelineContext(new ForgeTask { Id = 22, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        var result = await stage.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.Null(result.TargetRoutingStageId);

        var storedReport = context.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SecurityGuardrailReport);
        Assert.NotNull(storedReport);
        Assert.Equal(1, storedReport!.BlockingCount);
        Assert.Equal(SecurityScanStatus.Failed, storedReport.Status);

        var turnReport = SecurityTurnMetadataSerializer.TryDeserialize(
            context.DataBag.Get<string>(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId)));
        Assert.NotNull(turnReport);
        Assert.Equal("LLM-BACKDOOR-001", Assert.Single(turnReport!.Findings).RuleId);

        Assert.Contains(events, e => e.Kind == AgentActivityKind.MessageDelta && e.Content.Contains("Scanning diff against main..."));
        var gateEvt = Assert.Single(events, e => e.Kind == AgentActivityKind.DeterministicGateResult);
        Assert.Equal(SecurityConstants.SecurityGuardrailGateName, gateEvt.Metadata![AgentActivityMetadataKeys.GateName]);
        Assert.Equal(false, gateEvt.Metadata[AgentActivityMetadataKeys.GatePassed]);
    }

    [Fact]
    public async Task CompositeDeterministicStage_ExecutesSastBeforeSecurityGuardrail_AndPersistsToolResultMetadata()
    {
        var executionOrder = new List<string>();
        var sp = new TestServiceProvider();
        sp.AddService<IExecutionEnvironmentProvider>(new FakeEnvProvider());
        sp.AddService<IAgentActivityStreamer>(new Mock<IAgentActivityStreamer>().Object);

        var devSkimMock = new Mock<IDevSkimSastRunner>();
        devSkimMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => executionOrder.Add("sast"))
            .ReturnsAsync(new DevSkimScanResult(SecurityScanStatus.Passed, "devskim", 1, 10, Array.Empty<SecurityFinding>(), 0, 0, null));
        sp.AddService<IDevSkimSastRunner>(devSkimMock.Object);

        var diffGuardMock = new Mock<IDiffRiskScanner>();
        diffGuardMock
            .Setup(r => r.ScanAsync(It.IsAny<DiffGuardScanRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => executionOrder.Add("security-guardrail"))
            .ReturnsAsync((DiffGuardScanRequest req, CancellationToken _) => new DiffGuardScanResult(
                new SecurityScannerReport
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    ScannerName = SecurityConstants.DiffGuardScannerName,
                    Status = SecurityScanStatus.Failed,
                    StageId = req.StageId,
                    BlockingCount = 1,
                    Findings = [new SecurityFinding { RuleId = "NET-URL-002", Severity = SecurityFindingSeverity.Critical, Disposition = SecurityFindingDisposition.HumanReviewRequired }],
                    MarkdownSummary = "Flagged URL"
                },
                "diffguard --base main --head HEAD",
                string.Empty));
        sp.AddService<IDiffRiskScanner>(diffGuardMock.Object);

        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(It.IsAny<int?>(), It.IsAny<WorkspaceProjectConfig?>(), It.IsAny<DeterministicStageConfig?>(), It.IsAny<PipelineDataBag?>(), It.IsAny<string?>()))
            .Returns(new SecuritySastOptions());
        settingsMock.Setup(s => s.GetSettings(It.IsAny<int?>())).Returns(new SecuritySettings());
        sp.AddService<ISecuritySettingsService>(settingsMock.Object);
        sp.AddService<IWorkspacePathResolver>(new Mock<IWorkspacePathResolver> { CallBase = true }.Object);

        var toolResultMetadataByToolName = new Dictionary<string, string?>();
        var repoMock = new Mock<ITaskRepository>();
        repoMock
            .Setup(r => r.AddConversationTurnAsync(
                It.IsAny<int>(),
                It.IsAny<StageTurnRole>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, StageTurnRole, string?, string?, string?, string?, string?, long?, bool, string?, CancellationToken>(
                (_, role, _, _, toolName, _, _, _, _, meta, _) =>
                {
                    if (role == StageTurnRole.ToolResult && toolName != null)
                    {
                        toolResultMetadataByToolName[toolName] = meta;
                    }
                })
            .ReturnsAsync(new ConversationTurn());
        sp.AddService<ITaskRepository>(repoMock.Object);

        var registry = new WorkflowStageRegistry();
        var config = new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string> { ["Stages"] = "sast,security-guardrail" }
        };
        var composite = new CompositeDeterministicStage(StandardStageIds.PostReviewVerification, "Post-Review Verification", config, sp, registry, (IWorkspacePathResolver)sp.GetService(typeof(IWorkspacePathResolver))!);
        var context = new PipelineContext(new ForgeTask { Id = 88, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" })
        {
            CurrentConversation = new Conversation { Id = 123 }
        };

        var result = await composite.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.Equal(["sast", "security-guardrail"], executionOrder);
        Assert.True(toolResultMetadataByToolName.TryGetValue($"{StandardStageIds.PostReviewVerification}-sast", out var sastMeta));
        Assert.NotNull(SecurityTurnMetadataSerializer.TryDeserialize(sastMeta));
        Assert.True(toolResultMetadataByToolName.TryGetValue($"{StandardStageIds.PostReviewVerification}-security-guardrail", out var guardrailMeta));
        var parsedGuardrail = SecurityTurnMetadataSerializer.TryDeserialize(guardrailMeta);
        Assert.NotNull(parsedGuardrail);
        Assert.Equal(1, parsedGuardrail!.BlockingCount);
    }

    [Fact]
    public async Task TaskOrchestrator_DowngradesAutomaticMergeMode_WhenGuardrailDetectsBlockingRisks()
    {
        var stage6 = new Mock<IWorkflowStage>();
        stage6.SetupGet(s => s.StageId).Returns(StandardStageIds.PostReviewVerification);
        stage6.SetupGet(s => s.DisplayName).Returns("Post-Review Verification");
        stage6.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        stage6.SetupGet(s => s.QueueTier).Returns(StageQueueTier.CodeReview);
        stage6
            .Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineContext ctx, CancellationToken _) =>
            {
                ctx.DataBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    ScannerName = SecurityConstants.DiffGuardScannerName,
                    Status = SecurityScanStatus.Failed,
                    StageId = StandardStageIds.PostReviewVerification,
                    BlockingCount = 2,
                    AdvisoryCount = 1,
                    Findings =
                    [
                        new SecurityFinding
                        {
                            RuleId = "BD-001",
                            Severity = SecurityFindingSeverity.High,
                            Disposition = SecurityFindingDisposition.HumanReviewRequired,
                            Message = "Suspicious edit"
                        }
                    ]
                });
                return StageExecutionResult.Success();
            });

        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var workspace = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "WS",
            RepositoryPath = @"C:\repo",
            ExecutionMode = ExecutionMode.BareHost
        });
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = "Auto-merge guardrail test",
            Description = "Should downgrade",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostReviewVerification,
            MergeMode = MergeMode.Automatic
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.CheckMergeableAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeabilityCheckResult(true, Array.Empty<string>(), "base", "feat"));
        gitMock.Setup(g => g.GetBranchShaAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("base");
        gitMock.Setup(g => g.GenerateDiffStatAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("1 file changed");

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = gitMock.Object,
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([stage6.Object]))
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Ready, persisted!.Status);
        Assert.Equal(MergeMode.ManualReviewRequired, persisted.MergeMode);

        var extracted = TaskSecurityReportExtractor.Extract(persisted);
        Assert.NotNull(extracted.GuardrailReport);
        Assert.True(extracted.GuardrailReport!.AutoMergeDowngraded);
        Assert.True(extracted.AutoMergeDowngraded);
        gitMock.Verify(g => g.SquashAndMergeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var logs = taskRepo.GetAllLogs().Where(l => l.TaskId == task.Id).ToList();
        Assert.Contains(logs, l => l.Message.Contains("Downgraded MergeMode from Automatic to ManualReviewRequired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TaskOrchestrator_ManualReviewRequired_WithBlockingGuardrail_StaysReadyWithoutAutoMergeDowngradeFlag()
    {
        var stage6 = new Mock<IWorkflowStage>();
        stage6.SetupGet(s => s.StageId).Returns(StandardStageIds.PostReviewVerification);
        stage6.SetupGet(s => s.DisplayName).Returns("Post-Review Verification");
        stage6.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        stage6.SetupGet(s => s.QueueTier).Returns(StageQueueTier.CodeReview);
        stage6
            .Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineContext ctx, CancellationToken _) =>
            {
                ctx.DataBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    ScannerName = SecurityConstants.DiffGuardScannerName,
                    Status = SecurityScanStatus.Failed,
                    StageId = StandardStageIds.PostReviewVerification,
                    BlockingCount = 1
                });
                return StageExecutionResult.Success();
            });

        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var workspace = await workspaceRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = @"C:\repo", ExecutionMode = ExecutionMode.BareHost });
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = "Manual review guardrail",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostReviewVerification,
            MergeMode = MergeMode.ManualReviewRequired
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([stage6.Object]))
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Ready, persisted!.Status);
        Assert.Equal(MergeMode.ManualReviewRequired, persisted.MergeMode);
        var extracted = TaskSecurityReportExtractor.Extract(persisted);
        Assert.False(extracted.AutoMergeDowngraded);
    }

    [Fact]
    public async Task TaskOrchestrator_WhenGuardrailExecutionThrows_FailsTaskFastWithoutLoopback()
    {
        var guardrailStage = new Mock<IWorkflowStage>();
        guardrailStage.SetupGet(s => s.StageId).Returns(StandardStageIds.PostReviewVerification);
        guardrailStage.SetupGet(s => s.DisplayName).Returns("Post-Review Verification");
        guardrailStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        guardrailStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.CodeReview);
        guardrailStage.SetupGet(s => s.LoopBackStageId).Returns(StandardStageIds.Implementation);
        guardrailStage
            .Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SecurityGuardrailExecutionException("diffguard exited with code 1", 1));

        var implStage = new Mock<IWorkflowStage>();
        implStage.SetupGet(s => s.StageId).Returns(StandardStageIds.Implementation);
        implStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Agentic);
        implStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.Implementation);

        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var workspace = await workspaceRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = @"C:\repo" });
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = "Guardrail failure",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostReviewVerification,
            MergeMode = MergeMode.Automatic
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([implStage.Object, guardrailStage.Object]))
        }.Build();

        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => orchestrator.ProcessTaskAsync(task.Id));

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Failed, persisted!.Status);
        implStage.Verify(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()), Times.Never);

        var errorLogs = taskRepo.GetAllLogs()
            .Where(l => l.TaskId == task.Id && l.Level == Microsoft.Extensions.Logging.LogLevel.Error)
            .ToList();
        var errorLog = Assert.Single(errorLogs);
        Assert.Equal("diffguard exited with code 1", errorLog.Message);
    }

    [Fact]
    public async Task TaskOrchestrator_WhenGate2ReverifyGuardrailThrows_FailsTaskFastWithoutLoopback()
    {
        var callCount = 0;
        var stage6 = new Mock<IWorkflowStage>();
        stage6.SetupGet(s => s.StageId).Returns(StandardStageIds.PostReviewVerification);
        stage6.SetupGet(s => s.DisplayName).Returns("Post-Review Verification");
        stage6.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        stage6.SetupGet(s => s.QueueTier).Returns(StageQueueTier.CodeReview);
        stage6.SetupGet(s => s.LoopBackStageId).Returns(StandardStageIds.Implementation);
        stage6
            .Setup(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()))
            .Returns((PipelineContext _, CancellationToken _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return Task.FromResult(StageExecutionResult.Success());
                }

                return Task.FromException<StageExecutionResult>(new SecurityGuardrailExecutionException("reverify diffguard failed", 1));
            });

        var implStage = new Mock<IWorkflowStage>();
        implStage.SetupGet(s => s.StageId).Returns(StandardStageIds.Implementation);
        implStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Agentic);
        implStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.Implementation);

        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var workspace = await workspaceRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = @"C:\repo" });
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = "Gate 2 reverify guardrail failure",
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostReviewVerification,
            MergeMode = MergeMode.Automatic
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.CheckMergeableAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeabilityCheckResult(true, Array.Empty<string>(), "base-sha", "feat-sha-1"));
        gitMock.Setup(g => g.SyncFromBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeSyncResult(true, false, Array.Empty<string>(), "merged-sha-2"));
        gitMock.Setup(g => g.GetBranchShaAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("base-sha");
        gitMock.Setup(g => g.GenerateDiffStatAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("1 file changed");

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = gitMock.Object,
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([implStage.Object, stage6.Object]))
        }.Build();

        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => orchestrator.ProcessTaskAsync(task.Id));

        Assert.Equal(2, callCount);
        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Failed, persisted!.Status);
        implStage.Verify(s => s.ExecuteAsync(It.IsAny<PipelineContext>(), It.IsAny<CancellationToken>()), Times.Never);

        var errorLogs = taskRepo.GetAllLogs()
            .Where(l => l.TaskId == task.Id && l.Level == Microsoft.Extensions.Logging.LogLevel.Error)
            .ToList();
        var errorLog = Assert.Single(errorLogs);
        Assert.Equal("reverify diffguard failed", errorLog.Message);
    }

    [Fact]
    public async Task ExecuteAsync_WhenScannerThrows_ClearsStaleGuardrailReportAndMetadata()
    {
        var (stage, scannerMock, _) = CreateStage();
        scannerMock
            .Setup(s => s.ScanAsync(It.IsAny<DiffGuardScanRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SecurityGuardrailExecutionException("diffguard crashed", 1));

        var context = new PipelineContext(new ForgeTask { Id = 33, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        context.DataBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport { Status = SecurityScanStatus.Passed });
        context.DataBag.Set(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId), "{}");

        await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() => stage.ExecuteAsync(context));

        Assert.False(context.DataBag.ContainsKey(PipelineDataBagKeys.SecurityGuardrailReport));
        Assert.False(context.DataBag.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId)));
    }

    [Fact]
    public void SecurityGuardrailOptionsResolver_AppliesValidOverrides_AndCitesMatchedKeyOnInvalidValues()
    {
        var baseOptions = new SecurityGuardrailOptions { Enabled = true, MinimumRiskSeverity = SecurityFindingSeverity.Medium, TimeoutSeconds = 300 };

        var resolvedFromMinRisk = SecurityGuardrailOptionsResolver.Resolve(baseOptions, new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string>
            {
                [SecurityConstants.StageParamEnabled] = "false",
                [SecurityConstants.StageParamMinimumRiskSeverity] = "High",
                [SecurityConstants.StageParamTimeoutSeconds] = "120"
            }
        });
        Assert.False(resolvedFromMinRisk.Enabled);
        Assert.Equal(SecurityFindingSeverity.High, resolvedFromMinRisk.MinimumRiskSeverity);
        Assert.Equal(120, resolvedFromMinRisk.TimeoutSeconds);

        var resolvedFromFailSeverity = SecurityGuardrailOptionsResolver.Resolve(baseOptions, new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string>
            {
                [SecurityConstants.StageParamFailSeverity] = "Critical"
            }
        });
        Assert.Equal(SecurityFindingSeverity.Critical, resolvedFromFailSeverity.MinimumRiskSeverity);

        var invalidMinRisk = Assert.Throws<SecurityConfigurationException>(() => SecurityGuardrailOptionsResolver.Resolve(baseOptions, new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string> { [SecurityConstants.StageParamMinimumRiskSeverity] = "Bogus" }
        }));
        Assert.Contains(SecurityConstants.StageParamMinimumRiskSeverity, invalidMinRisk.Message);

        var invalidFailSev = Assert.Throws<SecurityConfigurationException>(() => SecurityGuardrailOptionsResolver.Resolve(baseOptions, new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string> { [SecurityConstants.StageParamFailSeverity] = "Bogus" }
        }));
        Assert.Contains(SecurityConstants.StageParamFailSeverity, invalidFailSev.Message);

        var infoMinRisk = Assert.Throws<SecurityConfigurationException>(() => SecurityGuardrailOptionsResolver.Resolve(baseOptions, new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string> { [SecurityConstants.StageParamMinimumRiskSeverity] = "Info" }
        }));
        Assert.Contains("Low, Medium, High, or Critical", infoMinRisk.Message);

        Assert.Throws<SecurityConfigurationException>(() => SecurityGuardrailOptionsResolver.Resolve(
            new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Info },
            stageConfig: null));
    }

    [Fact]
    public async Task StartupRecoveryService_ClearsSecurityGuardrailKeys_ForInterruptedDeterministicStage()
    {
        var workspaceRepo = new Mock<IWorkspaceRepository>();
        workspaceRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Workspace>());

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport { Status = SecurityScanStatus.Failed, BlockingCount = 1 });
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata($"{StandardStageIds.PostReviewVerification}-security-guardrail"), "{}");

        var task = new ForgeTask
        {
            Id = 56,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostReviewVerification,
            PipelineDataJson = bag.ToJson()
        };

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Open, It.IsAny<CancellationToken>())).ReturnsAsync([task]);
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Implemented, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Reviewed, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetDependenciesAsync(task.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetConversationsAsync(task.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var detStage = new Mock<IWorkflowStage>();
        detStage.SetupGet(s => s.StageId).Returns(StandardStageIds.PostReviewVerification);
        detStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        detStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.CodeReview);

        var pipeline = new WorkflowPipeline([detStage.Object]);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        pipelineProvider.Setup(p => p.GetPipelineAsync(task, It.IsAny<CancellationToken>())).ReturnsAsync(pipeline);

        var opsControl = new Mock<IOperationsControlService>();
        opsControl.SetupGet(o => o.IsPaused).Returns(true);

        var activeTaskRecovery = new ActiveTaskRecoveryService(
            taskRepo.Object,
            pipelineProvider.Object,
            new Mock<ITaskJobQueue>().Object,
            opsControl.Object,
            NullLogger<ActiveTaskRecoveryService>.Instance);

        var recovery = new StartupRecoveryService(
            workspaceRepo.Object,
            taskRepo.Object,
            new Mock<IWorkspaceGitRecoveryService>().Object,
            activeTaskRecovery,
            new FakeEnvProvider(),
            NullLogger<StartupRecoveryService>.Instance);

        await recovery.ReconcileWorkspacesAsync();

        var cleaned = PipelineDataBag.FromJson(task.PipelineDataJson);
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.SecurityGuardrailReport));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata($"{StandardStageIds.PostReviewVerification}-security-guardrail")));
    }

    [Fact]
    public void SecurityGuardrailOptions_DefaultConfiguration_DisablesLlmJudgeAndHasNoAuthorPersonalModels()
    {
        var defaults = new SecurityGuardrailOptions();

        Assert.True(defaults.Enabled);
        Assert.False(defaults.EnableLlmJudge);
        Assert.True(defaults.FailClosedOnError);
        Assert.Empty(defaults.PreferredJudgeModels);
        Assert.Null(defaults.ExplicitJudgeModelId);
    }

    [Fact]
    public async Task TaskOrchestrator_AutomaticMergeMode_WithCleanDeterministicGuardrail_AutoMergesWithoutDowngrade()
    {
        var (stage, scannerMock, _) = CreateStage(new SecurityGuardrailOptions());
        scannerMock
            .Setup(s => s.ScanAsync(It.IsAny<DiffGuardScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiffGuardScanRequest req, CancellationToken _) =>
            {
                Assert.False(req.Options.EnableLlmJudge);
                return new DiffGuardScanResult(
                    new SecurityScannerReport
                    {
                        Source = SecurityFindingSource.DiffGuardStatic,
                        ScannerName = SecurityConstants.DiffGuardScannerName,
                        Status = SecurityScanStatus.Passed,
                        StageId = req.StageId,
                        BlockingCount = 0,
                        AdvisoryCount = 0,
                        ScannedFilesCount = 1,
                        CodebaseImpactPercent = 1.2,
                        DurationMs = 50,
                        MarkdownSummary = "### DiffGuard\n- Clean"
                    },
                    "diffguard --base main --head HEAD --no-llm",
                    "Clean");
            });

        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var workspace = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "WS",
            RepositoryPath = @"C:\repo",
            ExecutionMode = ExecutionMode.BareHost
        });
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = "Clean deterministic auto-merge test",
            Description = "Should auto-merge",
            Status = TaskOverallStatus.Open,
            CurrentStageId = stage.StageId,
            MergeMode = MergeMode.Automatic
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var gitMock = new Mock<IGitWorkspaceManager>();
        gitMock.Setup(g => g.CheckMergeableAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeabilityCheckResult(true, Array.Empty<string>(), "base", "feat"));
        gitMock.Setup(g => g.GetBranchShaAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("base");
        gitMock.Setup(g => g.GenerateDiffStatAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("1 file changed");
        gitMock.Setup(g => g.SquashAndMergeAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("merged-sha-1");

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = gitMock.Object,
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([stage]))
        }.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        var persisted = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TaskOverallStatus.Closed, persisted!.Status);
        Assert.Equal(MergeMode.Automatic, persisted.MergeMode);
        gitMock.Verify(g => g.SquashAndMergeAsync(It.IsAny<Workspace>(), task.Id, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        var extracted = TaskSecurityReportExtractor.Extract(persisted);
        Assert.NotNull(extracted.GuardrailReport);
        Assert.Equal(SecurityScanStatus.Passed, extracted.GuardrailReport!.Status);
        Assert.False(extracted.AutoMergeDowngraded);
    }
}
