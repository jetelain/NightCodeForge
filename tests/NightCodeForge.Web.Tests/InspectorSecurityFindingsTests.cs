using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class InspectorSecurityFindingsTests : BunitContext
{
    public InspectorSecurityFindingsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton<ISyntaxHighlightingService, SimpleSyntaxHighlighter>();
    }

    [Fact]
    public void StageConversationViewer_RendersStage4AndStage6SecurityFindings_FromPairedToolResults()
    {
        var stage4SastReport = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Failed,
            StageId = StandardStageIds.PostImplementationGates,
            BlockingCount = 1,
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DevSkimSast,
                    RuleId = "DS126858",
                    Title = "Weak Hash Algorithm",
                    Category = SecurityFindingCategory.SecurityVulnerability,
                    Severity = SecurityFindingSeverity.High,
                    Disposition = SecurityFindingDisposition.AgentLoopback,
                    FilePath = "src/LegacyHash.cs",
                    StartLine = 22,
                    Message = "SHA1 is weak."
                }
            ]
        };

        var stage6GuardrailReport = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            StageId = StandardStageIds.PostReviewVerification,
            BlockingCount = 1,
            AutoMergeDowngraded = true,
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DiffGuardLlmJudge,
                    RuleId = "LLM-001",
                    Title = "Hidden Backdoor Branch",
                    Category = SecurityFindingCategory.BackdoorPattern,
                    Severity = SecurityFindingSeverity.Critical,
                    Disposition = SecurityFindingDisposition.HumanReviewRequired,
                    FilePath = "src/AuthGate.cs",
                    StartLine = 99,
                    Message = "Suspicious hardcoded bypass condition."
                }
            ]
        };

        // Stage 4 composite run with paired SAST tool result
        var stage4Conv = new Conversation
        {
            Id = 1,
            TaskId = 10,
            StageId = StandardStageIds.PostImplementationGates,
            Status = StageExecutionStatus.Failed,
            Turns =
            [
                new ConversationTurn
                {
                    Id = 1,
                    TurnIndex = 0,
                    Role = StageTurnRole.Tool,
                    ToolName = "sast",
                    ToolArguments = "devskim analyze",
                    MetadataJson = "{\"CallId\":\"c1\"}"
                },
                new ConversationTurn
                {
                    Id = 2,
                    TurnIndex = 1,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "sast",
                    ToolResult = "1 blocking finding",
                    IsError = true,
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(stage4SastReport)
                }
            ]
        };

        var stage4Cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, stage4Conv)
            .Add(x => x.IsActiveStage, false));

        var stage4Findings = stage4Cut.Find(".scv-security-findings");
        Assert.Contains("DevSkim SAST", stage4Findings.TextContent);
        Assert.Contains("DS126858", stage4Findings.TextContent);
        Assert.Contains("src/LegacyHash.cs:22", stage4Findings.TextContent);
        // Read-only mode in Inspector (no interactive allowlist/draft buttons)
        Assert.Empty(stage4Cut.FindAll(".finding-action-btn"));
        Assert.Empty(stage4Cut.FindAll(".finding-draft-comment-btn"));

        // Stage 6 composite run with paired DiffGuard tool result
        var stage6Conv = new Conversation
        {
            Id = 2,
            TaskId = 10,
            StageId = StandardStageIds.PostReviewVerification,
            Status = StageExecutionStatus.Completed,
            Turns =
            [
                new ConversationTurn
                {
                    Id = 3,
                    TurnIndex = 0,
                    Role = StageTurnRole.Tool,
                    ToolName = "security-guardrail",
                    ToolArguments = "diffguard scan"
                },
                new ConversationTurn
                {
                    Id = 4,
                    TurnIndex = 1,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "security-guardrail",
                    ToolResult = "1 human review risk",
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(stage6GuardrailReport)
                }
            ]
        };

        var stage6Cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, stage6Conv)
            .Add(x => x.IsActiveStage, false));

        var stage6Findings = stage6Cut.Find(".scv-security-findings");
        Assert.Contains("DiffGuard", stage6Findings.TextContent);
        Assert.Contains("LLM-001", stage6Findings.TextContent);
        Assert.Contains("Blocks Auto-Merge", stage6Findings.TextContent);
        Assert.Contains("src/AuthGate.cs:99", stage6Findings.TextContent);
    }

    [Fact]
    public void StageConversationViewer_AutoExpandsSkippedNotice_AndKeepsDisabledNoticeCollapsed()
    {
        var skippedReport = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Skipped,
            Notice = "DevSkim CLI missing; skipped."
        };
        var disabledReport = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Disabled,
            Notice = "Post-review DiffGuard security guardrail disabled by security configuration."
        };

        var conv = new Conversation
        {
            Id = 3,
            TaskId = 11,
            StageId = StandardStageIds.PostReviewVerification,
            Status = StageExecutionStatus.Completed,
            Turns =
            [
                new ConversationTurn { Id = 10, TurnIndex = 0, Role = StageTurnRole.Tool, ToolName = "sast" },
                new ConversationTurn
                {
                    Id = 11,
                    TurnIndex = 1,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "sast",
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(skippedReport)
                },
                new ConversationTurn { Id = 12, TurnIndex = 2, Role = StageTurnRole.Tool, ToolName = "security-guardrail" },
                new ConversationTurn
                {
                    Id = 13,
                    TurnIndex = 3,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "security-guardrail",
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(disabledReport)
                }
            ]
        };

        var cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, conv)
            .Add(x => x.IsActiveStage, false));

        var details = cut.FindAll(".scv-security-findings");
        Assert.Equal(2, details.Count);
        Assert.True(details[0].HasAttribute("open"));
        Assert.False(details[1].HasAttribute("open"));
    }

    [Fact]
    public async Task TaskExecutionInspector_GitDiffTab_ShowsPerFileSecurityBadges_AndStageViewerReflectsStandaloneAndTaskAutoMerge()
    {
        // Part A: StageConversationViewer renders standalone security stage IDs, task-level AutoMergeDowngraded, zero-finding failure & truncated count
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("src/Exposed.cs", FileChangeType.Modified, 2, 1, "old", "new")
        });
        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 3,
            AdvisoryCount = 1,
            AutoMergeDowngraded = true,
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    RuleId = "NET-URL-001",
                    Title = "Unexpected URL",
                    Category = SecurityFindingCategory.SuspiciousPayload,
                    Severity = SecurityFindingSeverity.High,
                    Disposition = SecurityFindingDisposition.HumanReviewRequired,
                    FilePath = @".\src\Exposed.cs",
                    StartLine = 10,
                    Message = "Outbound URL introduced."
                }
            ]
        });

        var inspectorTasks = new InMemoryTaskRepository();
        var inspectorTask = await inspectorTasks.CreateAsync(new ForgeTask
        {
            Id = 310,
            WorkspaceId = 1,
            Title = "Inspector Security Integration Task",
            Status = TaskOverallStatus.Ready,
            HasExecutionRun = true,
            PipelineDataJson = bag.ToJson()
        });

        var turnGuardrailReport = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 3,
            AdvisoryCount = 1,
            AutoMergeDowngraded = false, // Simulate Stage 6 turn persisted before orchestrator downgraded auto-merge
            Findings =
            [
                new SecurityFinding
                {
                    Source = SecurityFindingSource.DiffGuardStatic,
                    RuleId = "NET-URL-001",
                    Title = "Unexpected URL",
                    Category = SecurityFindingCategory.SuspiciousPayload,
                    Severity = SecurityFindingSeverity.High,
                    Disposition = SecurityFindingDisposition.HumanReviewRequired,
                    FilePath = "src/Exposed.cs",
                    StartLine = 10,
                    Message = "Outbound URL introduced."
                }
            ]
        };

        var failedZeroSast = new SecurityScannerReport
        {
            Source = SecurityFindingSource.CustomSast,
            ScannerName = SecurityConstants.CustomSastScannerName,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 2,
            MarkdownSummary = "custom-sast process crashed."
        };

        var standaloneConv = new Conversation
        {
            Id = 50,
            TaskId = inspectorTask.Id,
            StageId = "deterministic-security-guardrail",
            Status = StageExecutionStatus.Failed,
            Turns =
            [
                new ConversationTurn { Id = 1, TurnIndex = 0, Role = StageTurnRole.Tool, ToolName = "security-guardrail" },
                new ConversationTurn
                {
                    Id = 2,
                    TurnIndex = 1,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "security-guardrail",
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(turnGuardrailReport)
                },
                new ConversationTurn { Id = 3, TurnIndex = 2, Role = StageTurnRole.Tool, ToolName = "sast" },
                new ConversationTurn
                {
                    Id = 4,
                    TurnIndex = 3,
                    Role = StageTurnRole.ToolResult,
                    ToolName = "sast",
                    MetadataJson = SecurityTurnMetadataSerializer.Serialize(failedZeroSast)
                }
            ]
        };

        var stageCut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, standaloneConv)
            .Add(x => x.Task, inspectorTask)
            .Add(x => x.IsActiveStage, false));

        Assert.Contains("1 of 4 finding(s)", stageCut.Markup);
        Assert.Contains("Blocks Auto-Merge", stageCut.Markup);
        Assert.Contains("2 risk(s)", stageCut.Markup);
        Assert.Contains("custom-sast process crashed.", stageCut.Find(".scv-security-failure-summary").TextContent);

        // Part B: TaskExecutionInspector Git Diff tab shows security badge on src/Exposed.cs
        using var inspectorCtx = new BunitContext();
        inspectorCtx.JSInterop.Mode = JSRuntimeMode.Loose;

        var reviewMock = new Mock<ITaskReviewService>();
        reviewMock.Setup(r => r.GetTaskDiffAsync(inspectorTask.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaskDiffResult(
                [new FileDiffSummary("src/Exposed.cs", FileChangeType.Modified, 1, 0, "a", "b")],
                DiffProvenance.LiveWorktree,
                "main"));

        var mockOrchestrator = new MockTaskOrchestrator();
        inspectorCtx.Services.AddSingleton<ITaskRepository>(inspectorTasks);
        inspectorCtx.Services.AddSingleton<ITaskOrchestrator>(mockOrchestrator);
        inspectorCtx.Services.AddSingleton(TestServices.CreateToastService());
        inspectorCtx.Services.AddSingleton<ITaskMutationService>(new TaskMutationService(
            inspectorTasks,
            new InMemoryWorkspaceRepository(),
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore(),
            new MockTaskMarkdownSyncService(),
            mockOrchestrator,
            new Mock<IOperationsTelemetryService>().Object,
            Mock.Of<IIdeationConversationCoordinator>(),
            NullLogger<TaskMutationService>.Instance));
        inspectorCtx.Services.AddSingleton<IWorkflowRepository>(new InMemoryWorkflowRepository([TestWorkflowFixtures.CreateStandardWorkflow()]));
        inspectorCtx.Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        inspectorCtx.Services.AddSingleton(TestHubConnectionHelper.Create());
        inspectorCtx.Services.AddSingleton<IDevQueueService>(Mock.Of<IDevQueueService>());
        inspectorCtx.Services.AddSingleton<ITaskReviewService>(reviewMock.Object);
        inspectorCtx.Services.AddSingleton<ITaskDiffService>(new TaskDiffService(reviewMock.Object));
        inspectorCtx.Services.AddSingleton<ReviewCommentStateService>();
        inspectorCtx.Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        inspectorCtx.Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());
        TestServices.AddDefaultWebUiServices(inspectorCtx.Services);

        var inspectorCut = inspectorCtx.Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, inspectorTask.Id));
        inspectorCut.FindAll("button").First(b => b.TextContent.Contains("Git Diff & Changes")).Click();
        inspectorCut.WaitForState(() => inspectorCut.FindAll(".file-security-badge").Count > 0);

        var badge = inspectorCut.Find(".file-security-badge");
        Assert.Contains("1", badge.TextContent);
    }
}
