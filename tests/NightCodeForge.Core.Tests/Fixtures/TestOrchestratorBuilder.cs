namespace NightCodeForge.Core.Tests.Fixtures;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;

public class TestOrchestratorBuilder
{
    private ITaskDependencyStore _dependencyStore = new InMemoryTaskDependencyStore();
    private IDependencyResolutionEngine? _dependencyEngine;

    public ITaskRepository TaskRepository { get; set; } = new InMemoryTaskRepository();
    public ITaskAttachmentRepository? AttachmentRepository { get; set; }
    public IWorkspaceRepository WorkspaceRepository { get; set; } = new InMemoryWorkspaceRepository();
    public ITaskDependencyStore DependencyStore
    {
        get => _dependencyStore;
        set
        {
            _dependencyStore = value;
            _dependencyEngine = new DependencyResolutionEngine(value);
        }
    }
    public IDependencyResolutionEngine DependencyEngine
    {
        get => _dependencyEngine ??= new DependencyResolutionEngine(_dependencyStore);
        set => _dependencyEngine = value;
    }
    public IWorkspaceLockProvider LockProvider { get; set; } = new WorkspaceLockProvider();
    public IGitWorkspaceManager GitWorkspaceManager { get; set; } = CreateDefaultGitWorkspaceManager();
    public ITaskWorkspacePreparer? WorkspacePreparer { get; set; }
    public Mock<IExecutionEnvironmentProvider> EnvironmentProviderMock { get; } = new();
    public IExecutionEnvironmentProvider? EnvironmentProvider { get; set; }
    public IWorkflowPipelineProvider PipelineProvider { get; set; } = CreateDefaultPipelineProvider();

    private static IWorkflowPipelineProvider CreateDefaultPipelineProvider()
    {
        var stages = new IWorkflowStage[]
        {
            new TestWorkflowStage(StandardStageIds.TaskReview, WorkflowStageKind.Agentic) { QueueTier = StageQueueTier.TaskReview },
            new TestWorkflowStage(StandardStageIds.PreImplementationBaseline, WorkflowStageKind.Deterministic) { QueueTier = StageQueueTier.Implementation },
            new TestWorkflowStage(StandardStageIds.Implementation, WorkflowStageKind.Agentic) { QueueTier = StageQueueTier.Implementation, IsConflictResolutionTarget = true, RequiresNonEmptyDiff = true },
            new TestWorkflowStage(StandardStageIds.PostImplementationGates, WorkflowStageKind.Deterministic) { QueueTier = StageQueueTier.Implementation },
            new TestWorkflowStage(StandardStageIds.CodeReviewAndFix, WorkflowStageKind.Agentic, AgentMode.Review) { QueueTier = StageQueueTier.CodeReview },
            new TestWorkflowStage(StandardStageIds.PostReviewVerification, WorkflowStageKind.Deterministic) { QueueTier = StageQueueTier.CodeReview }
        };
        return new DefaultWorkflowPipelineProvider(new WorkflowPipeline(stages));
    }

    private static IGitWorkspaceManager CreateDefaultGitWorkspaceManager()
    {
        var mock = new Mock<IGitWorkspaceManager>();
        mock.Setup(m => m.CheckMergeableAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeabilityCheckResult(IsMergeable: true, ConflictedFiles: Array.Empty<string>(), BaseBranchSha: "base-sha", FeatureBranchSha: "feat-sha"));
        mock.Setup(m => m.SyncFromBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MergeSyncResult(Success: true, HasConflict: false, ConflictedFiles: Array.Empty<string>(), MergeCommitSha: "base-sha"));
        mock.Setup(m => m.GetBranchShaAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("base-sha");
        mock.Setup(m => m.GenerateLiveDiffStatAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FakeGitWorkspaceManager().GeneratedDiffStat);
        mock.Setup(m => m.GenerateDiffStatAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FakeGitWorkspaceManager().GeneratedDiffStat);
        return mock.Object;
    }
    public ITaskJobQueue JobQueue { get; set; } = new FakeTaskJobQueue();
    public IHarnessRegistry HarnessRegistry { get; set; } = new HarnessRegistry();
    public IGitMirrorSyncService GitMirrorSyncService { get; set; } = new Mock<IGitMirrorSyncService>().Object;
    public ITaskMarkdownSyncService MarkdownSyncService { get; set; } = CreateDefaultMarkdownSync();

    private static ITaskMarkdownSyncService CreateDefaultMarkdownSync()
    {
        var mock = new Mock<ITaskMarkdownSyncService>();
        mock.Setup(m => m.SyncAllTasksToDiskAsync(
            It.IsAny<Workspace>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncAllToDiskResult(new Dictionary<int, string>(), new Dictionary<int, TaskBaselineEntry>()));
        mock.Setup(m => m.SyncAllTasksFromDiskAsync(
            It.IsAny<Workspace>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<int, TaskBaselineEntry>?>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ForgeTask>());
        return mock.Object;
    }

    private static IWorkspacePathResolver CreateDefaultPathResolver()
    {
        var mock = new Mock<IWorkspacePathResolver>();
        mock.Setup(m => m.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        return mock.Object;
    }

    public IWorkspacePathResolver PathResolver { get; set; } = CreateDefaultPathResolver();
    public IAgentActivityStreamer Streamer { get; set; } = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
    public ITaskCancellationManager CancellationManager { get; set; } = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);
    public IConflictResolutionVerifier ConflictResolutionVerifier { get; set; } = new Mock<IConflictResolutionVerifier>().Object;
    public IOperationsControlService OperationsControlService { get; set; } = CreateDefaultOperationsControlService();
    public IOperationsTelemetryService TelemetryService { get; set; } = new Mock<IOperationsTelemetryService>().Object;
    public Mock<IGitHubPullRequestDeliveryService> GitHubPrDeliveryMock { get; } = new();
    public IGitHubPullRequestDeliveryService? GitHubPrDeliveryService { get; set; }
    public Mock<IGitHubTaskMirrorService> GitHubTaskMirrorMock { get; } = CreateDefaultGitHubTaskMirrorMock();
    public IGitHubTaskMirrorService? GitHubTaskMirrorService { get; set; }
    public ILogger<TaskOrchestrator> Logger { get; set; } = NullLogger<TaskOrchestrator>.Instance;

    private static Mock<IGitHubTaskMirrorService> CreateDefaultGitHubTaskMirrorMock()
    {
        var mock = new Mock<IGitHubTaskMirrorService>();
        mock.Setup(m => m.TryClaimIssueForExecutionAsync(
                It.IsAny<ForgeTask>(),
                It.IsAny<Workspace>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return mock;
    }

    private static IOperationsControlService CreateDefaultOperationsControlService()
    {
        var mock = new Mock<IOperationsControlService>();
        mock.Setup(m => m.IsPaused).Returns(false);
        mock.Setup(m => m.ReclaimStatus).Returns(OperationsReclaimStatus.Idle);
        mock.Setup(m => m.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
        return mock.Object;
    }

    public TaskWorkspacePreparer BuildWorkspacePreparer() => new(
        WorkspaceRepository,
        LockProvider,
        GitWorkspaceManager,
        GitMirrorSyncService,
        MarkdownSyncService,
        PathResolver,
        EnvironmentProvider ?? EnvironmentProviderMock.Object,
        GitHubPrDeliveryService ?? GitHubPrDeliveryMock.Object,
        GitHubTaskMirrorService ?? GitHubTaskMirrorMock.Object,
        NullLogger<TaskWorkspacePreparer>.Instance);

    public TaskMergeAndCascadeCoordinator BuildMergeAndCascadeCoordinator(ITaskWorkspacePreparer? workspacePreparer = null) => new(
        TaskRepository,
        workspacePreparer ?? BuildWorkspacePreparer(),
        DependencyEngine,
        DependencyStore,
        JobQueue,
        PipelineProvider,
        ConflictResolutionVerifier,
        Streamer,
        TelemetryService,
        NullLogger<TaskMergeAndCascadeCoordinator>.Instance);

    public IEnvironmentRemediationService EnvironmentRemediationService { get; set; } = new Mock<IEnvironmentRemediationService>().Object;

    public TaskLifecycleMutationCoordinator BuildLifecycleMutationCoordinator(
        ITaskWorkspacePreparer? workspacePreparer = null,
        ITaskMergeAndCascadeCoordinator? mergeAndCascadeCoordinator = null)
    {
        var preparer = workspacePreparer ?? BuildWorkspacePreparer();
        var mergeCoordinator = mergeAndCascadeCoordinator ?? BuildMergeAndCascadeCoordinator(preparer);
        return new TaskLifecycleMutationCoordinator(
            TaskRepository,
            preparer,
            mergeCoordinator,
            PipelineProvider,
            JobQueue,
            CancellationManager,
            Streamer,
            TelemetryService,
            EnvironmentRemediationService,
            NullLogger<TaskLifecycleMutationCoordinator>.Instance);
    }

    public TaskOrchestrator Build()
    {
        var workspacePreparer = WorkspacePreparer ?? BuildWorkspacePreparer();
        var mergeAndCascadeCoordinator = BuildMergeAndCascadeCoordinator(workspacePreparer);
        var lifecycleMutationCoordinator = BuildLifecycleMutationCoordinator(workspacePreparer, mergeAndCascadeCoordinator);
        return new TaskOrchestrator(
            TaskRepository,
            workspacePreparer,
            mergeAndCascadeCoordinator,
            lifecycleMutationCoordinator,
            HarnessRegistry,
            Streamer,
            OperationsControlService,
            TelemetryService,
            AttachmentRepository ?? new InMemoryTaskAttachmentRepository(TaskRepository),
            Logger);
    }
}
