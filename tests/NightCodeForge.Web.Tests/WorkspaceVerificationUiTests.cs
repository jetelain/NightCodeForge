using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Web.Components.Workspaces;
using NightCodeForge.Web.Components.Workspaces.Steps;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public sealed class WorkspaceVerificationUiTests : BunitContext
{
    [Fact]
    public void UiHelper_MapsStatusesAndStaleAndDurations()
    {
        var unverified = WorkspaceVerificationUiHelper.BuildBadge(new Workspace());
        Assert.Equal("Unverified", unverified.Label);
        Assert.Equal("badge-gray", unverified.BadgeCssClass);
        Assert.False(unverified.IsStale);

        var passedStale = WorkspaceVerificationUiHelper.BuildBadge(new Workspace
        {
            LastVerificationStatus = WorkspaceVerificationStatus.Passed,
            LastVerifiedCommitSha = "abcdef0123456789",
            LastVerifiedAtUtc = new DateTime(2027, 1, 1, 10, 30, 0, DateTimeKind.Utc)
        }, isStale: true);
        Assert.Equal("Verified", passedStale.Label);
        Assert.Equal("badge-teal", passedStale.BadgeCssClass);
        Assert.Equal("abcdef01", passedStale.ShortCommitSha);
        Assert.True(passedStale.IsStale);

        Assert.Equal("Warnings", WorkspaceVerificationUiHelper.BuildBadge(WorkspaceVerificationStatus.PassedWithWarnings, null, null, null).Label);
        Assert.Equal("Failed", WorkspaceVerificationUiHelper.BuildBadge(WorkspaceVerificationStatus.Failed, null, null, null).Label);
        Assert.Equal("450ms", WorkspaceVerificationUiHelper.FormatDuration(450));
        Assert.Equal("2.5s", WorkspaceVerificationUiHelper.FormatDuration(2500));
        Assert.Equal("1m 15s", WorkspaceVerificationUiHelper.FormatDuration(75000));
    }

    [Fact]
    public void WorkspaceVerificationPanel_RendersBadge_RunsVerification_DisplaysPhasesAndHints()
    {
        var ws = new Workspace
        {
            Id = 7,
            Name = "PanelDemo",
            RepositoryPath = "/repos/panel",
            DefaultBaseBranch = "main",
            LastVerificationStatus = WorkspaceVerificationStatus.Passed,
            LastVerifiedCommitSha = "1234567890abcdef"
        };

        var uiService = new Mock<IWorkspaceVerificationUiService>();
        uiService.Setup(s => s.CheckIsStaleAsync(ws, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        uiService.Setup(s => s.VerifyAsync(7, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceVerificationResult(
                WorkspaceId: 7,
                WorkspaceName: "PanelDemo",
                Status: WorkspaceVerificationStatus.Failed,
                VerifiedAtUtc: DateTime.UtcNow,
                BaseBranch: "main",
                VerifiedCommitSha: "abcdef1234567890",
                ContainerImage: "ncf-agent-dotnet:v7",
                ContainerName: "ncf-sandbox-7-verify",
                ExecutionMode: "ContainerSandbox",
                SkipTests: false,
                TotalDurationMs: 2100,
                Summary: "Build failed",
                Phases:
                [
                    new(WorkspaceVerificationPhaseKind.Build, "Build Gate", WorkspaceVerificationPhaseStatus.Failed, 1, 2100, "dotnet build", "Build failed with exit code 1.", StderrTail: "error NETSDK1100: Windows target")
                ],
                TestSummary: null,
                RemediationHints: ["Run ncf init --solution <linux-solution>."]));

        Services.AddSingleton(uiService.Object);
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<WorkspaceVerificationPanel>(p => p
            .Add(c => c.Workspace, ws)
            .Add(c => c.CheckStalenessOnLoad, true));

        Assert.Contains("Verified", cut.Find("#ws-verify-status-badge").TextContent);
        Assert.NotNull(cut.Find("#ws-verify-stale-badge"));

        cut.Find("#ws-verify-btn").Click();

        Assert.Contains("Failed", cut.Find("#ws-verify-status-badge").TextContent);
        Assert.Contains("NETSDK1100", cut.Find("#ws-verify-results").TextContent);
        Assert.Contains("ncf init --solution", cut.Find("#ws-verify-hints").TextContent);
    }

    [Fact]
    public void WizardStep4Provisioning_ShowsOptionalVerifyCtaWhenComplete()
    {
        var uiService = new Mock<IWorkspaceVerificationUiService>();
        Services.AddSingleton(uiService.Object);
        Services.AddSingleton(TestServices.CreateToastService());

        var ws = new Workspace { Id = 12, Name = "NewRepo", RepositoryPath = "/repos/new", DefaultBaseBranch = "main" };
        var cut = Render<WizardStep4Provisioning>(p => p
            .Add(c => c.IsComplete, true)
            .Add(c => c.CreatedWorkspace, ws));

        Assert.NotNull(cut.Find("#wizard-verify-panel"));
        Assert.Contains("Verify Build & Tests Now", cut.Find("#wizard-verify-btn").TextContent);
    }

    [Fact]
    public async Task HomeDashboardBuilder_IncludesVerificationBadgeWithoutReadingGitHead()
    {
        var ws = new Workspace
        {
            Id = 3,
            Name = "HomeRepo",
            RepositoryPath = "/repos/home",
            DefaultBaseBranch = "main",
            LastVerificationStatus = WorkspaceVerificationStatus.PassedWithWarnings,
            LastVerifiedCommitSha = "deadbeef00000000"
        };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([ws]);

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetQuestionsByStatusAsync(QuestionStatus.Pending, null, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taskRepo.Setup(r => r.GetByWorkspaceIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var snapshot = await HomeDashboardBuilder.BuildSnapshotAsync(
            wsRepo.Object,
            taskRepo.Object,
            Mock.Of<IDevQueueService>(),
            NullLogger.Instance);

        var summary = Assert.Single(snapshot.RecentWorkspaces);
        Assert.NotNull(summary.VerificationBadge);
        Assert.Equal("Warnings", summary.VerificationBadge!.Label);
        Assert.False(summary.VerificationBadge.IsStale);
    }

    [Fact]
    public void WorkspaceVerificationPanel_SwitchingWorkspace_ResetsPriorResultsErrorsAndStaleState()
    {
        var ws1 = new Workspace
        {
            Id = 1,
            Name = "First",
            RepositoryPath = "/repos/first",
            DefaultBaseBranch = "main",
            LastVerificationStatus = WorkspaceVerificationStatus.Passed,
            LastVerifiedCommitSha = "1111111111111111"
        };
        var ws2 = new Workspace
        {
            Id = 2,
            Name = "Second",
            RepositoryPath = "/repos/second",
            DefaultBaseBranch = "main",
            LastVerificationStatus = WorkspaceVerificationStatus.Unverified
        };

        var uiService = new Mock<IWorkspaceVerificationUiService>();
        uiService.Setup(s => s.CheckIsStaleAsync(ws1, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        uiService.Setup(s => s.CheckIsStaleAsync(ws2, It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);
        uiService.Setup(s => s.VerifyAsync(1, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceVerificationResult(
                1, "First", WorkspaceVerificationStatus.Failed, DateTime.UtcNow, "main", "1111111111111111",
                "ncf-agent-dotnet:v7", "ncf-sandbox-1-verify", "ContainerSandbox", false, 500, "Build failed",
                [new(WorkspaceVerificationPhaseKind.Build, "Build Gate", WorkspaceVerificationPhaseStatus.Failed, 1, 500, "dotnet build", "Failed", StderrTail: "boom")],
                null, ["Fix it"]));

        Services.AddSingleton(uiService.Object);
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<WorkspaceVerificationPanel>(p => p
            .Add(c => c.Workspace, ws1)
            .Add(c => c.CheckStalenessOnLoad, true));

        Assert.NotNull(cut.Find("#ws-verify-stale-badge"));
        cut.Find("#ws-verify-btn").Click();
        Assert.Contains("boom", cut.Find("#ws-verify-results").TextContent);

        cut.Render(p => p
            .Add(c => c.Workspace, ws2)
            .Add(c => c.CheckStalenessOnLoad, true));

        Assert.Empty(cut.FindAll("#ws-verify-results"));
        Assert.Empty(cut.FindAll("#ws-verify-stale-badge"));
        Assert.Contains("Unverified", cut.Find("#ws-verify-status-badge").TextContent);
    }
}
