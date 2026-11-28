using System.Text;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Commands;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Tests.Datasets;

public sealed class DatasetMergeAndMojibakeTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _tempDir;
    private readonly BenchmarkDatasetLoader _loader = new();

    public DatasetMergeAndMojibakeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-bench-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("patch", "\u00EF\u00BB\u00BFusing System;")]
    [InlineData("patch", "var box = \"\u00E2\u201D\u008C\";")]
    [InlineData("patch", "var doubleBox = \"\u00E2\u2022\u0090\";")]
    [InlineData("fail_to_pass", "api: watch > 'flush: s\u00E2\u20AC\u00A6'")]
    [InlineData("fail_to_pass", "OnCleanup also needs to be cleaned\u00EF\u00BC\u0081")]
    [InlineData("pass_to_pass", "fullwidth brace\u00EF\u00BD\u009D")]
    [InlineData("hints_text", "Try checking \u00E2\u20AC\u201C this edge case")]
    [InlineData("custom_test_command", "pytest -k \"test_\u00EF\u00BC\u0081\"")]
    [InlineData("test_patch", "diff --git a/T.cs b/T.cs\n+// \u00E2\u2022\u0094")]
    [InlineData("problem_statement", "Bug with \u00EF\u00BD\u009D token")]
    [InlineData("candidate_patch", "diff --git a/A.cs b/A.cs\n+// \u00E2\u201D\u0080")]
    [InlineData("task_specification", "# Task\nFix \u00E2\u20AC\u00A6")]
    [InlineData("expected_findings_summary", "Missing guard \u00EF\u00BC\u0081")]
    [InlineData("expected_findings_keywords", "guard\u00E2\u20AC\u00A6")]
    public async Task BenchmarkDatasetLoader_RejectsMojibakeSignatures(string fieldKind, string corruptedText)
    {
        var datasetPath = Path.Combine(_tempDir, "corrupt.jsonl");
        var escaped = System.Text.Json.JsonEncodedText.Encode(corruptedText).ToString();
        var jsonLine = fieldKind switch
        {
            "patch" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bug","patch":"{{escaped}}"}""",
            "fail_to_pass" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"typescript","repo":"o/r","base_commit":"abc","problem_statement":"Bug","fail_to_pass":["{{escaped}}"]}""",
            "pass_to_pass" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"typescript","repo":"o/r","base_commit":"abc","problem_statement":"Bug","pass_to_pass":["{{escaped}}"]}""",
            "hints_text" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bug","hints_text":"{{escaped}}"}""",
            "custom_test_command" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"python","repo":"o/r","base_commit":"abc","problem_statement":"Bug","custom_test_command":"{{escaped}}"}""",
            "test_patch" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bug","test_patch":"{{escaped}}"}""",
            "problem_statement" => $$"""{"instance_id":"corrupt-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"{{escaped}}"}""",
            "candidate_patch" => $$"""{"instance_id":"corrupt-1","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"{{escaped}}","expected_verdict":"Approve"}""",
            "task_specification" => $$"""{"instance_id":"corrupt-1","category":"TaskReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Task","task_specification":"{{escaped}}","expected_verdict":"Ready"}""",
            "expected_findings_summary" => $$"""{"instance_id":"corrupt-1","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff --git a/A.cs b/A.cs\n+x","expected_verdict":"RequestChanges","expected_findings":[{"summary":"{{escaped}}"}]}""",
            "expected_findings_keywords" => $$"""{"instance_id":"corrupt-1","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff --git a/A.cs b/A.cs\n+x","expected_verdict":"RequestChanges","expected_findings":[{"keywords":["{{escaped}}"]}]}""",
            _ => throw new ArgumentOutOfRangeException(nameof(fieldKind))
        };
        await File.WriteAllTextAsync(datasetPath, jsonLine + "\n", Utf8NoBom);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => _loader.LoadAsync(datasetPath));
        Assert.Contains("UTF-8 mojibake", ex.Message);
        Assert.Contains("corrupt-1", ex.Message);
        Assert.Contains("ncf-bench dataset merge", ex.Message);
    }

    [Fact]
    public async Task BenchmarkDatasetLoader_AcceptsGenuineUtf8CharactersAndRealBom()
    {
        var datasetPath = Path.Combine(_tempDir, "valid-utf8.jsonl");
        var jsonLine = """{"instance_id":"valid-utf8-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Unicode test","patch":"\uFEFFusing System;\n// ┌─┐ ═║╔╗ … ！｝","fail_to_pass":["api > 'flush: …！｝'"]}""";
        await File.WriteAllTextAsync(datasetPath, jsonLine + "\n", Utf8NoBom);

        var loaded = await _loader.LoadAsync(datasetPath);
        var inst = Assert.Single(loaded);
        Assert.Contains("\uFEFFusing System;", inst.GoldPatch);
        Assert.Contains("┌─┐ ═║╔╗ … ！｝", inst.GoldPatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BenchmarkDatasetLoader_JsonArrayAndObject_RejectsMojibake(bool asArray)
    {
        var datasetPath = Path.Combine(_tempDir, asArray ? "array-corrupt.json" : "obj-corrupt.json");
        var item = """{"instance_id":"json-corrupt-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bug","patch":"// \u00E2\u2022\u0090"}""";
        var content = asArray ? $"[{item}]" : item;
        await File.WriteAllTextAsync(datasetPath, content, Utf8NoBom);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => _loader.LoadAsync(datasetPath));
        Assert.Contains("UTF-8 mojibake", ex.Message);
        Assert.Contains("json-corrupt-1", ex.Message);
    }

    [Theory]
    [InlineData(".jsonl")]
    [InlineData(".json")]
    public async Task BenchmarkDatasetLoader_RejectsInvalidRawUtf8Bytes(string extension)
    {
        var datasetPath = Path.Combine(_tempDir, $"invalid-bytes{extension}");
        var prefix = extension == ".json" ? "[" : string.Empty;
        var suffix = extension == ".json" ? "]" : "\n";
        var headerBytes = Utf8NoBom.GetBytes(
            prefix + """{"instance_id":"bad-utf8-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Bad """);
        // Raw Windows-1252 bytes (0x93, 0x85, 0xE9) that are invalid UTF-8 sequences.
        byte[] invalidBytes = [0x93, 0x85, 0xE9];
        var tailBytes = Utf8NoBom.GetBytes(""" bytes"}""" + suffix);

        await File.WriteAllBytesAsync(datasetPath, [.. headerBytes, .. invalidBytes, .. tailBytes]);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => _loader.LoadAsync(datasetPath));
        Assert.Contains("Invalid UTF-8 byte sequence", ex.Message);
        Assert.Contains("ncf-bench dataset merge", ex.Message);
    }

    [Theory]
    [InlineData(".jsonl")]
    [InlineData(".json")]
    public async Task BenchmarkDatasetLoader_AcceptsValidUtf8WithBom(string extension)
    {
        var datasetPath = Path.Combine(_tempDir, $"valid-bom{extension}");
        var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var json = """{"instance_id":"bom-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Valid ─ ═ …"}""";
        var content = extension == ".json" ? $"[{json}]" : json + "\n";
        await File.WriteAllTextAsync(datasetPath, content, utf8WithBom);

        var loaded = await _loader.LoadAsync(datasetPath);
        var inst = Assert.Single(loaded);
        Assert.Equal("bom-1", inst.InstanceId);
        Assert.Contains("─ ═ …", inst.ProblemStatement);
    }

    [Fact]
    public async Task BenchmarkDatasetLoader_RejectsMojibakeIntroducedByManifestOverlay()
    {
        var manifestPath = Path.Combine(_tempDir, "overlay-corrupt.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "overlay-corrupt",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "ov-1",
              "source": "swe-sharp-bench",
              "category": "Implementation",
              "language": "csharp",
              "repo": "o/r",
              "fail_to_pass": ["TestName\u00E2\u20AC\u00A6"]
            }
          ]
        }
        """, Utf8NoBom);

        var datasetPath = Path.Combine(_tempDir, "ov-input.jsonl");
        await File.WriteAllTextAsync(datasetPath,
            """{"instance_id":"ov-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Clean"}""" + "\n",
            Utf8NoBom);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => _loader.LoadAsync(datasetPath, manifestPath: manifestPath));
        Assert.Contains("UTF-8 mojibake", ex.Message);
        Assert.Contains("fail_to_pass", ex.Message);
        Assert.Contains(manifestPath, ex.Message);
    }

    [Fact]
    public async Task DatasetMergeCommand_MergesInManifestOrderWithOverridesAndCraftedSiblingsInUtf8NoBom()
    {
        var manifestDir = Path.Combine(_tempDir, "manifest-dir");
        Directory.CreateDirectory(manifestDir);

        var manifestPath = Path.Combine(manifestDir, "suite.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "test-suite",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "rust-1",
              "source": "swebench-multilingual",
              "category": "Implementation",
              "language": "rust",
              "repo": "tokio-rs/axum",
              "custom_test_command": "cargo test -p axum --lib --no-fail-fast"
            },
            {
              "instance_id": "py-1",
              "source": "swebench-verified",
              "category": "Implementation",
              "language": "python",
              "repo": "pallets/flask",
              "custom_container_image": "ncf-bench-python-3.11:v1",
              "pip_constraints": ["Werkzeug<3.0"]
            },
            {
              "instance_id": "cr-1",
              "source": "crafted-code-review",
              "category": "CodeReview",
              "language": "csharp",
              "repo": "o/r"
            }
          ]
        }
        """, Utf8NoBom);

        await File.WriteAllTextAsync(
            Path.Combine(manifestDir, BenchmarkDatasetConstants.CraftedCodeReviewFileName),
            """{"instance_id":"cr-1","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"abc","problem_statement":"Review","candidate_patch":"diff --git a/A.cs b/A.cs\n+x","expected_verdict":"Approve"}""" + "\n",
            Utf8NoBom);

        var inputA = Path.Combine(_tempDir, "part-a.jsonl");
        var inputB = Path.Combine(_tempDir, "part-b.jsonl");
        await File.WriteAllTextAsync(inputA,
            """{"instance_id":"py-1","category":"Implementation","language":"python","repo":"pallets/flask","base_commit":"c1","problem_statement":"Fix","patch":"diff --git a/a.py b/a.py\n+1"}""" + "\n",
            Utf8NoBom);
        await File.WriteAllTextAsync(inputB,
            """{"instance_id":"rust-1","category":"Implementation","language":"rust","repo":"tokio-rs/axum","base_commit":"c2","problem_statement":"Fix rust","patch":"diff --git a/a.rs b/a.rs\n// ┌─┐ …"}""" + "\n",
            Utf8NoBom);

        var outPath = Path.Combine(_tempDir, "merged.jsonl");
        var cmd = new DatasetMergeCommand(_loader);
        var opts = new DatasetMergeCommandOptions
        {
            ManifestPath = manifestPath,
            OutputPath = outPath
        };
        opts.InputPaths.Add(inputA);
        opts.InputPaths.Add(inputB);

        var outputLines = new List<string>();
        var exitCode = await cmd.ExecuteAsync(opts, outputLines.Add);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.Contains(outputLines, l => l.Contains("Merged 3 instance(s)"));

        var rawBytes = await File.ReadAllBytesAsync(outPath);
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

        var merged = await _loader.LoadAsync(outPath);
        Assert.Equal(["rust-1", "py-1", "cr-1"], merged.Select(i => i.InstanceId).ToArray());
        Assert.Equal("cargo test -p axum --lib --no-fail-fast", merged[0].CustomTestCommand);
        Assert.Contains("┌─┐ …", merged[0].GoldPatch);
        Assert.Equal(BenchmarkContainerImages.Python311ChildImage, merged[1].CustomContainerImage);
        Assert.Equal(["Werkzeug<3.0"], merged[1].PipConstraints);
    }

    [Fact]
    public async Task DatasetMergeCommand_FailsFastOnMissingOrDuplicateIds()
    {
        var manifestPath = Path.Combine(_tempDir, "dup.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "dup-suite",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "id-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" },
            { "instance_id": "id-missing", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        var input1 = Path.Combine(_tempDir, "i1.jsonl");
        var input2 = Path.Combine(_tempDir, "i2.jsonl");
        await File.WriteAllTextAsync(input1, """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"A"}""" + "\n", Utf8NoBom);
        await File.WriteAllTextAsync(input2, """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"B"}""" + "\n", Utf8NoBom);

        var cmd = new DatasetMergeCommand(_loader);
        var dupOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = Path.Combine(_tempDir, "out.jsonl") };
        dupOpts.InputPaths.Add(input1);
        dupOpts.InputPaths.Add(input2);

        var dupEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(dupOpts, _ => { }));
        Assert.Contains("Duplicate instance_id 'id-1'", dupEx.Message);

        var missingOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = Path.Combine(_tempDir, "out.jsonl") };
        missingOpts.InputPaths.Add(input1);

        var missingEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(missingOpts, _ => { }));
        Assert.Contains("id-missing", missingEx.Message);

        var mojibakeInput = Path.Combine(_tempDir, "mojibake-in.jsonl");
        await File.WriteAllTextAsync(mojibakeInput, """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"A","patch":"\u00EF\u00BB\u00BFusing System;"}""" + "\n", Utf8NoBom);
        var mojibakeOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = Path.Combine(_tempDir, "out.jsonl") };
        mojibakeOpts.InputPaths.Add(mojibakeInput);

        var mojibakeEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(mojibakeOpts, _ => { }));
        Assert.Contains("UTF-8 mojibake", mojibakeEx.Message);
    }

    [Fact]
    public async Task Program_DatasetMergeCliDispatch_WritesMergedJsonl()
    {
        var manifestPath = Path.Combine(_tempDir, "cli.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "cli-suite",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "cli-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        var inputPath = Path.Combine(_tempDir, "cli-in.jsonl");
        await File.WriteAllTextAsync(inputPath, """{"instance_id":"cli-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Fix"}""" + "\n", Utf8NoBom);
        var outPath = Path.Combine(_tempDir, "cli-out.jsonl");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await Program.ExecuteAsync(
            ["dataset", "merge", "--manifest", manifestPath, "--input", inputPath, "--out", outPath],
            stdout,
            stderr);

        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);
        Assert.True(File.Exists(outPath));
        Assert.Contains("Merged 1 instance(s)", stdout.ToString());
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public async Task DatasetMergeCommand_DoesNotAutoDiscoverUnrelatedAdjacentManifestForInputs()
    {
        var inputDir = Path.Combine(_tempDir, "inputs");
        Directory.CreateDirectory(inputDir);

        // An unrelated manifest adjacent to the input file must NOT be auto-discovered during merge.
        var inputPath = Path.Combine(inputDir, "unrelated.jsonl");
        await File.WriteAllTextAsync(inputPath,
            """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Fix","custom_test_command":"dotnet test clean"}""" + "\n",
            Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(inputDir, "unrelated.manifest.json"), """
        {
          "suite_name": "unrelated",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "id-1",
              "source": "swe-sharp-bench",
              "category": "Implementation",
              "language": "csharp",
              "repo": "o/r",
              "custom_test_command": "POISONED_COMMAND"
            }
          ]
        }
        """, Utf8NoBom);

        var targetManifestPath = Path.Combine(_tempDir, "target.manifest.json");
        await File.WriteAllTextAsync(targetManifestPath, """
        {
          "suite_name": "target",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "id-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        var outPath = Path.Combine(_tempDir, "merged-clean.jsonl");
        var cmd = new DatasetMergeCommand(_loader);
        var opts = new DatasetMergeCommandOptions { ManifestPath = targetManifestPath, OutputPath = outPath };
        opts.InputPaths.Add(inputPath);

        var exitCode = await cmd.ExecuteAsync(opts, _ => { });
        Assert.Equal(BenchmarkCliConstants.ExitSuccess, exitCode);

        var merged = await _loader.LoadRawAsync(outPath);
        var inst = Assert.Single(merged);
        Assert.Equal("dotnet test clean", inst.CustomTestCommand);
    }

    [Fact]
    public async Task DatasetMergeCommand_FailsFastOnInvalidCategoryRequirementsAfterManifestOverrides_WithoutWritingOutput()
    {
        var manifestPath = Path.Combine(_tempDir, "cat-override.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "cat-override",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "id-1", "source": "crafted-code-review", "category": "CodeReview", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        var inputPath = Path.Combine(_tempDir, "impl-input.jsonl");
        await File.WriteAllTextAsync(inputPath,
            """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Fix"}""" + "\n",
            Utf8NoBom);

        var outPath = Path.Combine(_tempDir, "should-not-exist.jsonl");
        var cmd = new DatasetMergeCommand(_loader);
        var opts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = outPath };
        opts.InputPaths.Add(inputPath);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(opts, _ => { }));
        Assert.Contains("candidate_patch", ex.Message);
        Assert.Contains(manifestPath, ex.Message);
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public async Task DatasetMergeCommand_AttributesMojibakeFromManifestOverrideToManifestPath()
    {
        var manifestPath = Path.Combine(_tempDir, "mojibake-override.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "mojibake-override",
          "version": "1.0.0",
          "entries": [
            {
              "instance_id": "id-1",
              "source": "swe-sharp-bench",
              "category": "Implementation",
              "language": "csharp",
              "repo": "o/r",
              "custom_test_command": "dotnet test --filter \u00E2\u20AC\u00A6"
            }
          ]
        }
        """, Utf8NoBom);

        var inputPath = Path.Combine(_tempDir, "clean-input.jsonl");
        await File.WriteAllTextAsync(inputPath,
            """{"instance_id":"id-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Fix"}""" + "\n",
            Utf8NoBom);

        var outPath = Path.Combine(_tempDir, "nonexistent-out.jsonl");
        var cmd = new DatasetMergeCommand(_loader);
        var opts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = outPath };
        opts.InputPaths.Add(inputPath);

        var ex = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(opts, _ => { }));
        Assert.Contains("UTF-8 mojibake", ex.Message);
        Assert.Contains("custom_test_command", ex.Message);
        Assert.Contains(manifestPath, ex.Message);
        Assert.DoesNotContain(outPath, ex.Message);
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public async Task DuplicateInstanceIdAcrossSiblingCraftedFiles_FailsFastInMergeAndLoader()
    {
        var manifestDir = Path.Combine(_tempDir, "crafted-dup");
        Directory.CreateDirectory(manifestDir);

        var manifestPath = Path.Combine(manifestDir, "suite.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "crafted-dup",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "impl-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" },
            { "instance_id": "dup-crafted", "source": "crafted-code-review", "category": "CodeReview", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        await File.WriteAllTextAsync(
            Path.Combine(manifestDir, BenchmarkDatasetConstants.CraftedCodeReviewFileName),
            """{"instance_id":"dup-crafted","category":"CodeReview","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"CR","candidate_patch":"diff --git a/A.cs b/A.cs\n+x","expected_verdict":"Approve"}""" + "\n",
            Utf8NoBom);
        await File.WriteAllTextAsync(
            Path.Combine(manifestDir, BenchmarkDatasetConstants.CraftedTaskReviewFileName),
            """{"instance_id":"dup-crafted","category":"TaskReview","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"TR","task_specification":"# Task","expected_verdict":"Ready"}""" + "\n",
            Utf8NoBom);

        var implPath = Path.Combine(_tempDir, "impl.jsonl");
        await File.WriteAllTextAsync(implPath,
            """{"instance_id":"impl-1","category":"Implementation","language":"csharp","repo":"o/r","base_commit":"c1","problem_statement":"Fix"}""" + "\n",
            Utf8NoBom);

        var cmd = new DatasetMergeCommand(_loader);
        var mergeOpts = new DatasetMergeCommandOptions
        {
            ManifestPath = manifestPath,
            OutputPath = Path.Combine(_tempDir, "out.jsonl")
        };
        mergeOpts.InputPaths.Add(implPath);

        var mergeEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(mergeOpts, _ => { }));
        Assert.Contains("Duplicate instance_id 'dup-crafted'", mergeEx.Message);

        var loaderEx = await Assert.ThrowsAsync<BenchmarkDatasetException>(() =>
            _loader.LoadAsync(implPath, manifestPath: manifestPath));
        Assert.Contains("Duplicate instance_id 'dup-crafted'", loaderEx.Message);
    }

    [Fact]
    public async Task DatasetMergeCommand_FailsFastOnEmptyOptions()
    {
        var manifestPath = Path.Combine(_tempDir, "empty-opts.manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
        {
          "suite_name": "empty-opts",
          "version": "1.0.0",
          "entries": [
            { "instance_id": "id-1", "source": "swe-sharp-bench", "category": "Implementation", "language": "csharp", "repo": "o/r" }
          ]
        }
        """, Utf8NoBom);

        var cmd = new DatasetMergeCommand(_loader);

        var emptyOutOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = "   " };
        emptyOutOpts.InputPaths.Add(Path.Combine(_tempDir, "a.jsonl"));
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(emptyOutOpts, _ => { }));

        var noInputsOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = Path.Combine(_tempDir, "out.jsonl") };
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(noInputsOpts, _ => { }));

        var whitespaceInputOpts = new DatasetMergeCommandOptions { ManifestPath = manifestPath, OutputPath = Path.Combine(_tempDir, "out.jsonl") };
        whitespaceInputOpts.InputPaths.Add("   ");
        await Assert.ThrowsAsync<BenchmarkDatasetException>(() => cmd.ExecuteAsync(whitespaceInputOpts, _ => { }));
    }
}
