using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class Sarif210ParserAndMapperTests
{
    [Theory]
    [InlineData("Critical", SecurityFindingSeverity.Critical)]
    [InlineData("High", SecurityFindingSeverity.High)]
    [InlineData("Important", SecurityFindingSeverity.High)]
    [InlineData("Medium", SecurityFindingSeverity.Medium)]
    [InlineData("Moderate", SecurityFindingSeverity.Medium)]
    [InlineData("Low", SecurityFindingSeverity.Low)]
    [InlineData("BestPractice", SecurityFindingSeverity.Low)]
    [InlineData("Info", SecurityFindingSeverity.Info)]
    [InlineData("Informational", SecurityFindingSeverity.Info)]
    [InlineData("ManualReview", SecurityFindingSeverity.Info)]
    public void SecuritySeverityParser_ParsesCanonicalAndDevSkimAliases(string raw, SecurityFindingSeverity expected)
    {
        Assert.True(SecuritySeverityParser.TryParse(raw, out var actual));
        Assert.Equal(expected, actual);
        Assert.Equal(expected, SecuritySeverityParser.ParseOrThrow(raw, "sastFailSeverity"));
    }

    [Fact]
    public void SecuritySeverityParser_ThrowsOnInvalidValue()
    {
        var ex = Assert.Throws<SecurityConfigurationException>(() =>
            SecuritySeverityParser.ParseOrThrow("Catastrophic", "sastFailSeverity"));
        Assert.Contains("Catastrophic", ex.Message);
        Assert.Contains("Important", ex.Message);
    }

    [Fact]
    public void Sarif210Parser_ParsesRulesSuppressionsUriDecodingAndWindowsWslPaths()
    {
        const string sarifJson = """
        {
          "version": "2.1.0",
          "runs": [
            {
              "tool": {
                "driver": {
                  "name": "DevSkim",
                  "version": "1.0.59",
                  "rules": [
                    {
                      "id": "DS126858",
                      "name": "Weak/Broken Hash Algorithm",
                      "shortDescription": { "text": "Do not use MD5" },
                      "fullDescription": { "text": "MD5 is cryptographically broken." },
                      "help": { "text": "Replace MD5 with SHA256 or SHA512." },
                      "helpUri": "https://github.com/microsoft/DevSkim/blob/main/guidance/DS126858.md",
                      "properties": { "DevSkimSeverity": "Important" }
                    },
                    {
                      "id": "DS104456",
                      "name": "Best Practice Rule",
                      "shortDescription": { "text": "Use TLS 1.2+" },
                      "defaultConfiguration": { "level": "note" },
                      "properties": { "tags": ["BestPractice"] }
                    }
                  ]
                }
              },
              "results": [
                {
                  "ruleId": "DS126858",
                  "level": "error",
                  "message": { "text": "Weak hash algorithm MD5 detected." },
                  "properties": { "DevSkimSeverity": "Important" },
                  "locations": [
                    {
                      "physicalLocation": {
                        "artifactLocation": { "uri": "file:///mnt/c/Repos/My%20App/src/CryptoHelper.cs" },
                        "region": {
                          "startLine": 14,
                          "endLine": 14,
                          "startColumn": 21,
                          "snippet": { "text": "using var md5 = MD5.Create();" }
                        }
                      }
                    }
                  ]
                },
                {
                  "ruleId": "DS126858",
                  "level": "error",
                  "message": { "text": "Suppressed inline occurrence." },
                  "suppressions": [
                    { "kind": "inSource", "status": "accepted" }
                  ],
                  "locations": [
                    {
                      "physicalLocation": {
                        "artifactLocation": { "uri": "file:///C:/Repos/My%20App/src/Suppressed.cs" },
                        "region": { "startLine": 5 }
                      }
                    }
                  ]
                },
                {
                  "ruleId": "DS104456",
                  "message": { "text": "Rejected suppression should remain active." },
                  "suppressions": [
                    { "kind": "external", "status": "rejected" }
                  ],
                  "locations": [
                    {
                      "physicalLocation": {
                        "artifactLocation": { "uri": "\\\\wsl.localhost\\Ubuntu\\home\\dev\\repo\\src\\TlsClient.cs" },
                        "contextRegion": { "snippet": { "text": "ServicePointManager.SecurityProtocol = ...;" } }
                      }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var doc = Sarif210Parser.Parse(
            sarifJson,
            [
                @"C:\Repos\My App",
                "/home/dev/repo"
            ]);

        var run = Assert.Single(doc.Runs);
        Assert.Equal("DevSkim", run.ToolName);
        Assert.Equal(2, run.Rules.Count);
        Assert.Equal(2, run.Results.Count);

        Assert.Equal("src/CryptoHelper.cs", run.Results[0].FilePath);
        Assert.Equal(14, run.Results[0].StartLine);
        Assert.Equal(21, run.Results[0].StartColumn);
        Assert.Equal("using var md5 = MD5.Create();", run.Results[0].Snippet);

        Assert.Equal("src/TlsClient.cs", run.Results[1].FilePath);
        Assert.Equal("ServicePointManager.SecurityProtocol = ...;", run.Results[1].Snippet);

        var mapped = DevSkimSarifMapper.Map(doc, SecurityFindingSeverity.High);
        Assert.Equal(2, mapped.Count);

        var blocking = mapped[0];
        Assert.Equal(SecurityFindingSource.DevSkimSast, blocking.Source);
        Assert.Equal(SecurityFindingCategory.SecurityVulnerability, blocking.Category);
        Assert.Equal("DS126858", blocking.RuleId);
        Assert.Equal("DS126858", blocking.AllowlistTarget);
        Assert.Equal(SecurityFindingSeverity.High, blocking.Severity);
        Assert.Equal(SecurityFindingDisposition.AgentLoopback, blocking.Disposition);
        Assert.Equal("Replace MD5 with SHA256 or SHA512.", blocking.Recommendation);

        var advisory = mapped[1];
        Assert.Equal("DS104456", advisory.RuleId);
        Assert.Equal(SecurityFindingSeverity.Low, advisory.Severity);
        Assert.Equal(SecurityFindingDisposition.Advisory, advisory.Disposition);
    }

    [Fact]
    public void DevSkimSarifMapper_FallsBackToSarifLevel_AndScopesToDiffFilesAndIgnoreRules()
    {
        const string sarifJson = """
        {
          "version": "2.1.0",
          "runs": [
            {
              "tool": { "driver": { "name": "DevSkim", "rules": [] } },
              "results": [
                {
                  "ruleId": "DS100001",
                  "level": "error",
                  "message": { "text": "Error level fallback" },
                  "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Changed.cs" }, "region": { "startLine": 3 } } }]
                },
                {
                  "ruleId": "DS100002",
                  "level": "warning",
                  "message": { "text": "Warning level fallback" },
                  "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Changed.cs" }, "region": { "startLine": 9 } } }]
                },
                {
                  "ruleId": "DS100003",
                  "level": "note",
                  "message": { "text": "Note level fallback" },
                  "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Changed.cs" }, "region": { "startLine": 12 } } }]
                },
                {
                  "ruleId": "DS999999",
                  "level": "error",
                  "message": { "text": "Pre-existing in untouched file" },
                  "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "src/Untouched.cs" }, "region": { "startLine": 4 } } }]
                }
              ]
            }
          ]
        }
        """;

        var doc = Sarif210Parser.Parse(sarifJson);
        var allowedDiff = new HashSet<string>(StringComparer.Ordinal) { "src/Changed.cs" };
        var mapped = DevSkimSarifMapper.Map(
            doc,
            failThreshold: SecurityFindingSeverity.High,
            ignoreRules: ["ds100003"],
            allowedDiffFiles: allowedDiff);

        Assert.Equal(2, mapped.Count);
        Assert.Equal("DS100001", mapped[0].RuleId);
        Assert.Equal(SecurityFindingSeverity.High, mapped[0].Severity);
        Assert.Equal(SecurityFindingDisposition.AgentLoopback, mapped[0].Disposition);

        Assert.Equal("DS100002", mapped[1].RuleId);
        Assert.Equal(SecurityFindingSeverity.Medium, mapped[1].Severity);
        Assert.Equal(SecurityFindingDisposition.Advisory, mapped[1].Disposition);
    }

    [Fact]
    public void Sarif210Parser_HandlesEmptyRunsCleanly_AndThrowsOnMissingOrMalformed()
    {
        var emptyRuns = Sarif210Parser.Parse("""{ "version": "2.1.0", "runs": [] }""");
        Assert.Empty(emptyRuns.Runs);

        var nullResults = Sarif210Parser.Parse("""{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "DevSkim" } }, "results": [] } ] }""");
        Assert.Single(nullResults.Runs);
        Assert.Empty(nullResults.Runs[0].Results);

        Assert.Throws<SarifParseException>(() => Sarif210Parser.Parse(""));
        Assert.Throws<SarifParseException>(() => Sarif210Parser.Parse("{ invalid json"));
        Assert.Throws<SarifParseException>(() => Sarif210Parser.Parse("[]"));
        Assert.Throws<SarifParseException>(() => Sarif210Parser.ParseFile(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sarif")));
    }

    [Theory]
    [InlineData("bin/Debug/app.dll", "**/bin/**", true)]
    [InlineData("src/MyApp/obj/Release/net10.0/Foo.cs", "**/obj/**", true)]
    [InlineData("node_modules/pkg/index.js", "**/node_modules/**", true)]
    [InlineData(".nightcodeforge/config.json", "**/.nightcodeforge/**", true)]
    [InlineData("src/MyApp/Program.cs", "**/bin/**", false)]
    [InlineData("tests/FooTests.cs", "tests/*.cs", true)]
    public void GlobPatternMatcher_MatchesExpectedPaths(string path, string glob, bool expected)
    {
        Assert.Equal(expected, GlobPatternMatcher.IsMatch(path, glob));
    }

    [Fact]
    public void Sarif210Parser_NormalizePath_ExpandsStringArrayAndListPrefixes_AndAvoidsDoubleUnescaping()
    {
        string[] arrayPrefixes = [@"C:\Repos\My App", "/home/dev/repo"];
        Assert.Equal("src/A.cs", Sarif210Parser.NormalizePath("file:///C:/Repos/My%20App/src/A.cs", arrayPrefixes));
        Assert.Equal("src/A.cs", Sarif210Parser.NormalizePath("file:///mnt/c/Repos/My%20App/src/A.cs", arrayPrefixes));

        var listPrefixes = new List<string> { @"\\wsl.localhost\Ubuntu\home\dev\repo" };
        Assert.Equal("src/B.cs", Sarif210Parser.NormalizePath("/home/dev/repo/src/B.cs", listPrefixes));

        // Literal %20 in file:// URI is %2520; LocalPath already unescapes once, so %2520 must remain %20
        Assert.Equal(
            "dir%20name/file.cs",
            Sarif210Parser.NormalizePath("file:///mnt/c/Repos/dir%2520name/file.cs", [@"C:\Repos"]));

        // Raw filesystem root prefix containing literal %20 must not be unescaped
        Assert.Equal(
            "src/C.cs",
            Sarif210Parser.NormalizePath(@"C:\Repos%20Raw\src\C.cs", [@"C:\Repos%20Raw"]));
    }

    [Fact]
    public void DevSkimSarifMapper_PrefersRulePropertiesSeverityOverHeuristicResultTags()
    {
        const string sarifJson = """
        {
          "version": "2.1.0",
          "runs": [
            {
              "tool": {
                "driver": {
                  "name": "DevSkim",
                  "rules": [
                    {
                      "id": "DS126858",
                      "shortDescription": { "text": "Weak hash" },
                      "properties": { "DevSkimSeverity": "Critical" }
                    }
                  ]
                }
              },
              "results": [
                {
                  "ruleId": "DS126858",
                  "level": "note",
                  "message": { "text": "MD5 detected" },
                  "properties": { "tags": ["Info"] },
                  "locations": [
                    { "physicalLocation": { "artifactLocation": { "uri": "src/Crypto.cs" }, "region": { "startLine": 8 } } }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var doc = Sarif210Parser.Parse(sarifJson);
        var mapped = DevSkimSarifMapper.Map(doc, SecurityFindingSeverity.High);

        var finding = Assert.Single(mapped);
        Assert.Equal(SecurityFindingSeverity.Critical, finding.Severity);
        Assert.Equal(SecurityFindingDisposition.AgentLoopback, finding.Disposition);
    }

    [Fact]
    public void GlobPatternMatcher_HandlesPathologicalRepeatedDoubleStarsLinearly()
    {
        var deepNonMatchingPath = string.Join('/', Enumerable.Repeat("segment", 60)) + "/bar.cs";
        const string pathologicalPattern = "**/**/**/**/**/**/**/**/foo.cs";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var matched = GlobPatternMatcher.IsMatch(deepNonMatchingPath, pathologicalPattern);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected linear-time match, took {sw.Elapsed}.");
        Assert.True(GlobPatternMatcher.IsMatch("a/b/c/foo.cs", pathologicalPattern));
    }
}
