using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Benchmark.Cli.Tests;

public sealed class BenchmarkCliArgumentParserTests
{
    [Fact]
    public void ParseRunOptions_AllFlagsSeparateAndInline_ParsesCorrectly()
    {
        var args = new[]
        {
            "--dataset", "datasets/swe.jsonl",
            "--manifest", "benchmarks/datasets/v1-smoke.manifest.json",
            "--suite=swe-csharp",
            "--models", "qwen3:8b,deepseek-coder:6.7b",
            "--provider", "ollama-router",
            "--endpoint=http://localhost:11435",
            "--category", "code-review",
            "--filter", "inst-1,inst-2",
            "--filter=inst-3",
            "--limit", "5",
            "--no-verify",
            "--no-skills",
            "--hints",
            "--timeout=900",
            "--concurrency", "2",
            "--workspaces-dir", "/tmp/wks",
            "--no-wsl-workspaces",
            "--resume", "prev-run",
            "--judge-model", "gpt-4o-mini",
            "--judge-provider", "openai",
            "--judge-endpoint", "https://api.openai.com/v1",
            "--out", "out-dir"
        };

        var options = BenchmarkCliArgumentParser.ParseRunOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("datasets/swe.jsonl", options.DatasetPath);
        Assert.Equal("benchmarks/datasets/v1-smoke.manifest.json", options.ManifestPath);
        Assert.Equal("swe-csharp", options.SuiteName);
        Assert.Equal("qwen3:8b,deepseek-coder:6.7b", options.ModelsCsv);
        Assert.Null(options.ConfigPath);
        Assert.Equal(LlmProviderType.OllamaRouter, options.Provider);
        Assert.Equal("http://localhost:11435", options.Endpoint);
        Assert.Equal(BenchmarkProblemCategory.CodeReview, options.Category);
        Assert.Equal(new[] { "inst-1", "inst-2", "inst-3" }, options.FilterInstanceIds);
        Assert.Equal(5, options.Limit);
        Assert.False(options.VerifyWithTests);
        Assert.False(options.EnableStackSkills);
        Assert.True(options.IncludeHints);
        Assert.Equal(900, options.TimeoutSeconds);
        Assert.Equal(2, options.Concurrency);
        Assert.Equal("/tmp/wks", options.WorkspacesDirectory);
        Assert.False(options.UseWslExt4Workspaces);
        Assert.Equal("prev-run", options.ResumeFromDir);
        Assert.Equal("gpt-4o-mini", options.JudgeModel);
        Assert.Equal(LlmProviderType.OpenAiCompatible, options.JudgeProvider);
        Assert.Equal("https://api.openai.com/v1", options.JudgeEndpoint);
        Assert.Equal("out-dir", options.OutputDirectory);
    }

    [Fact]
    public void ParseRunOptions_Defaults_PreserveSequentialExecutionAndVerifyTrue()
    {
        var args = new[]
        {
            "--dataset", "tasks.json",
            "--config", "candidates.json",
            "--provider", "openai",
            "--category", "task-review",
            "--verify",
            "--skills"
        };

        var options = BenchmarkCliArgumentParser.ParseRunOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("candidates.json", options.ConfigPath);
        Assert.Equal(LlmProviderType.OpenAiCompatible, options.Provider);
        Assert.Equal(BenchmarkProblemCategory.TaskReview, options.Category);
        Assert.Equal(1, options.Concurrency);
        Assert.True(options.VerifyWithTests);
        Assert.True(options.EnableStackSkills);
        Assert.False(options.IncludeHints);
    }

    [Theory]
    [InlineData(new[] { "--models", "qwen3:8b" }, "--dataset")]
    [InlineData(new[] { "--dataset", "d.jsonl" }, "Either '--models")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--config", "c.json" }, "mutually exclusive")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--provider", "bad" }, "--provider")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--provider", "ollarouter" }, "--provider")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--category", "unknown" }, "--category")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--limit", "0" }, "--limit")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--concurrency", "-1" }, "--concurrency")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--timeout", "abc" }, "--timeout")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--endpoint", "not-a-url" }, "--endpoint")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--endpoint", "ftp://host" }, "http://")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--endpoint", "file:///tmp/x" }, "http://")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--endpoint", @"C:\foo" }, "http://")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--judge-model", "m", "--judge-endpoint", "ftp://host" }, "--judge-endpoint")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--judge-model", "m", "--judge-endpoint", "file:///tmp/x" }, "--judge-endpoint")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--judge-model", "m", "--judge-endpoint", @"C:\foo" }, "--judge-endpoint")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--judge-provider", "openai" }, "--judge-model")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--filter", " , , " }, "--filter")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", " , , " }, "--models")]
    [InlineData(new[] { "--dataset", "--models", "m1" }, "Missing value for option '--dataset'")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--out", "--no-verify" }, "Missing value for option '--out'")]
    [InlineData(new[] { "--dataset", "d.jsonl", "--models", "a", "--unknown-flag" }, "Unrecognized option")]
    public void ParseRunOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseRunOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ollama-router", LlmProviderType.OllamaRouter)]
    [InlineData("ollamarouter", LlmProviderType.OllamaRouter)]
    [InlineData("ollama", LlmProviderType.Ollama)]
    [InlineData("openai", LlmProviderType.OpenAiCompatible)]
    [InlineData("openrouter", LlmProviderType.OpenAiCompatible)]
    public void TryParseProvider_ValidAliases_ReturnsExpectedProvider(string raw, LlmProviderType expected)
    {
        Assert.True(BenchmarkCliArgumentParser.TryParseProvider(raw, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ParseRunOptions_OpenRouterProvider_PopulatesDefaultEndpointHint()
    {
        var args = new[]
        {
            "--dataset", "tasks.json",
            "--models", "particle-ai/particle-1:free",
            "--provider", "openrouter",
            "--judge-model", "google/gemma-4-31b-it:free",
            "--judge-provider", "openrouter"
        };

        var options = BenchmarkCliArgumentParser.ParseRunOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal(LlmProviderType.OpenAiCompatible, options.Provider);
        Assert.Equal(BenchmarkCliConstants.DefaultOpenRouterEndpoint, options.ProviderDefaultEndpoint);
        Assert.Equal(LlmProviderType.OpenAiCompatible, options.JudgeProvider);
        Assert.Equal(BenchmarkCliConstants.DefaultOpenRouterEndpoint, options.JudgeProviderDefaultEndpoint);
    }

    [Fact]
    public void ParseRunOptions_InvalidProvider_ListsOpenRouterInErrorMessage()
    {
        var options = BenchmarkCliArgumentParser.ParseRunOptions(
            ["--dataset", "d.jsonl", "--models", "m", "--provider", "bad"],
            out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains("openrouter", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseReportOptions_MultipleDirectoriesWithBaselineAndFormat_ParsesCorrectly()
    {
        var args = new[] { "run-v1", "run-v2", "--baseline", "run-v0", "--format=ascii" };

        var options = BenchmarkCliArgumentParser.ParseReportOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal(new[] { "run-v1", "run-v2" }, options.ResultDirectories);
        Assert.Equal("run-v0", options.BaselineDirectory);
        Assert.Equal(ReportOutputFormat.Ascii, options.Format);
    }

    [Theory]
    [InlineData(new string[0], "At least one results directory")]
    [InlineData(new[] { "run-1", "--format", "xml" }, "--format")]
    [InlineData(new[] { "run-1", "--baseline", "--format", "ascii" }, "Missing value for option '--baseline'")]
    [InlineData(new[] { "run-1", "--bogus" }, "Unrecognized option")]
    public void ParseReportOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseReportOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDatasetImportOptions_AllRequiredOptions_ParsesCorrectly()
    {
        var args = new[]
        {
            "--source", "swe-sharp-bench",
            "--input", "raw/swe.jsonl",
            "--manifest=benchmarks/datasets/v1-smoke.manifest.json",
            "--out", "out/v1-smoke-csharp.jsonl"
        };

        var options = BenchmarkCliArgumentParser.ParseDatasetImportOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal(BenchmarkDatasetSource.SweSharpBench, options.Source);
        Assert.Equal("raw/swe.jsonl", options.InputPath);
        Assert.Equal("benchmarks/datasets/v1-smoke.manifest.json", options.ManifestPath);
        Assert.Equal("out/v1-smoke-csharp.jsonl", options.OutputPath);
    }

    [Theory]
    [InlineData(new[] { "--input", "a.jsonl", "--manifest", "m.json", "--out", "o.jsonl" }, "--source")]
    [InlineData(new[] { "--source", "bad-source", "--input", "a.jsonl", "--manifest", "m.json", "--out", "o.jsonl" }, "--source")]
    [InlineData(new[] { "--source", "swebench-verified", "--manifest", "m.json", "--out", "o.jsonl" }, "--input")]
    [InlineData(new[] { "--source", "multi-swe-bench", "--input", "a.jsonl", "--out", "o.jsonl" }, "--manifest")]
    [InlineData(new[] { "--source", "swebench-multilingual", "--input", "a.jsonl", "--manifest", "m.json" }, "--out")]
    [InlineData(new[] { "--source", "swebench-verified", "--input", "a.jsonl", "--manifest", "m.json", "--out", "o.jsonl", "extra" }, "Unexpected positional argument")]
    public void ParseDatasetImportOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseDatasetImportOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDatasetValidateOptions_AllFlags_ParsesCorrectly()
    {
        var args = new[]
        {
            "--dataset", "benchmarks/datasets/v1-code-review.jsonl",
            "--manifest=benchmarks/datasets/v1-smoke.manifest.json",
            "--category=code-review",
            "--filter", "ncf-cr-csharp-001,ncf-cr-ts-001",
            "--limit", "2",
            "--concurrency=4",
            "--workspaces-dir", "~/bench-wks",
            "--wsl-workspaces",
            "--no-verify"
        };

        var options = BenchmarkCliArgumentParser.ParseDatasetValidateOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("benchmarks/datasets/v1-code-review.jsonl", options.DatasetPath);
        Assert.Equal("benchmarks/datasets/v1-smoke.manifest.json", options.ManifestPath);
        Assert.Equal(BenchmarkProblemCategory.CodeReview, options.Category);
        Assert.Equal(["ncf-cr-csharp-001", "ncf-cr-ts-001"], options.FilterInstanceIds);
        Assert.Equal(2, options.Limit);
        Assert.Equal(4, options.Concurrency);
        Assert.Equal("~/bench-wks", options.WorkspacesDirectory);
        Assert.True(options.UseWslExt4Workspaces);
        Assert.False(options.VerifyWithTests);
    }

    [Fact]
    public void ParseDatasetMergeOptions_RepeatableInputsAndRequiredOptions_ParsesCorrectly()
    {
        var args = new[]
        {
            "--manifest", "benchmarks/datasets/v1-smoke.manifest.json",
            "--input", "a.jsonl",
            "--input=b.jsonl",
            "--out", "merged.jsonl"
        };

        var options = BenchmarkCliArgumentParser.ParseDatasetMergeOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("benchmarks/datasets/v1-smoke.manifest.json", options.ManifestPath);
        Assert.Equal(["a.jsonl", "b.jsonl"], options.InputPaths);
        Assert.Equal("merged.jsonl", options.OutputPath);
    }

    [Theory]
    [InlineData(new[] { "--manifest", "m.json", "--out", "o.jsonl" }, "--input")]
    [InlineData(new[] { "--input", "--manifest", "m.json", "--out", "o.jsonl" }, "Missing value for option '--input'")]
    [InlineData(new[] { "--input=", "--manifest", "m.json", "--out", "o.jsonl" }, "Value for option '--input' cannot be empty")]
    [InlineData(new[] { "--input", "a.jsonl", "--out", "o.jsonl" }, "--manifest")]
    [InlineData(new[] { "--input", "a.jsonl", "--manifest", "m.json" }, "--out")]
    [InlineData(new[] { "--input", "a.jsonl", "--manifest", "m.json", "--out", "o.jsonl", "--bad" }, "Unrecognized option")]
    [InlineData(new[] { "--input", "a.jsonl", "--manifest", "m.json", "--out", "o.jsonl", "pos" }, "Unexpected positional argument")]
    public void ParseDatasetMergeOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseDatasetMergeOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(new string[0], "--dataset")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--category", "invalid" }, "--category")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--limit", "0" }, "--limit")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--concurrency", "0" }, "--concurrency")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--concurrency", "-1" }, "--concurrency")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--concurrency", "abc" }, "--concurrency")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--filter", " , " }, "--filter")]
    [InlineData(new[] { "--dataset", "ds.jsonl", "--bogus" }, "Unrecognized option")]
    public void ParseDatasetValidateOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseDatasetValidateOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDatasetBuildOptions_ValidFlags_ParsesCorrectly()
    {
        var args = new[]
        {
            "--suite", "v1-smoke",
            "--manifest-dir", "benchmarks/datasets",
            "--raw-dir=/tmp/raw",
            "--out-dir", "/tmp/out",
            "--refresh-raw"
        };

        var options = BenchmarkCliArgumentParser.ParseDatasetBuildOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("v1-smoke", options.Suite);
        Assert.Equal("benchmarks/datasets", options.ManifestDirectory);
        Assert.Equal("/tmp/raw", options.RawDirectory);
        Assert.Equal("/tmp/out", options.OutputDirectory);
        Assert.True(options.RefreshRaw);
        Assert.False(options.NoDownload);
    }

    [Theory]
    [InlineData(new[] { "--suite", "bad" }, "--suite")]
    [InlineData(new[] { "--refresh-raw", "--no-download" }, "mutually exclusive")]
    [InlineData(new[] { "--unknown" }, "Unrecognized option")]
    public void ParseDatasetBuildOptions_InvalidInputs_ReturnExpectedError(string[] args, string expectedSubstring)
    {
        var options = BenchmarkCliArgumentParser.ParseDatasetBuildOptions(args, out var error);

        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains(expectedSubstring, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseRunOptions_SuiteWithoutDatasetAndOutDirAndResultsRoot_ParsesCorrectly()
    {
        var args = new[]
        {
            "--suite", "v1-smoke",
            "--models", "Flint:latest",
            "--manifest-dir", "benchmarks/datasets",
            "--results-root", "/tmp/results",
            "--out-dir", "/tmp/custom-out"
        };

        var options = BenchmarkCliArgumentParser.ParseRunOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("v1-smoke", options.SuiteName);
        Assert.True(options.SuiteExplicit);
        Assert.False(options.DatasetExplicit);
        Assert.Equal("benchmarks/datasets", options.ManifestDirectory);
        Assert.Equal("/tmp/results", options.ResultsRoot);
        Assert.Equal("/tmp/custom-out", options.OutputDirectory);
    }

    [Fact]
    public void ParseDatasetValidateOptions_OrchestrationFlags_ParsesCorrectly()
    {
        var args = new[]
        {
            "--suite", "v1-full",
            "--language", "python,rust",
            "--out-dir", "/tmp/val",
            "--resume", "/tmp/prev",
            "--stop-on-failure",
            "--write-summary",
            "--configuration", "Debug",
            "--rerun-prefix", "./benchmarks/validate-golden.sh"
        };

        var options = BenchmarkCliArgumentParser.ParseDatasetValidateOptions(args, out var error);

        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal("v1-full", options.SuiteName);
        Assert.Equal(["python", "rust"], options.LanguageFilters);
        Assert.Equal("/tmp/val", options.OutputDirectory);
        Assert.Equal("/tmp/prev", options.ResumeFrom);
        Assert.True(options.StopOnFailure);
        Assert.True(options.WriteSummary);
        Assert.Equal("Debug", options.BuildConfiguration);
        Assert.Equal("./benchmarks/validate-golden.sh", options.RerunCommandPrefix);
    }

    [Fact]
    public void ParseRunOptions_DisqualifyOnAntiCheat_DefaultsFalseAndTogglesCleanly()
    {
        var defaultOptions = BenchmarkCliArgumentParser.ParseRunOptions(["--suite", "v1-smoke", "--models", "m1"], out var err1);
        Assert.Null(err1);
        Assert.NotNull(defaultOptions);
        Assert.False(defaultOptions.DisqualifyOnAntiCheat);

        var enabledOptions = BenchmarkCliArgumentParser.ParseRunOptions(["--suite", "v1-smoke", "--models", "m1", "--disqualify-on-anticheat"], out var err2);
        Assert.Null(err2);
        Assert.NotNull(enabledOptions);
        Assert.True(enabledOptions.DisqualifyOnAntiCheat);

        var disabledOptions = BenchmarkCliArgumentParser.ParseRunOptions(["--suite", "v1-smoke", "--models", "m1", "--disqualify-on-anticheat", "--no-disqualify-on-anticheat"], out var err3);
        Assert.Null(err3);
        Assert.NotNull(disabledOptions);
        Assert.False(disabledOptions.DisqualifyOnAntiCheat);
    }
}
