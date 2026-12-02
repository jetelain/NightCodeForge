using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Monitoring;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class InspectorSecurityFindingsTests : BunitContext
{
    public InspectorSecurityFindingsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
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
}
