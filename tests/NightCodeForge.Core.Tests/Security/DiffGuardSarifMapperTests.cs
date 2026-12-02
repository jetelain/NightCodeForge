using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class DiffGuardSarifMapperTests
{
    [Theory]
    [InlineData("NET-URL-001", SecurityFindingCategory.HardcodedNetworkEndpoint, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("BD-CONFIG-001", SecurityFindingCategory.BackdoorPattern, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("LLM-BACKDOOR-001", SecurityFindingCategory.BackdoorPattern, SecurityFindingSource.DiffGuardLlmJudge)]
    [InlineData("PAY-BIN-001", SecurityFindingCategory.BinaryArtifact, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("PAY-ENT-001", SecurityFindingCategory.SuspiciousPayload, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("DEP-NEW-001", SecurityFindingCategory.UnverifiedDependency, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("DEP-DOWN-001", SecurityFindingCategory.DependencyDowngrade, SecurityFindingSource.DiffGuardStatic)]
    [InlineData("SCOPE-001", SecurityFindingCategory.ExcessiveBlastRadius, SecurityFindingSource.DiffGuardStatic)]
    public void Map_AssignsCanonicalCategoryAndSource_FromRuleIdPrefix(
        string ruleId,
        SecurityFindingCategory expectedCategory,
        SecurityFindingSource expectedSource)
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult(
                        ruleId,
                        "warning",
                        "Detected issue",
                        "src/File.cs",
                        10,
                        10,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>())
                ])
        ]);

        var findings = DiffGuardSarifMapper.Map(doc, new SecurityGuardrailOptions());
        var finding = Assert.Single(findings);

        Assert.Equal(expectedCategory, finding.Category);
        Assert.Equal(expectedSource, finding.Source);
        Assert.NotEqual(SecurityFindingDisposition.AgentLoopback, finding.Disposition);
    }

    [Fact]
    public void Map_ResolvesSeverityAndDispositionThreshold_AndCriticalRuleIds()
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult("NET-URL-002", "error", "Exfiltration endpoint", "a.cs", 1, 1, 1, "https://evil.example/exfil", [], new Dictionary<string, string>()),
                    new SarifResult("PAY-UNI-001", "error", "Trojan Source BiDi char", "b.cs", 2, 2, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("PAY-BIN-002", "error", "Magic byte mismatch", "c.png", null, null, null, null, [], new Dictionary<string, string>()),
                    new SarifResult("BD-001", "error", "Suspicious shell call", "d.cs", 5, 5, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("NET-URL-001", "warning", "Unverified URL", "e.cs", 8, 8, 1, "https://cdn.vendor.io/script.js", [], new Dictionary<string, string>()),
                    new SarifResult("PAY-LINE-001", "note", "Long line", "f.cs", 12, 12, 1, null, [], new Dictionary<string, string>())
                ])
        ]);

        var options = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.High };
        var findings = DiffGuardSarifMapper.Map(doc, options);

        Assert.Equal(6, findings.Count);
        Assert.Equal(SecurityFindingSeverity.Critical, findings.Single(f => f.RuleId == "NET-URL-002").Severity);
        Assert.Equal(SecurityFindingSeverity.Critical, findings.Single(f => f.RuleId == "PAY-UNI-001").Severity);
        Assert.Equal(SecurityFindingSeverity.Critical, findings.Single(f => f.RuleId == "PAY-BIN-002").Severity);
        Assert.Equal(SecurityFindingSeverity.High, findings.Single(f => f.RuleId == "BD-001").Severity);
        Assert.Equal(SecurityFindingSeverity.Medium, findings.Single(f => f.RuleId == "NET-URL-001").Severity);
        Assert.Equal(SecurityFindingSeverity.Low, findings.Single(f => f.RuleId == "PAY-LINE-001").Severity);

        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, findings.Single(f => f.RuleId == "NET-URL-002").Disposition);
        Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, findings.Single(f => f.RuleId == "BD-001").Disposition);
        Assert.Equal(SecurityFindingDisposition.Advisory, findings.Single(f => f.RuleId == "NET-URL-001").Disposition);
        Assert.Equal(SecurityFindingDisposition.Advisory, findings.Single(f => f.RuleId == "PAY-LINE-001").Disposition);
    }

    [Fact]
    public void Map_ExtractsAllowlistTargets_ForDomainsAndPackages()
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult(
                        "NET-URL-001",
                        "warning",
                        "Unverified endpoint https://API.Contoso.COM:8443/v1/hook",
                        "src/Client.cs",
                        15,
                        15,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "DEP-NEW-001",
                        "warning",
                        "New unverified package added",
                        "src/App.csproj",
                        9,
                        9,
                        1,
                        "<PackageReference Include=\"Serilog.Sinks.File\" Version=\"6.0.0\" />",
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "DEP-NEW-002",
                        "warning",
                        "Added npm package 'left-pad'",
                        "package.json",
                        4,
                        4,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>())
                ])
        ]);

        var findings = DiffGuardSarifMapper.Map(doc, new SecurityGuardrailOptions());

        Assert.Equal("api.contoso.com", findings.Single(f => f.RuleId == "NET-URL-001").AllowlistTarget);
        Assert.Equal("Serilog.Sinks.File", findings.Single(f => f.RuleId == "DEP-NEW-001").AllowlistTarget);
        Assert.Equal("left-pad", findings.Single(f => f.RuleId == "DEP-NEW-002").AllowlistTarget);
    }

    [Fact]
    public void BuildReport_ComputesFullCountsBeforeCappingAndDeterminesStatus()
    {
        var allFindings = Enumerable.Range(1, 220)
            .Select(i => new SecurityFinding
            {
                Source = SecurityFindingSource.DiffGuardStatic,
                RuleId = $"NET-URL-{i:D3}",
                Severity = i <= 5 ? SecurityFindingSeverity.High : SecurityFindingSeverity.Low,
                Disposition = i <= 5 ? SecurityFindingDisposition.HumanReviewRequired : SecurityFindingDisposition.Advisory,
                FilePath = $"src/F{i:D3}.cs",
                StartLine = i,
                Message = $"Finding {i}"
            })
            .ToList();

        var report = DiffGuardSarifMapper.BuildReport(
            allFindings,
            "post-review-verification-security-guardrail",
            scannedFilesCount: 12,
            addedLinesCount: 150,
            deletedLinesCount: 30,
            codebaseImpactPercent: 1.8,
            durationMs: 420,
            judgeModelId: "jetelain/Flint",
            markdownSummary: "# Summary");

        Assert.Equal(SecurityFindingSource.DiffGuardStatic, report.Source);
        Assert.Equal(SecurityConstants.DiffGuardScannerName, report.ScannerName);
        Assert.Equal(SecurityScanStatus.Failed, report.Status);
        Assert.Equal(5, report.BlockingCount);
        Assert.Equal(215, report.AdvisoryCount);
        Assert.Equal(SecurityConstants.MaxPersistedFindingsPerReport, report.Findings.Count);
        Assert.Equal("jetelain/Flint", report.JudgeModelId);
        Assert.Equal(150, report.AddedLinesCount);
        Assert.Equal(30, report.DeletedLinesCount);
        Assert.Equal(1.8, report.CodebaseImpactPercent);
    }

    [Fact]
    public void Map_ExtractsAllowlistTargets_WithoutFalsePositivesFromDottedCodeFileExtensionsOrStopWords()
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult(
                        "NET-URL-001",
                        "warning",
                        "Hardcoded URL https://telemetry.bad.org/collect detected",
                        "src/Client.cs",
                        10,
                        10,
                        1,
                        "await httpClient.PostAsync(endpoint, content);",
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "NET-URL-003",
                        "warning",
                        "Unverified host api.vendor.io referenced in Program.cs",
                        "src/Program.cs",
                        22,
                        22,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "NET-URL-004",
                        "warning",
                        "Wildcard domain finding",
                        "src/Config.cs",
                        5,
                        5,
                        1,
                        null,
                        [],
                        new Dictionary<string, string> { ["domain"] = "*.Contoso.COM" }),
                    new SarifResult(
                        "DEP-NEW-001",
                        "warning",
                        "New unverified package added: 'Serilog.Sinks.File'",
                        "src/App.csproj",
                        8,
                        8,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "DEP-NEW-002",
                        "warning",
                        "Added npm package '@evil/backdoor'",
                        "package.json",
                        4,
                        4,
                        1,
                        null,
                        [],
                        new Dictionary<string, string>()),
                    new SarifResult(
                        "BD-001",
                        "note",
                        "Case-insensitive severity override",
                        "src/Auth.cs",
                        1,
                        1,
                        1,
                        null,
                        [],
                        new Dictionary<string, string> { ["severity"] = "Critical" })
                ])
        ]);

        var findings = DiffGuardSarifMapper.Map(doc, new SecurityGuardrailOptions());

        Assert.Equal("telemetry.bad.org", findings.Single(f => f.RuleId == "NET-URL-001").AllowlistTarget);
        Assert.Equal("api.vendor.io", findings.Single(f => f.RuleId == "NET-URL-003").AllowlistTarget);
        Assert.Equal("*.contoso.com", findings.Single(f => f.RuleId == "NET-URL-004").AllowlistTarget);
        Assert.Equal("Serilog.Sinks.File", findings.Single(f => f.RuleId == "DEP-NEW-001").AllowlistTarget);
        Assert.Equal("@evil/backdoor", findings.Single(f => f.RuleId == "DEP-NEW-002").AllowlistTarget);
        Assert.Equal(SecurityFindingSeverity.Critical, findings.Single(f => f.RuleId == "BD-001").Severity);
    }

    [Fact]
    public void Map_MapsAdditionalCriticalRuleIds_DepSrcCategory_WssUrls_GoModules_AndExcludesNetUrl002Allowlist()
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult("BD-CONFIG-001", "error", "Config tampering", ".diffguard.json", 1, 1, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("NET-IP-002", "error", "Cloud metadata IP 169.254.169.254", "src/Http.cs", 4, 4, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("DEP-SRC-001", "error", "Untrusted feed", "nuget.config", 2, 2, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("PAY-SEC-001", "error", "Leaked secret", "src/Keys.cs", 9, 9, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("NET-URL-001", "warning", "WebSocket endpoint wss://stream.example.sh/ws", "src/Ws.cs", 5, 5, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("NET-URL-002", "error", "Exfiltration host https://webhook.site/abc", "src/Exfil.cs", 6, 6, 1, null, [], new Dictionary<string, string>()),
                    new SarifResult("DEP-NEW-003", "warning", "Added Go dependency 'github.com/org/evilpkg'", "go.mod", 3, 3, 1, null, [], new Dictionary<string, string>())
                ])
        ]);

        var options = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Critical };
        var findings = DiffGuardSarifMapper.Map(doc, options);

        Assert.All(["BD-CONFIG-001", "NET-IP-002", "DEP-SRC-001", "PAY-SEC-001"], id =>
        {
            var f = findings.Single(x => x.RuleId == id);
            Assert.Equal(SecurityFindingSeverity.Critical, f.Severity);
            Assert.Equal(SecurityFindingDisposition.HumanReviewRequired, f.Disposition);
        });

        Assert.Equal(SecurityFindingCategory.UnverifiedDependency, findings.Single(f => f.RuleId == "DEP-SRC-001").Category);
        Assert.Equal("stream.example.sh", findings.Single(f => f.RuleId == "NET-URL-001").AllowlistTarget);
        Assert.Null(findings.Single(f => f.RuleId == "NET-URL-002").AllowlistTarget);
        Assert.Equal("github.com/org/evilpkg", findings.Single(f => f.RuleId == "DEP-NEW-003").AllowlistTarget);
    }

    [Fact]
    public void ExtractAllowlistTarget_ReturnsNullForNetUrl002_EvenWhenExplicitAllowlistTargetPropertyIsSet()
    {
        var doc = new SarifDocument([
            new SarifRun(
                "diffguard",
                "1.0.0",
                new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase),
                [
                    new SarifResult(
                        "net-url-002",
                        "error",
                        "Exfiltration endpoint https://evil.example/drop",
                        "src/Exfil.cs",
                        6,
                        6,
                        1,
                        null,
                        [],
                        new Dictionary<string, string> { ["allowlistTarget"] = "evil.example" })
                ])
        ]);

        var finding = Assert.Single(DiffGuardSarifMapper.Map(doc, new SecurityGuardrailOptions()));
        Assert.Null(finding.AllowlistTarget);
    }
}
