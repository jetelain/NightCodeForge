using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class TopNavBarTests : BunitContext
{
    private readonly InMemoryWorkspaceRepository _workspaceRepo = new();
    private readonly WorkspaceStateService _workspaceState = new();
    private readonly Mock<IOperationsTelemetryService> _telemetryMock = new();
    private readonly Mock<IOperationsControlService> _operationsControlMock = new();
    private readonly Mock<ILlmGatewayService> _gatewayServiceMock = new();

    public TopNavBarTests()
    {
        _gatewayServiceMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OllamaRouter);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepo);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton(WorkerStateTestHelper.Create(_telemetryMock.Object));
        Services.AddSingleton(_operationsControlMock.Object);
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(_gatewayServiceMock.Object);
        Services.AddSingleton(new Mock<IIdeationBacklogService>().Object);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<TopNavBar>.Instance);
        _operationsControlMock.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
    }

    [Fact]
    public void TopNavBar_WhenOperationsRunning_RendersPauseButton()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(false);

        var cut = Render<TopNavBar>();

        var pauseBtn = cut.Find("#nav-btn-pause-operations");
        Assert.NotNull(pauseBtn);
        Assert.Contains("Pause Operations", pauseBtn.TextContent);
        Assert.Contains("forge-btn-secondary", pauseBtn.ClassName);
        Assert.DoesNotContain("btn-pulse-amber", pauseBtn.ClassName);

        Assert.Empty(cut.FindAll("#nav-btn-resume-operations"));
    }

    [Fact]
    public async Task TopNavBar_WhenRunningWithDeferredTasks_RendersRetryDeferredButton()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(false);
        _operationsControlMock.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);
        _operationsControlMock.Setup(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var cut = Render<TopNavBar>();

        var retryBtn = cut.Find("#nav-btn-retry-deferred");
        Assert.NotNull(retryBtn);
        Assert.Contains("Retry Deferred (3)", retryBtn.TextContent);
        Assert.Contains("forge-btn-warning", retryBtn.ClassName);

        // Clicking retry invokes ResumeOperationsAsync
        await retryBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        _operationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TopNavBar_WhenOperationsPaused_RendersResumeButtonWithAmberPulse()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(true);
        _operationsControlMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Evicted);

        var cut = Render<TopNavBar>();

        var resumeBtn = cut.Find("#nav-btn-resume-operations");
        Assert.NotNull(resumeBtn);
        Assert.Contains("Resume Operations", resumeBtn.TextContent);
        Assert.Contains("forge-btn-warning", resumeBtn.ClassName);
        Assert.Contains("btn-pulse-amber", resumeBtn.ClassName);

        Assert.Empty(cut.FindAll("#nav-btn-pause-operations"));
    }

    [Fact]
    public void TopNavBar_WhenReclaimFails_RendersGpuReclaimIncompleteBadge()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(true);
        _operationsControlMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Failed);
        _operationsControlMock.Setup(o => o.LastReclaimError).Returns("Connection refused to OllamaRouter");

        var cut = Render<TopNavBar>();

        var badge = cut.Find("#nav-badge-reclaim-failed");
        Assert.NotNull(badge);
        Assert.Contains("forge-badge", badge.ClassList);
        Assert.Contains("nav-reclaim-failed-badge", badge.ClassList);
        Assert.DoesNotContain("bg-danger-subtle", badge.ClassName);
        Assert.Contains("GPU Reclaim Incomplete", badge.TextContent);
        Assert.Equal("Connection refused to OllamaRouter", badge.GetAttribute("title"));
    }

    [Fact]
    public void TopNavBar_WhenProviderIsOpenAiCompatible_SuppressesGpuReclaimIncompleteBadge()
    {
        _gatewayServiceMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        _operationsControlMock.Setup(o => o.IsPaused).Returns(true);
        _operationsControlMock.Setup(o => o.ReclaimStatus).Returns(OperationsReclaimStatus.Failed);
        _operationsControlMock.Setup(o => o.LastReclaimError).Returns("VRAM reclaim failed");

        var cut = Render<TopNavBar>();

        Assert.Empty(cut.FindAll("#nav-badge-reclaim-failed"));
        Assert.DoesNotContain("GPU Reclaim Incomplete", cut.Markup);
    }

    [Fact]
    public void TopNavBar_WhenProviderIsOpenAiCompatible_UsesCloudFriendlyPauseTooltips()
    {
        _gatewayServiceMock.Setup(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        _operationsControlMock.Setup(o => o.IsPaused).Returns(false);

        var cut = Render<TopNavBar>();

        var pauseBtn = cut.Find("#nav-btn-pause-operations");
        Assert.Equal("Pause background agent execution & operations", pauseBtn.GetAttribute("title"));

        // Now test paused state tooltip
        _operationsControlMock.Setup(o => o.IsPaused).Returns(true);
        var cutPaused = Render<TopNavBar>();

        var resumeBtn = cutPaused.Find("#nav-btn-resume-operations");
        Assert.Equal("Operations paused. Click to resume operations.", resumeBtn.GetAttribute("title"));
    }

    [Fact]
    public async Task TopNavBar_ClickingPause_CallsPauseOperationsAsync()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(false);
        _operationsControlMock.Setup(o => o.PauseOperationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var cut = Render<TopNavBar>();

        var pauseBtn = cut.Find("#nav-btn-pause-operations");
        await pauseBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _operationsControlMock.Verify(o => o.PauseOperationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TopNavBar_ClickingResume_CallsResumeOperationsAsync()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(true);
        _operationsControlMock.Setup(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var cut = Render<TopNavBar>();

        var resumeBtn = cut.Find("#nav-btn-resume-operations");
        await resumeBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _operationsControlMock.Verify(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TopNavBar_SubscribesAndUnsubscribes_OnOperationsStateChanged()
    {
        _operationsControlMock.Setup(o => o.IsPaused).Returns(false);

        var cut = Render<TopNavBar>();

        // Verify event subscription was made
        _operationsControlMock.VerifyAdd(o => o.OnOperationsStateChanged += It.IsAny<Action<bool>>(), Times.Once);

        // Dispose component
        cut.Instance.Dispose();

        // Verify event unsubscription was made
        _operationsControlMock.VerifyRemove(o => o.OnOperationsStateChanged -= It.IsAny<Action<bool>>(), Times.Once);
    }

    [Fact]
    public async Task TopNavBar_RendersActiveWorkspaceEmoji_AndColorCode()
    {
        var ws = new Workspace
        {
            Id = 42,
            Name = "ComicGenCLI",
            Emoji = "🎨",
            ColorCode = "#f59e0b"
        };
        await _workspaceRepo.CreateAsync(ws);
        _workspaceState.SetKnownWorkspaces(new[] { ws });
        _workspaceState.SetActiveWorkspace(ws);

        var cut = Render<TopNavBar>();

        var selectIcon = cut.Find(".workspace-select-icon");
        Assert.Equal("📁", selectIcon.TextContent.Trim());

        var selectWrapper = cut.Find(".workspace-select-wrapper");
        Assert.Contains("border-left: 3px solid #f59e0b", selectWrapper.GetAttribute("style"));

        var option = cut.Find(".workspace-dropdown option");
        Assert.Contains("🎨 ComicGenCLI", option.TextContent);
    }

    [Fact]
    public async Task TopNavBar_WhenActiveWorkspaceChangedToNewlyCreatedWorkspace_DoesNotRevertToUrlWorkspace()
    {
        var ws1 = new Workspace { Id = 1, Name = "AlphaWorkspace" };
        await _workspaceRepo.CreateAsync(ws1);
        _workspaceState.SetKnownWorkspaces(new[] { ws1 });
        _workspaceState.SetActiveWorkspace(ws1);

        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/w/1");

        var cut = Render<TopNavBar>();
        Assert.Equal(1, _workspaceState.ActiveWorkspace?.Id);

        // Simulate creating a second workspace and activating it before NavigationManager URL updates from /w/1 to /w/2
        var ws2 = new Workspace { Id = 2, Name = "BetaWorkspace" };
        await _workspaceRepo.CreateAsync(ws2);
        _workspaceState.SetActiveWorkspace(ws2);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, _workspaceState.ActiveWorkspace?.Id);
            var selectedOption = cut.Find(".workspace-dropdown option[selected]");
            Assert.Equal("2", selectedOption.GetAttribute("value"));
            Assert.Contains("BetaWorkspace", selectedOption.TextContent);
        });
    }
}
