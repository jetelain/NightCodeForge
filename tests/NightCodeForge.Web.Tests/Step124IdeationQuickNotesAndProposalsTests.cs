using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Ideation;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class Step124IdeationQuickNotesAndProposalsTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepository = new();
    private readonly InMemoryWorkspaceRepository _workspaceRepository = new();
    private readonly InMemoryWorkflowRepository _workflowRepository = new();
    private readonly InMemoryTaskDependencyStore _dependencyStore = new();
    private readonly Mock<ITaskMarkdownSyncService> _markdownSyncMock = new();
    private readonly Mock<IGitHubTaskMirrorService> _gitHubMirrorMock = new();
    private readonly Mock<IGitHubPullRequestDeliveryService> _prDeliveryMock = new();
    private readonly MockTaskOrchestrator _orchestrator = new();
    private readonly MockIdeationConversationCoordinator _coordinator;
    private readonly WorkspaceStateService _workspaceState = new();
    private readonly ToastService _toastService = TestServices.CreateToastService();

    public Step124IdeationQuickNotesAndProposalsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _coordinator = new MockIdeationConversationCoordinator(_taskRepository);
        _workspaceRepository.SeedGlobalProfiles(AgentProfile.CreateStandardGlobalProfiles("test-model"));
    }

    private static WorkflowDefinition CreateDefaultWorkflow(int id = 1) => new()
    {
        Id = id,
        Name = "Standard Workflow",
        Code = StandardWorkflowDefinitions.Standard3AgentCode,
        IsDefault = true,
        Stages =
        [
            new StageDefinition
            {
                Id = 1,
                WorkflowId = id,
                StageId = StandardStageIds.TaskReview,
                DisplayName = "Review",
                SequenceOrder = 1,
                QueueTier = StageQueueTier.TaskReview,
                Kind = WorkflowStageKind.Agentic
            }
        ]
    };

    private IdeationBacklogService CreateBacklogService(
        ITaskMarkdownSyncService? markdownSync = null,
        IIdeationConversationCoordinator? coordinator = null) =>
        new(
            _taskRepository,
            _workflowRepository,
            _dependencyStore,
            markdownSync ?? _markdownSyncMock.Object,
            coordinator ?? _coordinator,
            _workspaceState,
            TimeProvider.System,
            NullLogger<IdeationBacklogService>.Instance);

    private IdeationProposalService CreateProposalService(
        IIdeationConversationCoordinator? coordinator = null,
        bool airGapped = false) =>
        new(
            _taskRepository,
            _workflowRepository,
            new InMemoryTaskAttachmentRepository(_taskRepository),
            _dependencyStore,
            _markdownSyncMock.Object,
            _gitHubMirrorMock.Object,
            new BacklogMergeModeValidator(
                _workspaceRepository,
                _prDeliveryMock.Object,
                Options.Create(new SecurityOptions { AirGappedMode = airGapped })),
            _orchestrator,
            coordinator ?? _coordinator,
            NullLogger<IdeationProposalService>.Instance);

    [Fact]
    public async Task CreateQuickNoteAsync_PersistsSuggestedTask_WithDefaults_SyncsDisk_MarksDirty_AndNotifiesState()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-qn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var wf = await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
            var ws = await _workspaceRepository.CreateAsync(new Workspace
            {
                Id = 10,
                Name = "QuickNoteWS",
                RepositoryPath = tempRepo,
                DefaultBaseBranch = "develop"
            });

            var coordMock = new Mock<IIdeationConversationCoordinator>();
            var notifiedWorkspaces = new List<int>();
            _workspaceState.OnWorkspaceTasksChanged += id => notifiedWorkspaces.Add(id);

            var service = CreateBacklogService(coordinator: coordMock.Object);
            var result = await service.CreateQuickNoteAsync(ws, "  Add Retry Jitter  ", "  Avoid thundering herd on backoff  ");

            Assert.Null(result.MarkdownSyncWarning);
            Assert.Equal(TaskOverallStatus.Suggested, result.Task.Status);
            Assert.Equal(TaskOrigin.Ideation, result.Task.Origin);
            Assert.Equal(TaskPriority.Normal, result.Task.Priority);
            Assert.Equal(TaskDifficulty.Standard, result.Task.Difficulty);
            Assert.Equal(MergeMode.ManualReviewRequired, result.Task.MergeMode);
            Assert.Equal(wf.Id, result.Task.WorkflowId);
            Assert.Equal("develop", result.Task.BaseBranch);
            Assert.Equal("Add Retry Jitter", result.Task.Title);
            Assert.Equal("Avoid thundering herd on backoff", result.Task.Description);

            var history = await _taskRepository.GetHistoryAsync(result.Task.Id);
            Assert.Equal(AuditActors.User, Assert.Single(history).ChangedBy);

            _markdownSyncMock.Verify(
                m => m.SyncTaskToDiskAsync(
                    It.Is<ForgeTask>(t => t.Id == result.Task.Id),
                    tempRepo,
                    It.IsAny<IReadOnlyList<int>>(),
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            coordMock.Verify(c => c.MarkWorkspaceContextDirty(ws.Id), Times.Once);
            Assert.Equal([ws.Id], notifiedWorkspaces);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateQuickNoteAsync_FailsFast_WhenNoDefaultWorkflowExists()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace
        {
            Id = 11,
            Name = "NoWorkflowWS",
            DefaultBaseBranch = "main"
        });

        var service = CreateBacklogService();

        await Assert.ThrowsAsync<WorkflowNotFoundException>(() =>
            service.CreateQuickNoteAsync(ws, "Should fail fast", "Missing default workflow"));
    }

    [Fact]
    public async Task CreateQuickNoteAsync_WhenDiskSyncFails_ReturnsWarningWithoutThrowing()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-qn-warn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
            var ws = await _workspaceRepository.CreateAsync(new Workspace
            {
                Id = 12,
                Name = "WarnWS",
                RepositoryPath = tempRepo
            });

            _markdownSyncMock
                .Setup(m => m.SyncTaskToDiskAsync(It.IsAny<ForgeTask>(), tempRepo, It.IsAny<IReadOnlyList<int>>(), null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Disk full"));

            var service = CreateBacklogService();
            var result = await service.CreateQuickNoteAsync(ws, "Resilient Note", null);

            Assert.NotNull(result.Task);
            Assert.Contains("Disk full", result.MarkdownSyncWarning);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Open)]
    [InlineData(TaskOverallStatus.Failed)]
    [InlineData(TaskOverallStatus.Closed)]
    public async Task DeleteSuggestionAsync_BlocksDeletion_WhenActiveDependentExists(TaskOverallStatus dependentStatus)
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 13, Name = "BlockDelWS" });
        var suggestion = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Root Suggestion",
            Status = TaskOverallStatus.Suggested
        });
        var dependent = await _taskRepository.CreateAsync(
            new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Dependent",
                Status = dependentStatus
            },
            dependsOn: [suggestion.Id]);
        _dependencyStore.AddTask(suggestion.Id, ws.Id, TaskOverallStatus.Suggested);
        _dependencyStore.AddTask(dependent.Id, ws.Id, dependentStatus);
        _dependencyStore.AddDependency(ws.Id, dependent.Id, suggestion.Id);

        var service = CreateBacklogService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteSuggestionAsync(ws, suggestion.Id));
        Assert.Contains($"#{dependent.Id}", ex.Message);
        Assert.NotNull(await _taskRepository.GetByIdAsync(suggestion.Id));
    }

    [Fact]
    public async Task DeleteSuggestionAsync_AllowsDeletion_WhenOnlyCancelledDependentExists_AndCleansMarkdown()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-del-ok-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 14, Name = "AllowDelWS", RepositoryPath = tempRepo });
            var suggestion = await _taskRepository.CreateAsync(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Safe To Delete",
                Status = TaskOverallStatus.Suggested
            });
            await _taskRepository.CreateAsync(
                new ForgeTask
                {
                    WorkspaceId = ws.Id,
                    Title = "Cancelled Dep",
                    Status = TaskOverallStatus.Cancelled
                },
                dependsOn: [suggestion.Id]);

            var service = CreateBacklogService();
            var result = await service.DeleteSuggestionAsync(ws, suggestion.Id);

            Assert.Equal(suggestion.Id, result.DeletedTaskId);
            Assert.Null(await _taskRepository.GetByIdAsync(suggestion.Id));
            _markdownSyncMock.Verify(
                m => m.ArchiveOrCleanupTaskFileAsync(
                    It.Is<ForgeTask>(t => t.Id == suggestion.Id),
                    tempRepo,
                    false,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IdeationProposalService_TriStateActions_PersistAtomically_AndScheduleAppropriately()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace
        {
            Id = 15,
            Name = "TriStateWS",
            DefaultBaseBranch = "main",
            GitHubSettings = new GitHubIntegrationSettings { Enabled = false, PullRequestDeliveryEnabled = false }
        });

        var coordMock = new Mock<IIdeationConversationCoordinator>();
        var proposalService = CreateProposalService(coordinator: coordMock.Object);

        // 1. Approve & Queue with closed prereq -> atomically Draft -> Open + TryScheduleOpenTaskIfReadyAsync called
        var draftToApprove = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = ws.Id, Title = "Initial Draft", Description = "Old", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "Draft created");

        var vmApprove = new IdeationProposalViewModel
        {
            CreatedTaskId = draftToApprove.Id,
            Title = "Approved Feature",
            Description = "Updated scope",
            Priority = TaskPriority.High,
            Difficulty = TaskDifficulty.Difficult,
            MergeMode = MergeMode.Automatic
        };
        _orchestrator.TryScheduleOpenTaskResult = true;

        var approveResult = await proposalService.ApproveAndQueueProposalAsync(ws, vmApprove);

        Assert.True(approveResult.WasScheduled);
        Assert.Equal(TaskOverallStatus.Open, approveResult.CreatedTask.Status);
        Assert.Equal(MergeMode.Automatic, approveResult.CreatedTask.MergeMode);
        Assert.Equal("Approved Feature", approveResult.CreatedTask.Title);
        Assert.Equal(TaskOverallStatus.Open, vmApprove.PersistedStatus);
        Assert.True(vmApprove.IsApprovedAndQueued);
        Assert.Contains(draftToApprove.Id, _orchestrator.TryScheduleOpenTaskCalls);
        // Atomic update: only 1 history entry added on top of baseline (no double-mutation)
        var approveHistory = await _taskRepository.GetHistoryAsync(draftToApprove.Id);
        Assert.Equal(2, approveHistory.Count);
        Assert.Equal(AuditActors.User, approveHistory[^1].ChangedBy);

        // 2. Keep as Suggestion -> Draft -> Suggested, never calls TryScheduleOpenTaskIfReadyAsync
        _orchestrator.TryScheduleOpenTaskCalls.Clear();
        var draftToKeep = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = ws.Id, Title = "Draft Suggestion", Description = "Scope", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "Draft created");

        var vmKeep = new IdeationProposalViewModel
        {
            CreatedTaskId = draftToKeep.Id,
            Title = "Kept Suggestion",
            Description = "Refined scope",
            Priority = TaskPriority.Low,
            MergeMode = MergeMode.ManualReviewRequired
        };

        var keepResult = await proposalService.KeepProposalAsSuggestionAsync(ws, vmKeep);

        Assert.False(keepResult.WasScheduled);
        Assert.Equal(TaskOverallStatus.Suggested, keepResult.CreatedTask.Status);
        Assert.Equal(TaskOverallStatus.Suggested, vmKeep.PersistedStatus);
        Assert.True(vmKeep.IsSavedAsSuggestion);
        Assert.Empty(_orchestrator.TryScheduleOpenTaskCalls);

        // 3. Approve & Queue with ExternalPullRequest when unavailable -> fails fast before mutating DB
        var draftInvalidPr = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = ws.Id, Title = "Invalid PR Draft", Description = "Scope", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "Draft created");
        var vmInvalidPr = new IdeationProposalViewModel
        {
            CreatedTaskId = draftInvalidPr.Id,
            Title = "Invalid PR Draft",
            Description = "Scope",
            MergeMode = MergeMode.ExternalPullRequest
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => proposalService.ApproveAndQueueProposalAsync(ws, vmInvalidPr));
        Assert.Equal(TaskOverallStatus.Draft, (await _taskRepository.GetByIdAsync(draftInvalidPr.Id))!.Status);

        // 4. Discard -> Deletes draft from DB
        await proposalService.PurgeDraftProposalAsync(ws, vmInvalidPr);
        Assert.Null(await _taskRepository.GetByIdAsync(draftInvalidPr.Id));
    }

    [Fact]
    public async Task IdeationBacklogTab_SupportsQuickNote_Filtering_PromoteModal_Refine_AndDelete()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 16, Name = "TabWS", DefaultBaseBranch = "main" });

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_dependencyStore);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSyncMock.Object);
        Services.AddSingleton<ITaskOrchestrator>(_orchestrator);
        Services.AddSingleton(Moq.Mock.Of<ITaskMutationService>());
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IIdeationBacklogService>(CreateBacklogService());
        TestServices.AddDefaultWebUiServices(Services);

        // Disabled state when ActiveWorkspace == null
        var noWsCut = Render<IdeationBacklogTab>(p => p
            .Add(t => t.ActiveWorkspace, null)
            .Add(t => t.WorkspaceTasks, Array.Empty<ForgeTask>()));
        Assert.True(noWsCut.Find("#ideation-quick-note-submit").HasAttribute("disabled"));
        Assert.Contains("Select or create an active workspace", noWsCut.Markup);

        // Active workspace: capture Quick Note, filter, promote, refine, delete
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);

        var draftShouldBeExcluded = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Hidden Draft Task",
            Status = TaskOverallStatus.Draft
        });
        var p1Suggestion = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Urgent Memory Leak",
            Description = "Fix circuit leak",
            Status = TaskOverallStatus.Suggested,
            Priority = TaskPriority.Critical,
            Origin = TaskOrigin.Ideation
        });

        ForgeTask? refinedTask = null;
        var refreshCalls = 0;

        var cut = Render<IdeationBacklogTab>(p => p
            .Add(t => t.ActiveWorkspace, ws)
            .Add(t => t.WorkspaceTasks, [draftShouldBeExcluded, p1Suggestion])
            .Add(t => t.OnRefineTask, EventCallback.Factory.Create<ForgeTask>(this, t => refinedTask = t))
            .Add(t => t.OnTasksChanged, EventCallback.Factory.Create(this, () => refreshCalls++)));

        // Draft must be strictly excluded
        Assert.DoesNotContain("Hidden Draft Task", cut.Markup);
        Assert.Contains("Urgent Memory Leak", cut.Markup);

        // Inline quick note submission
        await cut.InvokeAsync(() =>
        {
            cut.Find("#ideation-quick-note-title").Input("Quick Note Task");
            cut.Find("#ideation-quick-note-description").Input("Captured from tab");
        });
        await cut.InvokeAsync(() => cut.Find("#ideation-quick-note-submit").Click());

        var allTasks = await _taskRepository.GetByWorkspaceIdAsync(ws.Id);
        var quickNote = Assert.Single(allTasks, t => t.Title == "Quick Note Task");
        Assert.Equal(TaskOverallStatus.Suggested, quickNote.Status);
        Assert.True(refreshCalls >= 1);

        // Re-render with updated tasks and test filtering + refine + promote + delete
        cut.Render(p => p
            .Add(t => t.ActiveWorkspace, ws)
            .Add(t => t.WorkspaceTasks, allTasks)
            .Add(t => t.OnRefineTask, EventCallback.Factory.Create<ForgeTask>(this, t => refinedTask = t))
            .Add(t => t.OnTasksChanged, EventCallback.Factory.Create(this, () => refreshCalls++)));

        await cut.InvokeAsync(() => cut.Find("#ideation-suggestions-priority-filter").Change("1"));
        Assert.Single(cut.FindAll("article.suggestion-card"));
        Assert.Contains("Urgent Memory Leak", cut.Markup);

        await cut.InvokeAsync(() => cut.Find("#ideation-suggestions-priority-filter").Change("0"));
        Assert.Equal(2, cut.FindAll("article.suggestion-card").Count);

        // Refine button
        await cut.InvokeAsync(() =>
            cut.Find($"article[data-suggestion-id='{p1Suggestion.Id}'] button.suggestion-refine-btn").Click());
        Assert.NotNull(refinedTask);
        Assert.Equal(p1Suggestion.Id, refinedTask!.Id);

        // Approve & Queue modal promotion
        await cut.InvokeAsync(() =>
            cut.Find($"article[data-suggestion-id='{p1Suggestion.Id}'] button.suggestion-approve-btn").Click());
        var promoteConfirm = cut.Find(".maintainer-promotion-modal button.forge-btn-primary");
        await cut.InvokeAsync(() => promoteConfirm.Click());
        Assert.NotNull(_orchestrator.LastPromotedCall);
        Assert.Equal(p1Suggestion.Id, _orchestrator.LastPromotedCall!.Value.TaskId);

        // Delete with confirmation
        await cut.InvokeAsync(() =>
            cut.Find($"article[data-suggestion-id='{quickNote.Id}'] button.suggestion-delete-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#btn-confirm-delete-suggestion").Click());
        Assert.Null(await _taskRepository.GetByIdAsync(quickNote.Id));
    }

    [Fact]
    public async Task TopNavBar_QuickNoteModal_RendersOutsideHeader_AndLiveRefreshesIdeationPage()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 17, Name = "TopNavWS", DefaultBaseBranch = "main" });
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);

        var backlogService = CreateBacklogService();

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_dependencyStore);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSyncMock.Object);
        Services.AddSingleton(Moq.Mock.Of<ITaskMutationService>());
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IIdeationBacklogService>(backlogService);
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton(new Mock<ITaskDiskSyncCoordinator>().Object);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(_dependencyStore));
        Services.AddSingleton(new Mock<ITaskMutationService>().Object);
        Services.AddSingleton(NullLogger<TopNavBar>.Instance);
        Services.AddSingleton(NullLogger<Ideation>.Instance);
        TestServices.AddDefaultWebUiServices(Services);

        var topNavCut = Render<TopNavBar>();
        var ideationCut = Render<Ideation>(p => p.Add(i => i.WorkspaceId, ws.Id));

        // Open Quick Note modal from TopNavBar
        await topNavCut.InvokeAsync(() => topNavCut.Find("#nav-btn-quick-note").Click());
        var modal = topNavCut.Find("#topbar-quick-note-modal");
        Assert.NotNull(modal);

        // Must be rendered OUTSIDE <header class="top-navbar">
        var header = topNavCut.Find("header.top-navbar");
        Assert.Null(header.QuerySelector("#topbar-quick-note-modal"));

        // Submit Quick Note from TopNavBar
        await topNavCut.InvokeAsync(() =>
        {
            topNavCut.Find("#topbar-quick-note-title").Input("Global Quick Idea");
            topNavCut.Find("#topbar-quick-note-description").Input("Captured from top bar");
        });
        await topNavCut.InvokeAsync(() => topNavCut.Find("#topbar-quick-note-submit").Click());

        // Ideation.razor receives OnWorkspaceTasksChanged and updates Suggestions count badge live
        ideationCut.WaitForAssertion(() =>
        {
            Assert.Contains("1", ideationCut.Find("#ideation-side-tab-suggestions .forge-badge").TextContent);
        });

        await ideationCut.InvokeAsync(() => ideationCut.Find("#ideation-side-tab-suggestions").Click());
        ideationCut.WaitForAssertion(() =>
        {
            Assert.Contains("Global Quick Idea", ideationCut.Markup);
        });
    }

    [Fact]
    public async Task IdeationPage_RefineInIdeation_HandlesSameTaskIdReselection_AndSwitchesMobilePaneToChat()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 18, Name = "RefineSameWS", DefaultBaseBranch = "main" });
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);

        var suggestion = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Refine Me Twice",
                Description = "Scope",
                Status = TaskOverallStatus.Suggested,
                Priority = TaskPriority.Normal
            },
            null,
            AuditActors.User,
            "Seeded");

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_dependencyStore);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSyncMock.Object);
        Services.AddSingleton(Moq.Mock.Of<ITaskMutationService>());
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IIdeationBacklogService>(CreateBacklogService());
        Services.AddSingleton(NullLogger<Ideation>.Instance);
        TestServices.AddDefaultWebUiServices(Services);

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"/w/{ws.Id}/ideation?taskId={suggestion.Id}");

        var cut = Render<Ideation>(p => p.Add(i => i.WorkspaceId, ws.Id));

        cut.WaitForAssertion(() => Assert.Contains("Refine Me Twice", cut.Find("textarea.chat-textarea").GetAttribute("value") ?? string.Empty));

        // Switch mobile pane to Suggestions tab and clear composer
        await cut.InvokeAsync(() => cut.Find("#ideation-tab-suggestions").Click());
        Assert.Contains("active", cut.Find("#ideation-tab-suggestions").ClassName);
        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input(""));

        // Click Refine in Ideation for the SAME taskId already in URL
        await cut.InvokeAsync(() =>
            cut.Find($"article[data-suggestion-id='{suggestion.Id}'] button.suggestion-refine-btn").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("active", cut.Find("#ideation-tab-chat").ClassName);
            Assert.Contains("mobile-pane-chat", cut.Find(".ideation-grid").ClassName);
            Assert.Contains($"get_task({suggestion.Id})", cut.Find("textarea.chat-textarea").GetAttribute("value") ?? string.Empty);
        });
    }

    [Fact]
    public async Task TopNavBar_QuickNoteModal_DisablesWhenNoWorkspace_AndLiveRefreshesBacklogPage()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_dependencyStore);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSyncMock.Object);
        Services.AddSingleton(Moq.Mock.Of<ITaskMutationService>());
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IIdeationBacklogService>(CreateBacklogService());
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton(new Mock<ITaskDiskSyncCoordinator>().Object);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(_dependencyStore));
        Services.AddSingleton(new Mock<ITaskMutationService>().Object);
        Services.AddSingleton(NullLogger<TopNavBar>.Instance);
        Services.AddSingleton(NullLogger<Backlog>.Instance);
        TestServices.AddDefaultWebUiServices(Services);

        // 1. No active workspace -> modal disables submit and displays guidance
        var topNavCut = Render<TopNavBar>();
        await topNavCut.InvokeAsync(() => topNavCut.Find("#nav-btn-quick-note").Click());
        Assert.NotNull(topNavCut.Find("#topbar-quick-note-no-workspace"));
        Assert.True(topNavCut.Find("#topbar-quick-note-submit").HasAttribute("disabled"));
        Assert.True(topNavCut.Find("#topbar-quick-note-title").HasAttribute("disabled"));

        // 2. Activate workspace and mount Backlog page; submitting note live-refreshes Backlog
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 19, Name = "BacklogLiveWS", DefaultBaseBranch = "main" });
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);

        var backlogCut = Render<Backlog>(p => p.Add(b => b.WorkspaceId, ws.Id));
        backlogCut.WaitForAssertion(() => Assert.DoesNotContain("Backlog Live Note", backlogCut.Markup));

        await topNavCut.InvokeAsync(() =>
        {
            topNavCut.Find("#topbar-quick-note-title").Input("Backlog Live Note");
            topNavCut.Find("#topbar-quick-note-description").Input("Synced live");
        });
        await topNavCut.InvokeAsync(() => topNavCut.Find("#topbar-quick-note-submit").Click());

        backlogCut.WaitForAssertion(() =>
        {
            Assert.Contains("Backlog Live Note", backlogCut.Markup);
        });
    }

    [Theory]
    [InlineData(TaskOverallStatus.Suggested)]
    [InlineData(TaskOverallStatus.Open)]
    public async Task PurgeDraftProposalAsync_And_DismissProposalAsync_BlockDiscard_WhenActiveDependentExists(TaskOverallStatus dependentStatus)
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 20, Name = "DiscardGuardWS", DefaultBaseBranch = "main" });

        var draft = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = ws.Id, Title = "Prereq Draft", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "Draft created");
        var dependent = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = ws.Id, Title = "Active Dependent", Status = dependentStatus },
            dependsOn: [draft.Id],
            AuditActors.User,
            "Dependent created");
        _dependencyStore.AddTask(draft.Id, ws.Id, TaskOverallStatus.Draft);
        _dependencyStore.AddTask(dependent.Id, ws.Id, dependentStatus);
        _dependencyStore.AddDependency(ws.Id, dependent.Id, draft.Id);

        var proposalService = CreateProposalService();
        var vm = IdeationProposalViewModel.FromProposal(
            new IdeationProposal("Prereq Draft", "Scope", TaskPriority.Normal, TaskId: draft.Id),
            [draft]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => proposalService.PurgeDraftProposalAsync(ws, vm));
        Assert.Contains($"#{dependent.Id}", ex.Message);
        Assert.NotNull(await _taskRepository.GetByIdAsync(draft.Id));

        // Verify IdeationSessionState surfaces Dismissal Error and preserves card in Proposals
        var sessionState = TestServices.CreateIdeationSessionState(
            taskRepository: _taskRepository,
            workflowRepository: _workflowRepository,
            dependencyStore: _dependencyStore);
        sessionState.Proposals.Add(vm);

        var notifications = new List<(string Title, string Message, ToastLevel Level)>();
        sessionState.OnNotification += (title, msg, level) => notifications.Add((title, msg, level));

        var dismissed = await sessionState.DismissProposalAsync(ws, vm);

        Assert.False(dismissed);
        Assert.Single(sessionState.Proposals);
        Assert.NotNull(await _taskRepository.GetByIdAsync(draft.Id));
        Assert.Contains(notifications, n => n.Title == "Dismissal Error" && n.Level == ToastLevel.Error);
        Assert.DoesNotContain(notifications, n => n.Title == "Proposal Discarded");
    }

    [Fact]
    public async Task DismissProposalAsync_WhenDeleteThrows_KeepsProposalInList_AndShowsErrorNotification()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 21, Name = "DeleteErrWS", DefaultBaseBranch = "main" });
        var draft = new ForgeTask { Id = 301, WorkspaceId = ws.Id, Title = "Failing Draft", Status = TaskOverallStatus.Draft };

        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock.Setup(r => r.GetByIdAsync(draft.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(draft);
        taskRepoMock.Setup(r => r.GetWorkspaceDependenciesAsync(ws.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, IReadOnlyList<int>>());
        taskRepoMock.Setup(r => r.DeleteAsync(draft.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite busy"));

        var sessionState = TestServices.CreateIdeationSessionState(taskRepository: taskRepoMock.Object);
        var vm = IdeationProposalViewModel.FromProposal(
            new IdeationProposal("Failing Draft", "Scope", TaskPriority.Normal, TaskId: draft.Id),
            [draft]);
        sessionState.Proposals.Add(vm);

        var notifications = new List<(string Title, string Message, ToastLevel Level)>();
        sessionState.OnNotification += (title, msg, level) => notifications.Add((title, msg, level));

        var dismissed = await sessionState.DismissProposalAsync(ws, vm);

        Assert.False(dismissed);
        Assert.Single(sessionState.Proposals);
        Assert.Contains(notifications, n => n.Title == "Dismissal Error" && n.Message.Contains("SQLite busy") && n.Level == ToastLevel.Error);
        Assert.DoesNotContain(notifications, n => n.Title == "Proposal Discarded");
    }

    [Theory]
    [InlineData(TaskOverallStatus.Open)]
    [InlineData(TaskOverallStatus.Implemented)]
    [InlineData(TaskOverallStatus.Closed)]
    public async Task SaveProposalTaskAsync_RefusesToOverwrite_NonDraftTask(TaskOverallStatus existingStatus)
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 22, Name = "NonDraftGuardWS", DefaultBaseBranch = "main" });

        var existing = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Original Title",
                Description = "Original Scope",
                Status = existingStatus,
                Priority = TaskPriority.High
            },
            null,
            AuditActors.User,
            "Seeded");

        var proposalService = CreateProposalService();
        var vm = new IdeationProposalViewModel
        {
            CreatedTaskId = existing.Id,
            Title = "Attempted Overwrite",
            Description = "Should fail",
            Priority = TaskPriority.Trivial
        };

        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() => proposalService.KeepProposalAsSuggestionAsync(ws, vm));
        await Assert.ThrowsAsync<TaskCannotBeModifiedException>(() => proposalService.ApproveAndQueueProposalAsync(ws, vm));

        var reloaded = await _taskRepository.GetByIdAsync(existing.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Original Title", reloaded!.Title);
        Assert.Equal(existingStatus, reloaded.Status);
    }

    [Fact]
    public async Task RefreshWorkspaceTasksAsync_PreservesUnsavedDraftEdits_WhileMergingExternalDbChanges()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 23, Name = "MergeDraftWS", DefaultBaseBranch = "main" });

        var prereq = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Prereq",
            Status = TaskOverallStatus.Open
        });
        var draft1 = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Draft 1",
            Description = "Scope 1",
            Priority = TaskPriority.Normal,
            Status = TaskOverallStatus.Draft
        });
        var draft2 = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Draft 2 Initial",
            Description = "Scope 2 Initial",
            Priority = TaskPriority.Normal,
            MergeMode = MergeMode.ManualReviewRequired,
            Status = TaskOverallStatus.Draft
        });

        var sessionState = TestServices.CreateIdeationSessionState(
            taskRepository: _taskRepository,
            workflowRepository: _workflowRepository,
            dependencyStore: _dependencyStore);

        var vm1 = sessionState.TryAddProposal(new IdeationProposal("Draft 1", "Scope 1", TaskPriority.Normal, TaskId: draft1.Id), [prereq, draft1, draft2])!;
        var vm2 = sessionState.TryAddProposal(new IdeationProposal("Draft 2 Initial", "Scope 2 Initial", TaskPriority.Normal, TaskId: draft2.Id), [prereq, draft1, draft2])!;

        // User edits Draft 2 in memory without saving yet
        vm2.Title = "Unsaved User Title";
        vm2.Description = "Unsaved User Scope";
        vm2.Priority = TaskPriority.Critical;
        vm2.MergeMode = MergeMode.Automatic;
        vm2.SelectedDependencyIds.Add(prereq.Id);

        // Saving Draft 1 triggers RefreshWorkspaceTasksAsync
        await sessionState.KeepProposalAsSuggestionAsync(ws, vm1);

        Assert.Equal("Unsaved User Title", vm2.Title);
        Assert.Equal("Unsaved User Scope", vm2.Description);
        Assert.Equal(TaskPriority.Critical, vm2.Priority);
        Assert.Equal(MergeMode.Automatic, vm2.MergeMode);
        Assert.Equal([prereq.Id], vm2.SelectedDependencyIds);

        // External DB update changes Draft 2's Title ONLY; unsaved Description/Priority/MergeMode remain intact
        draft2.Title = "Externally Edited Title";
        await _taskRepository.UpdateAsync(draft2);

        await sessionState.RefreshWorkspaceTasksAsync(ws.Id);

        Assert.Equal("Externally Edited Title", vm2.Title);
        Assert.Equal("Unsaved User Scope", vm2.Description);
        Assert.Equal(TaskPriority.Critical, vm2.Priority);
        Assert.Equal(MergeMode.Automatic, vm2.MergeMode);
        Assert.Equal([prereq.Id], vm2.SelectedDependencyIds);

        // External transition of Draft 2 to Open updates PersistedStatus and marks IsApprovedAndQueued
        draft2.Status = TaskOverallStatus.Open;
        await _taskRepository.UpdateAsync(draft2);

        await sessionState.RefreshWorkspaceTasksAsync(ws.Id);

        Assert.Equal(TaskOverallStatus.Open, vm2.PersistedStatus);
        Assert.True(vm2.IsApprovedAndQueued);
    }

    [Fact]
    public async Task IdeationProposalCard_PreventsDoubleSubmit_AndCachesPullRequestAvailability()
    {
        var ws = await _workspaceRepository.CreateAsync(new Workspace
        {
            Id = 24,
            Name = "PrCacheWS",
            RepositoryPath = "/repo/pr-cache",
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = true,
                PullRequestDeliveryEnabled = true,
                RepositoryOwner = "org",
                RepositoryName = "repo"
            }
        });
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);
        _prDeliveryMock.Setup(s => s.IsPullRequestDeliveryAvailableAsync(It.IsAny<Workspace?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_prDeliveryMock.Object);
        Services.AddSingleton(_toastService);
        TestServices.AddDefaultWebUiServices(Services);

        var tcs = new TaskCompletionSource();
        var invokeCount = 0;
        var proposal = new IdeationProposalViewModel { Title = "Guarded Proposal" };

        var cut = Render<IdeationProposalCard>(p => p
            .Add(c => c.Proposal, proposal)
            .Add(c => c.OnApproveAndQueue, EventCallback.Factory.Create<IdeationProposalViewModel>(this, async _ =>
            {
                Interlocked.Increment(ref invokeCount);
                await tcs.Task;
            })));

        // Re-render with unchanged workspace settings -> PR delivery check should stay cached at 1 call
        cut.Render(p => p
            .Add(c => c.Proposal, proposal)
            .Add(c => c.WorkspaceTasks, [new ForgeTask { Id = 900, WorkspaceId = ws.Id, Title = "Other", Status = TaskOverallStatus.Open }]));

        _prDeliveryMock.Verify(
            s => s.IsPullRequestDeliveryAvailableAsync(It.Is<Workspace?>(w => w != null && w.Id == ws.Id), It.IsAny<CancellationToken>()),
            Times.Once);

        // Start first click without awaiting completion; buttons become disabled and second click is ignored
        var firstClickTask = cut.InvokeAsync(() => cut.Find("button.approve-queue-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Find("button.approve-queue-btn").HasAttribute("disabled"));
            Assert.True(cut.Find("button.keep-suggestion-btn").HasAttribute("disabled"));
            Assert.True(cut.Find("button.discard-btn").HasAttribute("disabled"));
        });

        await cut.InvokeAsync(() => cut.Find("button.approve-queue-btn").Click());
        Assert.Equal(1, invokeCount);

        tcs.SetResult();
        await firstClickTask;
    }

    [Fact]
    public async Task TasksPage_ExcludesDraftFromRawCount_AndLiveRefreshesOnQuickNote()
    {
        await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
        var ws = await _workspaceRepository.CreateAsync(new Workspace { Id = 25, Name = "TasksLiveWS", DefaultBaseBranch = "main" });
        _workspaceState.SetKnownWorkspaces([ws]);
        _workspaceState.SetActiveWorkspace(ws);

        await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Title = "Hidden Draft", Status = TaskOverallStatus.Draft });
        await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Title = "Visible Suggestion", Status = TaskOverallStatus.Suggested });
        await _taskRepository.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Title = "Visible Open", Status = TaskOverallStatus.Open });

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton(NullLogger<Tasks>.Instance);

        var cut = Render<Tasks>(p => p.Add(t => t.WorkspaceId, ws.Id));

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Hidden Draft", cut.Markup);
            Assert.Contains("Visible Suggestion", cut.Markup);
            Assert.Contains("Visible Open", cut.Markup);
            Assert.Contains("Showing 2 of 2 task(s)", cut.Find(".tasks-stats-row").TextContent);
        });

        // Creating a quick note via IdeationBacklogService live-refreshes /tasks
        var backlogService = CreateBacklogService();
        await backlogService.CreateQuickNoteAsync(ws, "Live Tasks Quick Note", "Added from TopNav");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Live Tasks Quick Note", cut.Markup);
            Assert.Contains("Showing 3 of 3 task(s)", cut.Find(".tasks-stats-row").TextContent);
        });
    }

    [Fact]
    public async Task IdeationBacklogTab_ResetsDeleteConfirmation_WhenWorkspaceChanges()
    {
        var wsA = new Workspace { Id = 26, Name = "WS-A", DefaultBaseBranch = "main" };
        var wsB = new Workspace { Id = 27, Name = "WS-B", DefaultBaseBranch = "main" };
        var suggestionA = new ForgeTask { Id = 401, WorkspaceId = wsA.Id, Title = "Suggestion A", Status = TaskOverallStatus.Suggested };

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<ITaskDependencyStore>(_dependencyStore);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSyncMock.Object);
        Services.AddSingleton<ITaskOrchestrator>(_orchestrator);
        Services.AddSingleton(Moq.Mock.Of<ITaskMutationService>());
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton<IIdeationBacklogService>(CreateBacklogService());
        TestServices.AddDefaultWebUiServices(Services);

        var cut = Render<IdeationBacklogTab>(p => p
            .Add(t => t.ActiveWorkspace, wsA)
            .Add(t => t.WorkspaceTasks, [suggestionA]));

        await cut.InvokeAsync(() =>
            cut.Find($"article[data-suggestion-id='{suggestionA.Id}'] button.suggestion-delete-btn").Click());
        Assert.NotEmpty(cut.FindAll(".suggestion-delete-confirm"));

        // Switch workspace -> stale delete confirmation must be cleared
        cut.Render(p => p
            .Add(t => t.ActiveWorkspace, wsB)
            .Add(t => t.WorkspaceTasks, [suggestionA]));
        Assert.Empty(cut.FindAll(".suggestion-delete-confirm"));
    }

    [Fact]
    public async Task IdeationBacklogService_MarksDirtyAndNotifiesWorkspace_EvenIfMarkdownSyncIsCancelled()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-qn-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            await _workflowRepository.CreateWorkflowAsync(CreateDefaultWorkflow());
            var ws = await _workspaceRepository.CreateAsync(new Workspace
            {
                Id = 28,
                Name = "CancelNoteWS",
                RepositoryPath = tempRepo,
                DefaultBaseBranch = "main"
            });

            using var cts = new CancellationTokenSource();
            _markdownSyncMock
                .Setup(m => m.SyncTaskToDiskAsync(It.IsAny<ForgeTask>(), tempRepo, It.IsAny<IReadOnlyList<int>>(), null, It.IsAny<CancellationToken>()))
                .Callback(() => cts.Cancel())
                .ThrowsAsync(new OperationCanceledException(cts.Token));

            var coordMock = new Mock<IIdeationConversationCoordinator>();
            var notifiedWorkspaces = new List<int>();
            _workspaceState.OnWorkspaceTasksChanged += id => notifiedWorkspaces.Add(id);

            var service = CreateBacklogService(coordinator: coordMock.Object);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.CreateQuickNoteAsync(ws, "Note With Cancelled Sync", null, cts.Token));

            coordMock.Verify(c => c.MarkWorkspaceContextDirty(ws.Id), Times.Once);
            Assert.Equal([ws.Id], notifiedWorkspaces);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }
}
