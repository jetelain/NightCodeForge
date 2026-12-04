using System.Text.Json;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Commands;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed class BenchmarkDatasetImporterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BenchmarkDatasetLoader _loader = new();

    public BenchmarkDatasetImporterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-bench-imp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SweSharpBenchImporter_NormalizesCSharpExportAndRoundTripsJsonl()
    {
        var manifestPath = Path.Combine(_tempDir, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "csharp-test",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "Humanizr__Humanizer-1234",
              "source": "swe-sharp-bench",
              "category": "Implementation",
              "language": "csharp",
              "custom_container_image": "mcr.microsoft.com/dotnet/sdk:9.0",
              "custom_test_command": "dotnet test --logger trx"
            }
          ]
        }
        """);

        var inputPath = Path.Combine(_tempDir, "swe_sharp.jsonl");
        await File.WriteAllTextAsync(inputPath, string.Join(Environment.NewLine,
        [
            """{"instance_id":"Other__Repo-1","repo":"other/repo","base_commit":"0000","problem_statement":"Skip me"}""",
            """{"instance_id":"Humanizr__Humanizer-1234","repo":"Humanizr/Humanizer","base_commit":"1111aaaa","problem_statement":"Fix ordinalize negative","hints_text":"Check Ordinalizer","patch":"diff --git a/A.cs b/A.cs\n","test_patch":"diff --git a/T.cs b/T.cs\n","FAIL_TO_PASS":"[\"OrdinalizeNegative\"]","PASS_TO_PASS":"[\"OrdinalizePositive\"]"}"""
        ]));

        var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(manifestPath);
        var importer = new SweSharpBenchImporter();

        var imported = await importer.ImportAsync(inputPath, manifest);

        var single = Assert.Single(imported);
        Assert.Equal("Humanizr__Humanizer-1234", single.InstanceId);
        Assert.Equal(BenchmarkProblemCategory.Implementation, single.Category);
        Assert.Equal(BenchmarkLanguages.CSharp, single.Language);
        Assert.Equal("Humanizr/Humanizer", single.Repo);
        Assert.Equal("1111aaaa", single.BaseCommit);
        Assert.Equal("Fix ordinalize negative", single.ProblemStatement);
        Assert.Equal("Check Ordinalizer", single.HintsText);
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:9.0", single.CustomContainerImage);
        Assert.Equal("dotnet test --logger trx", single.CustomTestCommand);
        Assert.Equal(TestResultFormat.Trx, single.TestResultFormat);
        Assert.Equal(["OrdinalizeNegative"], single.FailToPass);
        Assert.Equal(["OrdinalizePositive"], single.PassToPass);

        var outPath = Path.Combine(_tempDir, "out", "csharp.jsonl");
        await BenchmarkDatasetJsonlWriter.WriteAsync(outPath, imported);

        var reloaded = await _loader.LoadAsync(outPath);
        var reloadedSingle = Assert.Single(reloaded);
        Assert.Equal(single.InstanceId, reloadedSingle.InstanceId);
        Assert.Equal(single.Category, reloadedSingle.Category);
        Assert.Equal(single.Language, reloadedSingle.Language);
        Assert.Equal(single.BaseCommit, reloadedSingle.BaseCommit);
        Assert.Equal(single.GoldPatch, reloadedSingle.GoldPatch);
        Assert.Equal(single.TestPatch, reloadedSingle.TestPatch);
        Assert.Equal(single.FailToPass, reloadedSingle.FailToPass);
        Assert.Equal(single.PassToPass, reloadedSingle.PassToPass);
        Assert.Equal(TestResultFormat.Trx, reloadedSingle.TestResultFormat);
    }

    [Fact]
    public async Task SweBenchMultilingualImporter_NormalizesTsJsAndRustWithManifestOverrides()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "multi",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "colinhacks__zod-3142",
                    Source = BenchmarkDatasetConstants.SourceSweBenchMultilingual,
                    Language = BenchmarkLanguages.TypeScript,
                    CustomTestCommand = "npx vitest run --reporter=junit",
                    TestResultFormat = TestResultFormat.JUnitXml
                },
                new BenchmarkManifestEntry
                {
                    InstanceId = "markedjs__marked-3105",
                    Source = BenchmarkDatasetConstants.SourceSweBenchMultilingual,
                    Language = BenchmarkLanguages.JavaScript,
                    CustomTestCommand = "npm test",
                    TestResultFormat = TestResultFormat.ExitCode
                },
                new BenchmarkManifestEntry
                {
                    InstanceId = "BurntSushi__ripgrep-2576",
                    Source = BenchmarkDatasetConstants.SourceSweBenchMultilingual,
                    Language = BenchmarkLanguages.Rust,
                    CustomTestCommand = "cargo test --no-fail-fast",
                    TestResultFormat = TestResultFormat.CargoTest
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "multilingual.json");
        await File.WriteAllTextAsync(inputPath, """
        [
          {
            "instance_id": "colinhacks__zod-3142",
            "repo": "colinhacks/zod",
            "base_commit": "aaaa1111",
            "problem_statement": "Reject NaN in finite()",
            "patch": "diff ts",
            "test_patch": "test ts",
            "FAIL_TO_PASS": ["finite rejects NaN"],
            "PASS_TO_PASS": ["finite accepts 42"]
          },
          {
            "instance_id": "markedjs__marked-3105",
            "repo": "markedjs/marked",
            "base_commit": "bbbb2222",
            "problem_statement": "Sanitize href",
            "patch": "diff js",
            "fail_to_pass": ["sanitizes link"]
          },
          {
            "instance_id": "BurntSushi__ripgrep-2576",
            "repo": "BurntSushi/ripgrep",
            "base_commit": "cccc3333",
            "problem_statement": "Ignore empty globs",
            "patch": "diff rs",
            "fail_to_pass": ["tests::empty_glob"]
          }
        ]
        """);

        var importer = new SweBenchMultilingualImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        Assert.Equal(3, imported.Count);
        Assert.Equal(BenchmarkLanguages.TypeScript, imported[0].Language);
        Assert.Equal(TestResultFormat.JUnitXml, imported[0].TestResultFormat);
        Assert.Equal("npx vitest run --reporter=junit", imported[0].CustomTestCommand);

        Assert.Equal(BenchmarkLanguages.JavaScript, imported[1].Language);
        Assert.Equal(TestResultFormat.ExitCode, imported[1].TestResultFormat);
        Assert.Equal("npm test", imported[1].CustomTestCommand);

        Assert.Equal(BenchmarkLanguages.Rust, imported[2].Language);
        Assert.Equal(TestResultFormat.CargoTest, imported[2].TestResultFormat);
        Assert.Equal("cargo test --no-fail-fast", imported[2].CustomTestCommand);
    }

    [Fact]
    public async Task MultiSweBenchImporter_NormalizesNestedMultiSweBenchSchema()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "multiswe",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "BurntSushi__ripgrep-2576",
                    Language = BenchmarkLanguages.Rust
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "multiswe.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"BurntSushi__ripgrep-2576","org":"BurntSushi","repo":"ripgrep","base":{"sha":"deadbeef1234"},"resolved_issues":[{"title":"Empty glob crash","body":"Trim empty override globs."}],"fix_patch":"diff --git a/src/lib.rs b/src/lib.rs\n","test_patch":"diff test","f2p_tests":{"overrides::empty_glob":{"status":"FAIL"}},"p2p_tests":{"overrides::basic":{"status":"PASS"}}}
        """);

        var importer = new MultiSweBenchImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        var single = Assert.Single(imported);
        Assert.Equal("BurntSushi/ripgrep", single.Repo);
        Assert.Equal("deadbeef1234", single.BaseCommit);
        Assert.Equal("Empty glob crash\n\nTrim empty override globs.", single.ProblemStatement);
        Assert.Equal("diff --git a/src/lib.rs b/src/lib.rs\n", single.GoldPatch);
        Assert.Equal(["overrides::empty_glob"], single.FailToPass);
        Assert.Equal(["overrides::basic"], single.PassToPass);
        Assert.Equal(TestResultFormat.CargoTest, single.TestResultFormat);
    }

    [Fact]
    public async Task SweBenchVerifiedImporter_AppliesDefaultPythonJUnitMetadata()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "py-suite",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "psf__requests-2674",
                    Source = BenchmarkDatasetConstants.SourceSweBenchVerified,
                    Language = BenchmarkLanguages.Python
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "py.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"psf__requests-2674","repo":"psf/requests","base_commit":"abc123def","problem_statement":"Wrap urllib3 exceptions","patch":"diff py","test_patch":"test py","FAIL_TO_PASS":["tests/test_requests.py::test_timeout"],"PASS_TO_PASS":["tests/test_requests.py::test_get"]}
        """);

        var importer = new SweBenchVerifiedImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        var single = Assert.Single(imported);
        Assert.Equal(BenchmarkLanguages.Python, single.Language);
        Assert.Equal(TestResultFormat.JUnitXml, single.TestResultFormat);
        Assert.Equal(BenchmarkDatasetConstants.DefaultPythonJUnitTestCommand, single.CustomTestCommand);
    }

    [Fact]
    public async Task Importers_FailFastOnMissingInstanceIdsOrEmptyBaseCommit()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "fail-fast",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "missing__id-999",
                    Language = BenchmarkLanguages.Python
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "input.jsonl");
        await File.WriteAllTextAsync(inputPath, """{"instance_id":"other__id-1","repo":"o/r","base_commit":"abc","problem_statement":"stmt"}""");

        var importer = new SweBenchVerifiedImporter();
        var missingEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => importer.ImportAsync(inputPath, manifest));
        Assert.Contains("missing__id-999", missingEx.Message);

        var emptyCommitManifest = new BenchmarkDatasetManifest
        {
            SuiteName = "empty-commit",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "bad__commit-1",
                    Language = BenchmarkLanguages.Python
                }
            ]
        };
        await File.WriteAllTextAsync(inputPath, """{"instance_id":"bad__commit-1","repo":"o/r","base_commit":"   ","problem_statement":"stmt"}""");

        var commitEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => importer.ImportAsync(inputPath, emptyCommitManifest));
        Assert.Contains("base_commit", commitEx.Message);
    }

    [Fact]
    public async Task ManifestLoader_FailFastOnUnsupportedLanguageOrDuplicateInstanceId()
    {
        var unsupportedLangPath = Path.Combine(_tempDir, "bad-lang.manifest.json");
        await File.WriteAllTextAsync(unsupportedLangPath, """
        {
          "suite_name": "bad-lang",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "x-1", "language": "cobol" }
          ]
        }
        """);

        var langEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => BenchmarkDatasetManifestLoader.LoadAsync(unsupportedLangPath));
        Assert.Contains("Unsupported language", langEx.Message);

        var dupIdPath = Path.Combine(_tempDir, "dup-id.manifest.json");
        await File.WriteAllTextAsync(dupIdPath, """
        {
          "suite_name": "dup",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "x-1", "language": "csharp" },
            { "instance_id": "X-1", "language": "csharp" }
          ]
        }
        """);

        var dupEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => BenchmarkDatasetManifestLoader.LoadAsync(dupIdPath));
        Assert.Contains("Duplicate instance_id", dupEx.Message);
    }

    [Fact]
    public void ImporterRegistry_ResolvesRegisteredSourcesAndThrowsForUnknown()
    {
        var registry = new BenchmarkDatasetImporterRegistry(
        [
            new SweSharpBenchImporter(),
            new SweBenchMultilingualImporter(),
            new MultiSweBenchImporter(),
            new SweBenchVerifiedImporter()
        ]);

        Assert.IsType<SweSharpBenchImporter>(registry.GetImporter(BenchmarkDatasetSource.SweSharpBench));
        Assert.IsType<SweBenchMultilingualImporter>(registry.GetImporter(BenchmarkDatasetSource.SweBenchMultilingual));
        Assert.IsType<MultiSweBenchImporter>(registry.GetImporter(BenchmarkDatasetSource.MultiSweBench));
        Assert.IsType<SweBenchVerifiedImporter>(registry.GetImporter(BenchmarkDatasetSource.SweBenchVerified));

        Assert.Throws<BenchmarkDatasetException>(() => registry.GetImporter((BenchmarkDatasetSource)999));
    }

    [Fact]
    public async Task DatasetImportCommand_ExecuteAsync_ImportsManifestSubsetAndLogsSummary()
    {
        var manifestPath = Path.Combine(_tempDir, "cmd-manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "cmd-import",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "Humanizr__Humanizer-1234", "source": "swe-sharp-bench", "language": "csharp" }
          ]
        }
        """);

        var inputPath = Path.Combine(_tempDir, "cmd-raw.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"Humanizr__Humanizer-1234","repo":"Humanizr/Humanizer","base_commit":"abc123","problem_statement":"Fix bug","patch":"diff"}
        """);

        var outPath = Path.Combine(_tempDir, "cmd-out.jsonl");
        var registry = new BenchmarkDatasetImporterRegistry([new SweSharpBenchImporter()]);
        var command = new DatasetImportCommand(registry);
        var lines = new List<string>();

        var exitCode = await command.ExecuteAsync(
            new DatasetImportCommandOptions
            {
                Source = BenchmarkDatasetSource.SweSharpBench,
                InputPath = inputPath,
                ManifestPath = manifestPath,
                OutputPath = outPath
            },
            lines.Add);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.True(File.Exists(outPath));
        Assert.Contains(lines, l => l.Contains("Imported 1 instance(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ManifestLoader_NormalizesSourceVariants_AndFailsFastOnInvalidSourceCompatibilityOrMixedSources()
    {
        var normalizedPath = Path.Combine(_tempDir, "norm.manifest.json");
        await File.WriteAllTextAsync(normalizedPath, """
        {
          "suite_name": "norm",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "impl-1", "source": "swe_sharp_bench", "category": "Implementation", "language": "csharp" },
            { "instance_id": "cr-1", "source": "crafted_code_review", "category": "CodeReview", "language": "csharp" }
          ]
        }
        """);

        var loaded = await BenchmarkDatasetManifestLoader.LoadAsync(normalizedPath);
        Assert.Equal(BenchmarkDatasetConstants.SourceSweSharpBench, loaded.Entries[0].Source);
        Assert.Equal(BenchmarkDatasetConstants.SourceCraftedCodeReview, loaded.Entries[1].Source);

        var badSourcePath = Path.Combine(_tempDir, "bad-source.manifest.json");
        await File.WriteAllTextAsync(badSourcePath, """
        {
          "suite_name": "bad-src",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "impl-1", "source": "swe-sharp-bnech", "language": "csharp" }
          ]
        }
        """);
        var badEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => BenchmarkDatasetManifestLoader.LoadAsync(badSourcePath));
        Assert.Contains("Unsupported manifest source", badEx.Message);

        var incompatiblePath = Path.Combine(_tempDir, "incompatible.manifest.json");
        await File.WriteAllTextAsync(incompatiblePath, """
        {
          "suite_name": "incompat",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "impl-1", "source": "crafted-code-review", "category": "Implementation", "language": "csharp" }
          ]
        }
        """);
        var incompatEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => BenchmarkDatasetManifestLoader.LoadAsync(incompatiblePath));
        Assert.Contains("incompatible source", incompatEx.Message);

        var mixedImplPath = Path.Combine(_tempDir, "mixed-impl.manifest.json");
        await File.WriteAllTextAsync(mixedImplPath, """
        {
          "suite_name": "mixed",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "impl-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp" },
            { "instance_id": "impl-2", "category": "Implementation", "language": "csharp" }
          ]
        }
        """);
        var mixedEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => BenchmarkDatasetManifestLoader.LoadAsync(mixedImplPath));
        Assert.Contains("mixes explicit and omitted", mixedEx.Message);
    }

    [Fact]
    public async Task ExternalImporter_SelectsImplementationEntriesWhenReviewEntriesHaveExplicitSources_AndValidatesManifest()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "mixed-categories",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "ncf-cr-csharp-001",
                    Source = BenchmarkDatasetConstants.SourceCraftedCodeReview,
                    Category = BenchmarkProblemCategory.CodeReview,
                    Language = BenchmarkLanguages.CSharp
                },
                new BenchmarkManifestEntry
                {
                    InstanceId = "serilog__serilog-2083",
                    Category = BenchmarkProblemCategory.Implementation,
                    Language = BenchmarkLanguages.CSharp
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "sharp.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"serilog__serilog-2083","repo":"serilog/serilog","base_commit":"fdf4a4872b4effd02dcd7d788e45b6b8ffdfa2fc","problem_statement":"Fix logger issue","patch":"","gold_patch":" context\n-old\n+new\n","test_patch":" test_ctx\n+t\n","fail_to_pass":[],"f2p_tests":{"MyTest":{"status":"FAIL"}}}
        """);

        var importer = new SweSharpBenchImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        var item = Assert.Single(imported);
        Assert.Equal("serilog__serilog-2083", item.InstanceId);
        Assert.Equal(" context\n-old\n+new\n", item.GoldPatch);
        Assert.Equal(" test_ctx\n+t\n", item.TestPatch);
        Assert.Equal(["MyTest"], item.FailToPass);

        var dupManifest = manifest with
        {
            Entries =
            [
                new BenchmarkManifestEntry { InstanceId = "dup-1", Language = BenchmarkLanguages.CSharp },
                new BenchmarkManifestEntry { InstanceId = "DUP-1", Language = BenchmarkLanguages.CSharp }
            ]
        };
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() => importer.ImportAsync(inputPath, dupManifest));

        var badFmtManifest = manifest with
        {
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "serilog__serilog-2083",
                    Language = BenchmarkLanguages.CSharp,
                    TestResultFormat = (TestResultFormat)999
                }
            ]
        };
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() => importer.ImportAsync(inputPath, badFmtManifest));
    }

    [Fact]
    public async Task MultiSweBenchImporter_HandlesEmptyTitlesMultipleIssuesSlashesAndSynthesizedIds()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "multiswe-edge",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry { InstanceId = "orgA__repoA-42", Language = BenchmarkLanguages.Rust },
                new BenchmarkManifestEntry { InstanceId = "orgB__repoB-99", Language = BenchmarkLanguages.TypeScript }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "multiswe-edge.jsonl");
        await File.WriteAllTextAsync(inputPath, string.Join(Environment.NewLine,
        [
            """{"org":"/orgA/","repo":"/repoA/","number":42,"base":{"sha":"aaaa1111"},"resolved_issues":[{"title":"","body":"First body"},{"title":"Second title","body":"Second body"}],"patch":"","fix_patch":" diff_ctx\n+fix\n"}""",
            """{"org":"orgB","repo":"repoB","number":"99","base":{"sha":"bbbb2222"},"resolved_issues":[{"title":"Only title","body":""}],"fix_patch":" diff_ts\n+fix\n"}"""
        ]));

        var importer = new MultiSweBenchImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        Assert.Equal(2, imported.Count);
        Assert.Equal("orgA/repoA", imported[0].Repo);
        Assert.Equal("First body\n\n---\n\nSecond title\n\nSecond body", imported[0].ProblemStatement);
        Assert.Equal(" diff_ctx\n+fix\n", imported[0].GoldPatch);

        Assert.Equal("orgB/repoB", imported[1].Repo);
        Assert.Equal("Only title", imported[1].ProblemStatement);
    }

    [Fact]
    public async Task BenchmarkDatasetJsonlWriter_ValidatesEntriesAndWritesAtomically()
    {
        var outPath = Path.Combine(_tempDir, "atomic.jsonl");
        await File.WriteAllTextAsync(outPath, "ORIGINAL_CONTENT");

        var valid = new BenchmarkInstance
        {
            InstanceId = "id-1",
            Category = BenchmarkProblemCategory.Implementation,
            Language = BenchmarkLanguages.CSharp,
            Repo = "o/r",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            BenchmarkDatasetJsonlWriter.WriteAsync(outPath, [valid, null!]));
        Assert.Equal("ORIGINAL_CONTENT", await File.ReadAllTextAsync(outPath));

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            BenchmarkDatasetJsonlWriter.WriteAsync(outPath, [valid, valid with { InstanceId = "ID-1" }]));
        Assert.Equal("ORIGINAL_CONTENT", await File.ReadAllTextAsync(outPath));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BenchmarkDatasetJsonlWriter.WriteAsync(outPath, [valid], cts.Token));
        Assert.Equal("ORIGINAL_CONTENT", await File.ReadAllTextAsync(outPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        await BenchmarkDatasetJsonlWriter.WriteAsync(outPath, [valid]);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        var reloaded = await _loader.LoadAsync(outPath);
        Assert.Single(reloaded);
    }

    [Fact]
    public async Task SweSharpBenchImporter_ParsesPythonSingleQuotedTestListsAndRejectsMalformed()
    {
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "sharp-pylist",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "serilog__serilog-2083",
                    Category = BenchmarkProblemCategory.Implementation,
                    Language = BenchmarkLanguages.CSharp
                }
            ]
        };

        var inputPath = Path.Combine(_tempDir, "sharp-pylist.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"serilog__serilog-2083","repo":"serilog/serilog","base_commit":"fdf4a4872b4effd02dcd7d788e45b6b8ffdfa2fc","problem_statement":"Fix logger","patch":"diff","FAIL_TO_PASS":"['Serilog.Tests.A(\"x\")', 'Serilog.Tests.B(\\'y\\')', \"Test('z')\",]","PASS_TO_PASS":"[]"}
        """);

        var importer = new SweSharpBenchImporter();
        var imported = await importer.ImportAsync(inputPath, manifest);

        var item = Assert.Single(imported);
        Assert.Equal(
            ["""Serilog.Tests.A("x")""", """Serilog.Tests.B('y')""", """Test('z')"""],
            item.FailToPass);
        Assert.Empty(item.PassToPass);

        foreach (var badList in new[] { "['unterminated", "[123]", "['a' 'b']", "['bad\\u12']" })
        {
            var badPath = Path.Combine(_tempDir, $"bad-{Guid.NewGuid():N}.jsonl");
            var escapedBad = System.Text.Json.JsonSerializer.Serialize(badList);
            await File.WriteAllTextAsync(badPath,
                "{\"instance_id\":\"serilog__serilog-2083\",\"repo\":\"serilog/serilog\",\"base_commit\":\"fdf\",\"problem_statement\":\"Fix\",\"patch\":\"diff\",\"FAIL_TO_PASS\":" + escapedBad + "}");

            await Assert.ThrowsAsync<BenchmarkDatasetException>(() => importer.ImportAsync(badPath, manifest));
        }
    }

    [Fact]
    public void ImporterRegistry_RejectsNullElementsAndDuplicateSources()
    {
        Assert.Throws<ArgumentException>(() =>
            new BenchmarkDatasetImporterRegistry([new SweSharpBenchImporter(), null!]));

        Assert.Throws<BenchmarkDatasetException>(() =>
            new BenchmarkDatasetImporterRegistry([new SweSharpBenchImporter(), new SweSharpBenchImporter()]));
    }

    [Fact]
    public async Task SweSharpBenchImporter_AppliesManifestFailToPassAndPassToPassOverrides()
    {
        var manifestPath = Path.Combine(_tempDir, "override-manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "override-test",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "serilog__serilog-1903",
              "source": "swe-sharp-bench",
              "category": "Implementation",
              "language": "csharp",
              "fail_to_pass": [ "SelfLogTests.TestA", "SelfLogTests.TestB" ],
              "pass_to_pass": [ "GettablePropertyFinderTests.RenamedTest" ]
            }
          ]
        }
        """);

        var inputPath = Path.Combine(_tempDir, "raw-override.jsonl");
        await File.WriteAllTextAsync(inputPath, """
        {"instance_id":"serilog__serilog-1903","repo":"serilog/serilog","base_commit":"33de1c86","problem_statement":"Fix","patch":"diff","fail_to_pass":["SelfLogTests.TestA","GettablePropertyFinderTests.RenamedTest","SelfLogTests.TestB"],"pass_to_pass":[]}
        """);

        var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(manifestPath);
        var importer = new SweSharpBenchImporter();

        var imported = await importer.ImportAsync(inputPath, manifest);

        var single = Assert.Single(imported);
        Assert.Equal(["SelfLogTests.TestA", "SelfLogTests.TestB"], single.FailToPass);
        Assert.Equal(["GettablePropertyFinderTests.RenamedTest"], single.PassToPass);
    }

    [Fact]
    public async Task SweBenchVerifiedImporter_AppliesManifestPipConstraintsOverrideAndPreservesRawWhenOmitted()
    {
        var manifestPath = Path.Combine(_tempDir, "pip-constraints-manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "pip-test",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "pallets__flask-5014",
              "source": "swebench-verified",
              "category": "Implementation",
              "language": "python",
              "pip_constraints": [ "Werkzeug<3.0" ]
            },
            {
              "instance_id": "psf__requests-5414",
              "source": "swebench-verified",
              "category": "Implementation",
              "language": "python"
            }
          ]
        }
        """);

        var inputPath = Path.Combine(_tempDir, "raw-pip.jsonl");
        await File.WriteAllLinesAsync(inputPath,
        [
            """{"instance_id":"pallets__flask-5014","repo":"pallets/flask","base_commit":"abc123","problem_statement":"Fix","patch":"diff","pip_constraints":["Werkzeug<2.0"]}""",
            """{"instance_id":"psf__requests-5414","repo":"psf/requests","base_commit":"def456","problem_statement":"Fix","patch":"diff","pip_constraints":["MarkupSafe<2.1","Werkzeug<2.1"]}"""
        ]);

        var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(manifestPath);
        var importer = new SweBenchVerifiedImporter();

        var imported = await importer.ImportAsync(inputPath, manifest);

        Assert.Equal(2, imported.Count);
        var flask = Assert.Single(imported, i => i.InstanceId == "pallets__flask-5014");
        Assert.Equal(["Werkzeug<3.0"], flask.PipConstraints);

        var requests = Assert.Single(imported, i => i.InstanceId == "psf__requests-5414");
        Assert.Equal(["MarkupSafe<2.1", "Werkzeug<2.1"], requests.PipConstraints);
    }

    [Fact]
    public async Task Importers_CollapseVerbatimDuplicateProblemStatements_WhilePreservingNonIdenticalTitleAndBody()
    {
        var baseManifest = new BenchmarkDatasetManifest
        {
            SuiteName = "dup-test",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry { InstanceId = "dup-lf", Source = BenchmarkDatasetConstants.SourceSweSharpBench, Language = BenchmarkLanguages.CSharp },
                new BenchmarkManifestEntry { InstanceId = "dup-crlf", Source = BenchmarkDatasetConstants.SourceSweSharpBench, Language = BenchmarkLanguages.CSharp },
                new BenchmarkManifestEntry { InstanceId = "title-body", Source = BenchmarkDatasetConstants.SourceSweSharpBench, Language = BenchmarkLanguages.CSharp }
            ]
        };

        var dupBody = "Issue title\n\nDetailed description of the bug.";
        var sharpInput = Path.Combine(_tempDir, "dup-sharp.jsonl");
        await File.WriteAllLinesAsync(sharpInput,
        [
            JsonSerializer.Serialize(new { instance_id = "dup-lf", repo = "o/r", base_commit = "abc", problem_statement = $"{dupBody}\n\n{dupBody}", patch = "diff" }),
            JsonSerializer.Serialize(new { instance_id = "dup-crlf", repo = "o/r", base_commit = "abc", problem_statement = $"Line1\r\nLine2\r\n\r\nLine1\r\nLine2", patch = "diff" }),
            JsonSerializer.Serialize(new { instance_id = "title-body", repo = "o/r", base_commit = "abc", problem_statement = "Fix bug in Foo\nFix bug in Foo\nAdditional context and repro steps.", patch = "diff" })
        ]);

        var sharpImported = await new SweSharpBenchImporter().ImportAsync(sharpInput, baseManifest);
        Assert.Equal(dupBody, Assert.Single(sharpImported, i => i.InstanceId == "dup-lf").ProblemStatement);
        Assert.Equal("Line1\nLine2", Assert.Single(sharpImported, i => i.InstanceId == "dup-crlf").ProblemStatement);
        Assert.Equal("Fix bug in Foo\nFix bug in Foo\nAdditional context and repro steps.", Assert.Single(sharpImported, i => i.InstanceId == "title-body").ProblemStatement);

        var multiManifest = new BenchmarkDatasetManifest
        {
            SuiteName = "dup-multi",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry { InstanceId = "multi-direct", Language = BenchmarkLanguages.Rust },
                new BenchmarkManifestEntry { InstanceId = "multi-issues", Language = BenchmarkLanguages.Rust }
            ]
        };

        var multiInput = Path.Combine(_tempDir, "dup-multi.jsonl");
        await File.WriteAllLinesAsync(multiInput,
        [
            JsonSerializer.Serialize(new { instance_id = "multi-direct", org = "org", repo = "repo", @base = new { sha = "1234" }, problem_statement = "Rust bug\r\n\r\nRust bug", fix_patch = "diff" }),
            JsonSerializer.Serialize(new
            {
                instance_id = "multi-issues",
                org = "org",
                repo = "repo",
                @base = new { sha = "5678" },
                resolved_issues = new[] { new { title = "Exact title", body = "Exact title" } },
                fix_patch = "diff"
            })
        ]);

        var multiImported = await new MultiSweBenchImporter().ImportAsync(multiInput, multiManifest);
        Assert.Equal("Rust bug", Assert.Single(multiImported, i => i.InstanceId == "multi-direct").ProblemStatement);
        Assert.Equal("Exact title", Assert.Single(multiImported, i => i.InstanceId == "multi-issues").ProblemStatement);
    }

    [Fact]
    public async Task ManifestStripExternalImagesAndAddendum_SanitizeOnImportAndApplyIdempotently()
    {
        var manifestPath = Path.Combine(_tempDir, "sanitize.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "suite_name": "sanitize-test",
              "version": "1.0.0",
              "entries": [
                {
                  "instance_id": "img-with-heading",
                  "source": "swe-sharp-bench",
                  "language": "csharp",
                  "strip_external_images": true
                },
                {
                  "instance_id": "img-with-addendum",
                  "source": "swe-sharp-bench",
                  "language": "typescript",
                  "strip_external_images": true,
                  "problem_statement_addendum": "Inline reproduction:\n- OrderedSet(['a']).hashCode()"
                }
              ]
            }
            """);

        var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(manifestPath);
        var inputPath = Path.Combine(_tempDir, "sanitize-input.jsonl");
        await File.WriteAllLinesAsync(inputPath,
        [
            JsonSerializer.Serialize(new
            {
                instance_id = "img-with-heading",
                repo = "spectreconsole/spectre.console",
                base_commit = "abc",
                problem_statement = "Panel sizing bug\n\n```csharp\nnew Panel(\"hi\");\n```\n\n**Screenshots**\n\n![image](https://github.com/org/repo/assets/1/2.png)\n",
                patch = "diff"
            }),
            JsonSerializer.Serialize(new
            {
                instance_id = "img-with-addendum",
                repo = "immutable-js/immutable-js",
                base_commit = "def",
                problem_statement = "Hash bug\n\n### How to reproduce\n\n![shot](https://user-images.githubusercontent.com/1/2.png)\n",
                patch = "diff"
            })
        ]);

        var imported = await new SweSharpBenchImporter().ImportAsync(inputPath, manifest);
        var headingInst = Assert.Single(imported, i => i.InstanceId == "img-with-heading");
        Assert.Equal("Panel sizing bug\n\n```csharp\nnew Panel(\"hi\");\n```", headingInst.ProblemStatement);
        Assert.DoesNotContain("Screenshots", headingInst.ProblemStatement, StringComparison.Ordinal);
        Assert.Equal(0, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(headingInst.ProblemStatement));

        var addendumInst = Assert.Single(imported, i => i.InstanceId == "img-with-addendum");
        Assert.Equal("Hash bug\n\n### How to reproduce\n\nInline reproduction:\n- OrderedSet(['a']).hashCode()", addendumInst.ProblemStatement);
        Assert.Equal(0, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(addendumInst.ProblemStatement));

        // Applying manifest overrides again at load time must be strictly idempotent
        var addendumEntry = Assert.Single(manifest.Entries, e => e.InstanceId == "img-with-addendum");
        var overlaid = BenchmarkDatasetLoader.ApplyManifestEntryOverrides(addendumInst, addendumEntry);
        Assert.Equal(addendumInst.ProblemStatement, overlaid.ProblemStatement);

        // Invalid non-boolean strip_external_images fails fast
        var invalidManifestPath = Path.Combine(_tempDir, "invalid-strip.manifest.json");
        await File.WriteAllTextAsync(invalidManifestPath, """
            {
              "suite_name": "invalid",
              "version": "1.0.0",
              "entries": [
                {
                  "instance_id": "bad-strip",
                  "language": "csharp",
                  "strip_external_images": "yes"
                }
              ]
            }
            """);

        await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            BenchmarkDatasetManifestLoader.LoadAsync(invalidManifestPath));
    }

    [Fact]
    public async Task ExternalHtmlImgTags_CountStripAndProtectCodeBlocksAndOrphanHeadings()
    {
        var promptWithHtmlImages = """
            TextPath behaves strangely

            **Screenshots**

            <img width="667" alt="image" src="https://github.com/spectreconsole/spectre.console/assets/357872/3cfaa951.png">

            ### Details

            Before mid heading:

            <img
              alt='single quoted'
              src='http://example.com/shot.jpg'
              width="300" />

            #### Additional context/Screenshots
            ![md](https://user-images.githubusercontent.com/1/2.png)

            ## Next Section

            Keep local image <img src="./local.png" alt="local" /> and fenced/inline code:

            ```html
            <img src="https://example.com/in-backtick-fence.png" />
            ![inside-fence](https://example.com/fence.png)
            ```

            ~~~markdown
            <img src='https://example.com/in-tilde-fence.png'>
            ~~~

            Inline `<img src="https://example.com/inline.png">` and `` `![inline](https://example.com/inline2.png)` `` stay intact.
            """;

        Assert.Equal(3, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(promptWithHtmlImages));

        var stripped = ExternalBenchmarkDatasetImporterBase.StripExternalMarkdownImages(promptWithHtmlImages);
        Assert.Equal(0, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(stripped));
        Assert.DoesNotContain("3cfaa951.png", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("shot.jpg", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("user-images.githubusercontent.com", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("**Screenshots**", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("Additional context/Screenshots", stripped, StringComparison.Ordinal);
        Assert.Contains("### Details", stripped, StringComparison.Ordinal);
        Assert.Contains("## Next Section", stripped, StringComparison.Ordinal);
        Assert.Contains("<img src=\"./local.png\" alt=\"local\" />", stripped, StringComparison.Ordinal);
        Assert.Contains("<img src=\"https://example.com/in-backtick-fence.png\" />", stripped, StringComparison.Ordinal);
        Assert.Contains("![inside-fence](https://example.com/fence.png)", stripped, StringComparison.Ordinal);
        Assert.Contains("<img src='https://example.com/in-tilde-fence.png'>", stripped, StringComparison.Ordinal);
        Assert.Contains("`<img src=\"https://example.com/inline.png\">`", stripped, StringComparison.Ordinal);
        Assert.Contains("`` `![inline](https://example.com/inline2.png)` ``", stripped, StringComparison.Ordinal);

        // Non-image text under **Screenshots** keeps the heading
        var withCaption = "Bug\n\n**Screenshots**\n\nSee trace below:\n<img src=\"https://example.com/x.png\">";
        var strippedWithCaption = ExternalBenchmarkDatasetImporterBase.StripExternalMarkdownImages(withCaption);
        Assert.Contains("**Screenshots**", strippedWithCaption, StringComparison.Ordinal);
        Assert.Contains("See trace below:", strippedWithCaption, StringComparison.Ordinal);
        Assert.DoesNotContain("x.png", strippedWithCaption, StringComparison.Ordinal);

        // Import strips HTML <img> and EOF orphan heading cleanly via manifest strip_external_images
        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "html-img-import",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "spectre-html-img",
                    Source = BenchmarkDatasetConstants.SourceSweSharpBench,
                    Language = BenchmarkLanguages.CSharp,
                    StripExternalImages = true
                }
            ]
        };
        var inputPath = Path.Combine(_tempDir, "html-img.jsonl");
        await File.WriteAllTextAsync(inputPath, JsonSerializer.Serialize(new
        {
            instance_id = "spectre-html-img",
            repo = "spectreconsole/spectre.console",
            base_commit = "2af3f7fa",
            problem_statement = "Bug\n\n**Screenshots**\n\n<img width=\"667\" src=\"https://github.com/org/repo/assets/1/2.png\">\n",
            patch = "diff"
        }));

        var imported = await new SweSharpBenchImporter().ImportAsync(inputPath, manifest);
        Assert.Equal("Bug", Assert.Single(imported).ProblemStatement);
    }

    [Fact]
    public async Task Importers_StripOutsideCodeHtmlCommentsAndCollapsePrefixedDuplicates_AtImportTimeOnly()
    {
        var duplicatedIssue = "Consider MRO when obtaining marks for classes\n" +
                              "When using pytest markers in two baseclasses, inheriting from both loses markers.\n\n" +
                              "```python\n# Keep comment inside code\n```\n";
        var prTitleAndComment = "\nFix missing marks when inheritance from multiple classes\n\n" +
                                "<!--\nThanks for submitting a PR!\n- [ ] Checklist item with `changelog` and ``closes #XYZW``\n-->\n";
        var rawProblemStatement = $"{duplicatedIssue}{duplicatedIssue}{prTitleAndComment}";

        Assert.True(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(rawProblemStatement));

        var manifest = new BenchmarkDatasetManifest
        {
            SuiteName = "prefix-dup-test",
            Version = "1.0.0",
            Entries =
            [
                new BenchmarkManifestEntry
                {
                    InstanceId = "pytest-dup",
                    Source = BenchmarkDatasetConstants.SourceSweBenchVerified,
                    Language = BenchmarkLanguages.Python,
                    ProblemStatementAddendum = "API note."
                },
                new BenchmarkManifestEntry
                {
                    InstanceId = "code-comment",
                    Source = BenchmarkDatasetConstants.SourceSweBenchVerified,
                    Language = BenchmarkLanguages.Python
                }
            ]
        };

        var codeWithComments = "Template bug\n\n<!-- PR boilerplate to strip -->\n\n```html\n<!-- keep fenced comment -->\n<div>hi</div>\n```\n\nInline `<!-- keep inline comment -->` stays.";
        var inputPath = Path.Combine(_tempDir, "prefix-dup.jsonl");
        await File.WriteAllLinesAsync(inputPath,
        [
            JsonSerializer.Serialize(new
            {
                instance_id = "pytest-dup",
                repo = "pytest-dev/pytest",
                base_commit = "3c153494",
                problem_statement = rawProblemStatement,
                patch = "diff"
            }),
            JsonSerializer.Serialize(new
            {
                instance_id = "code-comment",
                repo = "pytest-dev/pytest",
                base_commit = "3c153494",
                problem_statement = codeWithComments,
                patch = "diff"
            })
        ]);

        var imported = await new SweBenchVerifiedImporter().ImportAsync(inputPath, manifest);

        var pytestDup = Assert.Single(imported, i => i.InstanceId == "pytest-dup");
        Assert.False(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(pytestDup.ProblemStatement));
        Assert.DoesNotContain("Checklist item", pytestDup.ProblemStatement, StringComparison.Ordinal);
        Assert.Contains("Fix missing marks when inheritance from multiple classes", pytestDup.ProblemStatement, StringComparison.Ordinal);
        Assert.Contains("API note.", pytestDup.ProblemStatement, StringComparison.Ordinal);
        Assert.Equal(1, pytestDup.ProblemStatement.Split("Consider MRO when obtaining marks for classes").Length - 1);

        var codeCommentInst = Assert.Single(imported, i => i.InstanceId == "code-comment");
        Assert.DoesNotContain("PR boilerplate to strip", codeCommentInst.ProblemStatement, StringComparison.Ordinal);
        Assert.Contains("<!-- keep fenced comment -->", codeCommentInst.ProblemStatement, StringComparison.Ordinal);
        Assert.Contains("`<!-- keep inline comment -->`", codeCommentInst.ProblemStatement, StringComparison.Ordinal);

        // Runtime ApplyManifestEntryOverrides must NOT strip HTML comments or collapse duplicates on un-reimported JSONL
        var rawRuntimeInstance = new BenchmarkInstance
        {
            InstanceId = "pytest-dup",
            Category = BenchmarkProblemCategory.Implementation,
            Language = BenchmarkLanguages.Python,
            Repo = "pytest-dev/pytest",
            BaseCommit = "3c153494",
            ProblemStatement = rawProblemStatement
        };
        var overlaid = BenchmarkDatasetLoader.ApplyManifestEntryOverrides(rawRuntimeInstance, manifest.Entries[0]);
        Assert.Contains("Checklist item", overlaid.ProblemStatement, StringComparison.Ordinal);
        Assert.True(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(overlaid.ProblemStatement));
    }

    [Fact]
    public void ExternalHtmlImgTags_HandlesAttributeParsingCodeProtectionAndIndentedImages()
    {
        var prompt = string.Join("\n",
        [
            "  <img src=\"https://example.com/leading.png\" />",
            "",
            "Keep data-src <img src=\"./local.png\" data-src=\"https://example.com/lazy.png\" /> and alt <img src=\"./local2.png\" alt=\"use src='https://example.com/x.png'\" />.",
            "",
            "**Screenshots**",
            "",
            "  <img src=https://example.com/u.png>",
            "",
            "### `Details`",
            "",
            "### Screenshot",
            "",
            "  <img src=\" https://example.com/p.png \">",
            "",
            "## Next",
            "",
            "```markdown",
            "### Screenshots",
            "",
            "### Details",
            "```",
            "",
            "```python",
            "def first():",
            "    return 1",
            "",
            "",
            "def second():",
            "    return 2",
            "```"
        ]);

        Assert.Equal(3, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(prompt));

        var stripped = ExternalBenchmarkDatasetImporterBase.StripExternalMarkdownImages(prompt);
        Assert.Equal(0, ExternalBenchmarkDatasetImporterBase.CountExternalMarkdownImages(stripped));
        Assert.DoesNotContain("leading.png", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("u.png", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("p.png", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("**Screenshots**", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("### Screenshot\n", stripped, StringComparison.Ordinal);
        Assert.StartsWith("Keep data-src", stripped, StringComparison.Ordinal);
        Assert.Contains("<img src=\"./local.png\" data-src=\"https://example.com/lazy.png\" />", stripped, StringComparison.Ordinal);
        Assert.Contains("<img src=\"./local2.png\" alt=\"use src='https://example.com/x.png'\" />", stripped, StringComparison.Ordinal);
        Assert.Contains("Keep data-src <img src=\"./local.png\" data-src=\"https://example.com/lazy.png\" /> and alt <img src=\"./local2.png\" alt=\"use src='https://example.com/x.png'\" />.\n\n### `Details`\n\n## Next", stripped, StringComparison.Ordinal);
        Assert.Contains("```markdown\n### Screenshots\n\n### Details\n```", stripped, StringComparison.Ordinal);
        Assert.Contains("def first():\n    return 1\n\n\ndef second():\n    return 2", stripped, StringComparison.Ordinal);
    }

    [Fact]
    public void StripHtmlCommentsOutsideCode_PreservesFencedBlankLinesAndCollapsesWhitespaceOnlyLines()
    {
        var prompt = string.Join("\n",
        [
            "Summary",
            "",
            "  <!-- Indented comment with `backticks` and ``nested`` -->  ",
            "",
            "After comment",
            "",
            "```python",
            "def a():",
            "    pass",
            "",
            "",
            "def b():",
            "    pass",
            "```"
        ]);

        var stripped = ExternalBenchmarkDatasetImporterBase.StripHtmlCommentsOutsideCode(prompt);

        Assert.DoesNotContain("Indented comment", stripped, StringComparison.Ordinal);
        Assert.Equal(
            "Summary\n\nAfter comment\n\n```python\ndef a():\n    pass\n\n\ndef b():\n    pass\n```",
            stripped);
    }

    [Fact]
    public void CollapseVerbatimDuplicateProblemStatement_HandlesTrailingSpacesThreeCopiesAndNonDuplicateMatches()
    {
        var blockWithTrailingSpace = "First line of a detailed bug report\nSecond line with trailing spaces   ";
        var trailingSpacePrompt = $"{blockWithTrailingSpace}\n{blockWithTrailingSpace}\nPR summary line";
        Assert.True(ExternalBenchmarkDatasetImporterBase.TryCollapseVerbatimDuplicateProblemStatement(trailingSpacePrompt, out var collapsedTrailing));
        Assert.Equal("First line of a detailed bug report\nSecond line with trailing spaces\n\nPR summary line", collapsedTrailing);
        Assert.False(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(collapsedTrailing));

        var block = "Repeated issue title line\nRepeated issue body paragraph with enough characters.";
        var threeCopiesNoTail = $"{block}\n\n{block}\n\n{block}";
        Assert.True(ExternalBenchmarkDatasetImporterBase.TryCollapseVerbatimDuplicateProblemStatement(threeCopiesNoTail, out var collapsedThreeNoTail));
        Assert.Equal(block, collapsedThreeNoTail);
        Assert.False(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(collapsedThreeNoTail));

        var threeCopiesWithTail = $"{block}\n{block}\n{block}\nTrailing PR title";
        Assert.True(ExternalBenchmarkDatasetImporterBase.TryCollapseVerbatimDuplicateProblemStatement(threeCopiesWithTail, out var collapsedThreeWithTail));
        Assert.Equal($"{block}\n\nTrailing PR title", collapsedThreeWithTail);
        Assert.False(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(collapsedThreeWithTail));

        var nonDuplicateSameFirstLine = "Shared heading line\nOriginal body describing one scenario in detail.\n\nShared heading line\nDifferent body describing another scenario.";
        Assert.False(ExternalBenchmarkDatasetImporterBase.HasVerbatimDuplicateProblemStatement(nonDuplicateSameFirstLine));
        Assert.Equal(nonDuplicateSameFirstLine, ExternalBenchmarkDatasetImporterBase.CollapseVerbatimDuplicateProblemStatement(nonDuplicateSameFirstLine));
    }
}
