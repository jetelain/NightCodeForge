using System.Text.Json;
using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Showcase;
using NightCodeForge.Infrastructure.Telemetry;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Showcase;
using Xunit;

namespace NightCodeForge.Web.Tests.Showcase;

public class ShowcaseUiRenderingTests : BunitContext
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public ShowcaseUiRenderingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-showcase-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, ShowcaseOptions.DefaultMainDbFileName);
        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False;")
            .Options;
        _dbFactory = new SimpleDbContextFactory(_dbOptions);

        using var db = _dbFactory.CreateDbContext();
        db.EnsureDatabaseCreatedAndWalAsync().GetAwaiter().GetResult();
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ShowcaseUi_SuppressesPauseAndDeferredBanners_AndRendersHydratedMonitoringTelemetry()
    {
        await using var db = new AppDbContext(_dbOptions);
        db.SystemSettings.Add(new SystemSetting { Key = "Operations.IsPaused", Value = "true" });
        var ws = new Workspace { Name = "Showcase App", RepositoryPath = "/nonexistent/repo" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        var deferredTask = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Deferred In DB Task",
            Status = TaskOverallStatus.Open,
            IsDeferredByPause = true,
            CurrentStageId = "implementation"
        };
        db.Tasks.Add(deferredTask);
        await db.SaveChangesAsync();

        var overlay = new ShowcaseOverlay
        {
            ActiveTasks =
            [
                new ShowcaseActiveTaskOverlay
                {
                    TaskId = deferredTask.Id,
                    TaskTitle = deferredTask.Title,
                    CurrentStageId = "implementation",
                    Priority = 1,
                    QueueType = "llm-urgent",
                    StartedAt = "-90s"
                }
            ],
            ActiveLlmCalls =
            [
                new ShowcaseLlmCallOverlay
                {
                    CallId = "live-llm-ui",
                    Model = "qwen3-coder:32b",
                    TargetBackend = "Local",
                    StartTime = "-12s",
                    PromptTokens = 12800,
                    CompletionTokens = 310,
                    TokensPerSecond = 51.2,
                    PromptPreview = "Generate showcase UI"
                }
            ],
            LatestModelPreload = new ShowcaseModelPreloadOverlay
            {
                Model = "qwen3-coder:32b",
                SelectedTarget = "rtx-4090",
                Success = true,
                NumCtx = 65536,
                DurationMs = 740,
                Timestamp = "-2m"
            },
            Gateway = new ShowcaseGatewayOverlay
            {
                ProviderType = LlmProviderType.OllamaRouter,
                IsConnected = true,
                BaseUrl = "http://router.showcase:11434",
                FleetTargets =
                [
                    new ShowcaseFleetTargetOverlay
                    {
                        Name = "rtx-4090",
                        Liveness = FleetLiveness.Online,
                        LatencyMs = 4,
                        Hardware = new ShowcaseFleetTargetHardwareOverlay { HardwareHint = "RTX 4090", GpuVendor = "NVIDIA", MaxVramMB = 24576 },
                        Execution = new ShowcaseFleetTargetExecutionOverlay { InFlightRequests = 1, ActiveModel = "qwen3-coder:32b" }
                    }
                ],
                ResidentModels =
                [
                    new ShowcaseResidentModelOverlay
                    {
                        Name = "qwen3-coder:32b",
                        Size = 21474836480,
                        SizeVram = 21474836480,
                        ExpiresAt = "+20m"
                    }
                ]
            }
        };

        var overlayProvider = new ShowcaseOverlayProvider(true, _tempDir, null, overlay);
        var llmOptions = Options.Create(new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, MaxConcurrentInferenceTasks = 2 });
        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        using var workerState = new WorkerStateService(telemetry, new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(llmOptions.Value));
        var taskRepo = new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly());
        var hydrator = new ShowcaseTelemetryHydrator(
            db,
            taskRepo,
            telemetry,
            workerState,
            overlayProvider,
            llmOptions,
            TimeProvider.System,
            NullLogger<ShowcaseTelemetryHydrator>.Instance);
        await hydrator.HydrateAsync();

        var hub = TestHubConnectionHelper.Create();
        var telemetryUi = new OperationsTelemetryUiService(hub, telemetry);
        var opsControl = new ShowcaseOperationsControlService(NullLogger<ShowcaseOperationsControlService>.Instance);
        var gateway = new ShowcaseLlmGatewayService(overlayProvider, llmOptions, TimeProvider.System, NullLogger<ShowcaseLlmGatewayService>.Instance);
        var wsState = new WorkspaceStateService();
        wsState.SetActiveWorkspace(ws);

        var depStore = new EfCoreTaskDependencyStore(_dbFactory);
        var wsRepo = new EfCoreWorkspaceRepository(_dbFactory);
        var orchestrator = new ShowcaseTaskOrchestrator(NullLogger<ShowcaseTaskOrchestrator>.Instance);
        var ideationServiceCollection = new ServiceCollection();
        ideationServiceCollection.AddSingleton<ITaskRepository>(taskRepo);
        using var ideationSp = ideationServiceCollection.BuildServiceProvider();
        var ideationCoordinator = new ShowcaseIdeationConversationCoordinator(
            ideationSp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ShowcaseIdeationConversationCoordinator>.Instance);

        Services.AddSingleton<IOperationsTelemetryService>(telemetry);
        Services.AddSingleton(workerState);
        Services.AddSingleton(hub);
        Services.AddSingleton(telemetryUi);
        Services.AddSingleton<IOperationsControlService>(opsControl);
        Services.AddSingleton<ILlmGatewayService>(gateway);
        Services.AddSingleton(wsState);
        Services.AddSingleton<IWorkspaceRepository>(wsRepo);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<IWorkflowRepository>(new EfCoreWorkflowRepository(_dbFactory));
        Services.AddSingleton<ITaskDependencyStore>(depStore);
        Services.AddSingleton<IDependencyResolutionEngine>(sp => new DependencyResolutionEngine(sp.GetRequiredService<ITaskDependencyStore>()));
        Services.AddSingleton<ITaskMarkdownSyncService>(new MockTaskMarkdownSyncService());
        Services.AddSingleton<ITaskOrchestrator>(orchestrator);
        Services.AddSingleton<IIdeationConversationCoordinator>(ideationCoordinator);
        Services.AddSingleton<IDevQueueService>(new MockDevQueueService());
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ITaskDiskSyncCoordinator>(new ShowcaseTaskDiskSyncCoordinator(NullLogger<ShowcaseTaskDiskSyncCoordinator>.Instance));
        Services.AddSingleton<IDagLayoutEngine, DagLayoutEngine>();
        Services.AddSingleton<ITaskMutationService>(new TaskMutationService(
            taskRepo,
            wsRepo,
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            depStore,
            new MockTaskMarkdownSyncService(),
            orchestrator,
            telemetry,
            ideationCoordinator,
            NullLogger<TaskMutationService>.Instance));
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);

        var heroCut = Render<ActiveOperationsHero>();
        Assert.Empty(heroCut.FindAll("#gamer-mode-paused-card"));
        Assert.Empty(heroCut.FindAll("#deferred-tasks-retry-card"));
        Assert.Contains("qwen3-coder:32b", heroCut.Markup);
        Assert.Contains("Generate showcase UI", heroCut.Markup);
        Assert.NotNull(heroCut.Find("#badge-jit-warmup"));

        var clusterCut = Render<OllamaRouterClusterMonitor>();
        Assert.Contains("Gateway Connected", clusterCut.Markup);
        Assert.Contains("rtx-4090", clusterCut.Markup);
        Assert.Contains("qwen3-coder:32b", clusterCut.Markup);
        Assert.Equal("OllamaRouter Cluster & VRAM Monitor", clusterCut.Find("h3.or-title").TextContent.Trim());

        var navCut = Render<TopNavBar>();
        Assert.Empty(navCut.FindAll("#nav-btn-retry-deferred"));
        Assert.Empty(navCut.FindAll("#nav-btn-resume-operations"));

        JSInterop.Setup<string?>(KanbanColumnCollapseState.LoadJsFunction, KanbanColumnCollapseState.StorageKey)
            .SetResult(null);
        var backlogCut = Render<Backlog>();
        Assert.Empty(backlogCut.FindAll("#backlog-paused-banner"));
    }

    [Fact]
    public async Task TaskReviewService_AndAttachmentUiService_WorkOfflineWithoutRepoOrWsl2()
    {
        await using var db = new AppDbContext(_dbOptions);
        var ws = new Workspace { Name = "Offline Review", RepositoryPath = "/does/not/exist" };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        var snapshottedFiles = new List<FileDiffSummary>
        {
            new("src/Program.cs", FileChangeType.Modified, Additions: 3, Deletions: 1, OldContent: "old", NewContent: "new")
        };
        var bag = PipelineDataBag.FromJson(null);
        bag.Set(PipelineDataBagKeys.ReviewFiles, snapshottedFiles);

        var readyTask = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Snapshotted Review Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = bag.ToJson()
        };
        db.Tasks.Add(readyTask);

        // Bundle attachment on host filesystem
        var attDir = Path.Combine(_tempDir, "attachments", "wks", ws.Id.ToString());
        Directory.CreateDirectory(attDir);
        File.WriteAllText(Path.Combine(attDir, "design.md"), "# Design Spec");
        // Valid 1x1 PNG bytes
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(attDir, "diagram.png"), pngBytes);

        var mdAttachment = new TaskAttachment
        {
            WorkspaceId = ws.Id,
            Title = "design.md",
            Slug = "design-md",
            RelativePath = "design.md",
            ContentKind = TaskAttachmentContentKind.PlainText,
            MediaType = "text/markdown",
            Sha256 = new string('a', 64),
            SizeBytes = 13
        };
        var imgAttachment = new TaskAttachment
        {
            WorkspaceId = ws.Id,
            Title = "diagram.png",
            Slug = "diagram-png",
            RelativePath = "diagram.png",
            ContentKind = TaskAttachmentContentKind.Image,
            MediaType = "image/png",
            Sha256 = new string('b', 64),
            SizeBytes = pngBytes.Length
        };
        db.TaskAttachments.AddRange(mdAttachment, imgAttachment);
        await db.SaveChangesAsync();

        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, null);
        var pathResolver = new ShowcaseWorkspacePathResolver(provider);
        var gitMgr = new ShowcaseGitWorkspaceManager(pathResolver, NullLogger<ShowcaseGitWorkspaceManager>.Instance);
        var showcaseTaskRepo = new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly());
        var showcaseWsRepo = new EfCoreWorkspaceRepository(_dbFactory);
        var reviewService = new TaskReviewService(
            showcaseTaskRepo,
            new NightCodeForge.Core.Services.TaskDiffReader(showcaseTaskRepo, showcaseWsRepo, gitMgr, NullLogger<NightCodeForge.Core.Services.TaskDiffReader>.Instance),
            new TaskPullRequestService(showcaseTaskRepo, showcaseWsRepo, new WorkspaceLockProvider(), new ShowcaseGitHubPullRequestDeliveryService(NullLogger<ShowcaseGitHubPullRequestDeliveryService>.Instance), new MockTaskMarkdownSyncService(), NullLogger<TaskPullRequestService>.Instance),
            new ShowcaseTaskOrchestrator(NullLogger<ShowcaseTaskOrchestrator>.Instance),
            NullLogger<TaskReviewService>.Instance);

        var reviewSnapshot = await reviewService.GetSnapshotAsync(readyTask.Id);
        Assert.NotNull(reviewSnapshot);
        Assert.Single(reviewSnapshot.Files);
        Assert.Equal("src/Program.cs", reviewSnapshot.Files[0].Path);

        var attRepo = new EfCoreTaskAttachmentRepository(_dbFactory);
        var attIdeationServices = new ServiceCollection();
        attIdeationServices.AddSingleton<ITaskRepository>(new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly()));
        using var attIdeationSp = attIdeationServices.BuildServiceProvider();
        var attUiService = new AttachmentUiService(
            new ShowcaseAttachmentIntakeService(attRepo, NullLogger<ShowcaseAttachmentIntakeService>.Instance),
            attRepo,
            new EfCoreTaskRepository(_dbFactory, SecretRedactor.CreatePatternOnly()),
            new EfCoreWorkspaceRepository(_dbFactory),
            pathResolver,
            new ShowcaseIdeationConversationCoordinator(attIdeationSp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ShowcaseIdeationConversationCoordinator>.Instance),
            new VisionCapabilityUiService(
                new EfCoreWorkspaceRepository(_dbFactory),
                new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { DefaultModelId = "qwen3-coder:32b" }),
                new ShowcaseLlmGatewayService(provider, Options.Create(new LlmProviderOptions()), TimeProvider.System, NullLogger<ShowcaseLlmGatewayService>.Instance),
                new Moq.Mock<ILlmCapabilityResolver>().Object,
                NullLogger<VisionCapabilityUiService>.Instance),
            new MockTaskMarkdownSyncService(),
            new WorkspaceLockProvider(),
            NullLogger<AttachmentUiService>.Instance);

        var preview = await attUiService.LoadPreviewAsync(mdAttachment.Id);
        Assert.Equal("# Design Spec", preview.MarkdownContent);

        var thumbDataUri = await attUiService.LoadImageThumbnailDataUriAsync(imgAttachment.Id);
        Assert.NotNull(thumbDataUri);
        Assert.StartsWith("data:image/", thumbDataUri);
    }

    [Fact]
    public async Task IdeationSessionState_SwitchingFromPopulatedWorkspaceToEmptyWorkspace_ClearsMessagesWithoutCreatingDbRows()
    {
        var taskRepo = new InMemoryTaskRepository();
        var conv = await taskRepo.StartIdeationConversationAsync(workspaceId: 1, title: "Persisted Chat");
        await taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, "How is auth wired?");
        await taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.Assistant, "Via LocalApi key store.");

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var coordinator = new ShowcaseIdeationConversationCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ShowcaseIdeationConversationCoordinator>.Instance);
        using var sessionState = TestServices.CreateIdeationSessionState(
            coordinator: coordinator,
            taskRepository: taskRepo);

        var ws1 = new Workspace { Id = 1, Name = "Populated Workspace" };
        var ws2 = new Workspace { Id = 2, Name = "Empty Showcase Workspace" };

        await sessionState.ReloadWorkspaceContextAsync(ws1, taskId: null, draftId: null);
        Assert.Equal(1, sessionState.BoundWorkspaceId);
        Assert.Equal(2, sessionState.Messages.Count);

        await sessionState.ReloadWorkspaceContextAsync(ws2, taskId: null, draftId: null);
        Assert.Equal(2, sessionState.BoundWorkspaceId);
        Assert.Empty(sessionState.Messages);
        Assert.Empty(await taskRepo.GetIdeationConversationsAsync(2));
    }
}
