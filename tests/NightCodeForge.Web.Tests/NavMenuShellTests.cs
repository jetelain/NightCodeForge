using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class NavMenuShellTests : BunitContext
{
    private readonly OrchestratorHubClientConnection _hub = TestHubConnectionHelper.Create();

    public NavMenuShellTests()
    {
        Services.AddSingleton(WorkerStateTestHelper.Create(new Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService>().Object));
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton(_hub);
        Services.AddSingleton<MemoryUpdateTracker>();
    }

    [Fact]
    public void NavMenu_RendersSvgFavicon_InsteadOfEmoji()
    {
        var cut = Render<NavMenu>();

        var faviconImg = cut.Find("img.brand-favicon");
        Assert.NotNull(faviconImg);
        Assert.Equal("favicon.svg", faviconImg.GetAttribute("src"));
        Assert.Equal("NightCodeForge", faviconImg.GetAttribute("alt"));
        Assert.DoesNotContain("🌙", cut.Markup);
    }

    [Fact]
    public void NavMenu_WhenExpanded_RendersCollapseToggleState()
    {
        var cut = Render<NavMenu>(parameters => parameters
            .Add(p => p.IsCollapsed, false));

        var toggleBtn = cut.Find("button.sidebar-toggle-btn");
        Assert.NotNull(toggleBtn);
        Assert.Equal("Collapse Sidebar", toggleBtn.GetAttribute("title"));
        Assert.Equal("true", toggleBtn.GetAttribute("aria-expanded"));
        Assert.Contains("«", toggleBtn.TextContent);
    }

    [Fact]
    public void NavMenu_WhenCollapsed_RendersExpandToggleState()
    {
        var cut = Render<NavMenu>(parameters => parameters
            .Add(p => p.IsCollapsed, true));

        var toggleBtn = cut.Find("button.sidebar-toggle-btn");
        Assert.NotNull(toggleBtn);
        Assert.Equal("Expand Sidebar", toggleBtn.GetAttribute("title"));
        Assert.Equal("false", toggleBtn.GetAttribute("aria-expanded"));
        Assert.Contains("»", toggleBtn.TextContent);
    }

    [Fact]
    public async Task NavMenu_ClickingToggle_InvokesOnToggleSidebar()
    {
        bool toggled = false;
        var cut = Render<NavMenu>(parameters => parameters
            .Add(p => p.OnToggleSidebar, () => { toggled = true; }));

        var toggleBtn = cut.Find("button.sidebar-toggle-btn");
        await toggleBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.True(toggled);
    }

    private void RegisterMainLayoutServices()
    {
        Services.AddSingleton<NightCodeForge.Core.Repositories.ITaskRepository>(new NightCodeForge.Core.Repositories.InMemoryTaskRepository());
        Services.AddSingleton<NightCodeForge.Core.Repositories.IWorkspaceRepository>(new NightCodeForge.Core.Repositories.InMemoryWorkspaceRepository());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(new Moq.Mock<IHandoffWebService>().Object);
        Services.AddSingleton(new Moq.Mock<IHandoffReadinessChecklistService>().Object);
        Services.AddSingleton(new Moq.Mock<ISandboxCustomizationUiService>().Object);
        var mockGateway = new Moq.Mock<NightCodeForge.Core.Interfaces.ILlmGatewayService>();
        mockGateway.Setup(g => g.ProviderType).Returns(NightCodeForge.Core.Domain.LlmProviderType.OllamaRouter);
        Services.AddSingleton<NightCodeForge.Core.Interfaces.ILlmGatewayService>(mockGateway.Object);
        Services.AddSingleton(new Moq.Mock<IWorkspaceProvisioningService>().Object);
        Services.AddSingleton(new Moq.Mock<NightCodeForge.Core.Interfaces.IWorkspaceTemplateService>().Object);
        Services.AddSingleton(new Moq.Mock<IWorkspaceTemplateUiService>().Object);
        Services.AddSingleton(new Moq.Mock<IWebNotificationService>().Object);
        Services.AddSingleton(new Moq.Mock<IIdeationBacklogService>().Object);
        Services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<TopNavBar>.Instance);
        Services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Web.Components.Handoff.PostImportReadinessPanel>.Instance);
        Services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Web.Components.Handoff.StandbyModeBanner>.Instance);
        Services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandPaletteService>.Instance);
        Services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandPaletteModal>.Instance);
        Services.AddSingleton<ICommandPaletteService, CommandPaletteService>();
        JSInterop.SetupVoid(MainLayoutForegroundRegisterFunction, _ => true);
        JSInterop.SetupVoid(MainLayoutForegroundUnregisterFunction);
        JSInterop.SetupVoid(CommandPaletteConstants.JsRegisterFunction, _ => true);
        JSInterop.SetupVoid(CommandPaletteConstants.JsUnregisterFunction);
        JSInterop.SetupVoid(CommandPaletteConstants.JsOpenFocusFunction, _ => true);
        JSInterop.SetupVoid(CommandPaletteConstants.JsCloseFocusFunction);
        JSInterop.SetupVoid(CommandPaletteConstants.JsScrollActiveIntoViewFunction, _ => true);
    }

    private const string MainLayoutForegroundRegisterFunction = "NightCodeForge.registerForegroundSync";
    private const string MainLayoutForegroundUnregisterFunction = "NightCodeForge.unregisterForegroundSync";

    [Fact]
    public async Task MainLayout_ClickingSidebarToggle_TogglesCollapsedClassOnForgeLayout()
    {
        RegisterMainLayoutServices();

        var cut = Render<MainLayout>();

        var layoutDiv = cut.Find("div.forge-layout");
        Assert.DoesNotContain("sidebar-collapsed", layoutDiv.ClassName);

        var toggleBtn = cut.Find("button.sidebar-toggle-btn");
        Assert.Equal("«", toggleBtn.TextContent.Trim());

        await toggleBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        layoutDiv = cut.Find("div.forge-layout");
        Assert.Contains("sidebar-collapsed", layoutDiv.ClassName);

        toggleBtn = cut.Find("button.sidebar-toggle-btn");
        Assert.Equal("»", toggleBtn.TextContent.Trim());
    }

    [Fact]
    public void NavMenu_WhenMobileOpen_RendersMobileOpenClass()
    {
        var closed = Render<NavMenu>();
        Assert.DoesNotContain("mobile-open", closed.Find("aside.forge-sidebar").ClassName);

        var open = Render<NavMenu>(parameters => parameters.Add(p => p.IsMobileOpen, true));
        Assert.Contains("mobile-open", open.Find("aside.forge-sidebar").ClassName);
    }

    [Fact]
    public async Task NavMenu_ClickingNavLink_InvokesOnNavigate()
    {
        var navigated = false;
        var cut = Render<NavMenu>(parameters => parameters
            .Add(p => p.OnNavigate, () => { navigated = true; }));

        await cut.Find("a.forge-nav-link").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.True(navigated);
    }

    [Fact]
    public async Task MainLayout_HamburgerToggle_OpensDrawerWithBackdrop_AndBackdropClickCloses()
    {
        RegisterMainLayoutServices();
        var cut = Render<MainLayout>();

        Assert.Empty(cut.FindAll("#mobile-nav-backdrop"));
        Assert.DoesNotContain("mobile-nav-open", cut.Find("div.forge-layout").ClassName);

        var hamburger = cut.Find("#mobile-nav-toggle");
        Assert.Equal("false", hamburger.GetAttribute("aria-expanded"));
        await hamburger.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("mobile-nav-open", cut.Find("div.forge-layout").ClassName);
        Assert.Contains("mobile-open", cut.Find("aside.forge-sidebar").ClassName);
        Assert.Equal("true", cut.Find("#mobile-nav-toggle").GetAttribute("aria-expanded"));

        await cut.Find("#mobile-nav-backdrop").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Empty(cut.FindAll("#mobile-nav-backdrop"));
        Assert.DoesNotContain("mobile-open", cut.Find("aside.forge-sidebar").ClassName);
    }

    [Fact]
    public async Task MainLayout_ClickingNavLinkInOpenDrawer_ClosesDrawer()
    {
        RegisterMainLayoutServices();
        var cut = Render<MainLayout>();

        await cut.Find("#mobile-nav-toggle").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Assert.Contains("mobile-open", cut.Find("aside.forge-sidebar").ClassName);

        await cut.Find("a.forge-nav-link").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.DoesNotContain("mobile-open", cut.Find("aside.forge-sidebar").ClassName);
        Assert.Empty(cut.FindAll("#mobile-nav-backdrop"));
    }

    [Fact]
    public void MainLayout_RendersReconnectBanner_AndRegistersForegroundSync()
    {
        RegisterMainLayoutServices();
        var cut = Render<MainLayout>();

        var banner = cut.Find("#components-reconnect-modal");
        Assert.Contains("Reconnecting to Forge...", banner.TextContent);
        JSInterop.VerifyInvoke(MainLayoutForegroundRegisterFunction);
    }

    [Fact]
    public void WorkerState_RefreshFromTelemetry_RaisesStateChanged()
    {
        var workerState = WorkerStateTestHelper.Create(new Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService>().Object);
        var raised = 0;
        workerState.OnWorkerStateChanged += () => raised++;

        workerState.RefreshFromTelemetry();

        Assert.Equal(1, raised);
    }

    [Fact]
    public void WorkerState_RefreshFromTelemetry_ClearsStaleRunningTaskWhenTelemetryIsIdle()
    {
        var telemetryMock = new Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService>();
        telemetryMock.Setup(t => t.GetActiveTask()).Returns((NightCodeForge.Core.Workflow.ActiveTaskSummary?)null);
        var workerState = WorkerStateTestHelper.Create(telemetryMock.Object);

        workerState.HandleWorkerStatus("Running", 42, "Implementation", "Local GPU", "Task 42");
        Assert.Equal(WorkerExecutionStatus.Running, workerState.Current.Status);
        Assert.Equal(42, workerState.Current.ActiveTaskId);

        // When telemetry reports no active task (e.g. finished while mobile tab was backgrounded),
        // RefreshFromTelemetry / Current reconciles back to Idle.
        workerState.RefreshFromTelemetry();

        Assert.Equal(WorkerExecutionStatus.Idle, workerState.Current.Status);
        Assert.Null(workerState.Current.ActiveTaskId);
    }

    [Fact]
    public void TopNavBar_MobileWorkerPill_UsesWorkspaceScopedHref()
    {
        RegisterMainLayoutServices();
        var workspaceState = Services.GetRequiredService<WorkspaceStateService>();
        var ws = new NightCodeForge.Core.Domain.Workspace { Id = 7, Name = "Mobile WS", RepositoryPath = "/repos/mobile" };
        workspaceState.SetKnownWorkspaces(new[] { ws });
        workspaceState.SetActiveWorkspace(ws);

        var workerState = Services.GetRequiredService<WorkerStateService>();
        workerState.UpdateStatus(new WorkerStatusSnapshot(
            WorkerExecutionStatus.Running, 42, "Task 42", "Implementation", null, "Local GPU", 0));

        var cut = Render<TopNavBar>();

        var pill = cut.Find("#mobile-worker-pill");
        Assert.Equal("w/7/inspector/42", pill.GetAttribute("href"));
    }

    [Fact]
    public void NavMenu_WhenPendingReviewCountZero_DoesNotRenderReviewBadge()
    {
        var workerState = Services.GetRequiredService<WorkerStateService>();
        workerState.UpdatePendingReviews(0);

        var cut = Render<NavMenu>();

        var reviewLink = cut.Find("a[href*='review']");
        Assert.DoesNotContain("nav-badge", reviewLink.InnerHtml);
    }

    [Fact]
    public void NavMenu_WhenPendingReviewCountGreaterThanZero_RendersReviewBadge()
    {
        var workerState = Services.GetRequiredService<WorkerStateService>();
        workerState.UpdatePendingReviews(4);

        var cut = Render<NavMenu>();

        var reviewLink = cut.Find("a[href*='review']");
        var badge = reviewLink.QuerySelector(".nav-badge");
        Assert.NotNull(badge);
        Assert.Equal("4", badge.TextContent.Trim());
    }

    [Fact]
    public void NavMenu_DynamicPendingReviewCountUpdate_ReRendersBadgeWithoutNavigation()
    {
        var workerState = Services.GetRequiredService<WorkerStateService>();
        workerState.UpdatePendingReviews(0);

        var cut = Render<NavMenu>();
        var reviewLink = cut.Find("a[href*='review']");
        Assert.Null(reviewLink.QuerySelector(".nav-badge"));

        cut.InvokeAsync(() => workerState.UpdatePendingReviews(2));

        var updatedBadge = cut.Find("a[href*='review'] .nav-badge");
        Assert.NotNull(updatedBadge);
        Assert.Equal("2", updatedBadge.TextContent.Trim());
    }

    [Fact]
    public async Task MainLayout_HydratesBadgeCountsOnInit_AndRefreshesOnTabForegrounded()
    {
        RegisterMainLayoutServices();
        var taskRepo = Services.GetRequiredService<NightCodeForge.Core.Repositories.ITaskRepository>();
        var workerState = Services.GetRequiredService<WorkerStateService>();

        await taskRepo.CreateAsync(new NightCodeForge.Core.Domain.ForgeTask
        {
            Id = 1,
            WorkspaceId = 1,
            Title = "Task Waiting For Question",
            Status = NightCodeForge.Core.Domain.TaskOverallStatus.Open,
            Questions = new List<NightCodeForge.Core.Domain.Question>
            {
                new() { Id = 10, TaskId = 1, Prompt = "Clarify?", Status = NightCodeForge.Core.Domain.QuestionStatus.Pending }
            }
        });
        await taskRepo.CreateAsync(new NightCodeForge.Core.Domain.ForgeTask
        {
            Id = 2,
            WorkspaceId = 1,
            Title = "Task Ready For Review",
            Status = NightCodeForge.Core.Domain.TaskOverallStatus.Ready,
            HasExecutionRun = true
        });

        var cut = Render<MainLayout>();

        Assert.Equal(1, workerState.Current.PendingQuestionCount);
        Assert.Equal(1, workerState.Current.PendingReviewCount);

        // Simulate background DB change while tab was backgrounded, then fire OnTabForegrounded
        await taskRepo.CreateAsync(new NightCodeForge.Core.Domain.ForgeTask
        {
            Id = 3,
            WorkspaceId = 1,
            Title = "Second Ready Task",
            Status = NightCodeForge.Core.Domain.TaskOverallStatus.Ready,
            HasExecutionRun = true
        });

        await cut.InvokeAsync(() => cut.Instance.OnTabForegrounded());

        Assert.Equal(1, workerState.Current.PendingQuestionCount);
        Assert.Equal(2, workerState.Current.PendingReviewCount);
    }

    [Fact]
    public void NavMenu_AgentMemoryLink_RendersLiveUnreadBadge_AndClearsOnReset()
    {
        var workspaceState = Services.GetRequiredService<WorkspaceStateService>();
        workspaceState.SetActiveWorkspace(new Workspace { Id = 5, Name = "Mem WS", RepositoryPath = "/repos/mem" });
        var tracker = Services.GetRequiredService<MemoryUpdateTracker>();

        var cut = Render<NavMenu>();
        var memoryLink = cut.Find("#nav-memory-link");
        Assert.Equal("w/5/memory", memoryLink.GetAttribute("href"));
        Assert.Empty(cut.FindAll("[data-testid=nav-memory-badge]"));

        _hub.TriggerMemoryUpdated(5, null, "", AgentMemoryConstants.ScopeLocalMetadataValue, "/workspace/memory/a.md", "Updated", "x");
        cut.WaitForAssertion(() => Assert.Equal("1", cut.Find("[data-testid=nav-memory-badge]").TextContent.Trim()));

        tracker.Reset(5);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid=nav-memory-badge]")));
    }

    [Fact]
    public void NavMenu_RepositoryFilesLink_UsesWorkspaceScopedHref()
    {
        var workspaceState = Services.GetRequiredService<WorkspaceStateService>();
        workspaceState.SetActiveWorkspace(new Workspace { Id = 5, Name = "Files WS", RepositoryPath = "/repos/files" });

        var cut = Render<NavMenu>();
        var filesLink = cut.Find("#nav-files-link");
        Assert.Equal("w/5/files", filesLink.GetAttribute("href"));
        Assert.Contains("Repository Files", filesLink.TextContent);
    }

    [Theory]
    [InlineData("1.0.0+abcdef123456", "v1.0.0")]
    [InlineData("0.1.0-beta.1+sha999", "v0.1.0-beta.1")]
    [InlineData("v0.2.0+meta", "v0.2.0")]
    [InlineData("v", "v0.0.0")]
    [InlineData("V+sha123", "v0.0.0")]
    [InlineData(null, "v0.0.0")]
    [InlineData("   ", "v0.0.0")]
    public void ProductVersionHelper_FormatDisplayVersion_StripsBuildMetadata(string? raw, string expected)
    {
        Assert.Equal(expected, ProductVersionHelper.FormatDisplayVersion(raw));
    }

    [Fact]
    public void NavMenu_RendersDynamicProductVersion_WithoutHardcodedRcOrBuildMetadata()
    {
        var cut = Render<NavMenu>();

        var versionEl = cut.Find("#nav-product-version");
        var text = versionEl.TextContent.Trim();
        Assert.Equal(ProductVersionHelper.CurrentDisplayVersion, text);
        Assert.StartsWith("v", text);
        Assert.DoesNotContain("v1.0.0-rc", text);
        Assert.DoesNotContain("+", text);
    }

    [Fact]
    public void NavMenu_UserGuideLink_UsesGlobalGuideHref()
    {
        var workspaceState = Services.GetRequiredService<WorkspaceStateService>();
        workspaceState.SetActiveWorkspace(new Workspace { Id = 5, Name = "Guide WS", RepositoryPath = "/repos/guide" });

        var cut = Render<NavMenu>();
        var guideLink = cut.Find("a#nav-guide-link");
        Assert.Equal("guide", guideLink.GetAttribute("href"));
        Assert.Contains("User Guide", guideLink.TextContent);
    }
}