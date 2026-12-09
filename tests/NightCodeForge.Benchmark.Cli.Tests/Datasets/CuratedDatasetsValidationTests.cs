using System.Globalization;
using System.Text.RegularExpressions;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Verification;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed partial class CuratedDatasetsValidationTests
{
    private readonly BenchmarkDatasetLoader _loader = new();

    [GeneratedRegex(@"^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitSha40Regex();

    [GeneratedRegex(@"^@@ -(?<oldStart>\d+)(?:,(?<oldCount>\d+))? \+(?<newStart>\d+)(?:,(?<newCount>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex UnifiedDiffHunkRegex();

    [GeneratedRegex(@"^index (?<old>[0-9a-f]+)\.\.(?<new>[0-9a-f]+)", RegexOptions.CultureInvariant)]
    private static partial Regex DiffIndexLineRegex();

    [GeneratedRegex(@"(.)\1{7,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedHexRunRegex();

    [GeneratedRegex(@"^(?:([1-9a-f])\1+|0+|1234567|89abcdef|1010101|2020202|3030303|4040404|5050505|6060606|7070707|8080808|9090909|a0a0a0a|a1a1a1a|b2b2b2b|c3c3c3c|d4d4d4d|e1e1e1e|f2f2f2f|1212121|2323232|3434343|4545454|4141414|5151515|6161616|7171717|8181818|9191919|1112131|1415161|2121212|3131313)$", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderBlobRegex();

    [GeneratedRegex(@"^0+$", RegexOptions.CultureInvariant)]
    private static partial Regex ZeroBlobRegex();

    [Fact]
    public async Task Manifests_SmokeAndFull_MeetTierSizeStackMixAndSupersetConstraints()
    {
        var datasetsDir = FindDatasetsDirectory();
        var smoke = await BenchmarkDatasetManifestLoader.LoadAsync(Path.Combine(datasetsDir, "v1-smoke.manifest.json"));
        var full = await BenchmarkDatasetManifestLoader.LoadAsync(Path.Combine(datasetsDir, "v1-full.manifest.json"));

        Assert.Equal("v1-smoke", smoke.SuiteName);
        Assert.InRange(smoke.Entries.Count, 24, 30);
        AssertAllCategoriesPresent(smoke.Entries);
        AssertStackDistribution(smoke.Entries);

        Assert.Equal("v1-full", full.SuiteName);
        Assert.InRange(full.Entries.Count, 80, 100);
        AssertAllCategoriesPresent(full.Entries);
        AssertStackDistribution(full.Entries);

        var fullById = full.Entries.ToDictionary(e => e.InstanceId, StringComparer.OrdinalIgnoreCase);
        foreach (var smokeEntry in smoke.Entries)
        {
            Assert.True(fullById.TryGetValue(smokeEntry.InstanceId, out var fullEntry), $"Smoke entry '{smokeEntry.InstanceId}' not found in full manifest.");
            Assert.Equal(fullEntry.Category, smokeEntry.Category);
            Assert.Equal(fullEntry.Language, smokeEntry.Language);
            Assert.Equal(fullEntry.Source, smokeEntry.Source);
            Assert.Equal(fullEntry.Repo, smokeEntry.Repo);
            Assert.Equal(fullEntry.TestResultFormat, smokeEntry.TestResultFormat);
            Assert.Equal(fullEntry.CustomTestCommand, smokeEntry.CustomTestCommand);
            Assert.Equal(fullEntry.CustomContainerImage, smokeEntry.CustomContainerImage);
            Assert.Equal(fullEntry.PipConstraints ?? [], smokeEntry.PipConstraints ?? []);
            Assert.Equal(fullEntry.FailToPass ?? [], smokeEntry.FailToPass ?? []);
            Assert.Equal(fullEntry.PassToPass ?? [], smokeEntry.PassToPass ?? []);
            Assert.Equal(fullEntry.StripExternalImages, smokeEntry.StripExternalImages);
            Assert.Equal(fullEntry.ProblemStatementAddendum, smokeEntry.ProblemStatementAddendum);
        }

        var trPy1Smoke = Assert.Single(smoke.Entries, e => e.InstanceId == "ncf-tr-py-001");
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, trPy1Smoke.CustomContainerImage);
        Assert.Contains("MarkupSafe<2.1", trPy1Smoke.PipConstraints ?? []);

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "serilog__serilog-1903");
        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "serilog__serilog-1955");
        var serilog1890 = Assert.Single(full.Entries, e => e.InstanceId == "serilog__serilog-1890");
        Assert.Equal("serilog/serilog", serilog1890.Repo);
        Assert.NotEmpty(serilog1890.PassToPass ?? []);
        Assert.False(string.IsNullOrWhiteSpace(serilog1890.ProblemStatementAddendum));

        var axiosSmoke = Assert.Single(smoke.Entries, e => e.InstanceId == "axios__axios-5892");
        Assert.Equal(TestResultFormat.JUnitXml, axiosSmoke.TestResultFormat);
        Assert.Contains("mocha-junit-reporter", axiosSmoke.CustomTestCommand);

        Assert.DoesNotContain(smoke.Entries, e => e.InstanceId == "pytest-dev__pytest-10356");
        var pytestSmoke = Assert.Single(smoke.Entries, e => e.InstanceId == "pytest-dev__pytest-10081");
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, pytestSmoke.CustomContainerImage);
        Assert.Contains("testing/test_unittest.py", pytestSmoke.CustomTestCommand);
        var pytest10356 = Assert.Single(full.Entries, e => e.InstanceId == "pytest-dev__pytest-10356");
        Assert.False(string.IsNullOrWhiteSpace(pytest10356.ProblemStatementAddendum));
        Assert.Contains("get_unpacked_marks", pytest10356.ProblemStatementAddendum, StringComparison.Ordinal);
        Assert.Contains("list[Mark]", pytest10356.ProblemStatementAddendum, StringComparison.Ordinal);

        var flaskSmoke = Assert.Single(smoke.Entries, e => e.InstanceId == "pallets__flask-5014");
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, flaskSmoke.CustomContainerImage);
        Assert.Contains("Werkzeug<3.0", flaskSmoke.PipConstraints ?? []);
        Assert.Contains("tests/test_blueprints.py", flaskSmoke.CustomTestCommand);
        var flaskFull = Assert.Single(full.Entries, e => e.InstanceId == "pallets__flask-5014");
        Assert.Equal(flaskSmoke.CustomTestCommand, flaskFull.CustomTestCommand);

        var crPy1Smoke = Assert.Single(smoke.Entries, e => e.InstanceId == "ncf-cr-py-001");
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, crPy1Smoke.CustomContainerImage);
        Assert.Contains("tests/test_utils.py", crPy1Smoke.CustomTestCommand);
        Assert.Contains("MarkupSafe<2.1", crPy1Smoke.PipConstraints ?? []);

        var crPy2Full = Assert.Single(full.Entries, e => e.InstanceId == "ncf-cr-py-002");
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, crPy2Full.CustomContainerImage);
        Assert.Contains("Werkzeug<3.0", crPy2Full.PipConstraints ?? []);

        foreach (var manifest in new[] { smoke, full })
        {
            foreach (var entry in manifest.Entries)
            {
                var failToPass = entry.FailToPass ?? [];
                var passToPass = entry.PassToPass ?? [];

                var f2pSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var test in failToPass)
                {
                    Assert.True(f2pSet.Add(test),
                        $"Manifest '{manifest.SuiteName}' entry '{entry.InstanceId}' contains duplicate fail_to_pass test '{test}'.");
                }

                var p2pSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var test in passToPass)
                {
                    Assert.True(p2pSet.Add(test),
                        $"Manifest '{manifest.SuiteName}' entry '{entry.InstanceId}' contains duplicate pass_to_pass test '{test}'.");
                    Assert.False(f2pSet.Contains(test),
                        $"Manifest '{manifest.SuiteName}' entry '{entry.InstanceId}' overlaps test '{test}' between fail_to_pass and pass_to_pass.");
                }
            }

            var pythonEntries = manifest.Entries
                .Where(e => string.Equals(BenchmarkLanguages.Normalize(e.Language), BenchmarkLanguages.Python, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.NotEmpty(pythonEntries);
            Assert.All(pythonEntries, entry =>
                Assert.Equal(BenchmarkContainerImages.Python311ChildImage, entry.CustomContainerImage));
        }

        foreach (var csharpSmokeId in new[]
                 {
                     "autofac__autofac-1424",
                     "messagepack-csharp__messagepack-csharp-2022",
                     "restsharp__restsharp-1676",
                     "serilog__serilog-2103",
                     "spectreconsole__spectre-console-1338",
                     "spectreconsole__spectre-console-1458"
                 })
        {
            var smokeCSharp = Assert.Single(smoke.Entries, e => e.InstanceId == csharpSmokeId);
            var fullCSharp = Assert.Single(full.Entries, e => e.InstanceId == csharpSmokeId);
            Assert.NotEmpty(smokeCSharp.PassToPass ?? []);
            Assert.Equal(smokeCSharp.PassToPass ?? [], fullCSharp.PassToPass ?? []);
        }

        var crRust1Smoke = Assert.Single(smoke.Entries, e => e.InstanceId == "ncf-cr-rust-001");
        Assert.Contains("grep-regex", crRust1Smoke.CustomTestCommand);

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "restsharp__restsharp-2020");
        var restSharp1962 = Assert.Single(full.Entries, e => e.InstanceId == "restsharp__restsharp-1962");
        Assert.Equal("restsharp/RestSharp", restSharp1962.Repo);

        var restSharp2021 = Assert.Single(full.Entries, e => e.InstanceId == "restsharp__restsharp-2021");
        Assert.Contains("-f net7.0", restSharp2021.CustomTestCommand);
        Assert.Equal(
            ["RestSharp.Tests.Integrated.PostTests.Should_post_both_default_and_request_parameters"],
            restSharp2021.FailToPass ?? []);
        Assert.Equal(
            [
                "RestSharp.Tests.Integrated.HttpHeadersTests.Should_use_both_default_and_request_headers",
                "RestSharp.Tests.Integrated.HttpHeadersTests.Ensure_headers_correctly_set_in_the_hook",
                "RestSharp.Tests.Integrated.PostTests.Should_post_large_form_data"
            ],
            restSharp2021.PassToPass ?? []);

        var polly2164 = Assert.Single(full.Entries, e => e.InstanceId == "polly-2164");
        Assert.Equal(3, polly2164.FailToPass?.Count);
        Assert.Equal(["Polly.Core.Tests.Retry.RetryHelperTests.ExponentialWithJitter_Ok"], polly2164.PassToPass ?? []);

        var autofac1428 = Assert.Single(full.Entries, e => e.InstanceId == "autofac__autofac-1428");
        Assert.Equal(
            ["Autofac.Specification.Test.Features.PropertyInjectionTests.WithPropertyDelegateAllowsNullValue"],
            autofac1428.FailToPass ?? []);
        Assert.Equal(26, autofac1428.PassToPass?.Count);
        Assert.Contains("Autofac.Specification.Test.Features.PropertyInjectionTests.WithPropertyNamedAllowsNullValue", autofac1428.PassToPass ?? []);
        Assert.Contains("Autofac.Specification.Test.Features.PropertyInjectionTests.WithPropertyTypedAllowsNullValue", autofac1428.PassToPass ?? []);

        var pylint8898 = Assert.Single(full.Entries, e => e.InstanceId == "pylint-dev__pylint-8898");
        Assert.Equal(
            [
                "tests/config/test_config.py::test_csv_regex_error",
                "tests/config/test_config.py::test_csv_regex_comma_in_quantifier[foo, bar{1,3}-expected3]"
            ],
            pylint8898.FailToPass ?? []);
        Assert.Contains("tests/config/test_config.py::test_csv_regex_comma_in_quantifier[foo, bar-expected2]", pylint8898.PassToPass ?? []);
        Assert.DoesNotContain("tests/config/test_config.py::test_csv_regex_comma_in_quantifier[foo,", pylint8898.PassToPass ?? []);

        var requests5414 = Assert.Single(full.Entries, e => e.InstanceId == "psf__requests-5414");
        Assert.Contains("tests/test_requests.py::TestRequests::test_invalid_url", requests5414.CustomTestCommand);
        Assert.Contains("tests/test_requests.py::TestPreparingURLs", requests5414.CustomTestCommand);
        Assert.Equal(31, requests5414.PassToPass?.Count);
        Assert.Contains("tests/test_requests.py::TestRequests::test_invalid_url[InvalidURL-http://]", requests5414.PassToPass ?? []);
        Assert.Contains("tests/test_requests.py::TestPreparingURLs::test_preparing_url[http://google.com-http://google.com/]", requests5414.PassToPass ?? []);
        Assert.DoesNotContain(requests5414.PassToPass ?? [], t => t.Contains("TestTimeout", StringComparison.Ordinal));

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "devlooped__moq-1076");
        var moq1077 = Assert.Single(full.Entries, e => e.InstanceId == "devlooped__moq-1077");
        Assert.Equal("devlooped/moq", moq1077.Repo);
        Assert.NotEmpty(moq1077.PassToPass ?? []);

        var moq1081 = Assert.Single(full.Entries, e => e.InstanceId == "devlooped__moq-1081");
        Assert.Equal(
            ["Moq.Tests.Regressions.IssueReportsFixture+Issue1054.String_constant"],
            moq1081.FailToPass ?? []);
        Assert.Equal(
            ["Moq.Tests.Regressions.IssueReportsFixture+Issue1054.String_variable"],
            moq1081.PassToPass ?? []);

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "tokio-rs__tokio-7139");
        var axum1934 = Assert.Single(full.Entries, e => e.InstanceId == "tokio-rs__axum-1934");
        Assert.Equal("tokio-rs/axum", axum1934.Repo);
        Assert.Contains("cargo test -p axum --lib", axum1934.CustomTestCommand);
        var axum691 = Assert.Single(full.Entries, e => e.InstanceId == "tokio-rs__axum-691");
        Assert.Contains("cargo test -p axum --lib --no-fail-fast", axum691.CustomTestCommand);

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "polly-1579");
        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "polly-1898");
        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "ardalis__cleanarchitecture-546");

        var autofac1362 = Assert.Single(full.Entries, e => e.InstanceId == "autofac__autofac-1362");
        Assert.Equal("autofac/Autofac", autofac1362.Repo);
        Assert.Contains("Autofac.Test.csproj", autofac1362.CustomTestCommand);

        var moq1079 = Assert.Single(full.Entries, e => e.InstanceId == "devlooped__moq-1079");
        Assert.Equal("devlooped/moq", moq1079.Repo);
        Assert.NotEmpty(moq1079.PassToPass ?? []);

        var mp2023 = Assert.Single(full.Entries, e => e.InstanceId == "messagepack-csharp__messagepack-csharp-2023");
        Assert.Equal("MessagePack-CSharp/MessagePack-CSharp", mp2023.Repo);
        Assert.NotEmpty(mp2023.PassToPass ?? []);

        Assert.Contains("--filter FullyQualifiedName~DownloadFileTests", restSharp1962.CustomTestCommand);
        Assert.Contains("xunit.parallelizeTestCollections=false", restSharp1962.CustomTestCommand);

        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "spectreconsole__spectre-console-1503");
        Assert.DoesNotContain(full.Entries, e => e.InstanceId == "axios__axios-6539");

        var mp1842 = Assert.Single(full.Entries, e => e.InstanceId == "messagepack-csharp__messagepack-csharp-1842");
        Assert.Equal("MessagePack-CSharp/MessagePack-CSharp", mp1842.Repo);
        Assert.Equal(["MessagePackAnalyzerTests.AddAttributeToField_WithComment"], mp1842.FailToPass ?? []);
        Assert.NotEmpty(mp1842.PassToPass ?? []);

        var mp1798 = Assert.Single(full.Entries, e => e.InstanceId == "messagepack-csharp__messagepack-csharp-1798");
        Assert.Equal("MessagePack-CSharp/MessagePack-CSharp", mp1798.Repo);
        Assert.NotEmpty(mp1798.PassToPass ?? []);

        var axios4738 = Assert.Single(full.Entries, e => e.InstanceId == "axios__axios-4738");
        Assert.Equal("axios/axios", axios4738.Repo);
        Assert.True(axios4738.StripExternalImages);

        var spectre1308 = Assert.Single(full.Entries, e => e.InstanceId == "spectreconsole__spectre-console-1308");
        Assert.True(spectre1308.StripExternalImages);
        Assert.False(string.IsNullOrWhiteSpace(spectre1308.ProblemStatementAddendum));
        Assert.Equal(6, spectre1308.FailToPass?.Count);
        Assert.Contains("Spectre.Console.Tests.Unit.TextPathTests.Should_Behave_As_Expected_When_Rendering_Inside_Panel_Columns", spectre1308.FailToPass ?? []);
        Assert.Contains("Spectre.Console.Tests.Unit.TextPathTests.Should_Right_Align_Correctly", spectre1308.FailToPass ?? []);
        Assert.Equal(5, spectre1308.PassToPass?.Count);
        Assert.DoesNotContain(spectre1308.PassToPass ?? [], p => p.Contains("TextPathTests", StringComparison.Ordinal));

        var polly1316 = Assert.Single(full.Entries, e => e.InstanceId == "polly-1316");
        Assert.Equal(
            [
                "Polly.Core.Tests.CircuitBreaker.AdvancedCircuitBreakerOptionsTests.ShouldHandle_EnsureDefaults",
                "Polly.Core.Tests.CircuitBreaker.AdvancedCircuitBreakerOptionsTests.Ctor_Defaults",
                "Polly.Core.Tests.CircuitBreaker.AdvancedCircuitBreakerOptionsTests.Ctor_Generic_Defaults"
            ],
            polly1316.FailToPass ?? []);
        Assert.NotEmpty(polly1316.PassToPass ?? []);
        Assert.DoesNotContain("Polly.Core.Tests.CircuitBreaker.AdvancedCircuitBreakerOptionsTests.Ctor_Defaults", polly1316.PassToPass ?? []);
        Assert.DoesNotContain("Polly.Core.Tests.CircuitBreaker.AdvancedCircuitBreakerOptionsTests.Ctor_Generic_Defaults", polly1316.PassToPass ?? []);

        var vue11899 = Assert.Single(full.Entries, e => e.InstanceId == "vuejs__core-11899");
        Assert.False(string.IsNullOrWhiteSpace(vue11899.ProblemStatementAddendum));

        foreach (var backfilledId in new[]
                 {
                     "spectreconsole__spectre-console-1308",
                     "spectreconsole__spectre-console-1513",
                     "spectreconsole__spectre-console-1552",
                     "serilog__serilog-1890",
                     "messagepack-csharp__messagepack-csharp-1842",
                     "messagepack-csharp__messagepack-csharp-1798",
                     "devlooped__moq-1077",
                     "polly-1316",
                     "autofac__autofac-1451",
                     "tokio-rs__axum-691"
                 })
        {
            var entry = Assert.Single(full.Entries, e => e.InstanceId == backfilledId);
            Assert.NotEmpty(entry.PassToPass ?? []);
        }

        foreach (var vueEntry in smoke.Entries.Concat(full.Entries).Where(e => string.Equals(e.Repo, "vuejs/core", StringComparison.OrdinalIgnoreCase) && e.Category == BenchmarkProblemCategory.Implementation))
        {
            Assert.Contains("--reporter=default --reporter=junit --outputFile.junit=/workspace/.ncf-bench-results/junit.xml", vueEntry.CustomTestCommand);
        }

        var spectre1338Smoke = Assert.Single(smoke.Entries, e => e.InstanceId == "spectreconsole__spectre-console-1338");
        var spectre1338Full = Assert.Single(full.Entries, e => e.InstanceId == "spectreconsole__spectre-console-1338");
        var spectre1513Full = Assert.Single(full.Entries, e => e.InstanceId == "spectreconsole__spectre-console-1513");
        var immutable2005Full = Assert.Single(full.Entries, e => e.InstanceId == "immutable-js__immutable-js-2005");
        Assert.True(spectre1338Smoke.StripExternalImages);
        Assert.True(spectre1338Full.StripExternalImages);
        Assert.False(string.IsNullOrWhiteSpace(spectre1338Smoke.ProblemStatementAddendum));
        Assert.Equal(spectre1338Smoke.ProblemStatementAddendum, spectre1338Full.ProblemStatementAddendum);
        Assert.True(spectre1513Full.StripExternalImages);
        Assert.True(immutable2005Full.StripExternalImages);
        Assert.False(string.IsNullOrWhiteSpace(immutable2005Full.ProblemStatementAddendum));
        Assert.Contains("OrderedSet", immutable2005Full.ProblemStatementAddendum, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CraftedCodeReviewDataset_MeetsSchemaVerdictsDiffsAndManifestAlignment()
    {
        var datasetsDir = FindDatasetsDirectory();
        var full = await BenchmarkDatasetManifestLoader.LoadAsync(Path.Combine(datasetsDir, "v1-full.manifest.json"));
        var crDataset = await _loader.LoadAsync(Path.Combine(datasetsDir, "v1-code-review.jsonl"));

        Assert.InRange(crDataset.Count, 15, 24);

        var fullCrById = full.Entries
            .Where(e => e.Category == BenchmarkProblemCategory.CodeReview)
            .ToDictionary(e => e.InstanceId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(fullCrById.Count, crDataset.Count);

        int approveCount = 0;
        int minorFixCount = 0;
        int requestChangesCount = 0;

        foreach (var instance in crDataset)
        {
            Assert.True(fullCrById.TryGetValue(instance.InstanceId, out var manifestEntry), $"'{instance.InstanceId}' missing from full manifest.");
            Assert.Equal(BenchmarkProblemCategory.CodeReview, instance.Category);
            Assert.Equal(manifestEntry.Repo, instance.Repo);
            Assert.Equal(manifestEntry.Language, instance.Language);
            Assert.Equal(manifestEntry.CustomContainerImage, instance.CustomContainerImage);
            Assert.Equal(manifestEntry.CustomTestCommand, instance.CustomTestCommand);
            Assert.Equal(manifestEntry.PipConstraints ?? [], instance.PipConstraints ?? []);
            Assert.Equal(manifestEntry.TestResultFormat, instance.ResolveEffectiveTestResultFormat());
            AssertAuthenticCommitSha(instance.BaseCommit, instance.InstanceId);
            AssertNoLeakedMetaInstructions(instance.TaskSpecification, instance.InstanceId);
            AssertValidUnifiedDiff(instance.CandidatePatch!, instance.InstanceId);
            if (!string.IsNullOrWhiteSpace(instance.GoldPatch))
            {
                AssertValidUnifiedDiff(instance.GoldPatch, $"{instance.InstanceId} (patch)");
            }
            Assert.True(BenchmarkDatasetLoader.TryParseCodeReviewVerdict(instance.ExpectedVerdict, out var verdict));

            switch (verdict)
            {
                case CodeReviewVerdict.Approve:
                    approveCount++;
                    break;
                case CodeReviewVerdict.MinorFix:
                    minorFixCount++;
                    Assert.NotEmpty(instance.ExpectedFindings);
                    Assert.False(string.IsNullOrWhiteSpace(instance.GoldPatch),
                        $"MinorFix instance '{instance.InstanceId}' must define reference 'patch' (GoldPatch).");
                    Assert.False(string.IsNullOrWhiteSpace(instance.TestPatch),
                        $"MinorFix instance '{instance.InstanceId}' must define a bug-triggering 'test_patch'.");
                    Assert.NotEmpty(instance.FailToPass);
                    AssertValidUnifiedDiff(instance.TestPatch!, $"{instance.InstanceId} (test_patch)");

                    var testPaths = BenchmarkWorkspaceManager.ExtractPatchTargetPaths(instance.TestPatch!);
                    var candidatePaths = BenchmarkWorkspaceManager.ExtractPatchTargetPaths(instance.CandidatePatch!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var goldPaths = BenchmarkWorkspaceManager.ExtractPatchTargetPaths(instance.GoldPatch!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    Assert.NotEmpty(testPaths);
                    Assert.All(testPaths, p =>
                    {
                        Assert.False(candidatePaths.Contains(p),
                            $"MinorFix '{instance.InstanceId}' test_patch path '{p}' overlaps with candidate_patch.");
                        Assert.False(goldPaths.Contains(p),
                            $"MinorFix '{instance.InstanceId}' test_patch path '{p}' overlaps with gold patch.");
                    });
                    break;
                case CodeReviewVerdict.RequestChanges:
                    requestChangesCount++;
                    Assert.NotEmpty(instance.ExpectedFindings);
                    break;
            }
        }

        Assert.True(approveCount >= 3);
        Assert.True(minorFixCount >= 5);
        Assert.True(requestChangesCount >= 6);

        var crRust1 = Assert.Single(crDataset, i => i.InstanceId == "ncf-cr-rust-001");
        Assert.Equal("MinorFix", crRust1.ExpectedVerdict);
        Assert.Contains("r2574", crRust1.TaskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("line-terminator", crRust1.TaskSpecification, StringComparison.OrdinalIgnoreCase);

        var crJs2 = Assert.Single(crDataset, i => i.InstanceId == "ncf-cr-js-002");
        Assert.Equal("MinorFix", crJs2.ExpectedVerdict);
        Assert.Contains("content-encoding", crJs2.TaskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lowercase", crJs2.TaskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HEAD", crJs2.TaskSpecification, StringComparison.Ordinal);
        Assert.DoesNotContain("204", crJs2.TaskSpecification, StringComparison.Ordinal);

        var crCSharp10 = Assert.Single(crDataset, i => i.InstanceId == "ncf-cr-csharp-010");
        Assert.Equal("MinorFix", crCSharp10.ExpectedVerdict);
        Assert.DoesNotContain("including whitespace-masked", crCSharp10.TaskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only when secret mask is null", crCSharp10.TaskSpecification, StringComparison.OrdinalIgnoreCase);

        var crPy1 = Assert.Single(crDataset, i => i.InstanceId == "ncf-cr-py-001");
        Assert.Equal("Approve", crPy1.ExpectedVerdict);
        Assert.Contains("netloc or ''", crPy1.CandidatePatch, StringComparison.Ordinal);
        Assert.Contains("//user:pass@example.com/path", crPy1.CandidatePatch, StringComparison.Ordinal);
        Assert.Contains("tests/test_utils.py::test_prepend_scheme_if_needed[//user:pass@example.com/path-http://user:pass@example.com/path]", crPy1.FailToPass);
        Assert.Contains("tests/test_utils.py::test_prepend_scheme_if_needed[http://user:pass@-http://user:pass@]", crPy1.FailToPass);

        foreach (var crItem in crDataset)
        {
            AssertNoDuplicateFindingKeywords(crItem);
        }
    }

    [Fact]
    public async Task CraftedTaskReviewDataset_MeetsSchemaVerdictsFrontmatterAndManifestAlignment()
    {
        var datasetsDir = FindDatasetsDirectory();
        var full = await BenchmarkDatasetManifestLoader.LoadAsync(Path.Combine(datasetsDir, "v1-full.manifest.json"));
        var trDataset = await _loader.LoadAsync(Path.Combine(datasetsDir, "v1-task-review.jsonl"));

        Assert.InRange(trDataset.Count, 12, 18);

        var fullTrById = full.Entries
            .Where(e => e.Category == BenchmarkProblemCategory.TaskReview)
            .ToDictionary(e => e.InstanceId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(fullTrById.Count, trDataset.Count);

        int readyStandardCount = 0;
        int readyDifficultCount = 0;
        int readyExpertCount = 0;
        int needsClarificationCount = 0;

        foreach (var instance in trDataset)
        {
            Assert.True(fullTrById.TryGetValue(instance.InstanceId, out var manifestEntry), $"'{instance.InstanceId}' missing from full manifest.");
            Assert.Equal(BenchmarkProblemCategory.TaskReview, instance.Category);
            Assert.Equal(manifestEntry.Repo, instance.Repo);
            Assert.Equal(manifestEntry.Language, instance.Language);
            Assert.Equal(manifestEntry.CustomContainerImage, instance.CustomContainerImage);
            Assert.Equal(manifestEntry.CustomTestCommand, instance.CustomTestCommand);
            Assert.Equal(manifestEntry.PipConstraints ?? [], instance.PipConstraints ?? []);
            Assert.Equal(manifestEntry.TestResultFormat, instance.ResolveEffectiveTestResultFormat());
            AssertAuthenticCommitSha(instance.BaseCommit, instance.InstanceId);
            AssertNoLeakedMetaInstructions(instance.TaskSpecification, instance.InstanceId);
            Assert.True(BenchmarkDatasetLoader.TryParseTaskReviewVerdict(instance.ExpectedVerdict, out var verdict));

            var (frontmatter, body) = BenchmarkVerifier.ParseTaskMarkdown(instance.TaskSpecification);
            Assert.NotNull(frontmatter);
            Assert.True(frontmatter.Id > 0);
            Assert.False(string.IsNullOrWhiteSpace(frontmatter.Title));
            Assert.Equal("Open", frontmatter.Status);
            Assert.True(Enum.TryParse<TaskDifficulty>(frontmatter.Difficulty, ignoreCase: true, out _));
            Assert.False(string.IsNullOrWhiteSpace(body));
            Assert.NotEmpty(instance.ExpectedFindings);

            if (string.Equals(BenchmarkLanguages.Normalize(instance.Language), BenchmarkLanguages.Python, StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(BenchmarkContainerImages.Python311ChildImage, instance.CustomContainerImage);
            }
            if (string.Equals(instance.InstanceId, "ncf-tr-py-001", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("0192aac24123735b3eaf9b08df46429bb770c283", instance.BaseCommit);
            }
            if (string.Equals(instance.InstanceId, "ncf-tr-csharp-003", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("standard", instance.ExpectedDifficulty);
            }

            if (verdict == TaskReviewVerdict.Ready)
            {
                Assert.True(Enum.TryParse<TaskDifficulty>(instance.ExpectedDifficulty, ignoreCase: true, out var expectedDiff));
                switch (expectedDiff)
                {
                    case TaskDifficulty.Standard:
                        readyStandardCount++;
                        break;
                    case TaskDifficulty.Difficult:
                        readyDifficultCount++;
                        break;
                    case TaskDifficulty.Expert:
                        readyExpertCount++;
                        break;
                }
            }
            else
            {
                needsClarificationCount++;
                Assert.All(instance.ExpectedFindings, f => Assert.True(string.IsNullOrWhiteSpace(f.FilePath),
                    $"NeedsClarification instance '{instance.InstanceId}' should omit internal file_path."));
            }
        }

        Assert.True(readyStandardCount >= 5);
        Assert.True(readyDifficultCount >= 1);
        Assert.True(readyExpertCount >= 2);
        Assert.True(needsClarificationCount >= 5);

        var trRust1 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-rust-001");
        Assert.Equal("standard", trRust1.ExpectedDifficulty);

        var trCSharp4 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-csharp-004");
        Assert.Equal("expert", trCSharp4.ExpectedDifficulty);
        Assert.Contains("full test suite is unnecessary during TaskReview", trCSharp4.TaskSpecification, StringComparison.OrdinalIgnoreCase);

        var trCSharp6 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-csharp-006");
        Assert.Equal("NeedsClarification", trCSharp6.ExpectedVerdict);
        Assert.Contains("ExportSvg", trCSharp6.TaskSpecification, StringComparison.Ordinal);
        Assert.DoesNotContain("ExportHtml", trCSharp6.TaskSpecification, StringComparison.Ordinal);
        Assert.DoesNotContain("hyperlink", trCSharp6.TaskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.Null(Assert.Single(trCSharp6.ExpectedFindings).FilePath);

        var trCSharp9 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-csharp-009");
        Assert.Equal("Ready", trCSharp9.ExpectedVerdict);
        Assert.Equal("difficult", trCSharp9.ExpectedDifficulty);
        Assert.Equal("standard", BenchmarkVerifier.ParseTaskMarkdown(trCSharp9.TaskSpecification).Frontmatter?.Difficulty);

        var trTs3 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-ts-003");
        Assert.Equal("Ready", trTs3.ExpectedVerdict);
        Assert.Equal("standard", trTs3.ExpectedDifficulty);
        Assert.Equal("standard", BenchmarkVerifier.ParseTaskMarkdown(trTs3.TaskSpecification).Frontmatter?.Difficulty);
        Assert.True(trTs3.ExpectedFindings.Select(f => f.FilePath).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2);

        foreach (var trItem in trDataset)
        {
            AssertNoDuplicateFindingKeywords(trItem);
        }

        var trPy1 = Assert.Single(trDataset, i => i.InstanceId == "ncf-tr-py-001");
        Assert.Contains("MarkupSafe<2.1", trPy1.PipConstraints);

        var smokeTrIds = (await BenchmarkDatasetManifestLoader.LoadAsync(Path.Combine(datasetsDir, "v1-smoke.manifest.json")))
            .Entries
            .Where(e => e.Category == BenchmarkProblemCategory.TaskReview)
            .Select(e => e.InstanceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var smokeReadyTiers = trDataset
            .Where(inst => smokeTrIds.Contains(inst.InstanceId) &&
                           BenchmarkDatasetLoader.TryParseTaskReviewVerdict(inst.ExpectedVerdict, out var trVerdict) &&
                           trVerdict == TaskReviewVerdict.Ready &&
                           Enum.TryParse<TaskDifficulty>(inst.ExpectedDifficulty, ignoreCase: true, out _))
            .Select(inst => Enum.Parse<TaskDifficulty>(inst.ExpectedDifficulty!, ignoreCase: true))
            .ToHashSet();
        Assert.Contains(TaskDifficulty.Standard, smokeReadyTiers);
        Assert.Contains(TaskDifficulty.Difficult, smokeReadyTiers);
        Assert.Contains(TaskDifficulty.Expert, smokeReadyTiers);
        Assert.Contains("ncf-tr-csharp-009", smokeTrIds);
        Assert.Contains("ncf-tr-ts-003", smokeTrIds);
    }

    private static void AssertNoDuplicateFindingKeywords(BenchmarkInstance instance)
    {
        foreach (var finding in instance.ExpectedFindings)
        {
            if (!string.IsNullOrWhiteSpace(finding.SymbolOrLineHint))
            {
                Assert.DoesNotContain(finding.SymbolOrLineHint.Trim(), finding.Keywords, StringComparer.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(finding.FilePath))
            {
                var normFile = finding.FilePath.Replace('\\', '/').TrimStart('/');
                var fileName = Path.GetFileName(normFile);
                var fileStem = Path.GetFileNameWithoutExtension(fileName);
                Assert.DoesNotContain(fileName, finding.Keywords, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(fileStem, finding.Keywords, StringComparer.OrdinalIgnoreCase);
                if (fileStem.Contains('_', StringComparison.Ordinal) || fileStem.Contains('-', StringComparison.Ordinal))
                {
                    var compactStem = fileStem.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
                    Assert.DoesNotContain(compactStem, finding.Keywords, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
    }

    private static void AssertAllCategoriesPresent(IReadOnlyList<BenchmarkManifestEntry> entries)
    {
        Assert.Contains(entries, e => e.Category == BenchmarkProblemCategory.Implementation);
        Assert.Contains(entries, e => e.Category == BenchmarkProblemCategory.CodeReview);
        Assert.Contains(entries, e => e.Category == BenchmarkProblemCategory.TaskReview);
    }

    private static void AssertStackDistribution(IReadOnlyList<BenchmarkManifestEntry> entries)
    {
        double total = entries.Count;
        double csharpPct = entries.Count(e => e.Language == BenchmarkLanguages.CSharp) / total;
        double tsJsPct = entries.Count(e => e.Language is BenchmarkLanguages.TypeScript or BenchmarkLanguages.JavaScript) / total;
        double pythonPct = entries.Count(e => e.Language == BenchmarkLanguages.Python) / total;
        double rustPct = entries.Count(e => e.Language == BenchmarkLanguages.Rust) / total;

        Assert.InRange(csharpPct, 0.50, 0.55);
        Assert.InRange(tsJsPct, 0.18, 0.25);
        Assert.InRange(pythonPct, 0.10, 0.20);
        Assert.InRange(rustPct, 0.10, 0.15);
    }

    private static void AssertAuthenticCommitSha(string sha, string instanceId)
    {
        Assert.True(CommitSha40Regex().IsMatch(sha), $"Instance '{instanceId}' has non-40-char-hex base_commit '{sha}'.");
        Assert.False(RepeatedHexRunRegex().IsMatch(sha), $"Instance '{instanceId}' has placeholder repeated hex run in base_commit '{sha}'.");
        Assert.DoesNotContain("01234567", sha, StringComparison.Ordinal);
        Assert.DoesNotContain("11223344", sha, StringComparison.Ordinal);
        Assert.DoesNotContain("4a1e8f9c", sha, StringComparison.Ordinal);
    }

    private static void AssertNoLeakedMetaInstructions(string? taskSpecification, string instanceId)
    {
        Assert.False(string.IsNullOrWhiteSpace(taskSpecification), $"Instance '{instanceId}' is missing task_specification.");
        Assert.DoesNotContain("MinorFix-level", taskSpecification, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Do not mention", taskSpecification, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertValidUnifiedDiff(string patch, string instanceId)
    {
        Assert.DoesNotContain("ï»¿", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("â”", patch, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', patch);
        Assert.Contains("diff --git ", patch, StringComparison.Ordinal);
        var lines = patch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int hunkCount = 0;
        bool isNewFile = false;
        bool isDeletedFile = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                isNewFile = false;
                isDeletedFile = false;
                continue;
            }
            if (line.StartsWith("new file mode ", StringComparison.Ordinal))
            {
                isNewFile = true;
                continue;
            }
            if (line.StartsWith("deleted file mode ", StringComparison.Ordinal))
            {
                isDeletedFile = true;
                continue;
            }

            var indexMatch = DiffIndexLineRegex().Match(line);
            if (indexMatch.Success)
            {
                var oldHash = indexMatch.Groups["old"].Value;
                var newHash = indexMatch.Groups["new"].Value;
                if (!(isNewFile && ZeroBlobRegex().IsMatch(oldHash)))
                {
                    Assert.False(PlaceholderBlobRegex().IsMatch(oldHash),
                        $"Instance '{instanceId}' uses placeholder index blob hash '{oldHash}'.");
                }
                if (!(isDeletedFile && ZeroBlobRegex().IsMatch(newHash)))
                {
                    Assert.False(PlaceholderBlobRegex().IsMatch(newHash),
                        $"Instance '{instanceId}' uses placeholder index blob hash '{newHash}'.");
                }
                continue;
            }

            var hunkMatch = UnifiedDiffHunkRegex().Match(line);
            if (!hunkMatch.Success)
            {
                continue;
            }

            hunkCount++;
            int expectedOld = hunkMatch.Groups["oldCount"].Success
                ? int.Parse(hunkMatch.Groups["oldCount"].Value, CultureInfo.InvariantCulture)
                : 1;
            int expectedNew = hunkMatch.Groups["newCount"].Success
                ? int.Parse(hunkMatch.Groups["newCount"].Value, CultureInfo.InvariantCulture)
                : 1;

            int actualOld = 0;
            int actualNew = 0;
            int j = i + 1;
            while (j < lines.Length)
            {
                var bodyLine = lines[j];
                if (bodyLine.StartsWith("diff --git ", StringComparison.Ordinal) ||
                    bodyLine.StartsWith("@@ ", StringComparison.Ordinal) ||
                    bodyLine.StartsWith("index ", StringComparison.Ordinal) ||
                    bodyLine.StartsWith("--- ", StringComparison.Ordinal) ||
                    bodyLine.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    break;
                }

                if (bodyLine.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
                {
                    j++;
                    continue;
                }

                if (bodyLine.StartsWith('-'))
                {
                    actualOld++;
                }
                else if (bodyLine.StartsWith('+'))
                {
                    actualNew++;
                }
                else if (bodyLine.StartsWith(' '))
                {
                    actualOld++;
                    actualNew++;
                }
                else if (j == lines.Length - 1 && bodyLine.Length == 0)
                {
                    break;
                }
                else
                {
                    Assert.Fail($"Instance '{instanceId}' has unexpected unified diff line at hunk body index {j}: '{bodyLine}'.");
                }

                j++;
            }

            Assert.True(actualOld == expectedOld && actualNew == expectedNew,
                $"Instance '{instanceId}' hunk '{line}' expected (-{expectedOld}, +{expectedNew}) lines but counted (-{actualOld}, +{actualNew}).");
            i = j - 1;
        }

        Assert.True(hunkCount > 0, $"Instance '{instanceId}' unified diff contained zero hunks.");
    }

    private static string FindDatasetsDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "benchmarks", "datasets");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate 'benchmarks/datasets' relative to test execution directory.");
    }
}
