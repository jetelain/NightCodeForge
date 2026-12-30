using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class CommandPaletteTests : BunitContext
{
    private static readonly string[] ExpectedSidebarRoutes =
    [
        "/w/5",
        "/w/5/ideation",
        "/w/5/triage",
        "/w/5/backlog",
        "/w/5/tasks",
        "/w/5/inspector",
        "/w/5/review",
        "/w/5/inbox",
        "/w/5/files",
        "/w/5/memory",
        "/w/5/monitoring",
        "/w/5/transcripts",
        "/w/5/git-sync",
        "/w/5/dev-queue",
        "/handoff",
        "/guide",
        "/w/5/settings",
        "/w/5/diagnostics/shell"
    ];

    public CommandPaletteTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private sealed record PaletteTestContext(
        WorkspaceStateService WorkspaceState,
        WorkerStateService WorkerState,
        InMemoryWorkspaceRepository WorkspaceRepo,
        InMemoryTaskRepository TaskRepo,
        Mock<IOperationsControlService> OperationsControlMock,
        Mock<IInstanceOwnershipStore> OwnershipStoreMock,
        CommandPaletteService Service);

    private static PaletteTestContext CreateContext(
        bool isPaused = false,
        bool isStandby = false,
        IReadOnlyList<ActiveTaskSummary>? activeTasks = null)
    {
        var workspaceState = new WorkspaceStateService();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetActiveTasks())
            .Returns(activeTasks ?? Array.Empty<ActiveTaskSummary>());
        telemetryMock.Setup(t => t.GetActiveTask())
            .Returns(activeTasks is { Count: > 0 } ? activeTasks[^1] : null);

        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();

        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(isPaused);
        opsMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Idle);
        opsMock.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
        opsMock.Setup(o => o.PauseOperationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        opsMock.Setup(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.IsStandby).Returns(isStandby);
        ownershipMock.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });

        var service = new CommandPaletteService(
            workspaceState,
            workerState,
            workspaceRepo,
            taskRepo,
            opsMock.Object,
            ownershipMock.Object,
            NullLogger<CommandPaletteService>.Instance);

        return new PaletteTestContext(workspaceState, workerState, workspaceRepo, taskRepo, opsMock, ownershipMock, service);
    }

    [Fact]
    public async Task BuildItemsAsync_IncludesAll18SidebarPages_WithWorkspacePrefixAndUnprefixedGlobalRoutes()
    {
        var ctx = CreateContext();
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 5, Name = "Core Repo", RepositoryPath = "/repos/core" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        var items = await ctx.Service.BuildItemsAsync();
        var navItems = items.Where(i => i.Category == CommandPaletteCategory.Navigation).ToList();

        Assert.Equal(18, navItems.Count);
        var actualUrls = navItems.Select(i => i.TargetUrl).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in ExpectedSidebarRoutes)
        {
            Assert.Contains(expected, actualUrls);
        }
    }

    [Fact]
    public async Task BuildItemsAsync_ExcludesTriageAndDraftTasks_AndAppliesSmartRouting()
    {
        var activeSummary = new ActiveTaskSummary(10, "Active Worker Task", "Implementation", 1, "default", DateTime.UtcNow, "Local GPU");
        var ctx = CreateContext(activeTasks: [activeSummary]);
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 7, Name = "Smart WS", RepositoryPath = "/repos/smart" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 1, WorkspaceId = 7, Title = "Triage Record", Status = TaskOverallStatus.Triage });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 2, WorkspaceId = 7, Title = "Draft Proposal", Status = TaskOverallStatus.Draft });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 10, WorkspaceId = 7, Title = "Active Worker Task", Status = TaskOverallStatus.Open });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 11, WorkspaceId = 7, Title = "Ready For Review", Status = TaskOverallStatus.Ready });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 12, WorkspaceId = 7, Title = "Mid-Stage Reviewed", Status = TaskOverallStatus.Reviewed, CurrentStageId = "impl-stage" });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 13, WorkspaceId = 7, Title = "Idle Reviewed", Status = TaskOverallStatus.Reviewed, CurrentStageId = string.Empty });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 14, WorkspaceId = 7, Title = "Mid-Stage Implemented", Status = TaskOverallStatus.Implemented, CurrentStageId = "verify-stage" });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 15, WorkspaceId = 7, Title = "Plain Open Task", Status = TaskOverallStatus.Open });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 16, WorkspaceId = 99, Title = "Other Workspace Task", Status = TaskOverallStatus.Open });

        var items = await ctx.Service.BuildItemsAsync();
        var taskItems = items.Where(i => i.Category == CommandPaletteCategory.Tasks).ToDictionary(i => i.TargetTaskId!.Value);

        Assert.False(taskItems.ContainsKey(1));
        Assert.False(taskItems.ContainsKey(2));
        Assert.False(taskItems.ContainsKey(16));

        Assert.Equal("/w/7/inspector/10", taskItems[10].TargetUrl);
        Assert.Equal("Running", taskItems[10].BadgeText);

        Assert.Equal("/w/7/review/11", taskItems[11].TargetUrl);
        Assert.Equal("Ready", taskItems[11].BadgeText);

        Assert.Equal("/w/7/inspector/12", taskItems[12].TargetUrl);
        Assert.Equal("Running", taskItems[12].BadgeText);

        Assert.Equal("/w/7/tasks/13", taskItems[13].TargetUrl);
        Assert.Equal("Reviewed", taskItems[13].BadgeText);

        Assert.Equal("/w/7/inspector/14", taskItems[14].TargetUrl);
        Assert.Equal("Running", taskItems[14].BadgeText);

        Assert.Equal("/w/7/tasks/15", taskItems[15].TargetUrl);
        Assert.Equal("Open", taskItems[15].BadgeText);
    }

    [Fact]
    public async Task FilterAndRank_PrioritizesExactTaskIdMatch_AbovePrefixAndSubstringHits()
    {
        var ctx = CreateContext();
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "Main", RepositoryPath = "/repos/main" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 42, WorkspaceId = 1, Title = "Fix command palette focus", Status = TaskOverallStatus.Ready });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 420, WorkspaceId = 1, Title = "Prefix id task", Status = TaskOverallStatus.Open });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 9, WorkspaceId = 1, Title = "Migrate issue 42 docs", Status = TaskOverallStatus.Open });

        var items = await ctx.Service.BuildItemsAsync();

        var hashResult = CommandPaletteQueryHelper.FilterAndRank(items, "#42");
        Assert.NotEmpty(hashResult.FlatItems);
        Assert.Equal(42, hashResult.FlatItems[0].TargetTaskId);
        Assert.Equal(420, hashResult.FlatItems[1].TargetTaskId);

        var bareResult = CommandPaletteQueryHelper.FilterAndRank(items, "42");
        Assert.NotEmpty(bareResult.FlatItems);
        Assert.Equal(42, bareResult.FlatItems[0].TargetTaskId);
        Assert.Equal(420, bareResult.FlatItems[1].TargetTaskId);
        Assert.Equal(9, bareResult.FlatItems[2].TargetTaskId);
    }

    [Fact]
    public async Task FilterAndRank_MatchesKeywordAliasesCaseInsensitively()
    {
        var ctx = CreateContext(isPaused: false);
        var items = await ctx.Service.BuildItemsAsync();

        var diffResult = CommandPaletteQueryHelper.FilterAndRank(items, "DIFF");
        Assert.Contains(diffResult.FlatItems, i => i.Id == "cmd-nav-review");

        var gpuResult = CommandPaletteQueryHelper.FilterAndRank(items, "gpu");
        Assert.Contains(gpuResult.FlatItems, i => i.Id == "cmd-nav-monitoring");
        Assert.Contains(gpuResult.FlatItems, i => i.Id == CommandPaletteConstants.ActionPauseId);
    }

    [Fact]
    public async Task FilterAndRank_EmptyQueryAndLargeBacklog_CapsRenderedItems()
    {
        var ctx = CreateContext();
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "Big WS", RepositoryPath = "/repos/big" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        for (var i = 1; i <= 50; i++)
        {
            await ctx.TaskRepo.CreateAsync(new ForgeTask
            {
                Id = i,
                WorkspaceId = 1,
                Title = $"Perf Task {i}",
                Status = TaskOverallStatus.Open
            });
        }

        var items = await ctx.Service.BuildItemsAsync();

        var emptyQueryResult = CommandPaletteQueryHelper.FilterAndRank(items, string.Empty);
        var defaultTasks = emptyQueryResult.Groups.Single(g => g.Category == CommandPaletteCategory.Tasks).Items;
        Assert.Equal(CommandPaletteConstants.DefaultMaxItemsPerCategory, defaultTasks.Count);
        Assert.True(emptyQueryResult.FlatItems.Count <= CommandPaletteConstants.MaxTotalItems);

        var broadQueryResult = CommandPaletteQueryHelper.FilterAndRank(items, "Perf Task");
        var matchedTasks = broadQueryResult.Groups.Single(g => g.Category == CommandPaletteCategory.Tasks).Items;
        Assert.Equal(CommandPaletteConstants.MaxItemsPerCategory, matchedTasks.Count);
        Assert.Equal(50, broadQueryResult.TotalMatchCount);
    }

    [Fact]
    public async Task BuildItemsAsync_WhenPausedInStandby_DisablesResumeOperationsAndRefusesExecution()
    {
        var ctx = CreateContext(isPaused: true, isStandby: true);
        var items = await ctx.Service.BuildItemsAsync();

        var resumeItem = items.Single(i => i.Id == CommandPaletteConstants.ActionResumeId);
        Assert.True(resumeItem.IsDisabled);
        Assert.Equal(CommandPaletteConstants.StandbyBadgeText, resumeItem.BadgeText);
        Assert.Equal(CommandPaletteConstants.StandbyResumeDisabledReason, resumeItem.DisabledReason);

        var result = await ctx.Service.ExecuteAsync(resumeItem, "http://localhost/", _ => { });
        Assert.False(result.ShouldClose);
        Assert.Equal(CommandPaletteConstants.StandbyResumeDisabledReason, result.ErrorMessage);
        ctx.OperationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPausedAndActive_ResumesOperations()
    {
        var ctx = CreateContext(isPaused: true, isStandby: false);
        var items = await ctx.Service.BuildItemsAsync();
        var resumeItem = items.Single(i => i.Id == CommandPaletteConstants.ActionResumeId);

        Assert.False(resumeItem.IsDisabled);
        var result = await ctx.Service.ExecuteAsync(resumeItem, "http://localhost/", _ => { });

        Assert.True(result.ShouldClose);
        ctx.OperationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_GlobalActions_DispatchPauseQuickNoteAndWizard()
    {
        var ctx = CreateContext(isPaused: false);
        var quickNoteTriggered = false;
        var wizardTriggered = false;
        ctx.WorkspaceState.OnOpenQuickNoteRequested += () => quickNoteTriggered = true;
        ctx.WorkspaceState.OnOpenWizardRequested += () => wizardTriggered = true;

        var items = await ctx.Service.BuildItemsAsync();

        var pauseResult = await ctx.Service.ExecuteAsync(items.Single(i => i.Id == CommandPaletteConstants.ActionPauseId), "http://localhost/", _ => { });
        Assert.True(pauseResult.ShouldClose);
        ctx.OperationsControlMock.Verify(o => o.PauseOperationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        var quickNoteResult = await ctx.Service.ExecuteAsync(items.Single(i => i.Id == CommandPaletteConstants.ActionQuickNoteId), "http://localhost/", _ => { });
        Assert.True(quickNoteResult.ShouldClose);
        Assert.True(quickNoteTriggered);

        var wizardResult = await ctx.Service.ExecuteAsync(items.Single(i => i.Id == CommandPaletteConstants.ActionNewWorkspaceId), "http://localhost/", _ => { });
        Assert.True(wizardResult.ShouldClose);
        Assert.True(wizardTriggered);
    }

    [Fact]
    public async Task ExecuteAsync_SwitchWorkspace_ActivatesWorkspaceAndUsesWorkspaceUrlHelper()
    {
        var ctx = CreateContext();
        var ws1 = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "Alpha", RepositoryPath = "/repos/alpha" });
        var ws2 = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 2, Name = "Beta", RepositoryPath = "/repos/beta", Emoji = "🚀", ColorCode = "#10b981" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws1, ws2]);
        ctx.WorkspaceState.SetActiveWorkspace(ws1);

        var items = await ctx.Service.BuildItemsAsync();
        var ws2Item = items.Single(i => i.Id == "cmd-ws-2");
        Assert.Equal("🚀", ws2Item.Icon);
        Assert.Equal("#10b981", ws2Item.AccentColor);

        string? navigatedTo = null;
        var result = await ctx.Service.ExecuteAsync(ws2Item, "http://localhost/w/1/review/42", url => navigatedTo = url);

        Assert.True(result.ShouldClose);
        Assert.Equal(2, ctx.WorkspaceState.ActiveWorkspaceId);
        Assert.Equal("/w/2/review", navigatedTo);
    }

    [Fact]
    public async Task CommandPaletteModal_OpenKeyboardNavigationAriaAndEnter_ExecutesSmartTaskRoute()
    {
        var ctx = CreateContext();
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 3, Name = "Forge", RepositoryPath = "/repos/forge" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);
        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 42, WorkspaceId = 3, Title = "Ship Command Palette", Status = TaskOverallStatus.Ready });

        RegisterPaletteServices(ctx);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/w/3/backlog");

        var cut = Render<CommandPaletteModal>();
        Assert.Empty(cut.FindAll("#command-palette-modal"));

        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());

        var dialog = cut.Find("#command-palette-modal");
        Assert.Equal("dialog", dialog.GetAttribute("role"));
        Assert.Equal("true", dialog.GetAttribute("aria-modal"));

        var listbox = cut.Find("#command-palette-listbox");
        Assert.Equal("listbox", listbox.GetAttribute("role"));

        var input = cut.Find("#command-palette-search-input");
        var initialActiveId = input.GetAttribute("aria-activedescendant");
        Assert.False(string.IsNullOrEmpty(initialActiveId));

        await input.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        var secondActiveId = cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant");
        Assert.NotEqual(initialActiveId, secondActiveId);
        Assert.Equal("true", cut.Find($"#{secondActiveId}").GetAttribute("aria-selected"));

        await input.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        Assert.Equal(initialActiveId, cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));

        await input.InputAsync(new ChangeEventArgs { Value = "#42" });
        Assert.Equal("cmd-task-42", cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));

        await input.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Assert.Empty(cut.FindAll("#command-palette-modal"));
        Assert.EndsWith("/w/3/review/42", nav.Uri);
    }

    [Fact]
    public async Task CommandPaletteModal_EscapeAndBackdrop_CloseWithoutNavigating()
    {
        var ctx = CreateContext();
        RegisterPaletteServices(ctx);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/w/1/backlog");

        var cut = Render<CommandPaletteModal>();

        await cut.InvokeAsync(() => ctx.WorkspaceState.RequestToggleCommandPalette());
        Assert.NotEmpty(cut.FindAll("#command-palette-modal"));

        await cut.Find("#command-palette-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll("#command-palette-modal"));
        Assert.EndsWith("/w/1/backlog", nav.Uri);

        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());
        Assert.NotEmpty(cut.FindAll("#command-palette-modal"));

        await cut.Find("#command-palette-backdrop").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#command-palette-modal"));
    }

    [Fact]
    public async Task CommandPaletteModal_WorkspaceSwitchAndStandbyError_WorkEndToEnd()
    {
        var ctx = CreateContext(isPaused: true, isStandby: true);
        var ws1 = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "Alpha", RepositoryPath = "/repos/alpha" });
        var ws2 = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 2, Name = "Beta", RepositoryPath = "/repos/beta", ColorCode = "#0ea5e9" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws1, ws2]);
        ctx.WorkspaceState.SetActiveWorkspace(ws1);

        RegisterPaletteServices(ctx);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/w/1/tasks/7");

        var cut = Render<CommandPaletteModal>();
        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());

        // Disabled Resume Operations stays open with alert
        var resumeOpt = cut.Find($"#{CommandPaletteConstants.ActionResumeId}");
        Assert.Equal("true", resumeOpt.GetAttribute("aria-disabled"));
        await resumeOpt.ClickAsync(new MouseEventArgs());
        Assert.NotEmpty(cut.FindAll("#command-palette-error"));
        ctx.OperationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);

        // Switching workspace closes modal, updates active workspace, and routes cleanly
        var ws2Opt = cut.Find("#cmd-ws-2");
        var dot = ws2Opt.QuerySelector(".cmd-palette-accent-dot");
        Assert.NotNull(dot);
        Assert.Contains("--ws-accent: #0ea5e9", dot!.GetAttribute("style"));
        await ws2Opt.ClickAsync(new MouseEventArgs());

        Assert.Empty(cut.FindAll("#command-palette-modal"));
        Assert.Equal(2, ctx.WorkspaceState.ActiveWorkspaceId);
        Assert.EndsWith("/w/2/backlog", nav.Uri);
    }

    [Fact]
    public async Task TopNavBar_TriggerPill_AndSharedQuickNoteTrigger_IntegrateWithCommandPalette()
    {
        var ctx = CreateContext();
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 1, Name = "Main", RepositoryPath = "/repos/main" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        RegisterPaletteServices(ctx);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(Mock.Of<ILlmGatewayService>());
        Services.AddSingleton(Mock.Of<IIdeationBacklogService>());
        Services.AddSingleton(NullLogger<TopNavBar>.Instance);

        var toggled = 0;
        ctx.WorkspaceState.OnToggleCommandPaletteRequested += () => toggled++;

        var topNav = Render<TopNavBar>();
        var triggerBtn = topNav.Find("#nav-btn-command-palette");
        Assert.Equal("Control+K Meta+K", triggerBtn.GetAttribute("aria-keyshortcuts"));
        Assert.Contains("Ctrl+K", triggerBtn.TextContent);

        await triggerBtn.ClickAsync(new MouseEventArgs());
        Assert.Equal(1, toggled);

        Assert.Empty(topNav.FindAll("#topbar-quick-note-modal"));
        await topNav.InvokeAsync(() => ctx.WorkspaceState.RequestOpenQuickNote());
        Assert.NotEmpty(topNav.FindAll("#topbar-quick-note-modal"));
    }

    [Fact]
    public async Task BuildItemsAsync_ReadyTaskAlsoInActiveTaskIds_UsesReviewRouteBadgeSubtitleAndIcon()
    {
        var activeSummary = new ActiveTaskSummary(11, "Ready And Active", "Verify", 1, "default", DateTime.UtcNow, "Local GPU");
        var ctx = CreateContext(activeTasks: [activeSummary]);
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace { Id = 7, Name = "Smart WS", RepositoryPath = "/repos/smart" });
        ctx.WorkspaceState.SetKnownWorkspaces([ws]);
        ctx.WorkspaceState.SetActiveWorkspace(ws);

        await ctx.TaskRepo.CreateAsync(new ForgeTask { Id = 11, WorkspaceId = 7, Title = "Ready And Active", Status = TaskOverallStatus.Ready });

        var items = await ctx.Service.BuildItemsAsync();
        var item = items.Single(i => i.TargetTaskId == 11);

        Assert.Equal("/w/7/review/11", item.TargetUrl);
        Assert.Equal("Ready", item.BadgeText);
        Assert.Equal("🔍", item.Icon);
        Assert.Contains("review/11", item.Subtitle);
    }

    [Fact]
    public async Task ExecuteAsync_WhenOwnershipBecomesStandbyAfterBuild_StillRefusesResumeOperations()
    {
        var ctx = CreateContext(isPaused: true, isStandby: false);
        var items = await ctx.Service.BuildItemsAsync();
        var resumeItem = items.Single(i => i.Id == CommandPaletteConstants.ActionResumeId);
        Assert.False(resumeItem.IsDisabled);

        // Simulate handoff transition to Standby after the palette list was loaded
        ctx.OwnershipStoreMock.Setup(o => o.IsStandby).Returns(true);

        var result = await ctx.Service.ExecuteAsync(resumeItem, "http://localhost/", _ => { });

        Assert.False(result.ShouldClose);
        Assert.Equal(CommandPaletteConstants.StandbyResumeDisabledReason, result.ErrorMessage);
        ctx.OperationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CommandPaletteModal_EnterOnDisabledStandbyResume_StaysOpenAndShowsAlert()
    {
        var ctx = CreateContext(isPaused: true, isStandby: true);
        RegisterPaletteServices(ctx);

        var cut = Render<CommandPaletteModal>();
        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());

        var input = cut.Find("#command-palette-search-input");
        await input.InputAsync(new ChangeEventArgs { Value = "Resume Operations" });
        Assert.Equal(CommandPaletteConstants.ActionResumeId, cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));

        await input.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Assert.NotEmpty(cut.FindAll("#command-palette-modal"));
        var alert = cut.Find("#command-palette-error");
        Assert.Equal("alert", alert.GetAttribute("role"));
        Assert.Contains("Standby", alert.TextContent);
        ctx.OperationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CommandPaletteModal_NoMatchQueryOmitsAriaActiveDescendant_AndNarrowingResetsActiveIndex()
    {
        var ctx = CreateContext();
        RegisterPaletteServices(ctx);

        var cut = Render<CommandPaletteModal>();
        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());

        var input = cut.Find("#command-palette-search-input");
        Assert.False(string.IsNullOrWhiteSpace(input.GetAttribute("aria-label")));
        var firstActive = input.GetAttribute("aria-activedescendant");

        await input.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await input.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.NotEqual(firstActive, cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));

        await input.InputAsync(new ChangeEventArgs { Value = "zzz-no-such-command-zzz" });
        Assert.NotEmpty(cut.FindAll("#command-palette-empty"));
        Assert.Null(cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));

        await input.InputAsync(new ChangeEventArgs { Value = "diff" });
        Assert.Equal("cmd-nav-review", cut.Find("#command-palette-search-input").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public async Task CommandPaletteModal_StaleOpenLoad_DoesNotOverwriteClosedSession()
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<CommandPaletteItem>>();
        var paletteServiceMock = new Mock<ICommandPaletteService>();
        paletteServiceMock
            .Setup(s => s.BuildItemsAsync(It.IsAny<CancellationToken>()))
            .Returns(tcs.Task);

        var workspaceState = new WorkspaceStateService();
        Services.AddSingleton(workspaceState);
        Services.AddSingleton(paletteServiceMock.Object);
        Services.AddSingleton(NullLogger<CommandPaletteModal>.Instance);

        var cut = Render<CommandPaletteModal>();

        var openTask = cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());
        Assert.NotEmpty(cut.FindAll("#command-palette-modal"));

        // Close before BuildItemsAsync completes
        await cut.InvokeAsync(() => cut.Instance.ToggleCommandPaletteFromJs());
        Assert.Empty(cut.FindAll("#command-palette-modal"));

        tcs.SetResult([
            new CommandPaletteItem(
                Id: "cmd-stale-item",
                Category: CommandPaletteCategory.Navigation,
                Label: "Stale Item",
                Subtitle: null,
                Icon: null,
                BadgeText: null,
                BadgeCssClass: null,
                AccentColor: null,
                Keywords: [],
                IsDisabled: false,
                DisabledReason: null,
                IsDefaultVisible: true,
                ActionKind: CommandPaletteActionKind.Navigate,
                TargetUrl: "/")
        ]);
        await openTask;

        Assert.Empty(cut.FindAll("#command-palette-modal"));
    }

    private void RegisterPaletteServices(PaletteTestContext ctx)
    {
        Services.AddSingleton<IWorkspaceRepository>(ctx.WorkspaceRepo);
        Services.AddSingleton<ITaskRepository>(ctx.TaskRepo);
        Services.AddSingleton(ctx.WorkspaceState);
        Services.AddSingleton(ctx.WorkerState);
        Services.AddSingleton(ctx.OperationsControlMock.Object);
        Services.AddSingleton(ctx.OwnershipStoreMock.Object);
        Services.AddSingleton<ICommandPaletteService>(ctx.Service);
        Services.AddSingleton(NullLogger<CommandPaletteModal>.Instance);
    }
}
