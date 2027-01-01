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

public class DeterministicSastStageTests
{
    private sealed class FakeEnvProvider : IExecutionEnvironment, IExecutionEnvironmentProvider
    {
        public ExecutionTier Tier => ExecutionTier.BareHost;
        public CommandResult NextResult { get; set; } = new(0, "OK", string.Empty, TimeSpan.FromMilliseconds(10));
        public string? LastCommand { get; private set; }
        public int? LastTimeoutSeconds { get; private set; }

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
            CancellationToken cancellationToken = default)
        {
            LastCommand = command;
            LastTimeoutSeconds = timeoutSeconds;
            return Task.FromResult(NextResult);
        }
    }

    private static (DeterministicSastStage Stage, Mock<IDevSkimSastRunner> RunnerMock, List<AgentActivityEvent> Events) CreateStage(
        SecuritySastOptions? resolvedOptions = null,
        FakeEnvProvider? env = null,
        DeterministicStageConfig? stageConfig = null,
        string stageId = DeterministicSastStage.DefaultStageId)
    {
        var runnerMock = new Mock<IDevSkimSastRunner>();
        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(
                It.IsAny<int?>(),
                It.IsAny<WorkspaceProjectConfig?>(),
                It.IsAny<DeterministicStageConfig?>(),
                It.IsAny<PipelineDataBag?>(),
                It.IsAny<string?>()))
            .Returns((int? _, WorkspaceProjectConfig? repoCfg, DeterministicStageConfig? cfg, PipelineDataBag? bag, string? cmdOverride) =>
                SecuritySastOptionsResolver.Resolve(resolvedOptions ?? new SecuritySastOptions(), null, repoCfg, cfg, bag, cmdOverride));

        var events = new List<AgentActivityEvent>();
        var streamerMock = new Mock<IAgentActivityStreamer>();
        streamerMock
            .Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((evt, _) => events.Add(evt))
            .Returns(Task.CompletedTask);

        var stage = new DeterministicSastStage(
            env ?? new FakeEnvProvider(),
            runnerMock.Object,
            settingsMock.Object,
            new Mock<IWorkspacePathResolver> { CallBase = true }.Object,
            streamerMock.Object,
            NullLogger<DeterministicSastStage>.Instance,
            stageConfig ?? new DeterministicStageConfig(),
            stageId,
            "Deterministic SAST");

        return (stage, runnerMock, events);
    }

    [Fact]
    public async Task ExecuteAsync_WhenBlockingFindingsPresent_FailsAndRoutesLoopbackAndWritesMetadataEnvelope()
    {
        var (stage, runnerMock, events) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim analyze -I /repo -O /tmp/out.sarif -f sarif",
                ScannedFilesCount: 2,
                DurationMs: 42,
                Findings:
                [
                    new SecurityFinding
                    {
                        Source = SecurityFindingSource.DevSkimSast,
                        RuleId = "DS126858",
                        Title = "Weak hash",
                        Category = SecurityFindingCategory.SecurityVulnerability,
                        Severity = SecurityFindingSeverity.High,
                        Disposition = SecurityFindingDisposition.AgentLoopback,
                        FilePath = "src/Hash.cs",
                        StartLine = 12,
                        Message = "MD5.Create() used",
                        Recommendation = "Use SHA256",
                        AllowlistTarget = "DS126858"
                    }
                ],
                TotalBlockingCount: 1,
                TotalAdvisoryCount: 0,
                RawOutput: string.Empty));

        var task = new ForgeTask { Id = 10, WorkspaceId = 1 };
        var workspace = new Workspace { Id = 1, RepositoryPath = @"C:\repo" };
        var context = new PipelineContext(task, workspace);

        var result = await stage.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Equal(SecurityConstants.SastGateStatusFailed, context.DataBag.Get<string>(PipelineDataBagKeys.SastGateStatus));
        Assert.Contains("DS126858", context.DataBag.Get<string>(PipelineDataBagKeys.SastFailureReason));
        Assert.Contains("src/Hash.cs:12", context.DataBag.Get<string>(PipelineDataBagKeys.SastFailureReason));

        var report = context.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SastReport);
        Assert.NotNull(report);
        Assert.Equal(SecurityScanStatus.Failed, report!.Status);
        Assert.Equal(1, report.BlockingCount);

        var metadataJson = context.DataBag.Get<string>(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId));
        var roundTrip = SecurityTurnMetadataSerializer.TryDeserialize(metadataJson);
        Assert.NotNull(roundTrip);
        Assert.Equal(SecurityScanStatus.Failed, roundTrip!.Status);
        Assert.Single(roundTrip.Findings);

        var gateEvent = Assert.Single(events, e => e.Kind == AgentActivityKind.DeterministicGateResult);
        Assert.Equal(SecurityConstants.SastGateName, gateEvent.Metadata![AgentActivityMetadataKeys.GateName]);
        Assert.Equal(false, gateEvent.Metadata[AgentActivityMetadataKeys.GatePassed]);
    }

    [Fact]
    public async Task ExecuteAsync_WhenOnlyAdvisoryFindingsPresent_PassesWithWarningAndClearsFailureReason()
    {
        var (stage, runnerMock, events) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Warning,
                "devskim analyze -I /repo -O /tmp/out.sarif -f sarif",
                ScannedFilesCount: 1,
                DurationMs: 15,
                Findings:
                [
                    new SecurityFinding
                    {
                        Source = SecurityFindingSource.DevSkimSast,
                        RuleId = "DS104456",
                        Title = "Advisory",
                        Category = SecurityFindingCategory.SecurityVulnerability,
                        Severity = SecurityFindingSeverity.Low,
                        Disposition = SecurityFindingDisposition.Advisory,
                        FilePath = "src/App.cs",
                        StartLine = 7,
                        Message = "Best practice note"
                    }
                ],
                TotalBlockingCount: 0,
                TotalAdvisoryCount: 1,
                RawOutput: string.Empty));

        var task = new ForgeTask { Id = 11, WorkspaceId = 1 };
        var workspace = new Workspace { Id = 1, RepositoryPath = @"C:\repo" };
        var context = new PipelineContext(task, workspace);
        context.DataBag.Set(PipelineDataBagKeys.SastFailureReason, "stale failure");

        var result = await stage.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.False(context.DataBag.ContainsKey(PipelineDataBagKeys.SastFailureReason));
        Assert.Equal(SecurityConstants.SastGateStatusWarning, context.DataBag.Get<string>(PipelineDataBagKeys.SastGateStatus));

        var gateEvent = Assert.Single(events, e => e.Kind == AgentActivityKind.DeterministicGateResult);
        Assert.Equal(true, gateEvent.Metadata![AgentActivityMetadataKeys.GatePassed]);
    }

    [Fact]
    public async Task ExecuteAsync_RespectsLoopBackIdDataBagOverride_AndPropagatesToolUnavailable()
    {
        var (stage, runnerMock, _) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SecurityToolUnavailableException("devskim not found", "devskim"));

        var context = new PipelineContext(new ForgeTask { Id = 12, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        await Assert.ThrowsAsync<SecurityToolUnavailableException>(() => stage.ExecuteAsync(context));

        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim",
                1,
                10,
                [new SecurityFinding { RuleId = "DS1", Disposition = SecurityFindingDisposition.AgentLoopback, Severity = SecurityFindingSeverity.Critical }],
                1,
                0,
                null));

        context.DataBag.Set(PipelineDataBagKeys.LoopBackId, "custom-loopback");
        var failResult = await stage.ExecuteAsync(context);
        Assert.False(failResult.IsSuccess);
        Assert.Equal("custom-loopback", failResult.TargetRoutingStageId);
    }

    [Fact]
    public async Task CompositeDeterministicStage_ClearsAndPersistsToolResultMetadataTurnForSastSubStage()
    {
        var sp = new TestServiceProvider();
        var fakeEnv = new FakeEnvProvider();
        sp.AddService<IExecutionEnvironmentProvider>(fakeEnv);

        var runnerMock = new Mock<IDevSkimSastRunner>();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim analyze -I /repo -O /tmp/out.sarif -f sarif",
                1,
                30,
                [new SecurityFinding { RuleId = "DS126858", Disposition = SecurityFindingDisposition.AgentLoopback, Severity = SecurityFindingSeverity.High, FilePath = "src/A.cs", StartLine = 4 }],
                1,
                0,
                string.Empty));
        sp.AddService<IDevSkimSastRunner>(runnerMock.Object);

        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(
                It.IsAny<int?>(),
                It.IsAny<WorkspaceProjectConfig?>(),
                It.IsAny<DeterministicStageConfig?>(),
                It.IsAny<PipelineDataBag?>(),
                It.IsAny<string?>()))
            .Returns(new SecuritySastOptions());
        sp.AddService<ISecuritySettingsService>(settingsMock.Object);
        sp.AddService<IWorkspacePathResolver>(new Mock<IWorkspacePathResolver> { CallBase = true }.Object);
        sp.AddService<IAgentActivityStreamer>(new Mock<IAgentActivityStreamer>().Object);

        string? capturedMetadataJson = null;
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
                (_, role, _, _, _, _, _, _, _, meta, _) =>
                {
                    if (role == StageTurnRole.ToolResult)
                    {
                        capturedMetadataJson = meta;
                    }
                })
            .ReturnsAsync(new ConversationTurn());
        sp.AddService<ITaskRepository>(repoMock.Object);

        var registry = new WorkflowStageRegistry();
        var config = new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string> { ["Stages"] = "sast" }
        };
        var composite = new CompositeDeterministicStage(StandardStageIds.PostReviewVerification, "Post-Review Verification", config, sp, registry, (IWorkspacePathResolver)sp.GetService(typeof(IWorkspacePathResolver))!);
        var context = new PipelineContext(new ForgeTask { Id = 77, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" })
        {
            CurrentConversation = new Conversation { Id = 99 }
        };

        // Pre-seed stale metadata to confirm it is cleared before execution
        context.DataBag.Set(PipelineDataBagKeys.StageToolResultMetadata($"{StandardStageIds.PostReviewVerification}-sast"), "{\"stale\":true}");

        var result = await composite.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.NotNull(capturedMetadataJson);
        var deserialized = SecurityTurnMetadataSerializer.TryDeserialize(capturedMetadataJson);
        Assert.NotNull(deserialized);
        Assert.Equal(SecurityScanStatus.Failed, deserialized!.Status);
        Assert.Equal("DS126858", Assert.Single(deserialized.Findings).RuleId);
    }

    [Fact]
    public async Task StartupRecoveryService_ClearsSastDataBagKeys_ForInterruptedDeterministicStage()
    {
        var workspaceRepo = new Mock<IWorkspaceRepository>();
        workspaceRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Workspace>());

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport { Status = SecurityScanStatus.Failed });
        bag.Set(PipelineDataBagKeys.SastGateStatus, SecurityConstants.SastGateStatusFailed);
        bag.Set(PipelineDataBagKeys.SastFindingsSummary, "1 blocking");
        bag.Set(PipelineDataBagKeys.SastFailureReason, "DS126858");
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.PostImplementationGates), "{}");
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata($"{StandardStageIds.PostImplementationGates}-sast"), "{}");

        var task = new ForgeTask
        {
            Id = 55,
            WorkspaceId = 1,
            Status = TaskOverallStatus.Open,
            CurrentStageId = StandardStageIds.PostImplementationGates,
            PipelineDataJson = bag.ToJson()
        };

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Open, It.IsAny<CancellationToken>())).ReturnsAsync([task]);
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Implemented, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetByStatusAsync(TaskOverallStatus.Reviewed, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetDependenciesAsync(task.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetConversationsAsync(task.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var detStage = new Mock<IWorkflowStage>();
        detStage.SetupGet(s => s.StageId).Returns(StandardStageIds.PostImplementationGates);
        detStage.SetupGet(s => s.Kind).Returns(WorkflowStageKind.Deterministic);
        detStage.SetupGet(s => s.QueueTier).Returns(StageQueueTier.Implementation);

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
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.SastReport));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.SastGateStatus));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.SastFindingsSummary));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.SastFailureReason));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.PostImplementationGates)));
        Assert.False(cleaned.ContainsKey(PipelineDataBagKeys.StageToolResultMetadata($"{StandardStageIds.PostImplementationGates}-sast")));
    }

    [Fact]
    public async Task ExecuteAsync_PreservesTotalCounts_WhenFindingsAreCapped()
    {
        var capped = SecurityFindingOrdering.OrderAndCap(
            Enumerable.Range(1, 250).Select(i => new SecurityFinding
            {
                Source = SecurityFindingSource.DevSkimSast,
                RuleId = $"DS{i:D6}",
                Severity = SecurityFindingSeverity.High,
                Disposition = SecurityFindingDisposition.AgentLoopback,
                FilePath = $"src/File{i:D3}.cs",
                StartLine = i,
                Message = $"Finding {i}"
            }));

        Assert.Equal(SecurityConstants.MaxPersistedFindingsPerReport, capped.Count);

        var (stage, runnerMock, _) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim",
                250,
                100,
                capped,
                TotalBlockingCount: 250,
                TotalAdvisoryCount: 5,
                RawOutput: null));

        var context = new PipelineContext(new ForgeTask { Id = 88, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        var result = await stage.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        var report = context.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SastReport);
        Assert.NotNull(report);
        Assert.Equal(250, report!.BlockingCount);
        Assert.Equal(5, report.AdvisoryCount);
        Assert.Equal(SecurityConstants.MaxPersistedFindingsPerReport, report.Findings.Count);
        Assert.Contains("capped at 200", report.MarkdownSummary);
    }

    [Fact]
    public async Task ExecuteAsync_WhenScanStatusFailedWithZeroBlockingCount_StillFailsGateAndEmitsFailedTelemetry()
    {
        var (stage, runnerMock, events) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim analyze -I /repo -O /tmp/out.sarif -f sarif",
                ScannedFilesCount: 1,
                DurationMs: 25,
                Findings: Array.Empty<SecurityFinding>(),
                TotalBlockingCount: 0,
                TotalAdvisoryCount: 0,
                RawOutput: "Unexpected failure",
                Notice: "Runner flagged failure"));

        var context = new PipelineContext(new ForgeTask { Id = 89, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        var result = await stage.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        Assert.Equal(StandardStageIds.Implementation, result.TargetRoutingStageId);
        Assert.Equal(SecurityConstants.SastGateStatusFailed, context.DataBag.Get<string>(PipelineDataBagKeys.SastGateStatus));
        Assert.True(context.DataBag.ContainsKey(PipelineDataBagKeys.SastFailureReason));

        var gateEvent = Assert.Single(events, e => e.Kind == AgentActivityKind.DeterministicGateResult);
        Assert.Equal(false, gateEvent.Metadata![AgentActivityMetadataKeys.GatePassed]);
    }

    [Fact]
    public async Task TaskOrchestrator_StandaloneDeterministicSastStage_PersistsMetadataJsonOnToolResultTurn()
    {
        var (stage, runnerMock, _) = CreateStage(stageId: "standalone-sast");
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Passed,
                "devskim analyze -I /repo -O /tmp/out.sarif -f sarif",
                1,
                18,
                Array.Empty<SecurityFinding>(),
                0,
                0,
                null));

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
            Title = "Standalone SAST",
            Description = "Verify turn metadata handoff",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "standalone-sast"
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var builder = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([stage]))
        };
        var orchestrator = builder.Build();

        await orchestrator.ProcessTaskAsync(task.Id);

        var convs = await taskRepo.GetConversationsAsync(task.Id);
        Assert.NotEmpty(convs);
        var conv = convs.OrderBy(c => c.AttemptIndex).Last();
        var fullConv = await taskRepo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(fullConv);
        var toolResultTurn = Assert.Single(fullConv!.Turns, t => t.Role == StageTurnRole.ToolResult);
        var report = SecurityTurnMetadataSerializer.TryDeserialize(toolResultTurn.MetadataJson);
        Assert.NotNull(report);
        Assert.Equal(SecurityScanStatus.Passed, report!.Status);
        Assert.Equal("standalone-sast", report.StageId);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesRepoConfigViaWorkspacePathResolver_ForWslPosixWorkingDirectory()
    {
        var tempHostDir = Path.Combine(Path.GetTempPath(), $"ncf-sast-wsl-cfg-{Guid.NewGuid():N}");
        var ncfDir = Path.Combine(tempHostDir, ".nightcodeforge");
        Directory.CreateDirectory(ncfDir);
        File.WriteAllText(Path.Combine(ncfDir, "config.json"), """
        {
          "sastFailSeverity": "Critical",
          "sastTimeoutSeconds": 222
        }
        """);

        try
        {
            var pathResolverMock = new Mock<IWorkspacePathResolver> { CallBase = true };
            pathResolverMock
                .Setup(r => r.ToHostPath("/home/alice/.nightcodeforge/wks/1/task-9", "Ubuntu-Custom"))
                .Returns(tempHostDir);

            WorkspaceProjectConfig? capturedRepoConfig = null;
            var settingsMock = new Mock<ISecuritySettingsService>();
            settingsMock
                .Setup(s => s.ResolveEffectiveSastOptions(
                    It.IsAny<int?>(),
                    It.IsAny<WorkspaceProjectConfig?>(),
                    It.IsAny<DeterministicStageConfig?>(),
                    It.IsAny<PipelineDataBag?>(),
                    It.IsAny<string?>()))
                .Callback<int?, WorkspaceProjectConfig?, DeterministicStageConfig?, PipelineDataBag?, string?>(
                    (_, repoCfg, _, _, _) => capturedRepoConfig = repoCfg)
                .Returns((int? _, WorkspaceProjectConfig? repoCfg, DeterministicStageConfig? stageCfg, PipelineDataBag? bag, string? cmdOverride) =>
                    SecuritySastOptionsResolver.Resolve(new SecuritySastOptions(), null, repoCfg, stageCfg, bag, cmdOverride));

            var runnerMock = new Mock<IDevSkimSastRunner>();
            DevSkimScanRequest? capturedRequest = null;
            runnerMock
                .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
                .Callback<DevSkimScanRequest, CancellationToken>((req, _) => capturedRequest = req)
                .ReturnsAsync(new DevSkimScanResult(SecurityScanStatus.Passed, "devskim", 1, 10, [], 0, 0, null));

            var stage = new DeterministicSastStage(
                new FakeEnvProvider(),
                runnerMock.Object,
                settingsMock.Object,
                pathResolverMock.Object,
                new Mock<IAgentActivityStreamer>().Object,
                NullLogger<DeterministicSastStage>.Instance);

            var workspace = new Workspace
            {
                Id = 1,
                RepositoryPath = "/home/alice/repo",
                WslDistribution = "Ubuntu-Custom"
            };
            var context = new PipelineContext(new ForgeTask { Id = 9, WorkspaceId = 1 }, workspace)
            {
                WorkingDirectory = "/home/alice/.nightcodeforge/wks/1/task-9"
            };

            var result = await stage.ExecuteAsync(context);

            Assert.True(result.IsSuccess);
            Assert.NotNull(capturedRepoConfig);
            Assert.Equal("Critical", capturedRepoConfig!.SastFailSeverity);
            Assert.Equal(222, capturedRepoConfig.SastTimeoutSeconds);
            Assert.NotNull(capturedRequest);
            Assert.Equal(SecurityFindingSeverity.Critical, capturedRequest!.Options.FailSeverity);
            Assert.Equal(222, capturedRequest.Options.TimeoutSeconds);
        }
        finally
        {
            if (Directory.Exists(tempHostDir))
            {
                Directory.Delete(tempHostDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_TruncatesOversizedFailureDiagnosticsInDataBagAndResult()
    {
        var hugeMessage = new string('X', WorkflowDefaults.MaxStageOutputChars + 1000);
        var (stage, runnerMock, _) = CreateStage();
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim",
                1,
                50,
                [
                    new SecurityFinding
                    {
                        Source = SecurityFindingSource.DevSkimSast,
                        RuleId = "DS126858",
                        Severity = SecurityFindingSeverity.High,
                        Disposition = SecurityFindingDisposition.AgentLoopback,
                        FilePath = "src/A.cs",
                        StartLine = 1,
                        Message = hugeMessage
                    }
                ],
                1,
                0,
                null));

        var context = new PipelineContext(new ForgeTask { Id = 90, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" });
        var result = await stage.ExecuteAsync(context);

        Assert.False(result.IsSuccess);
        var reason = context.DataBag.Get<string>(PipelineDataBagKeys.SastFailureReason);
        Assert.NotNull(reason);
        Assert.True(reason!.Length <= WorkflowDefaults.MaxStageOutputChars);
        Assert.True(result.ErrorMessage!.Length <= WorkflowDefaults.MaxStageOutputChars);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("config")]
    [InlineData("scan")]
    [InlineData("sarif")]
    public async Task TaskOrchestrator_SecurityExceptions_FailFastWithoutLlmLoopback(string kind)
    {
        Exception toThrow = kind switch
        {
            "tool" => new SecurityToolUnavailableException("devskim missing", "devskim"),
            "config" => new SecurityConfigurationException("invalid sast severity"),
            "scan" => new SecurityScanExecutionException("devskim crashed", 1),
            _ => new SarifParseException("invalid sarif json")
        };

        var (stage, runnerMock, _) = CreateStage(stageId: "standalone-sast");
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(toThrow);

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
            Title = "Fail fast SAST",
            Description = "Ensure security exceptions do not loop back",
            Status = TaskOverallStatus.Open,
            CurrentStageId = "standalone-sast"
        });
        var depStore = new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore();
        depStore.AddTask(task.Id, task.WorkspaceId, task.Status);

        var orchestrator = new TestOrchestratorBuilder
        {
            TaskRepository = taskRepo,
            WorkspaceRepository = workspaceRepo,
            DependencyStore = depStore,
            GitWorkspaceManager = new FakeGitWorkspaceManager(),
            PipelineProvider = new DefaultWorkflowPipelineProvider(new WorkflowPipeline([stage]))
        }.Build();

        await Assert.ThrowsAnyAsync<Exception>(() => orchestrator.ProcessTaskAsync(task.Id));

        var failed = await taskRepo.GetByIdAsync(task.Id);
        Assert.NotNull(failed);
        Assert.Equal(TaskOverallStatus.Failed, failed!.Status);
        runnerMock.Verify(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CompositeDeterministicStage_RecordsErrorToolResultWhenSubStageThrows_AndPreservesTargetRoutingStageId()
    {
        var sp = new TestServiceProvider();
        var fakeEnv = new FakeEnvProvider();
        sp.AddService<IExecutionEnvironment>(fakeEnv);
        sp.AddService<IExecutionEnvironmentProvider>(fakeEnv);
        sp.AddService<ILlmModelPreloadService>(new NightCodeForge.Core.Tests.Fixtures.FakePreloadService());
        sp.AddService<IBackgroundTaskRunner>(new BackgroundTaskRunner(NullLogger<BackgroundTaskRunner>.Instance));
        sp.AddService<IWorkspacePathResolver>(new Mock<IWorkspacePathResolver> { CallBase = true }.Object);
        sp.AddService<IAgentActivityStreamer>(new Mock<IAgentActivityStreamer>().Object);

        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(
                It.IsAny<int?>(),
                It.IsAny<WorkspaceProjectConfig?>(),
                It.IsAny<DeterministicStageConfig?>(),
                It.IsAny<PipelineDataBag?>(),
                It.IsAny<string?>()))
            .Returns(new SecuritySastOptions());
        sp.AddService<ISecuritySettingsService>(settingsMock.Object);

        var throwingRunnerMock = new Mock<IDevSkimSastRunner>();
        throwingRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SecurityToolUnavailableException("devskim missing", "devskim"));
        sp.AddService<IDevSkimSastRunner>(throwingRunnerMock.Object);

        var recordedRoles = new List<(StageTurnRole Role, bool IsError)>();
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
                (_, role, _, _, _, _, _, _, isError, _, _) => recordedRoles.Add((role, isError)))
            .ReturnsAsync(new ConversationTurn());
        sp.AddService<ITaskRepository>(repoMock.Object);

        var registry = new WorkflowStageRegistry();
        var config = new DeterministicStageConfig
        {
            LoopBackStageId = StandardStageIds.Implementation,
            ExtraParameters = new Dictionary<string, string> { ["Stages"] = "sast" }
        };
        var composite = new CompositeDeterministicStage(StandardStageIds.PostImplementationGates, "Gates", config, sp, registry, (IWorkspacePathResolver)sp.GetService(typeof(IWorkspacePathResolver))!);
        var ctx = new PipelineContext(new ForgeTask { Id = 91, WorkspaceId = 1 }, new Workspace { Id = 1, RepositoryPath = @"C:\repo" })
        {
            CurrentConversation = new Conversation { Id = 123 }
        };

        await Assert.ThrowsAsync<SecurityToolUnavailableException>(() => composite.ExecuteAsync(ctx));
        Assert.Contains((StageTurnRole.Tool, false), recordedRoles);
        Assert.Contains((StageTurnRole.ToolResult, true), recordedRoles);

        // Now verify sub-stage TargetRoutingStageId (via DataBag LoopBackId) is preserved
        var failingRunnerMock = new Mock<IDevSkimSastRunner>();
        failingRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<DevSkimScanRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DevSkimScanResult(
                SecurityScanStatus.Failed,
                "devskim",
                1,
                10,
                [
                    new SecurityFinding
                    {
                        Source = SecurityFindingSource.DevSkimSast,
                        RuleId = "DS126858",
                        Severity = SecurityFindingSeverity.High,
                        Disposition = SecurityFindingDisposition.AgentLoopback,
                        FilePath = "src/A.cs",
                        StartLine = 1,
                        Message = "MD5"
                    }
                ],
                1,
                0,
                null));
        sp.AddService<IDevSkimSastRunner>(failingRunnerMock.Object);

        ctx.DataBag.Set(PipelineDataBagKeys.LoopBackId, "custom-repair-stage");
        var failureResult = await composite.ExecuteAsync(ctx);
        Assert.False(failureResult.IsSuccess);
        Assert.Equal("custom-repair-stage", failureResult.TargetRoutingStageId);
    }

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
}
