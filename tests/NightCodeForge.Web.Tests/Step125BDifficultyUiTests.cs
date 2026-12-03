using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Backlog;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Components.Triage;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class Step125BDifficultyUiTests : BunitContext
{
    [Fact]
    public void TaskHistoryDiffService_EmitsDifficultyFieldChange_WhenDifficultyChanges()
    {
        var diffService = new TaskHistoryDiffService();
        var histories = new List<ForgeTaskHistory>
        {
            new()
            {
                Id = 1,
                TaskId = 5,
                Version = 1,
                Title = "Task",
                Description = "Desc",
                Status = TaskOverallStatus.Open,
                Priority = TaskPriority.Normal,
                Difficulty = TaskDifficulty.Standard,
                ChangedAt = DateTime.UtcNow.AddMinutes(-5)
            },
            new()
            {
                Id = 2,
                TaskId = 5,
                Version = 2,
                Title = "Task",
                Description = "Desc",
                Status = TaskOverallStatus.Open,
                Priority = TaskPriority.Normal,
                Difficulty = TaskDifficulty.Expert,
                ChangedAt = DateTime.UtcNow
            }
        };

        var timeline = diffService.BuildTimeline(histories);
        Assert.Equal(2, timeline.Count);
        var latest = timeline[0];
        Assert.Equal(TaskDifficulty.Expert, latest.Difficulty);
        var diffChange = Assert.Single(latest.FieldChanges);
        Assert.Equal("Difficulty", diffChange.FieldName);
        Assert.Equal("Standard", diffChange.OldValue);
        Assert.Equal("Expert", diffChange.NewValue);
        Assert.Equal("badge-purple", diffChange.BadgeClass);
    }

    [Fact]
    public async Task TaskMutationService_UpdateDifficultyAsync_UpdatesTaskAndRecordsHistory()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var syncMock = new MockTaskMarkdownSyncService();
        var orchestrator = new MockTaskOrchestrator();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        var mutationService = new TaskMutationService(
            taskRepo,
            workspaceRepo,
            new InMemoryTaskDependencyStore(),
            syncMock,
            orchestrator,
            telemetryMock.Object,
            Mock.Of<NightCodeForge.Core.Interfaces.IIdeationConversationCoordinator>(),
            NullLogger<TaskMutationService>.Instance);

        var ws = await workspaceRepo.CreateAsync(new Workspace { Name = "MutWS", RepositoryPath = "/mut" });
        var task = await taskRepo.CreateWithBaselineAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Mutate Difficulty",
            Difficulty = TaskDifficulty.Standard
        }, null, AuditActors.User, "Init");

        await mutationService.UpdateDifficultyAsync(task, TaskDifficulty.Expert);

        var updated = await taskRepo.GetByIdAsync(task.Id);
        Assert.Equal(TaskDifficulty.Expert, updated!.Difficulty);

        var history = await taskRepo.GetHistoryAsync(task.Id);
        Assert.Contains(history, h => h.Difficulty == TaskDifficulty.Expert && (h.ChangeReason?.Contains("Standard to Expert") ?? false));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            mutationService.UpdateDifficultyAsync(task, (TaskDifficulty)999));
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_OrdersLifecycle_ManagesSelfContainedTiers_AndTracksDirtyState()
    {
        var profiles = AgentProfile.CreateStandardGlobalProfiles("qwen3.5:35b").ToList();
        profiles.Add(new AgentProfile
        {
            Id = "custom-stage",
            Name = "Custom Stage",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3.5:35b"
        });

        var ordered = AgentProfileSettingsPresentationHelper.OrderProfilesByLifecycle(profiles);
        Assert.Equal(
            [StandardStageIds.TaskReview, StandardStageIds.Implementation, StandardStageIds.CodeReviewAndFix, "custom-stage"],
            ordered.PipelineRoles.Select(r => r.BaseStageId).ToArray());
        Assert.Equal(
            [StandardStageIds.Triage, StandardStageIds.Ideation],
            ordered.PrePipelineRoles.Select(r => r.BaseStageId).ToArray());
        Assert.Equal([1, 2, 3, 4, 5, 6], ordered.AllOrdered.Select(r => r.StepNumber).ToArray());

        var impl = profiles.Single(p => p.Id == StandardStageIds.Implementation);
        var review = profiles.Single(p => p.Id == StandardStageIds.TaskReview);
        var codeReview = profiles.Single(p => p.Id == StandardStageIds.CodeReviewAndFix);

        var snapshot = AgentProfileSettingsPresentationHelper.CreateSnapshot(profiles);
        Assert.Equal(0, AgentProfileSettingsPresentationHelper.CountDirtyProfiles(profiles, snapshot));

        // Inherit Expert on impl -> inherits Difficult ("Same as Difficult")
        AgentProfileSettingsPresentationHelper.InheritTier(impl, TaskDifficulty.Expert);
        var implTiersAfterExpertInherit = AgentProfileSettingsPresentationHelper.BuildTierViewStates(impl, LlmProviderType.OllamaRouter);
        var expertInherited = implTiersAfterExpertInherit.Single(t => t.Difficulty == TaskDifficulty.Expert);
        Assert.False(expertInherited.HasExplicitOverride);
        Assert.Equal("Same as Difficult", expertInherited.InheritedSourceLabel);
        Assert.Equal(impl.DifficultyOverrides![TaskDifficulty.Difficult].ModelName, expertInherited.ModelName);

        // Inherit Difficult as well -> Expert now inherits Standard ("Same as Standard")
        AgentProfileSettingsPresentationHelper.InheritTier(impl, TaskDifficulty.Difficult);
        Assert.Null(impl.DifficultyOverrides);
        var implTiersAllInherited = AgentProfileSettingsPresentationHelper.BuildTierViewStates(impl, LlmProviderType.OllamaRouter);
        Assert.Equal("Same as Standard", implTiersAllInherited.Single(t => t.Difficulty == TaskDifficulty.Difficult).InheritedSourceLabel);
        Assert.Equal("Same as Standard", implTiersAllInherited.Single(t => t.Difficulty == TaskDifficulty.Expert).InheritedSourceLabel);
        Assert.Equal("qwen3.5:35b", implTiersAllInherited.Single(t => t.Difficulty == TaskDifficulty.Expert).ModelName);

        // Customize Expert on task-review -> pre-populates and does NOT affect code-review-fix or implementation
        AgentProfileSettingsPresentationHelper.ApplyTierHarnessChange(
            review,
            TaskDifficulty.Expert,
            StandardHarnessIds.Acp,
            "qwen3.5:35b",
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);

        Assert.Equal(StandardHarnessIds.Acp, review.DifficultyOverrides![TaskDifficulty.Expert].HarnessId);
        Assert.Equal(SandboxSecurityTier.Standard, review.SecurityTier);
        Assert.NotEqual(StandardHarnessIds.Acp, codeReview.DifficultyOverrides![TaskDifficulty.Expert].HarnessId);
        Assert.Equal(2, AgentProfileSettingsPresentationHelper.CountDirtyProfiles(profiles, snapshot));

        var drawerSummary = AgentProfileSettingsPresentationHelper.BuildDrawerSummary(review);
        Assert.True(drawerSummary.IsSecurityLockedByAcp);
        Assert.True(drawerSummary.IsMixedHarness);
        Assert.False(drawerSummary.IsAllAcp);
        Assert.Equal("Global Optimizations", drawerSummary.OptimizationsLabel);

        // Restore from snapshot discards dirty edits
        var restored = AgentProfileSettingsPresentationHelper.RestoreFromSnapshot(profiles, snapshot);
        Assert.Equal(0, AgentProfileSettingsPresentationHelper.CountDirtyProfiles(restored, snapshot));
    }

    [Fact]
    public async Task AgentProfilesTab_RendersLifecycleSections_ThreeRowPerRoleTiers_AndDirtyStateBar_WithoutEscalationMatrix()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            await initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen3.5:35b");
        }

        Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlite(conn));
        Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        Services.AddScoped<IWorkspaceRepository, EfCoreWorkspaceRepository>();
        Services.AddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<IGlobalOptimizationSettingsService>(new Mock<IGlobalOptimizationSettingsService>().Object);
        Services.AddSingleton<IWebSearchSettingsService>(new Mock<IWebSearchSettingsService>().Object);
        Services.AddSingleton<IWebSearchService>(new MockWebSearchService());

        var modelCatalog = new Mock<ILlmModelCatalogService>();
        modelCatalog.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3.5:35b", "qwen3.5:35b"), new AvailableModelInfo("qwen3.5:122b", "qwen3.5:122b")]);
        Services.AddSingleton(modelCatalog.Object);

        var gateway = new Mock<ILlmGatewayService>();
        gateway.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        Services.AddSingleton(gateway.Object);
        Services.AddSingleton<IWslMetadataService>(new Mock<IWslMetadataService>().Object);
        Services.AddSingleton<IGitMirrorSyncService>(new Mock<IGitMirrorSyncService>().Object);
        Services.AddMemoryCache();
        Services.AddSingleton<ILlmContextWindowCache, LlmContextWindowCache>();
        Services.AddSingleton<ILlmConfigurationWriter>(new Mock<ILlmConfigurationWriter>().Object);
        Services.AddSingleton(Options.Create(new LlmProviderOptions { DefaultModelId = "qwen3.5:35b" }));
        Services.AddSingleton(Options.Create(new SecurityOptions()));
        Services.AddSingleton(new Mock<IAcpHarnessCatalogService>().Object);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Matrix and cross-role copy action are completely removed
        Assert.Empty(cut.FindAll("#difficulty-escalation-matrix"));
        Assert.DoesNotContain("Same as Architecture & Review", cut.Markup);
        Assert.DoesNotContain("Copy tiers from", cut.Markup);

        // Lifecycle section grouping and jump strip ordering
        var pipelineCards = cut.FindAll("[data-role-section='pipeline'] .profile-card")
            .Select(c => c.GetAttribute("data-profile-id") ?? string.Empty)
            .ToArray();
        Assert.Equal([StandardStageIds.TaskReview, StandardStageIds.Implementation, StandardStageIds.CodeReviewAndFix], pipelineCards);

        var prePipelineCards = cut.FindAll("[data-role-section='pre-pipeline'] .profile-card")
            .Select(c => c.GetAttribute("data-profile-id") ?? string.Empty)
            .ToArray();
        Assert.Equal([StandardStageIds.Triage, StandardStageIds.Ideation], prePipelineCards);

        var jumpLinks = cut.FindAll("#role-jump-strip .role-jump-link");
        Assert.Equal(5, jumpLinks.Count);
        Assert.Contains("Task Review", jumpLinks[0].TextContent);
        Assert.Contains("Ideation", jumpLinks[4].TextContent);

        // Advanced drawers start collapsed with live summary chips and bulk toggle expands all
        Assert.Empty(cut.FindAll(".profile-drawer-body"));
        Assert.Contains("500 turns", cut.Find("[data-profile-id='implementation'] .profile-drawer-chips").TextContent);
        cut.Find("#btn-toggle-all-drawers").Click();
        Assert.Equal(5, cut.FindAll(".profile-drawer-body").Count);
        cut.Find("#btn-toggle-all-drawers").Click();
        Assert.Empty(cut.FindAll(".profile-drawer-body"));

        // Inherit Expert & Difficult on implementation -> collapses to single-line inherited summary
        cut.Find("[data-profile-id='implementation'] [data-tier='Expert'] button.tier-inherit-btn").Click();
        cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] button.tier-inherit-btn").Click();

        var implExpertInherited = cut.Find("[data-profile-id='implementation'] [data-tier='Expert']");
        Assert.Equal("inherited", implExpertInherited.GetAttribute("data-tier-state"));
        Assert.Contains("Same as Standard", implExpertInherited.TextContent);

        // Dirty-state badge and sticky unsaved-changes bar appear
        Assert.Contains("Modified", cut.Find("[data-profile-id='implementation'] .profile-modified-badge").TextContent);
        var unsavedBar = cut.Find("#unsaved-changes-bar");
        Assert.Contains("1 modified role", unsavedBar.TextContent);

        // Customize Expert -> pre-populates and switches harness to ACP without touching code-review-fix
        cut.Find("[data-profile-id='implementation'] [data-tier='Expert'] button.tier-customize-btn").Click();
        var implExpertCustom = cut.Find("[data-profile-id='implementation'] [data-tier='Expert']");
        Assert.Equal("customized", implExpertCustom.GetAttribute("data-tier-state"));
        implExpertCustom.QuerySelector("select.tier-harness-select")!.Change(StandardHarnessIds.Acp);

        var refreshedImplExpert = cut.Find("[data-profile-id='implementation'] [data-tier='Expert']");
        var expertModelSelect = refreshedImplExpert.QuerySelector("select.tier-model-select");
        Assert.NotNull(expertModelSelect);
        Assert.Equal(StandardHarnessIds.Acp, refreshedImplExpert.QuerySelector("select.tier-harness-select")!.GetAttribute("value"));

        // code-review-fix Expert remains on Crucible (no cross-role coupling)
        var codeReviewExpertHarness = cut.Find("[data-profile-id='code-review-fix'] [data-tier='Expert'] select.tier-harness-select");
        Assert.Equal(StandardHarnessIds.Crucible, codeReviewExpertHarness.GetAttribute("value"));

        // Discard restores original baseline and hides sticky bar
        cut.Find("#btn-discard-profiles").Click();
        Assert.Empty(cut.FindAll("#unsaved-changes-bar"));
        Assert.Equal("customized", cut.Find("[data-profile-id='implementation'] [data-tier='Expert']").GetAttribute("data-tier-state"));

        // Make an edit and save via sticky bar -> persists and clears dirty state
        cut.Find("[data-profile-id='implementation'] [data-tier='Expert'] button.tier-inherit-btn").Click();
        cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] button.tier-inherit-btn").Click();
        await cut.InvokeAsync(() => cut.Find("#btn-sticky-save-profiles").Click());

        Assert.Empty(cut.FindAll("#unsaved-changes-bar"));
        await using var verifyDb = new AppDbContext(dbOptions);
        var savedImpl = await verifyDb.AgentProfiles.FindAsync(StandardStageIds.Implementation);
        Assert.Null(savedImpl!.DifficultyOverrides);
    }

    [Fact]
    public async Task CreateTask_And_TaskDetail_And_StageConversationViewer_ExposeDifficultyControlsAndEscalationBadges()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var wsState = new WorkspaceStateService();
        var taskRepo = new InMemoryTaskRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var depStore = new InMemoryTaskDependencyStore();
        var orchestrator = new MockTaskOrchestrator();
        var mutationMock = new Mock<ITaskMutationService>();

        var ws = await wsRepo.CreateAsync(new Workspace { Id = 1, Name = "UI WS", RepositoryPath = "/ui", DefaultBaseBranch = "main" });
        wsState.SetActiveWorkspace(ws);

        Services.AddSingleton(wsState);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<IWorkspaceRepository>(wsRepo);
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<ITaskDependencyStore>(depStore);
        Services.AddSingleton<IDependencyResolutionEngine>(new DependencyResolutionEngine(depStore));
        Services.AddSingleton<ITaskJobQueue>(new Mock<ITaskJobQueue>().Object);
        Services.AddSingleton<IDevQueueService>(new MockDevQueueService());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<ITaskOrchestrator>(orchestrator);
        Services.AddSingleton<ITaskMutationService>(mutationMock.Object);
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ITaskDiffService>(new Mock<ITaskDiffService>().Object);
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        Services.AddSingleton(new ReviewCommentStateService());
        Services.AddSingleton(TestHubConnectionHelper.Create());
        TestServices.AddDefaultWebUiServices(Services);

        // 1. CreateTask selects Expert difficulty chip and submits ForgeTask with Difficulty = Expert
        var createCut = Render<CreateTask>();
        var diffChips = createCut.FindAll(".difficulty-chip-btn");
        Assert.Equal(3, diffChips.Count);
        diffChips[2].Click(); // Expert
        createCut.Find("#task-title-input").Input("Expert UI Task");
        await createCut.InvokeAsync(() => createCut.Find("#btn-save-as-open").Click());

        var createdTasks = await taskRepo.GetByWorkspaceIdAsync(ws.Id);
        var created = Assert.Single(createdTasks);
        Assert.Equal(TaskDifficulty.Expert, created.Difficulty);

        // 2. TaskDetail displays Difficulty badge and fires UpdateDifficultyAsync when clicking Difficult chip
        var detailCut = Render<TaskDetail>(p => p.Add(t => t.TaskId, created.Id));
        Assert.Contains("Expert", detailCut.Markup);
        var detailChips = detailCut.FindAll(".difficulty-chip-btn");
        detailChips[1].Click(); // Difficult
        mutationMock.Verify(
            m => m.UpdateDifficultyAsync(
                It.Is<ForgeTask>(t => t.Id == created.Id),
                TaskDifficulty.Difficult,
                It.IsAny<IEnumerable<int>?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // 3. StageConversationViewer renders Escalated badge on Agentic escalated stages
        var conv = new Conversation
        {
            Id = 50,
            TaskId = created.Id,
            StageId = StandardStageIds.TaskReview,
            StageKind = WorkflowStageKind.Agentic,
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "gemini-4-argon",
            Status = StageExecutionStatus.Completed,
            Turns = []
        };
        var viewerCut = Render<StageConversationViewer>(p => p
            .Add(x => x.Task, created)
            .Add(x => x.Conversation, conv));

        var escBadge = viewerCut.Find(".escalation-badge");
        Assert.Contains("Escalated (Expert: Antigravity ACP / gemini-4-argon)", escBadge.TextContent);
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_StripsPreTaskOverrides_AndCollectsCrucibleModelsAcrossOverrides()
    {
        var triage = new AgentProfile
        {
            Id = StandardStageIds.Triage,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "triage-model",
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Expert] = new() { HarnessId = StandardHarnessIds.Acp, ModelName = "gemini-4-argon" }
            }
        };
        var wsIdeation = new AgentProfile
        {
            Id = $"ws-3:{StandardStageIds.Ideation}",
            WorkspaceId = 3,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "ideation-model",
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Difficult] = new() { HarnessId = StandardHarnessIds.Crucible, ModelName = "arch-122b" }
            }
        };
        var impl = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "coder-32b",
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Difficult] = new() { HarnessId = StandardHarnessIds.Crucible, ModelName = "arch-122b" },
                [TaskDifficulty.Expert] = new() { HarnessId = StandardHarnessIds.Acp, ModelName = "claude-opus-5-5" }
            }
        };

        AgentProfileSettingsPresentationHelper.NormalizeDifficultyOverridesForSave(
            triage,
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);
        AgentProfileSettingsPresentationHelper.NormalizeDifficultyOverridesForSave(
            wsIdeation,
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);
        AgentProfileSettingsPresentationHelper.NormalizeDifficultyOverridesForSave(
            impl,
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);

        Assert.Null(triage.DifficultyOverrides);
        Assert.Null(wsIdeation.DifficultyOverrides);
        Assert.NotNull(impl.DifficultyOverrides);

        var distinctCrucibleModels = AgentProfileSettingsPresentationHelper.GetDistinctCrucibleModelNames([triage, wsIdeation, impl]);
        Assert.Contains("triage-model", distinctCrucibleModels);
        Assert.Contains("ideation-model", distinctCrucibleModels);
        Assert.Contains("coder-32b", distinctCrucibleModels);
        Assert.Contains("arch-122b", distinctCrucibleModels);
        Assert.DoesNotContain("claude-opus-5-5", distinctCrucibleModels);
        Assert.DoesNotContain("gemini-4-argon", distinctCrucibleModels);
    }

    [Fact]
    public void CloneToDedicatedProfile_DeepClonesPermittedToolsAndStageDirectives()
    {
        var globalTools = new List<string> { "read", "edit" };
        var globalDirectives = new Dictionary<string, string> { [StandardStageIds.Implementation] = "Implement carefully" };
        var globalProfile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Coder",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "coder-32b",
            PermittedTools = globalTools,
            StageDirectives = globalDirectives
        };

        var cloned = AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(globalProfile, 7, "Repo7");
        globalTools.Add("bash");
        cloned.StageDirectives![StandardStageIds.Implementation] = "Mutated directive";

        Assert.NotSame(globalTools, cloned.PermittedTools);
        Assert.Equal(["read", "edit"], cloned.PermittedTools);
        Assert.Equal("Implement carefully", globalDirectives[StandardStageIds.Implementation]);
    }

    [Fact]
    public async Task TaskCreationModal_ResetsDifficultyToStandardAfterSubmission()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var uiMock = new Mock<ITaskCreationUiService>();
        var createdRequests = new List<TaskCreationRequest>();
        uiMock.Setup(u => u.IsPullRequestDeliveryAvailableAsync(It.IsAny<int>(), It.IsAny<Workspace?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        uiMock.Setup(u => u.LoadWorkflowsAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WorkflowDefinition { Id = 1, Name = "Standard", IsDefault = true, Stages = [] }]);
        uiMock.Setup(u => u.ResolveDefaultWorkflowId(It.IsAny<IReadOnlyList<WorkflowDefinition>>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .Returns(1);
        uiMock.Setup(u => u.CreateTaskAsync(It.IsAny<TaskCreationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TaskCreationRequest, CancellationToken>((req, _) => createdRequests.Add(req))
            .ReturnsAsync((TaskCreationRequest req, CancellationToken _) => new TaskCreationResult(
                new ForgeTask { Id = createdRequests.Count, WorkspaceId = req.WorkspaceId, Title = req.Title, Difficulty = req.Difficulty },
                false));

        Services.AddSingleton(uiMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<TaskCreationModal>(p => p
            .Add(x => x.IsOpen, true)
            .Add(x => x.WorkspaceId, 1));

        cut.Find("#task-title-input").Change("First Expert Task");
        cut.Find("#task-difficulty-select").Change(TaskDifficulty.Expert);
        await cut.InvokeAsync(() => cut.Find("#btn-confirm-create-task").Click());

        cut.Render(p => p
            .Add(x => x.IsOpen, true)
            .Add(x => x.WorkspaceId, 1));

        Assert.Equal(TaskDifficulty.Standard.ToString(), cut.Find("#task-difficulty-select").GetAttribute("value"));
        cut.Find("#task-title-input").Change("Second Default Task");
        await cut.InvokeAsync(() => cut.Find("#btn-confirm-create-task").Click());

        Assert.Equal(2, createdRequests.Count);
        Assert.Equal(TaskDifficulty.Expert, createdRequests[0].Difficulty);
        Assert.Equal(TaskDifficulty.Standard, createdRequests[1].Difficulty);
    }

    [Fact]
    public void AcpAndTierHelpers_ClearStaleContextWindowTokens_PreserveNullConfigJson_AndCopyAllowNoTests()
    {
        var profile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Coder",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3.5:35b",
            ContextWindowTokens = 65536,
            AllowNoTests = true
        };

        var cloned = AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(profile, 4, "WS4");
        Assert.True(cloned.AllowNoTests);

        // Switching to ACP clears stale Crucible ContextWindowTokens
        AgentProfileAcpPresentationHelper.ApplyHarnessChange(profile, StandardHarnessIds.Acp, acpStatus: null, fallbackCrucibleModel: "qwen3.5:35b");
        Assert.Null(profile.ContextWindowTokens);

        // Tier editing preserves null HarnessConfigurationJson and clears ContextWindowTokens for ACP
        var profiles = AgentProfile.CreateStandardGlobalProfiles("qwen3.5:35b").ToList();
        var impl = profiles.Single(p => p.Id == StandardStageIds.Implementation);
        impl.HarnessConfigurationJson = null;
        AgentProfileSettingsPresentationHelper.ApplyTierHarnessChange(
            impl,
            TaskDifficulty.Difficult,
            StandardHarnessIds.Acp,
            "qwen3.5:35b",
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);
        Assert.Null(impl.HarnessConfigurationJson);
        Assert.Null(impl.DifficultyOverrides![TaskDifficulty.Difficult].ContextWindowTokens);
    }

    [Fact]
    public async Task AgentProfilesTab_ClearsStaleContextWindowWhenSwitchingToUncachedModelOrAcp()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            await initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen3.5:35b");
            var impl = await initDb.AgentProfiles.FindAsync(StandardStageIds.Implementation);
            impl!.ContextWindowTokens = 65536;
            await initDb.SaveChangesAsync();
        }

        Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlite(conn));
        Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        Services.AddScoped<IWorkspaceRepository, EfCoreWorkspaceRepository>();
        Services.AddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<IGlobalOptimizationSettingsService>(new Mock<IGlobalOptimizationSettingsService>().Object);
        Services.AddSingleton<IWebSearchSettingsService>(new Mock<IWebSearchSettingsService>().Object);
        Services.AddSingleton<IWebSearchService>(new MockWebSearchService());

        var modelCatalog = new Mock<ILlmModelCatalogService>();
        modelCatalog.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AvailableModelInfo("qwen3.5:35b", "qwen3.5:35b", ContextWindowTokens: 65536),
                new AvailableModelInfo("unprobed-custom:70b", "unprobed-custom:70b", ContextWindowTokens: null)
            ]);
        Services.AddSingleton(modelCatalog.Object);

        var gateway = new Mock<ILlmGatewayService>();
        gateway.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        gateway.Setup(g => g.ResolveContextWindowAsync("unprobed-custom:70b", It.IsAny<CancellationToken>())).ReturnsAsync(0);
        Services.AddSingleton(gateway.Object);
        Services.AddSingleton<IWslMetadataService>(new Mock<IWslMetadataService>().Object);
        Services.AddSingleton<IGitMirrorSyncService>(new Mock<IGitMirrorSyncService>().Object);
        Services.AddMemoryCache();
        Services.AddSingleton<ILlmContextWindowCache, LlmContextWindowCache>();
        Services.AddSingleton<ILlmConfigurationWriter>(new Mock<ILlmConfigurationWriter>().Object);
        Services.AddSingleton(Options.Create(new LlmProviderOptions { DefaultModelId = "qwen3.5:35b" }));
        Services.AddSingleton(Options.Create(new SecurityOptions()));
        Services.AddSingleton(new Mock<IAcpHarnessCatalogService>().Object);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var stdImplRow = cut.Find("[data-profile-id='implementation'] [data-tier='Standard']");
        var modelSelect = stdImplRow.QuerySelector("select.tier-model-select");
        Assert.NotNull(modelSelect);
        await cut.InvokeAsync(() => modelSelect!.Change("unprobed-custom:70b"));

        var saveBtn = cut.Find("#btn-save-profiles");
        await cut.InvokeAsync(() => saveBtn.Click());

        await using var verifyDb = new AppDbContext(dbOptions);
        var savedImpl = await verifyDb.AgentProfiles.FindAsync(StandardStageIds.Implementation);
        Assert.NotNull(savedImpl);
        Assert.Equal("unprobed-custom:70b", savedImpl!.ModelName);
        Assert.Null(savedImpl.ContextWindowTokens);
    }

    [Fact]
    public void StageConversationViewer_And_TriageTaskProposalCard_RenderAcpComputeBadgeAndProposalDifficultyBadge()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);

        var acpConv = new Conversation
        {
            Id = 51,
            TaskId = 9,
            StageId = StandardStageIds.Implementation,
            StageKind = WorkflowStageKind.Agentic,
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "gemini-4-argon",
            Status = StageExecutionStatus.Completed,
            Turns = []
        };
        var acpCut = Render<StageConversationViewer>(p => p.Add(x => x.Conversation, acpConv));
        Assert.Contains(TaskDifficultyPresentationHelper.AntigravityAcpComputeLabel, acpCut.Markup);
        Assert.DoesNotContain(TaskDifficultyPresentationHelper.AgenticGpuComputeLabel, acpCut.Markup);

        var crucibleConv = new Conversation
        {
            Id = 52,
            TaskId = 9,
            StageId = StandardStageIds.Implementation,
            StageKind = WorkflowStageKind.Agentic,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3.5:35b",
            Status = StageExecutionStatus.Completed,
            Turns = []
        };
        var crucibleCut = Render<StageConversationViewer>(p => p.Add(x => x.Conversation, crucibleConv));
        Assert.Contains(TaskDifficultyPresentationHelper.AgenticGpuComputeLabel, crucibleCut.Markup);

        var expertProposal = new ForgeTask
        {
            Id = 101,
            WorkspaceId = 1,
            Title = "Expert Proposal",
            Difficulty = TaskDifficulty.Expert,
            Priority = TaskPriority.High
        };
        var expertProposalCut = Render<TriageTaskProposalCard>(p => p.Add(x => x.Task, expertProposal));
        var diffBadge = expertProposalCut.Find(".difficulty-badge");
        Assert.Contains("Expert", diffBadge.TextContent);

        var standardProposal = new ForgeTask
        {
            Id = 102,
            WorkspaceId = 1,
            Title = "Standard Proposal",
            Difficulty = TaskDifficulty.Standard,
            Priority = TaskPriority.Normal
        };
        var standardProposalCut = Render<TriageTaskProposalCard>(p => p.Add(x => x.Task, standardProposal));
        Assert.Empty(standardProposalCut.FindAll(".difficulty-badge"));
    }

    private void ConfigureAgentProfilesTestServices(
        SqliteConnection conn,
        IReadOnlyList<AvailableModelInfo> availableModels,
        Action<Mock<ILlmGatewayService>>? configureGateway = null)
    {
        Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlite(conn));
        Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        Services.AddScoped<IWorkspaceRepository, EfCoreWorkspaceRepository>();
        Services.AddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<IGlobalOptimizationSettingsService>(new Mock<IGlobalOptimizationSettingsService>().Object);
        Services.AddSingleton<IWebSearchSettingsService>(new Mock<IWebSearchSettingsService>().Object);
        Services.AddSingleton<IWebSearchService>(new MockWebSearchService());

        var modelCatalog = new Mock<ILlmModelCatalogService>();
        modelCatalog.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(availableModels);
        Services.AddSingleton(modelCatalog.Object);

        var gateway = new Mock<ILlmGatewayService>();
        gateway.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        configureGateway?.Invoke(gateway);
        Services.AddSingleton(gateway.Object);

        Services.AddSingleton<IWslMetadataService>(new Mock<IWslMetadataService>().Object);
        Services.AddSingleton<IGitMirrorSyncService>(new Mock<IGitMirrorSyncService>().Object);
        Services.AddMemoryCache();
        Services.AddSingleton<ILlmContextWindowCache, LlmContextWindowCache>();
        Services.AddSingleton<ILlmConfigurationWriter>(new Mock<ILlmConfigurationWriter>().Object);
        Services.AddSingleton(Options.Create(new LlmProviderOptions { DefaultModelId = "qwen3.5:35b" }));
        Services.AddSingleton(Options.Create(new SecurityOptions()));
        Services.AddSingleton(new Mock<IAcpHarnessCatalogService>().Object);
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_BuildJumpHref_PreservesCurrentPathAndQuery_AndReplacesFragment()
    {
        Assert.Equal(
            "/settings#profile-card-task-review",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("http://localhost/settings", "profile-card-task-review"));

        Assert.Equal(
            "/w/42/settings?tab=profiles#profile-card-implementation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("https://forge.local/w/42/settings?tab=profiles#old-anchor", "profile-card-implementation"));

        Assert.Equal(
            "/w/7/settings#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("/w/7/settings#stale", "profile-card-ideation"));

        Assert.Equal(
            "/w/7/settings?tab=profiles#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("/w/7/settings?tab=profiles#stale", "profile-card-ideation"));

        Assert.Equal(
            "#profile-card-triage",
            AgentProfileSettingsPresentationHelper.BuildJumpHref(null, "profile-card-triage"));

        Assert.Equal(
            "#",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("http://localhost/settings", ""));
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_BuildJumpHref_RejectsUnsafeSchemesAndProtocolRelativeUrls_AndTrimsInputs()
    {
        Assert.Equal(
            "#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("javascript:alert(1)", "profile-card-ideation"));

        Assert.Equal(
            "#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("file:///w/7/settings?tab=profiles#stale", "profile-card-ideation"));

        Assert.Equal(
            "#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("data:text/html,hi", "profile-card-ideation"));

        Assert.Equal(
            "#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("//evil.example/settings#stale", "profile-card-ideation"));

        Assert.Equal(
            "/w/7/settings?tab=profiles#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("  /w/7/settings?tab=profiles#stale  ", "  profile-card-ideation  "));

        Assert.Equal(
            "w/7/settings?tab=profiles#profile-card-ideation",
            AgentProfileSettingsPresentationHelper.BuildJumpHref("w/7/settings?tab=profiles#stale", "profile-card-ideation"));
    }

    [Fact]
    public async Task AgentProfilesTab_RoleJumpStrip_EmitsPathQualifiedHrefs_AndScrollsViaJsInteropWithoutNavigatingAway()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            await initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen3.5:35b");
        }

        ConfigureAgentProfilesTestServices(conn, [new AvailableModelInfo("qwen3.5:35b", "qwen3.5:35b")]);

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/w/42/settings");
        JSInterop.SetupVoid(AgentProfileSettingsPresentationHelper.ScrollToElementJsFunction, "profile-card-code-review-fix");

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        var taskReviewLink = cut.Find("#role-jump-strip a[data-jump-stage='task-review']");
        Assert.Equal("/w/42/settings#profile-card-task-review", taskReviewLink.GetAttribute("href"));

        var codeReviewLink = cut.Find("#role-jump-strip a[data-jump-stage='code-review-fix']");
        Assert.Equal("/w/42/settings#profile-card-code-review-fix", codeReviewLink.GetAttribute("href"));

        await cut.InvokeAsync(() => codeReviewLink.Click());

        JSInterop.VerifyInvoke(AgentProfileSettingsPresentationHelper.ScrollToElementJsFunction, 1);
        Assert.Equal("http://localhost/w/42/settings", nav.Uri);
    }

    [Fact]
    public async Task AgentProfilesTab_InFlightModelProbe_DoesNotResurrectInheritedOverrideOrOverwriteNewerModel()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            await initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen3.5:35b");
        }

        var slowProbe1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowProbe1Result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowProbe2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowProbe2Result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        ConfigureAgentProfilesTestServices(
            conn,
            [
                new AvailableModelInfo("qwen3.5:35b", "qwen3.5:35b", ContextWindowTokens: 65536),
                new AvailableModelInfo("probe-slow-1:32b", "probe-slow-1:32b", ContextWindowTokens: null),
                new AvailableModelInfo("probe-slow-2:32b", "probe-slow-2:32b", ContextWindowTokens: null),
                new AvailableModelInfo("probe-fast:70b", "probe-fast:70b", ContextWindowTokens: null)
            ],
            gateway =>
            {
                gateway.Setup(g => g.ResolveContextWindowAsync("probe-slow-1:32b", It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        slowProbe1Started.TrySetResult();
                        return slowProbe1Result.Task;
                    });
                gateway.Setup(g => g.ResolveContextWindowAsync("probe-slow-2:32b", It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        slowProbe2Started.TrySetResult();
                        return slowProbe2Result.Task;
                    });
                gateway.Setup(g => g.ResolveContextWindowAsync("probe-fast:70b", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(131_072);
            });

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // 1. Start probing probe-slow-1:32b on Difficult, then click Inherit before probe resolves
        var diffSelect1 = cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] select.tier-model-select");
        var pendingProbe1 = cut.InvokeAsync(() => diffSelect1.ChangeAsync(new ChangeEventArgs { Value = "probe-slow-1:32b" }));
        await slowProbe1Started.Task;

        await cut.InvokeAsync(() =>
            cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] button.tier-inherit-btn")
                .ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));

        slowProbe1Result.SetResult(98_304);
        await pendingProbe1;

        var diffAfterInherit = cut.Find("[data-profile-id='implementation'] [data-tier='Difficult']");
        Assert.Equal("inherited", diffAfterInherit.GetAttribute("data-tier-state"));

        // 2. Customize Difficult again, start probing probe-slow-2:32b, then switch to probe-fast:70b before probe-slow-2 resolves
        await cut.InvokeAsync(() =>
            cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] button.tier-customize-btn")
                .ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));

        var diffSelect2 = cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] select.tier-model-select");
        var pendingProbe2 = cut.InvokeAsync(() => diffSelect2.ChangeAsync(new ChangeEventArgs { Value = "probe-slow-2:32b" }));
        await slowProbe2Started.Task;

        var diffSelectFast = cut.Find("[data-profile-id='implementation'] [data-tier='Difficult'] select.tier-model-select");
        await cut.InvokeAsync(() => diffSelectFast.ChangeAsync(new ChangeEventArgs { Value = "probe-fast:70b" }));

        slowProbe2Result.SetResult(64_000);
        await pendingProbe2;

        var refreshedDiff = cut.Find("[data-profile-id='implementation'] [data-tier='Difficult']");
        Assert.Equal("probe-fast:70b", refreshedDiff.QuerySelector("select.tier-model-select")!.GetAttribute("value"));
        Assert.Contains("131", refreshedDiff.TextContent);
        Assert.DoesNotContain("64,000", refreshedDiff.TextContent);
        Assert.DoesNotContain("64\u00A0000", refreshedDiff.TextContent);

        await cut.InvokeAsync(() => cut.Find("#btn-save-profiles").Click());
        await using var verifyDb = new AppDbContext(dbOptions);
        var savedImpl = await verifyDb.AgentProfiles.FindAsync(StandardStageIds.Implementation);
        Assert.NotNull(savedImpl?.DifficultyOverrides);
        Assert.Equal("probe-fast:70b", savedImpl!.DifficultyOverrides![TaskDifficulty.Difficult].ModelName);
        Assert.Equal(131_072, savedImpl.DifficultyOverrides[TaskDifficulty.Difficult].ContextWindowTokens);
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_EnforcesHarnessInvariants_OnInheritTierAndApplyTierModelChange()
    {
        // InheritTier collapsing a mixed-harness profile back to all-ACP clears OptimizationFlags and dirty state
        var acpBaseline = new AgentProfile
        {
            Id = StandardStageIds.TaskReview,
            Name = "Task Review",
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "gemini-4-argon",
            ThinkingEffort = ThinkingEffort.High,
            SecurityTier = SandboxSecurityTier.Standard,
            OptimizationFlags = null
        };

        var snapshot = AgentProfileSettingsPresentationHelper.CreateSnapshot([acpBaseline]);

        AgentProfileSettingsPresentationHelper.ApplyTierHarnessChange(
            acpBaseline,
            TaskDifficulty.Difficult,
            StandardHarnessIds.Crucible,
            "qwen3.5:35b",
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);
        acpBaseline.OptimizationFlags = new LocalOptimizationFlags { GuidedGrammarDecoding = false };

        Assert.True(AgentProfileSettingsPresentationHelper.IsProfileDirty(acpBaseline, snapshot));

        AgentProfileSettingsPresentationHelper.InheritTier(acpBaseline, TaskDifficulty.Difficult);

        Assert.Null(acpBaseline.DifficultyOverrides);
        Assert.Null(acpBaseline.OptimizationFlags);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(acpBaseline, snapshot));

        // ApplyTierModelChange enforces SecurityTier = Standard when an ACP profile or override is modified
        var restrictedProfile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Implementation",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3.5:35b",
            SecurityTier = SandboxSecurityTier.RestrictedReadOnly,
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Expert] = new()
                {
                    HarnessId = StandardHarnessIds.Acp,
                    ModelName = string.Empty,
                    ThinkingEffort = ThinkingEffort.High
                }
            }
        };

        AgentProfileSettingsPresentationHelper.ApplyTierModelChange(
            restrictedProfile,
            TaskDifficulty.Expert,
            "  gemini-4-argon  ",
            new Dictionary<string, int>(),
            acpStatus: null);

        Assert.Equal("gemini-4-argon", restrictedProfile.DifficultyOverrides![TaskDifficulty.Expert].ModelName);
        Assert.Equal(SandboxSecurityTier.Standard, restrictedProfile.SecurityTier);
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_NonSelectableProfilesAndAcpTiers_HandleMutatorsSafelyWithoutThrowing()
    {
        var triage = AgentProfile.CreateStandardGlobalProfiles("qwen3.5:35b").Single(p => p.Id == StandardStageIds.Triage);
        var ideation = AgentProfile.CreateDefaultIdeationProfile(null, "qwen3.5:35b");

        foreach (var pinned in new[] { triage, ideation })
        {
            AgentProfileSettingsPresentationHelper.ApplyTierModelChange(
                pinned, TaskDifficulty.Difficult, "other-model:70b", new Dictionary<string, int>(), acpStatus: null);
            AgentProfileSettingsPresentationHelper.ApplyTierThinkingEffortChange(
                pinned, TaskDifficulty.Expert, ThinkingEffort.High, acpStatus: null);
            AgentProfileSettingsPresentationHelper.ApplyTierThinkingBudgetChange(
                pinned, TaskDifficulty.Difficult, 4096);
            AgentProfileSettingsPresentationHelper.ApplyTierRoutingTargetChange(
                pinned, TaskDifficulty.Expert, OllamaRoutingTarget.Remote, LlmProviderType.OllamaRouter);

            Assert.Null(pinned.DifficultyOverrides);
            Assert.Equal(StandardHarnessIds.Crucible, pinned.HarnessId);
        }

        // ApplyTierThinkingBudgetChange must not assign a token budget onto an ACP baseline or override tier
        var acpProfile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "gemini-4-argon",
            ThinkingEffort = ThinkingEffort.High,
            ThinkingTokenBudget = null,
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Expert] = new()
                {
                    HarnessId = string.Empty, // inherits base ACP harness
                    ModelName = "claude-opus-5-5",
                    ThinkingEffort = ThinkingEffort.High,
                    ThinkingTokenBudget = null
                }
            }
        };

        AgentProfileSettingsPresentationHelper.ApplyTierThinkingBudgetChange(acpProfile, TaskDifficulty.Standard, 8192);
        AgentProfileSettingsPresentationHelper.ApplyTierThinkingBudgetChange(acpProfile, TaskDifficulty.Expert, 8192);

        Assert.Null(acpProfile.ThinkingTokenBudget);
        Assert.Null(acpProfile.DifficultyOverrides![TaskDifficulty.Expert].ThinkingTokenBudget);
    }

    [Fact]
    public void AgentProfileSettingsPresentationHelper_NormalizeLoadedProfile_AndDirtyComparison_HandleBlankOverrideHarnessAndInvalidEntries()
    {
        var loaded = new AgentProfile
        {
            Id = StandardStageIds.TaskReview,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3.5:35b",
            OptimizationFlags = new LocalOptimizationFlags(),
            SecurityTier = SandboxSecurityTier.RestrictedReadOnly,
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Standard] = new() { HarnessId = StandardHarnessIds.Crucible, ModelName = "stray-std" },
                [TaskDifficulty.Difficult] = new() { HarnessId = string.Empty, ModelName = "qwen3.5:122b", ThinkingEffort = ThinkingEffort.High },
                [TaskDifficulty.Expert] = new() { HarnessId = StandardHarnessIds.Acp, ModelName = "   " }
            }
        };

        AgentProfileSettingsPresentationHelper.NormalizeLoadedProfile(loaded, acpStatus: null);

        Assert.NotNull(loaded.DifficultyOverrides);
        Assert.False(loaded.DifficultyOverrides!.ContainsKey(TaskDifficulty.Standard));
        Assert.False(loaded.DifficultyOverrides.ContainsKey(TaskDifficulty.Expert));
        Assert.True(loaded.DifficultyOverrides.ContainsKey(TaskDifficulty.Difficult));
        Assert.Equal(StandardHarnessIds.Crucible, loaded.DifficultyOverrides[TaskDifficulty.Difficult].HarnessId);

        // Switching Standard to ACP must not hijack Difficult's Crucible harness
        AgentProfileSettingsPresentationHelper.ApplyTierHarnessChange(
            loaded,
            TaskDifficulty.Standard,
            StandardHarnessIds.Acp,
            "qwen3.5:35b",
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(),
            acpStatus: null);
        Assert.Equal(StandardHarnessIds.Crucible, loaded.DifficultyOverrides[TaskDifficulty.Difficult].HarnessId);

        // Dirty comparison accounts for inherited override harness against baseline ACP harness
        var baselineAcp = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "gemini-4-argon",
            ThinkingEffort = ThinkingEffort.High,
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Difficult] = new()
                {
                    HarnessId = string.Empty,
                    ModelName = "claude-opus-5-5",
                    ThinkingEffort = ThinkingEffort.High
                }
            }
        };
        var currentExplicitAcp = AgentProfileSettingsPresentationHelper.CloneProfileForSnapshot(baselineAcp);
        currentExplicitAcp.DifficultyOverrides![TaskDifficulty.Difficult].HarnessId = StandardHarnessIds.Acp;

        var snapshot = AgentProfileSettingsPresentationHelper.CreateSnapshot([baselineAcp]);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(currentExplicitAcp, snapshot));
    }

    [Fact]
    public void AgentProfileAcpPresentationHelper_TrimsStandardModelName_ClonesOptimizationFlagsOnSave_AndStripsPinnedOverridesOnClone()
    {
        var globalTriage = new AgentProfile
        {
            Id = StandardStageIds.Triage,
            Name = "Triage",
            HarnessId = StandardHarnessIds.Acp,
            ModelName = "triage-model",
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Difficult] = new() { HarnessId = StandardHarnessIds.Acp, ModelName = "stale-override" }
            }
        };

        var clonedTriage = AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(globalTriage, 7, "WS7");
        Assert.Equal(StandardHarnessIds.Crucible, clonedTriage.HarnessId);
        Assert.Null(clonedTriage.DifficultyOverrides);

        var source = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Implementation",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "  qwen3.5:35b  ",
            OptimizationFlags = new LocalOptimizationFlags { JitModelPreload = false }
        };
        var existing = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Implementation",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "old-model"
        };

        AgentProfileAcpPresentationHelper.SynchronizeProfileForSave(
            existing,
            source,
            LlmProviderType.OllamaRouter,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["qwen3.5:35b"] = 65_536 },
            acpStatus: null);

        Assert.Equal("qwen3.5:35b", source.ModelName);
        Assert.Equal("qwen3.5:35b", existing.ModelName);
        Assert.Equal(65_536, existing.ContextWindowTokens);
        Assert.NotNull(existing.OptimizationFlags);
        Assert.NotSame(source.OptimizationFlags, existing.OptimizationFlags);
        Assert.False(existing.OptimizationFlags!.JitModelPreload);
    }

    [Fact]
    public async Task AgentProfilesTab_SwitchingScopeOrWorkspace_ClearsExpandedDrawers()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            await initDb.EnsureDefaultGlobalAgentProfilesAsync("qwen3.5:35b");
            var ws = new Workspace { Id = 12, Name = "ScopedWS", RepositoryPath = "/scoped" };
            initDb.Workspaces.Add(ws);
            var globalProfiles = await initDb.AgentProfiles.Where(p => p.WorkspaceId == null).ToListAsync();
            foreach (var g in globalProfiles)
            {
                initDb.AgentProfiles.Add(AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(g, ws.Id, ws.Name));
            }

            await initDb.SaveChangesAsync();
        }

        ConfigureAgentProfilesTestServices(conn, [new AvailableModelInfo("qwen3.5:35b", "qwen3.5:35b", ContextWindowTokens: 65536)]);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        cut.Find("#btn-toggle-all-drawers").Click();
        Assert.Equal(5, cut.FindAll(".profile-drawer-body").Count);

        cut.Render(p => p
            .Add(x => x.Scope, AgentProfilesTab.ProfileScope.Workspace)
            .Add(x => x.WorkspaceId, 12)
            .Add(x => x.WorkspaceName, "ScopedWS"));

        Assert.NotEmpty(cut.FindAll("[data-profile-id='ws-12:implementation']"));
        Assert.Empty(cut.FindAll(".profile-drawer-body"));
    }
}
