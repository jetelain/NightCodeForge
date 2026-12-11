using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class SecurityPresentationHelperTests
{
    [Fact]
    public void TryBuildAlertBanner_ReturnsExpectedMessages_ForAutoMergeDowngradeHumanReviewAndAgentBlocker()
    {
        var clean = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Status = SecurityScanStatus.Passed, ScannerName = "DevSkim SAST" }
        };
        Assert.Null(SecurityPresentationHelper.TryBuildAlertBanner(clean));

        var downgraded = new TaskSecurityReport
        {
            GuardrailReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.DiffGuardStatic,
                Status = SecurityScanStatus.Failed,
                BlockingCount = 2,
                AutoMergeDowngraded = true
            },
            HumanReviewFindings =
            [
                CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired),
                CreateFinding(SecurityFindingSource.DiffGuardLlmJudge, "LLM-001", SecurityFindingSeverity.Critical, SecurityFindingDisposition.HumanReviewRequired)
            ],
            OverallStatus = SecurityScanStatus.Failed
        };

        var downgradedBanner = SecurityPresentationHelper.TryBuildAlertBanner(downgraded);
        Assert.NotNull(downgradedBanner);
        Assert.Contains("Auto-Merge Blocked by Security Guardrail: 2 point(s) require human review", downgradedBanner.Message);
        Assert.Contains("Automatic to Manual Review", downgradedBanner.Message);

        var humanOnly = downgraded with
        {
            GuardrailReport = downgraded.GuardrailReport! with { AutoMergeDowngraded = false }
        };
        var humanBanner = SecurityPresentationHelper.TryBuildAlertBanner(humanOnly);
        Assert.NotNull(humanBanner);
        Assert.Contains("Human Security Review Required: DiffGuard flagged 2 point(s)", humanBanner.Message);

        var agentBlocker = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.DevSkimSast,
                Status = SecurityScanStatus.Failed,
                BlockingCount = 1
            },
            UnresolvedAgentBlockers =
            [
                CreateFinding(SecurityFindingSource.DevSkimSast, "DS126858", SecurityFindingSeverity.High, SecurityFindingDisposition.AgentLoopback)
            ],
            OverallStatus = SecurityScanStatus.Failed
        };
        var agentBanner = SecurityPresentationHelper.TryBuildAlertBanner(agentBlocker);
        Assert.NotNull(agentBanner);
        Assert.Contains("Security Gate Alert: 1 unresolved SAST point(s) remain from DevSkim", agentBanner.Message);
    }

    [Fact]
    public void BuildGateCard_MapsPassWarnMutedAndFailStates()
    {
        var pass = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Status = SecurityScanStatus.Passed },
            GuardrailReport = new SecurityScannerReport { Status = SecurityScanStatus.Passed, CodebaseImpactPercent = 1.4 },
            OverallStatus = SecurityScanStatus.Passed
        };
        var passCard = SecurityPresentationHelper.BuildGateCard(pass);
        Assert.Equal("gate-pass", passCard.StatusCssClass);
        Assert.Equal("0 Findings", passCard.ValueText);
        Assert.Equal("DevSkim: Clean · DiffGuard: Clean (1.4% impact)", passCard.Subtitle);

        var warn = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Status = SecurityScanStatus.Warning, AdvisoryCount = 2 },
            GuardrailReport = new SecurityScannerReport { Status = SecurityScanStatus.Passed },
            AdvisoryFindings =
            [
                CreateFinding(SecurityFindingSource.DevSkimSast, "DS1", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory),
                CreateFinding(SecurityFindingSource.DevSkimSast, "DS2", SecurityFindingSeverity.Info, SecurityFindingDisposition.Advisory)
            ],
            OverallStatus = SecurityScanStatus.Warning
        };
        var warnCard = SecurityPresentationHelper.BuildGateCard(warn);
        Assert.Equal("gate-warn", warnCard.StatusCssClass);
        Assert.Equal("2 Advisory", warnCard.ValueText);
        Assert.Equal("DevSkim: 2 notes · DiffGuard: Clean", warnCard.Subtitle);

        var disabled = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Status = SecurityScanStatus.Disabled },
            GuardrailReport = new SecurityScannerReport { Status = SecurityScanStatus.Disabled },
            OverallStatus = SecurityScanStatus.Disabled
        };
        var disabledCard = SecurityPresentationHelper.BuildGateCard(disabled);
        Assert.Equal("gate-muted", disabledCard.StatusCssClass);
        Assert.Equal("Disabled", disabledCard.ValueText);

        var fail = new TaskSecurityReport
        {
            GuardrailReport = new SecurityScannerReport { Status = SecurityScanStatus.Failed, BlockingCount = 1, AutoMergeDowngraded = true },
            HumanReviewFindings =
            [
                CreateFinding(SecurityFindingSource.DiffGuardLlmJudge, "LLM-001", SecurityFindingSeverity.Critical, SecurityFindingDisposition.HumanReviewRequired)
            ],
            OverallStatus = SecurityScanStatus.Failed
        };
        var failCard = SecurityPresentationHelper.BuildGateCard(fail);
        Assert.Equal("gate-fail", failCard.StatusCssClass);
        Assert.Equal("1 Risk(s)", failCard.ValueText);
        Assert.Contains("Highest: Critical", failCard.Subtitle);
        Assert.Contains("Auto-Merge Blocked", failCard.Subtitle);
    }

    [Fact]
    public void FilterAndOrderFindings_And_GetFilterCounts_SeparateHumanReviewAndSastAdvisory()
    {
        var fHuman = CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/Client.cs", 12);
        var fSastBlocker = CreateFinding(SecurityFindingSource.DevSkimSast, "DS126858", SecurityFindingSeverity.Critical, SecurityFindingDisposition.AgentLoopback, "src/Auth.cs", 8);
        var fGuardrailAdvisory = CreateFinding(SecurityFindingSource.DiffGuardStatic, "SCOPE-001", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/Program.cs", 1);

        var report = new TaskSecurityReport
        {
            AllFindings = [fGuardrailAdvisory, fSastBlocker, fHuman],
            HumanReviewFindings = [fHuman],
            UnresolvedAgentBlockers = [fSastBlocker],
            AdvisoryFindings = [fGuardrailAdvisory]
        };

        var counts = SecurityPresentationHelper.GetFilterCounts(report);
        Assert.Equal((3, 1, 2), counts);

        var allOrdered = SecurityPresentationHelper.FilterAndOrderFindings(report.AllFindings, SecurityFilterTab.All);
        Assert.Equal("NET-URL-001", allOrdered[0].RuleId);
        Assert.Equal("DS126858", allOrdered[1].RuleId);
        Assert.Equal("SCOPE-001", allOrdered[2].RuleId);

        var humanOnly = SecurityPresentationHelper.FilterAndOrderFindings(report.AllFindings, SecurityFilterTab.HumanReview);
        Assert.Single(humanOnly);
        Assert.Equal("NET-URL-001", humanOnly[0].RuleId);

        var sastAndAdvisory = SecurityPresentationHelper.FilterAndOrderFindings(report.AllFindings, SecurityFilterTab.SastAndAdvisory);
        Assert.Equal(2, sastAndAdvisory.Count);
        Assert.Equal("DS126858", sastAndAdvisory[0].RuleId);
        Assert.Equal("SCOPE-001", sastAndAdvisory[1].RuleId);
    }

    [Fact]
    public void PathNormalization_FileMatching_And_FindingCountsByFile_WorkAcrossSlashesAndPrefixes()
    {
        var files = new List<FileDiffSummary>
        {
            new("src/Services/AuthService.cs", FileChangeType.Modified, 10, 2, "", ""),
            new("README.md", FileChangeType.Modified, 3, 1, "", "")
        };

        var match = SecurityPresentationHelper.FindMatchingDiffFile(files, @"./src\Services\authservice.cs");
        Assert.NotNull(match);
        Assert.Equal("src/Services/AuthService.cs", match.Path);

        Assert.Null(SecurityPresentationHelper.FindMatchingDiffFile(files, "src/Deleted.cs"));

        var findings = new[]
        {
            CreateFinding(SecurityFindingSource.DevSkimSast, "DS1", SecurityFindingSeverity.Medium, SecurityFindingDisposition.Advisory, @"./src\Services\AuthService.cs", 5),
            CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "/src/Services/AuthService.cs", 12),
            CreateFinding(SecurityFindingSource.DiffGuardStatic, "SCOPE-001", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, null, null)
        };

        var counts = SecurityPresentationHelper.CountFindingsByNormalizedFile(findings);
        Assert.Single(counts);
        Assert.Equal(2, counts["src/Services/AuthService.cs"]);
    }

    [Fact]
    public void GetContextualAction_And_DraftComment_ProduceExpectedDescriptors()
    {
        var domainFinding = CreateFinding(SecurityFindingSource.DiffGuardStatic, "NET-URL-001", SecurityFindingSeverity.High, SecurityFindingDisposition.HumanReviewRequired, "src/Api.cs", 42, allowlistTarget: "api.trusted.io");
        var domainAction = SecurityPresentationHelper.GetContextualAction(domainFinding);
        Assert.NotNull(domainAction);
        Assert.Equal(SecurityActionKind.AllowDomain, domainAction.Kind);
        Assert.Equal("Allow Domain", domainAction.ButtonLabel);
        Assert.Equal("api.trusted.io", domainAction.TargetValue);

        var pkgFinding = CreateFinding(SecurityFindingSource.DiffGuardStatic, "DEP-NEW-001", SecurityFindingSeverity.Medium, SecurityFindingDisposition.HumanReviewRequired, "src/App.csproj", 10, allowlistTarget: "Serilog");
        var pkgAction = SecurityPresentationHelper.GetContextualAction(pkgFinding);
        Assert.NotNull(pkgAction);
        Assert.Equal(SecurityActionKind.AllowPackage, pkgAction.Kind);
        Assert.Equal("Serilog", pkgAction.TargetValue);

        var sastFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS126858", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/Hash.cs", 7, recommendation: "Use SHA-256");
        var sastAction = SecurityPresentationHelper.GetContextualAction(sastFinding);
        Assert.NotNull(sastAction);
        Assert.Equal(SecurityActionKind.IgnoreSastRule, sastAction.Kind);
        Assert.Equal("DS126858", sastAction.TargetValue);

        Assert.True(SecurityPresentationHelper.CanDraftReviewComment(sastFinding, isPendingReview: true));
        Assert.False(SecurityPresentationHelper.CanDraftReviewComment(sastFinding, isPendingReview: false));

        var comment = SecurityPresentationHelper.FormatDraftReviewComment(sastFinding);
        Assert.Contains("DS126858", comment);
        Assert.Contains("Use SHA-256", comment);
    }

    [Fact]
    public void ExtractSecurityReport_PrefersPairedResultMetadata_AndFallsBackToTurnMetadata()
    {
        var expected = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = "DevSkim SAST",
            Status = SecurityScanStatus.Failed,
            StageId = "sast",
            BlockingCount = 1,
            Findings = [CreateFinding(SecurityFindingSource.DevSkimSast, "DS126858", SecurityFindingSeverity.High, SecurityFindingDisposition.AgentLoopback)]
        };

        var toolTurn = new ConversationTurn { Id = 1, Role = StageTurnRole.Tool, ToolName = "sast" };
        var pairedTurn = new ConversationTurn
        {
            Id = 2,
            Role = StageTurnRole.ToolResult,
            ToolName = "sast",
            MetadataJson = SecurityTurnMetadataSerializer.Serialize(expected)
        };

        var extracted = StageConversationParser.ExtractSecurityReport(toolTurn, pairedTurn);
        Assert.NotNull(extracted);
        Assert.Equal(SecurityScanStatus.Failed, extracted.Status);
        Assert.Single(extracted.Findings);

        var directTurn = new ConversationTurn
        {
            Id = 3,
            Role = StageTurnRole.ToolResult,
            ToolName = "sast",
            MetadataJson = SecurityTurnMetadataSerializer.Serialize(expected)
        };
        Assert.NotNull(StageConversationParser.ExtractSecurityReport(directTurn, null));
    }

    [Fact]
    public void ListTokens_And_JudgeModelAvailability_HelpersWork()
    {
        var list = new List<string> { "github.com" };
        var added = SecurityPresentationHelper.AddTokensToList(list, "github.com, *.nuget.org; custom.local");
        Assert.Equal(2, added);
        Assert.Equal(["github.com", "*.nuget.org", "custom.local"], list);
        Assert.True(SecurityPresentationHelper.RemoveTokenFromList(list, "*.nuget.org"));
        Assert.Equal(["github.com", "custom.local"], list);

        var models = new[]
        {
            new AvailableModelInfo("jetelain/Flint:latest", "Flint"),
            new AvailableModelInfo("qwen2.5-coder:32b", "Qwen")
        };

        var available = SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Flint", models);
        Assert.True(available.IsAvailable);
        Assert.Equal("Available", available.BadgeLabel);

        var missing = SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Gemma-4-26B-A4B", models);
        Assert.False(missing.IsAvailable);
        Assert.Equal("Not in Catalog", missing.BadgeLabel);
    }

    [Fact]
    public void ShouldAutoExpand_DistinguishesDisabledBoilerplateNotices_FromActiveNoticesAndZeroFindingFailures()
    {
        var disabledSast = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            Status = SecurityScanStatus.Disabled,
            Notice = "Deterministic SAST gate disabled by security configuration."
        };
        var disabledGuardrail = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            Status = SecurityScanStatus.Disabled,
            Notice = "Post-review DiffGuard security guardrail disabled by security configuration."
        };
        var cleanSast = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            Status = SecurityScanStatus.Passed
        };

        Assert.False(SecurityPresentationHelper.ShouldAutoExpandScannerReport(disabledSast));
        Assert.False(SecurityPresentationHelper.ShouldAutoExpandPanel(new TaskSecurityReport
        {
            SastReport = disabledSast,
            GuardrailReport = disabledGuardrail,
            OverallStatus = SecurityScanStatus.Disabled
        }));
        Assert.False(SecurityPresentationHelper.ShouldAutoExpandPanel(new TaskSecurityReport
        {
            SastReport = cleanSast,
            GuardrailReport = disabledGuardrail,
            OverallStatus = SecurityScanStatus.Passed
        }));

        var passedWithNotice = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            Status = SecurityScanStatus.Passed,
            Notice = "Same-model-family judge fallback applied."
        };
        var skippedWithNotice = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            Status = SecurityScanStatus.Skipped,
            Notice = "DevSkim CLI not found."
        };
        var failedCustomSastZeroFindings = new SecurityScannerReport
        {
            Source = SecurityFindingSource.CustomSast,
            Status = SecurityScanStatus.Failed,
            BlockingCount = 1,
            Findings = []
        };

        Assert.True(SecurityPresentationHelper.ShouldAutoExpandScannerReport(passedWithNotice));
        Assert.True(SecurityPresentationHelper.ShouldAutoExpandScannerReport(skippedWithNotice));
        Assert.True(SecurityPresentationHelper.ShouldAutoExpandScannerReport(failedCustomSastZeroFindings));
        Assert.True(SecurityPresentationHelper.ShouldAutoExpandPanel(new TaskSecurityReport
        {
            SastReport = failedCustomSastZeroFindings,
            OverallStatus = SecurityScanStatus.Failed
        }));
    }

    [Fact]
    public void BuildGateCard_And_TryBuildAlertBanner_HandleZeroAdvisoryWarningSkippedAndCustomSast()
    {
        var warningOnly = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Source = SecurityFindingSource.DevSkimSast, Status = SecurityScanStatus.Warning },
            OverallStatus = SecurityScanStatus.Warning
        };
        Assert.Equal("Warning", SecurityPresentationHelper.BuildGateCard(warningOnly).ValueText);

        var skipped = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport { Source = SecurityFindingSource.DevSkimSast, Status = SecurityScanStatus.Skipped },
            OverallStatus = SecurityScanStatus.Warning
        };
        Assert.Equal("Skipped", SecurityPresentationHelper.BuildGateCard(skipped).ValueText);

        var customSastFailed = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.CustomSast,
                ScannerName = SecurityConstants.CustomSastScannerName,
                Status = SecurityScanStatus.Failed,
                BlockingCount = 1
            },
            OverallStatus = SecurityScanStatus.Failed
        };
        var alert = SecurityPresentationHelper.TryBuildAlertBanner(customSastFailed);
        Assert.NotNull(alert);
        Assert.Contains("Custom SAST", alert.Message);
    }

    [Fact]
    public void NullSafety_LineClamping_PathGuards_And_JudgeSuggestions_Work()
    {
        var nullRuleFinding = new SecurityFinding
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            RuleId = null!,
            Title = "Null Rule",
            Category = SecurityFindingCategory.SecurityVulnerability,
            Severity = SecurityFindingSeverity.Medium,
            Disposition = SecurityFindingDisposition.Advisory,
            Message = "Message",
            AllowlistTarget = "example.com"
        };
        Assert.Null(SecurityPresentationHelper.GetContextualAction(nullRuleFinding));

        var rootSlashFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS1", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "/", 0);
        var dotSlashFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS2", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "./", -3);
        Assert.False(SecurityPresentationHelper.CanDraftReviewComment(rootSlashFinding, isPendingReview: true));
        Assert.False(SecurityPresentationHelper.CanDraftReviewComment(dotSlashFinding, isPendingReview: true));

        var zeroLineFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS3", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/File.cs", 0);
        var negLineFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS4", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/File.cs", -3);
        var nullLineFinding = CreateFinding(SecurityFindingSource.DevSkimSast, "DS5", SecurityFindingSeverity.Low, SecurityFindingDisposition.Advisory, "src/File.cs", null);
        Assert.Equal(1, SecurityPresentationHelper.ResolveCommentLineNumber(zeroLineFinding));
        Assert.Equal(1, SecurityPresentationHelper.ResolveCommentLineNumber(negLineFinding));
        Assert.Equal(1, SecurityPresentationHelper.ResolveCommentLineNumber(nullLineFinding));
        Assert.Equal("src/File.cs", SecurityPresentationHelper.FormatLocationLabel(zeroLineFinding));
        Assert.Equal("src/File.cs", SecurityPresentationHelper.FormatLocationLabel(negLineFinding));

        var suggestions = SecurityPresentationHelper.BuildJudgeModelSuggestions(
        [
            new AvailableModelInfo("qwen2.5-coder:32b", "Qwen"),
            new AvailableModelInfo("qwen2.5-coder:32b", "Qwen Dup"),
            new AvailableModelInfo("llama3.3:70b", "Llama 3.3"),
            new AvailableModelInfo("", "Empty")
        ]);
        Assert.Equal(["qwen2.5-coder:32b", "llama3.3:70b"], suggestions);
        Assert.DoesNotContain(suggestions, s => s.Contains("jetelain/", StringComparison.OrdinalIgnoreCase));

        var emptySelection = SecurityPresentationHelper.EvaluateJudgeModelAvailability(null,
        [
            new AvailableModelInfo("qwen2.5-coder:32b", "Qwen")
        ]);
        Assert.False(emptySelection.IsAvailable);
        Assert.Equal("Not Selected", emptySelection.BadgeLabel);
    }

    [Fact]
    public void TryBuildAlertBanner_ZeroBlockingFailedScanner_StillReturnsDangerBanner()
    {
        var failedZeroBlocking = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.CustomSast,
                ScannerName = SecurityConstants.CustomSastScannerName,
                Status = SecurityScanStatus.Failed,
                BlockingCount = 0,
                MarkdownSummary = "Custom scanner crashed with exit code 127."
            },
            OverallStatus = SecurityScanStatus.Failed
        };

        var alert = SecurityPresentationHelper.TryBuildAlertBanner(failedZeroBlocking);
        Assert.NotNull(alert);
        Assert.Equal("security-alert-danger", alert.CssClass);
        Assert.Contains("Security scan failed", alert.Message);
    }

    [Fact]
    public void EmptyMessages_EffectiveCountLabels_AllowlistCheck_FlushInputs_And_NormalizeCounts_Work()
    {
        var failedReport = new TaskSecurityReport
        {
            SastReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.DevSkimSast,
                Status = SecurityScanStatus.Failed,
                BlockingCount = 0,
                MarkdownSummary = "devskim timed out"
            },
            OverallStatus = SecurityScanStatus.Failed
        };
        Assert.Contains("failed", SecurityPresentationHelper.GetEmptyFindingsMessage(failedReport, SecurityFilterTab.All), StringComparison.OrdinalIgnoreCase);

        var failedScanners = SecurityPresentationHelper.GetFailedScannersWithoutFindings(failedReport);
        Assert.Single(failedScanners);

        Assert.Equal("2 risk(s)", SecurityPresentationHelper.GetEffectiveFindingCountLabel(new SecurityScannerReport
        {
            BlockingCount = 2,
            Findings = []
        }));
        Assert.Equal("1 of 3 finding(s)", SecurityPresentationHelper.GetEffectiveFindingCountLabel(new SecurityScannerReport
        {
            BlockingCount = 2,
            AdvisoryCount = 1,
            Findings = [CreateFinding(SecurityFindingSource.DevSkimSast, "DS1", SecurityFindingSeverity.High, SecurityFindingDisposition.AgentLoopback)]
        }));

        var settings = new SecuritySettings();
        settings.Guardrail.WellKnownSafeDomains.Add("trusted.example");
        settings.Sast.IgnoreRules.Add("DS126858");

        var domainAction = SecurityPresentationHelper.GetContextualAction(CreateFinding(
            SecurityFindingSource.DiffGuardStatic,
            "NET-URL-001",
            SecurityFindingSeverity.High,
            SecurityFindingDisposition.HumanReviewRequired,
            allowlistTarget: "trusted.example"));
        Assert.True(SecurityPresentationHelper.IsActionAlreadyApplied(domainAction, settings));
        Assert.Equal("✓ Allowlisted (trusted.example)", SecurityPresentationHelper.GetAppliedActionLabel(domainAction!));

        var ignoreAction = SecurityPresentationHelper.GetContextualAction(CreateFinding(
            SecurityFindingSource.DevSkimSast,
            "DS126858",
            SecurityFindingSeverity.High,
            SecurityFindingDisposition.AgentLoopback));
        Assert.True(SecurityPresentationHelper.IsActionAlreadyApplied(ignoreAction, settings));
        Assert.Equal("✓ Ignored (DS126858)", SecurityPresentationHelper.GetAppliedActionLabel(ignoreAction!));

        var pending = new Dictionary<string, string>
        {
            ["safe-domains"] = "api.github.com, registry.npmjs.org"
        };
        var added = SecurityPresentationHelper.FlushPendingListInputs(settings, pending);
        Assert.Equal(2, added);
        Assert.Contains("api.github.com", settings.Guardrail.WellKnownSafeDomains);
        Assert.Contains("registry.npmjs.org", settings.Guardrail.WellKnownSafeDomains);
        Assert.Empty(pending);

        var normalized = SecurityPresentationHelper.NormalizeFileFindingCounts(new Dictionary<string, int>
        {
            [@".\src\Api.cs"] = 1,
            ["src/Api.cs"] = 2,
            ["src/Ignored.cs"] = 0
        });
        Assert.Single(normalized);
        Assert.Equal(3, normalized["src/Api.cs"]);
    }

    [Fact]
    public void GetContextualAction_ReturnsNullForNetUrl002_EvenWhenAllowlistTargetIsPopulated()
    {
        var exfilFinding = CreateFinding(
            SecurityFindingSource.DiffGuardStatic,
            SecurityConstants.DiffGuardExfiltrationDomainRuleId,
            SecurityFindingSeverity.Critical,
            SecurityFindingDisposition.HumanReviewRequired,
            allowlistTarget: "evil.example");

        Assert.Null(SecurityPresentationHelper.GetContextualAction(exfilFinding));
    }

    [Fact]
    public void EvaluateJudgeModelAvailability_SupportsLatestAndRegistryPrefixedModels_WithoutFalseTagMatches()
    {
        var models = new[]
        {
            new AvailableModelInfo("hf.co/jetelain/Flint:latest", "Flint"),
            new AvailableModelInfo("hf.co/jetelain/Gemma-4:q4_k_m", "Gemma 4"),
            new AvailableModelInfo("jetelain/CustomModel", "Custom")
        };

        Assert.True(SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Flint", models).IsAvailable);
        Assert.True(SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Gemma-4", models).IsAvailable);
        Assert.True(SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/CustomModel:latest", models).IsAvailable);
        Assert.True(SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Flint:latest", models).IsAvailable);
        Assert.False(SecurityPresentationHelper.EvaluateJudgeModelAvailability("jetelain/Gemma-4:q8", models).IsAvailable);
    }

    [Fact]
    public void IsScannerReportAutoMergeDowngraded_AppliesOnlyToBlockingDiffGuardReports()
    {
        var taskSecurityReport = new TaskSecurityReport
        {
            GuardrailReport = new SecurityScannerReport
            {
                Source = SecurityFindingSource.DiffGuardStatic,
                AutoMergeDowngraded = true
            }
        };

        var blockingDiffGuard = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            BlockingCount = 1
        };
        var passedDiffGuard = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            BlockingCount = 0
        };
        var blockingSast = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            BlockingCount = 2
        };
        var explicitDowngraded = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardLlmJudge,
            BlockingCount = 0,
            AutoMergeDowngraded = true
        };

        Assert.True(SecurityPresentationHelper.IsScannerReportAutoMergeDowngraded(blockingDiffGuard, taskSecurityReport));
        Assert.False(SecurityPresentationHelper.IsScannerReportAutoMergeDowngraded(passedDiffGuard, taskSecurityReport));
        Assert.False(SecurityPresentationHelper.IsScannerReportAutoMergeDowngraded(blockingSast, taskSecurityReport));
        Assert.True(SecurityPresentationHelper.IsScannerReportAutoMergeDowngraded(explicitDowngraded, null));
        Assert.False(SecurityPresentationHelper.IsScannerReportAutoMergeDowngraded(null, taskSecurityReport));
    }

    [Fact]
    public void TryBuildLlmJudgeConfigurationWarning_FlagsMissingOrUnavailableModelsOnlyWhenLlmJudgeIsEnabled()
    {
        var catalog = new[]
        {
            new AvailableModelInfo("qwen2.5-coder:32b", "Qwen"),
            new AvailableModelInfo("org/security-judge:latest", "Judge")
        };

        Assert.Null(SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = false },
            catalog));

        var noModelWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true },
            catalog);
        Assert.NotNull(noModelWarning);
        Assert.Contains("no judge model is selected", noModelWarning, StringComparison.OrdinalIgnoreCase);

        var missingExplicitWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "missing-model" },
            catalog);
        Assert.NotNull(missingExplicitWarning);
        Assert.Contains("not found", missingExplicitWarning, StringComparison.OrdinalIgnoreCase);

        var unavailableCatalogWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "qwen2.5-coder:32b" },
            Array.Empty<AvailableModelInfo>());
        Assert.NotNull(unavailableCatalogWarning);
        Assert.Contains("unavailable", unavailableCatalogWarning, StringComparison.OrdinalIgnoreCase);

        Assert.Null(SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "qwen2.5-coder:32b" },
            catalog));

        Assert.Null(SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["org/security-judge"] },
            catalog));

        var missingPreferredWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["other/nonexistent-judge"] },
            catalog);
        Assert.NotNull(missingPreferredWarning);
        Assert.Contains("preferred judge models", missingPreferredWarning, StringComparison.OrdinalIgnoreCase);

        // Guardrail disabled suppresses LLM judge warnings even when EnableLlmJudge=true
        Assert.Null(SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { Enabled = false, EnableLlmJudge = true },
            catalog));

        // DisplayName-only matches must not pass availability or suppress warnings
        var displayNameMatch = SecurityPresentationHelper.EvaluateJudgeModelAvailability("Qwen", catalog);
        Assert.False(displayNameMatch.IsAvailable);
        Assert.Equal("Not in Catalog", displayNameMatch.BadgeLabel);

        var preferredDisplayNameOnlyWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["Qwen"] },
            catalog);
        Assert.NotNull(preferredDisplayNameOnlyWarning);

        // Empty/unavailable catalog with PreferredJudgeModels produces an unavailable-catalog warning
        var preferredUnavailableCatalogWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["org/security-judge"] },
            Array.Empty<AvailableModelInfo>());
        Assert.NotNull(preferredUnavailableCatalogWarning);
        Assert.Contains("unavailable", preferredUnavailableCatalogWarning, StringComparison.OrdinalIgnoreCase);

        // FailClosedOnError=false accurately reports advisory/skip semantics instead of fail-closed claims
        var failOpenNoModelWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, FailClosedOnError = false },
            catalog);
        Assert.NotNull(failOpenNoModelWarning);
        Assert.Contains("advisory", failOpenNoModelWarning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fail closed", failOpenNoModelWarning, StringComparison.OrdinalIgnoreCase);

        var failOpenMissingExplicitWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, FailClosedOnError = false, ExplicitJudgeModelId = "missing-model" },
            catalog);
        Assert.NotNull(failOpenMissingExplicitWarning);
        Assert.DoesNotContain("disable Fail Closed", failOpenMissingExplicitWarning, StringComparison.OrdinalIgnoreCase);

        var failOpenUnavailableCatalogWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, FailClosedOnError = false, ExplicitJudgeModelId = "qwen2.5-coder:32b" },
            Array.Empty<AvailableModelInfo>());
        Assert.NotNull(failOpenUnavailableCatalogWarning);
        Assert.Contains("advisory", failOpenUnavailableCatalogWarning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fail closed", failOpenUnavailableCatalogWarning, StringComparison.OrdinalIgnoreCase);

        var failOpenMissingPreferredWarning = SecurityPresentationHelper.TryBuildLlmJudgeConfigurationWarning(
            new SecurityGuardrailOptions { EnableLlmJudge = true, FailClosedOnError = false, PreferredJudgeModels = ["other/nonexistent-judge"] },
            catalog);
        Assert.NotNull(failOpenMissingPreferredWarning);
        Assert.DoesNotContain("failing closed", failOpenMissingPreferredWarning, StringComparison.OrdinalIgnoreCase);
    }

    private static SecurityFinding CreateFinding(
        SecurityFindingSource source,
        string ruleId,
        SecurityFindingSeverity severity,
        SecurityFindingDisposition disposition,
        string? filePath = "src/Test.cs",
        int? startLine = 1,
        string? recommendation = null,
        string? allowlistTarget = null) =>
        new()
        {
            Source = source,
            RuleId = ruleId,
            Title = $"Title {ruleId}",
            Category = SecurityFindingCategory.SecurityVulnerability,
            Severity = severity,
            Disposition = disposition,
            FilePath = filePath,
            StartLine = startLine,
            Message = $"Message {ruleId}",
            Recommendation = recommendation,
            AllowlistTarget = allowlistTarget
        };
}
