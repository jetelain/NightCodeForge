using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Benchmark.Cli.Cli;

/// <summary>
/// Output format for comparative benchmark reports.
/// </summary>
public enum ReportOutputFormat
{
    Markdown = 0,
    Ascii = 1,
    Json = 2
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench run</c>.
/// </summary>
public sealed class RunCommandOptions
{
    public string DatasetPath { get; set; } = string.Empty;
    public bool DatasetExplicit { get; set; }
    public string? ManifestPath { get; set; }
    public string? ManifestDirectory { get; set; }
    public string? SuiteName { get; set; }
    public bool SuiteExplicit { get; set; }
    public string? ModelsCsv { get; set; }
    public string? ConfigPath { get; set; }
    public LlmProviderType Provider { get; set; } = LlmProviderType.Ollama;
    public string? ProviderDefaultEndpoint { get; set; }
    public string? Endpoint { get; set; }
    public BenchmarkProblemCategory? Category { get; set; }
    public List<string> FilterInstanceIds { get; } = [];
    public int? Limit { get; set; }
    public bool VerifyWithTests { get; set; } = true;
    public bool? EnableStackSkills { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int Concurrency { get; set; } = 1;
    public string? WorkspacesDirectory { get; set; }
    public bool? UseWslExt4Workspaces { get; set; }
    public bool IncludeHints { get; set; }
    public string? ResumeFromDir { get; set; }
    public string? JudgeModel { get; set; }
    public LlmProviderType? JudgeProvider { get; set; }
    public string? JudgeProviderDefaultEndpoint { get; set; }
    public string? JudgeEndpoint { get; set; }
    public string? OutputDirectory { get; set; }
    public string? ResultsRoot { get; set; }
    public bool DisqualifyOnAntiCheat { get; set; }
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench report</c>.
/// </summary>
public sealed class ReportCommandOptions
{
    public List<string> ResultDirectories { get; } = [];
    public string? BaselineDirectory { get; set; }
    public ReportOutputFormat Format { get; set; } = ReportOutputFormat.Markdown;
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench dataset import</c>.
/// </summary>
public sealed class DatasetImportCommandOptions
{
    public BenchmarkDatasetSource Source { get; set; }
    public string InputPath { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench dataset merge</c>.
/// </summary>
public sealed class DatasetMergeCommandOptions
{
    public List<string> InputPaths { get; } = [];
    public string ManifestPath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench dataset build</c>.
/// </summary>
public sealed class DatasetBuildCommandOptions
{
    public string Suite { get; set; } = BenchmarkCliConstants.SuiteAll;
    public string? ManifestDirectory { get; set; }
    public string? RawDirectory { get; set; }
    public string? OutputDirectory { get; set; }
    public bool RefreshRaw { get; set; }
    public bool NoDownload { get; set; }
}

/// <summary>
/// Parsed CLI options for <c>ncf-bench dataset validate</c>.
/// </summary>
public sealed class DatasetValidateCommandOptions
{
    public string DatasetPath { get; set; } = string.Empty;
    public bool DatasetExplicit { get; set; }
    public string? ManifestPath { get; set; }
    public bool ManifestExplicit { get; set; }
    public string? ManifestDirectory { get; set; }
    public string? SuiteName { get; set; }
    public bool SuiteExplicit { get; set; }
    public BenchmarkProblemCategory? Category { get; set; }
    public List<string> LanguageFilters { get; } = [];
    public List<string> FilterInstanceIds { get; } = [];
    public int? Limit { get; set; }
    public int Concurrency { get; set; } = 1;
    public bool VerifyWithTests { get; set; } = true;
    public bool VerifyFlagExplicit { get; set; }
    public string? WorkspacesDirectory { get; set; }
    public bool? UseWslExt4Workspaces { get; set; }
    public string? OutputDirectory { get; set; }
    public string? ResumeFrom { get; set; }
    public bool StopOnFailure { get; set; }
    public string? BuildConfiguration { get; set; }
    public bool WriteSummary { get; set; }
    public string? RerunCommandPrefix { get; set; }
}
