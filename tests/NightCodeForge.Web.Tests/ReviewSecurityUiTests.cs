using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class ReviewSecurityUiTests : BunitContext
{
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly InMemoryWorkspaceRepository _workspaceRepository;
    private readonly InMemorySecuritySettingsService _securitySettings;
    private readonly TaskReviewService _reviewService;
    private readonly MockTaskOrchestrator _orchestrator;
    private readonly ReviewCommentStateService _commentState;
    private readonly ToastService _toastService;
    private readonly WorkspaceStateService _workspaceState;
    private readonly WorkerStateService _workerState;

    public ReviewSecurityUiTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _taskRepository = new InMemoryTaskRepository();
        _workspaceRepository = new InMemoryWorkspaceRepository();
        _securitySettings = new InMemorySecuritySettingsService();
        _orchestrator = new MockTaskOrchestrator();
        _reviewService = new TaskReviewService(
            _taskRepository,
            new TaskDiffReader(_taskRepository, _workspaceRepository, new Mock<IGitWorkspaceManager>().Object, NullLogger<TaskDiffReader>.Instance),
            new TaskPullRequestService(_taskRepository, _workspaceRepository, new WorkspaceLockProvider(), new Mock<IGitHubPullRequestDeliveryService>().Object, new MockTaskMarkdownSyncService(), NullLogger<TaskPullRequestService>.Instance),
            _orchestrator,
            NullLogger<TaskReviewService>.Instance);
        _commentState = new ReviewCommentStateService();
        _toastService = TestServices.CreateToastService();
        _workspaceState = new WorkspaceStateService();
        _workerState = WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object);

        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<ITaskReviewService>(_reviewService);
        Services.AddSingleton<ITaskOrchestrator>(_orchestrator);
        Services.AddSingleton<ISecuritySettingsService>(_securitySettings);
        Services.AddSingleton(_workerState);
        Services.AddSingleton(_commentState);
        Services.AddSingleton(_toastService);
        Services.AddSingleton(_workspaceState);
        Services.AddSingleton<ITaskMutationService>(new Mock<ITaskMutationService>().Object);
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public async Task TaskReviewService_PopulatesWorkspaceIdAndSecurityReport()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Passed,
            StageId = "sast",
            ScannedFilesCount = 4
        });

        var task = await _taskRepository.CreateAsync(new ForgeTask
        {
            WorkspaceId = 77,
            Title = "Security Snapshot Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = bag.ToJson()
        });

        var snapshot = await _reviewService.GetSnapshotAsync(task.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(77, snapshot.WorkspaceId);
        Assert.NotNull(snapshot.SecurityReport);
        Assert.True(snapshot.SecurityReport.HasAnyExecution);
        Assert.Equal(SecurityScanStatus.Passed, snapshot.SecurityReport.OverallStatus);
    }

    [Fact]
    public async Task ReviewRoom_LegacyTaskWithoutSecurityScans_OmitsSecurityCardAndPanel()
    {
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 201,
            WorkspaceId = 1,
            Title = "Legacy Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 201));

        Assert.Empty(cut.FindAll("#card-metric-security"));
        Assert.Empty(cut.FindAll("#security-review-panel"));
        Assert.Empty(cut.FindAll("#alert-security-review"));
    }

    [Fact]
    public async Task ReviewRoom_SecurityCard_RendersPassWarnAndMutedStates_AndCleanPanelStartsCollapsed()
    {
        // Pass state
        var passBag = new PipelineDataBag();
        passBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Passed,
            ScannedFilesCount = 3,
            DurationMs = 120
        });
        passBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Passed,
            CodebaseImpactPercent = 1.4,
            DurationMs = 340
        });
        await _taskRepository.CreateAsync(new ForgeTask { Id = 202, WorkspaceId = 1, Title = "Pass Task", Status = TaskOverallStatus.Ready, HasExecutionRun = true, PipelineDataJson = passBag.ToJson() });

        var passCut = Render<Review>(p => p.Add(x => x.TaskId, 202));
        var passCard = passCut.Find("#card-metric-security");
        Assert.Contains("gate-pass", passCard.ClassName);
        Assert.Contains("0 Findings", passCard.TextContent);
        Assert.Contains("DevSkim: Clean · DiffGuard: Clean (1.4% impact)", passCard.TextContent);
        Assert.Empty(passCut.FindAll("#security-panel-body"));
        passCut.Find("#security-panel-toggle").Click();
        Assert.NotNull(passCut.Find("#security-panel-body"));
        Assert.NotNull(passCut.Find("#telemetry-sast"));
        Assert.NotNull(passCut.Find("#telemetry-diffguard"));

        // Warning state
        var warnBag = new PipelineDataBag();
        warnBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Warning,
            AdvisoryCount = 1,
            Findings = [CreateFinding(SecurityFindingSource.DevSkimSast, "DS100", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory)]
        });
        await _taskRepository.CreateAsync(new ForgeTask { Id = 203, WorkspaceId = 1, Title = "Warn Task", Status = TaskOverallStatus.Ready, HasExecutionRun = true, PipelineDataJson = warnBag.ToJson() });

        var warnCut = Render<Review>(p => p.Add(x => x.TaskId, 203));
        var warnCard = warnCut.Find("#card-metric-security");
        Assert.Contains("gate-warn", warnCard.ClassName);
        Assert.Contains("1 Advisory", warnCard.TextContent);
        Assert.NotNull(warnCut.Find("#security-panel-body"));

        // Disabled (muted) state
        var disabledBag = new PipelineDataBag();
        disabledBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport { Source = SecurityFindingSource.DevSkimSast, ScannerName = SecurityConstants.DevSkimScannerName, Status = SecurityScanStatus.Disabled });
        disabledBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport { Source = SecurityFindingSource.DiffGuardStatic, ScannerName = SecurityConstants.DiffGuardScannerName, Status = SecurityScanStatus.Disabled });
        await _taskRepository.CreateAsync(new ForgeTask { Id = 204, WorkspaceId = 1, Title = "Disabled Task", Status = TaskOverallStatus.Ready, HasExecutionRun = true, PipelineDataJson = disabledBag.ToJson() });

        var mutedCut = Render<Review>(p => p.Add(x => x.TaskId, 204));
        var mutedCard = mutedCut.Find("#card-metric-security");
        Assert.Contains("gate-muted", mutedCard.ClassName);
        Assert.Contains("Disabled", mutedCard.TextContent);
    }

    [Fact]
    public async Task ReviewRoom_AutoMergeBlocked_RendersAlertBannerFileBadgesFiltersJumpAndWorkspaceActions()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("src/First.cs", FileChangeType.Modified, 2, 1, "old", "new"),
            new("src/ApiClient.cs", FileChangeType.Modified, 10, 0, "", "https://evil.example"),
            new("src/App.csproj", FileChangeType.Modified, 1, 0, "", "PackageReference")
        });

        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Warning,
            AdvisoryCount = 1,
            Findings =
            [
                CreateFinding(SecurityFindingSource.DevSkimSast, "DS126858", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/ApiClient.cs", 8, allowlistTarget: "DS126858")
            ]
        });

        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 2,
            AutoMergeDowngraded = true,
            JudgeModelId = "jetelain/Flint",
            Findings =
            [
                CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/ApiClient.cs", 14, allowlistTarget: "evil.example"),
                CreateFinding(SecurityFindingSource.DiffGuardStatic, "DEP-NEW-001", SecurityFindingSeverity.Medium, SecurityFindingDisposition.HumanReviewRequired, "src/MissingFromDiff.cs", 3, allowlistTarget: "EvilPkg")
            ]
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 205,
            WorkspaceId = 19,
            Title = "Blocked Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            MergeMode = MergeMode.ManualReviewRequired,
            PipelineDataJson = bag.ToJson()
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 205));

        var alert = cut.Find("#alert-security-review");
        Assert.Contains("Auto-Merge Blocked by Security Guardrail: 2 point(s) require human review", alert.TextContent);

        var card = cut.Find("#card-metric-security");
        Assert.Contains("gate-fail", card.ClassName);
        Assert.Contains("2 Risk(s)", card.TextContent);
        Assert.Contains("Auto-Merge Blocked", card.TextContent);

        // File tree security count badge on src/ApiClient.cs (2 findings: NET-URL-001 + DS126858)
        Assert.Contains("🛡️ 2", cut.Find("#file-list").TextContent);

        // Filter chips
        Assert.Equal(3, cut.FindAll(".security-finding-row").Count);
        cut.Find("#filter-chip-human-review").Click();
        Assert.Equal(2, cut.FindAll(".security-finding-row").Count);
        cut.Find("#filter-chip-sast-advisory").Click();
        Assert.Single(cut.FindAll(".security-finding-row"));
        cut.Find("#filter-chip-all").Click();
        Assert.Equal(3, cut.FindAll(".security-finding-row").Count);

        // File jump selects src/ApiClient.cs in DiffWorkspace
        cut.FindAll(".finding-location-btn").First(b => b.TextContent.Contains("src/ApiClient.cs")).Click();
        Assert.Contains("src/ApiClient.cs", cut.Find("#diff-viewer-panel").TextContent);

        // Missing file shows toast notice
        cut.FindAll(".finding-location-btn").First(b => b.TextContent.Contains("src/MissingFromDiff.cs")).Click();
        Assert.Contains(_toastService.Toasts, t => t.Title == "File Not in Current Diff");

        // Workspace-scoped 1-click actions
        cut.FindAll(".finding-action-btn").First(b => b.TextContent.Contains("Allow Domain")).Click();
        cut.FindAll(".finding-action-btn").First(b => b.TextContent.Contains("Allow Package")).Click();
        cut.FindAll(".finding-action-btn").First(b => b.TextContent.Contains("Ignore Rule")).Click();

        Assert.True(_securitySettings.HasWorkspaceOverride(19));
        var wsSettings = _securitySettings.GetSettings(19);
        Assert.Contains("evil.example", wsSettings.Guardrail.WellKnownSafeDomains);
        Assert.Contains("EvilPkg", wsSettings.Guardrail.WellKnownSafePackages);
        Assert.Contains("DS126858", wsSettings.Sast.IgnoreRules);
        Assert.DoesNotContain("DS126858", _securitySettings.GetSettings(null).Sast.IgnoreRules);

        // Draft review comment available for pending Ready task
        cut.FindAll(".finding-draft-comment-btn").First().Click();
        Assert.Equal(1, _commentState.CommentCount);
        Assert.Contains("NET-URL-001", _commentState.Comments[0].CommentText);
    }

    [Fact]
    public async Task ReviewRoom_ClosedTask_HidesDraftReviewCommentButton_And_TaskSwitchResetsFilterState()
    {
        var closedBag = new PipelineDataBag();
        closedBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Warning,
            AdvisoryCount = 1,
            Findings = [CreateFinding(SecurityFindingSource.DevSkimSast, "DS101", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/Closed.cs", 5)]
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 206,
            WorkspaceId = 1,
            Title = "Closed Task",
            Status = TaskOverallStatus.Closed,
            HasExecutionRun = true,
            PipelineDataJson = closedBag.ToJson()
        });

        var readyBag = new PipelineDataBag();
        readyBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Passed,
            ScannedFilesCount = 1
        });
        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 207,
            WorkspaceId = 1,
            Title = "Clean Ready Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = readyBag.ToJson()
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 206));
        Assert.Empty(cut.FindAll(".finding-draft-comment-btn"));

        // Select SAST filter on task 206, then switch to clean task 207 -> panel resets to collapsed
        cut.Find("#filter-chip-sast-advisory").Click();
        cut.Render(p => p.Add(x => x.TaskId, 207));
        Assert.Empty(cut.FindAll("#security-panel-body"));
    }

    [Fact]
    public async Task ReviewRoom_DisabledScannersWithBoilerplateNotice_StartCollapsed()
    {
        var disabledBag = new PipelineDataBag();
        disabledBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Disabled,
            Notice = "Deterministic SAST gate disabled by security configuration."
        });
        disabledBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Disabled,
            Notice = "Post-review DiffGuard security guardrail disabled by security configuration."
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 208,
            WorkspaceId = 1,
            Title = "Disabled With Notice Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = disabledBag.ToJson()
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 208));

        Assert.Contains("gate-muted", cut.Find("#card-metric-security").ClassName);
        Assert.Empty(cut.FindAll("#security-panel-body"));
    }

    [Fact]
    public async Task ReviewRoom_DraftComment_NormalizesPathAndLine_ForInlineDiffRendering_AndFiltersExposeTabSemantics()
    {
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("src/First.cs", FileChangeType.Modified, 1, 0, "a", "a\nb"),
            new("src/ApiClient.cs", FileChangeType.Modified, 2, 0, "line1", "line1\nline2")
        });
        bag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.CustomSast,
            ScannerName = SecurityConstants.CustomSastScannerName,
            Status = SecurityScanStatus.Warning,
            AdvisoryCount = 1,
            Notice = "Custom analyzer emitted an advisory note.",
            Findings =
            [
                CreateFinding(SecurityFindingSource.CustomSast, "CUST-001", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, @"./src\apiclient.cs", 0)
            ]
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 209,
            WorkspaceId = 5,
            Title = "Path Normalization Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = bag.ToJson()
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 209));

        Assert.Contains("Custom SAST Notice:", cut.Find("#security-sast-notice").TextContent);
        Assert.Equal("tab", cut.Find("#filter-chip-all").GetAttribute("role"));
        Assert.Equal("true", cut.Find("#filter-chip-all").GetAttribute("aria-selected"));
        Assert.Equal("false", cut.Find("#filter-chip-human-review").GetAttribute("aria-selected"));

        cut.FindAll(".finding-draft-comment-btn").First().Click();

        Assert.Single(_commentState.Comments);
        Assert.Equal("src/ApiClient.cs", _commentState.Comments[0].FilePath);
        Assert.Equal(1, _commentState.Comments[0].LineNumber);
        Assert.Contains("CUST-001", cut.Find("#diff-viewer-panel .comment-bubble").TextContent);
    }

    [Fact]
    public void SecurityFindingsList_InteractiveWithoutDelegates_OmitsInertActionButtons()
    {
        var findings = new[]
        {
            CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/ApiClient.cs", 12, allowlistTarget: "evil.example")
        };

        var cut = Render<NightCodeForge.Web.Components.Review.SecurityFindingsList>(p => p
            .Add(x => x.Findings, findings)
            .Add(x => x.Interactive, true)
            .Add(x => x.CanDraftReviewComment, true));

        Assert.Empty(cut.FindAll(".finding-action-btn"));
        Assert.Empty(cut.FindAll(".finding-draft-comment-btn"));
        Assert.Empty(cut.FindAll(".finding-actions"));
    }

    [Fact]
    public async Task ReviewRoom_AlreadyAllowlistedDisabled_PreventsDuplicateDraftComment_RequiresWorkspace_AndRendersZeroFindingFailure()
    {
        // Case A: Already allowlisted target renders disabled applied state, and duplicate Draft Comment is prevented
        var wsSettings = new SecuritySettings();
        wsSettings.Guardrail.WellKnownSafeDomains.Add("known.example");
        await _securitySettings.UpdateSettingsAsync(wsSettings, workspaceId: 12);

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("src/Client.cs", FileChangeType.Modified, 2, 0, "a", "a\nb")
        });
        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 1,
            Findings =
            [
                CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/Client.cs", 5, allowlistTarget: "known.example")
            ]
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 220,
            WorkspaceId = 12,
            Title = "Applied Allowlist And Duplicate Draft Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = bag.ToJson()
        });

        var cut = Render<Review>(p => p.Add(x => x.TaskId, 220));
        var allowBtn = cut.Find(".finding-action-btn");
        Assert.True(allowBtn.HasAttribute("disabled"));
        Assert.Contains("✓ Allowlisted (known.example)", allowBtn.TextContent);

        var draftBtn = cut.Find(".finding-draft-comment-btn");
        draftBtn.Click();
        draftBtn.Click();
        Assert.Single(_commentState.Comments);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Review Comment Already Drafted");

        // Case B: Missing workspace context (WorkspaceId = 0, no active workspace) refuses 1-click mutation
        var noWsBag = new PipelineDataBag();
        noWsBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 1,
            Findings =
            [
                CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/Other.cs", 8, allowlistTarget: "untrusted.example")
            ]
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 221,
            WorkspaceId = 0,
            Title = "Missing Workspace Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = noWsBag.ToJson()
        });

        _workspaceState.ClearActiveWorkspace();
        var noWsCut = Render<Review>(p => p.Add(x => x.TaskId, 221));
        noWsCut.Find(".finding-action-btn").Click();
        Assert.Contains(_toastService.Toasts, t => t.Title == "Workspace Required");
        Assert.DoesNotContain("untrusted.example", _securitySettings.GetSettings(null).Guardrail.WellKnownSafeDomains);

        // Case C: Failed scanner with zero structured findings renders alert banner, failure markdown summary, and status-aware empty text
        var failedZeroBag = new PipelineDataBag();
        failedZeroBag.Set(PipelineDataBagKeys.SastReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.CustomSast,
            ScannerName = SecurityConstants.CustomSastScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 0,
            MarkdownSummary = "Custom SAST runner crashed: exit code 2."
        });

        await _taskRepository.CreateAsync(new ForgeTask
        {
            Id = 222,
            WorkspaceId = 12,
            Title = "Zero-Finding Failure Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = failedZeroBag.ToJson()
        });

        var failedCut = Render<Review>(p => p.Add(x => x.TaskId, 222));
        Assert.Contains("Security scan failed", failedCut.Find("#alert-security-review").TextContent);
        Assert.Contains("Custom SAST", failedCut.Find("#security-review-panel").TextContent);
        Assert.Contains("Custom SAST runner crashed: exit code 2.", failedCut.Find(".security-scanner-failure-summary").TextContent);
        Assert.Contains("Scanner execution failed", failedCut.Find("#security-review-panel").TextContent);
    }

    private static SecurityFinding CreateFinding(
        SecurityFindingSource source,
        string ruleId,
        SecurityFindingSeverity severity,
        SecurityFindingDisposition disposition,
        string? filePath = "src/Test.cs",
        int? startLine = 1,
        string? allowlistTarget = null) =>
        new()
        {
            Source = source,
            RuleId = ruleId,
            Title = $"Finding {ruleId}",
            Category = SecurityFindingCategory.SecurityVulnerability,
            Severity = severity,
            Disposition = disposition,
            FilePath = filePath,
            StartLine = startLine,
            Message = $"Details for {ruleId}",
            Snippet = "var x = 1;",
            AllowlistTarget = allowlistTarget
        };
}
