using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Datasets;

/// <summary>
/// Persists incremental validation summaries (<c>summary.json</c>, <c>summary.md</c>, and <c>validation.log</c>)
/// and loads prior validation runs for <c>--resume</c>.
/// </summary>
public static class BenchmarkDatasetValidationSummaryWriter
{
    internal const string StatusPassed = "Passed";
    internal const string StatusFailed = "Failed";
    internal const string StatusPending = "Pending";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static LoadedValidationResumeState LoadResumeSummary(string resumePath)
    {
        if (string.IsNullOrWhiteSpace(resumePath))
        {
            throw new BenchmarkDatasetException("Resume path cannot be empty.", resumePath);
        }

        var trimmed = resumePath.Trim();
        var summaryJsonPath = Directory.Exists(trimmed)
            ? Path.Combine(trimmed, BenchmarkPaths.ValidationSummaryJsonFileName)
            : trimmed;

        if (!File.Exists(summaryJsonPath))
        {
            throw new BenchmarkDatasetException($"Resume summary file not found: '{summaryJsonPath}'.", summaryJsonPath);
        }

        var fullJsonPath = Path.GetFullPath(summaryJsonPath);
        var resolvedResumeDir = Path.GetDirectoryName(fullJsonPath) ?? Directory.GetCurrentDirectory();
        var content = File.ReadAllText(fullJsonPath, Utf8NoBom);

        ValidationSummaryDocument? doc;
        bool hasManifestProp = false;
        try
        {
            using var jsonDoc = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            hasManifestProp = jsonDoc.RootElement.ValueKind == JsonValueKind.Object &&
                              Engine.BenchmarkDatasetLoader.TryGetPropertyIgnoreCase(jsonDoc.RootElement, "manifest", out _);
            doc = jsonDoc.RootElement.Deserialize<ValidationSummaryDocument>(ReadJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new BenchmarkDatasetException($"Malformed JSON in resume summary '{fullJsonPath}': {ex.Message}", ex, fullJsonPath);
        }

        if (doc == null)
        {
            throw new BenchmarkDatasetException($"Resume summary '{fullJsonPath}' is empty.", fullJsonPath);
        }

        var passedById = new Dictionary<string, ValidationSummaryEntry>(StringComparer.OrdinalIgnoreCase);
        if (doc.Results != null)
        {
            foreach (var prev in doc.Results)
            {
                if (prev == null || string.IsNullOrWhiteSpace(prev.InstanceId))
                {
                    continue;
                }

                if (string.Equals(prev.Status, StatusPassed, StringComparison.Ordinal))
                {
                    var id = prev.InstanceId.Trim();
                    passedById[id] = new ValidationSummaryEntry
                    {
                        InstanceId = id,
                        Category = prev.Category ?? string.Empty,
                        Language = prev.Language ?? string.Empty,
                        Repo = prev.Repo ?? string.Empty,
                        Status = StatusPassed,
                        DurationMs = prev.DurationMs,
                        Resumed = true,
                        Detail = prev.Detail ?? string.Empty
                    };
                }
            }
        }

        return new LoadedValidationResumeState
        {
            ResumeDirectory = resolvedResumeDir,
            Suite = doc.Suite ?? string.Empty,
            Dataset = doc.Dataset ?? string.Empty,
            Manifest = doc.Manifest ?? string.Empty,
            HasManifestProperty = hasManifestProp,
            VerifyWithTests = doc.VerifyWithTests,
            PassedById = passedById
        };
    }

    public static ValidationSummaryStats BuildStats(
        IReadOnlyList<BenchmarkInstance> selectedInstances,
        IReadOnlyDictionary<string, ValidationSummaryEntry> resultsById)
    {
        var (orderedResults, passedCount, failedCount, pendingCount, resumedSkippedCount, totalDurationMs) =
            AggregateResults(selectedInstances, resultsById);

        return new ValidationSummaryStats
        {
            Passed = passedCount,
            Failed = failedCount,
            Pending = pendingCount,
            ResumedSkipped = resumedSkippedCount,
            Total = selectedInstances.Count,
            DurationMs = totalDurationMs,
            ByCategory = BuildGroupBreakdown(orderedResults, static r => r.Category),
            ByLanguage = BuildGroupBreakdown(orderedResults, static r => r.Language),
            FailedResults = orderedResults.Where(r => string.Equals(r.Status, StatusFailed, StringComparison.Ordinal)).ToList()
        };
    }

    private static (
        List<ValidationSummaryEntry> OrderedResults,
        int PassedCount,
        int FailedCount,
        int PendingCount,
        int ResumedSkippedCount,
        long TotalDurationMs) AggregateResults(
        IReadOnlyList<BenchmarkInstance> selectedInstances,
        IReadOnlyDictionary<string, ValidationSummaryEntry> resultsById)
    {
        var orderedResults = new List<ValidationSummaryEntry>(selectedInstances.Count);
        int passedCount = 0;
        int failedCount = 0;
        int pendingCount = 0;
        int resumedSkippedCount = 0;
        long totalDurationMs = 0;

        foreach (var inst in selectedInstances)
        {
            var effectiveCategory = inst.ResolveEffectiveCategory(categoryOverride: null).ToString();
            if (resultsById.TryGetValue(inst.InstanceId, out var existing))
            {
                totalDurationMs += existing.DurationMs;
                if (string.Equals(existing.Status, StatusPassed, StringComparison.Ordinal))
                {
                    passedCount++;
                    if (existing.Resumed)
                    {
                        resumedSkippedCount++;
                    }
                }
                else if (string.Equals(existing.Status, StatusFailed, StringComparison.Ordinal))
                {
                    failedCount++;
                }
                else
                {
                    pendingCount++;
                }

                orderedResults.Add(new ValidationSummaryEntry
                {
                    InstanceId = inst.InstanceId,
                    Category = string.IsNullOrWhiteSpace(existing.Category) ? effectiveCategory : existing.Category,
                    Language = string.IsNullOrWhiteSpace(existing.Language) ? inst.Language : existing.Language,
                    Repo = string.IsNullOrWhiteSpace(existing.Repo) ? inst.Repo : existing.Repo,
                    Status = string.IsNullOrWhiteSpace(existing.Status) ? StatusPending : existing.Status,
                    DurationMs = existing.DurationMs,
                    Resumed = existing.Resumed,
                    Detail = existing.Detail ?? string.Empty
                });
            }
            else
            {
                pendingCount++;
                orderedResults.Add(new ValidationSummaryEntry
                {
                    InstanceId = inst.InstanceId,
                    Category = effectiveCategory,
                    Language = inst.Language,
                    Repo = inst.Repo,
                    Status = StatusPending,
                    DurationMs = 0,
                    Resumed = false,
                    Detail = string.Empty
                });
            }
        }

        return (orderedResults, passedCount, failedCount, pendingCount, resumedSkippedCount, totalDurationMs);
    }

    public static ValidationSummaryStats WriteSummaries(
        string jsonPath,
        string markdownPath,
        string suiteName,
        string datasetPath,
        string manifestPath,
        bool useDatasetFlag,
        bool emitManifestFlag,
        bool verifyWithTests,
        string buildConfiguration,
        string startedUtc,
        string outDirectory,
        IReadOnlyList<BenchmarkInstance> selectedInstances,
        IReadOnlyDictionary<string, ValidationSummaryEntry> resultsById,
        int concurrency,
        string? rerunCommandPrefix)
    {
        var (orderedResults, passedCount, failedCount, pendingCount, resumedSkippedCount, totalDurationMs) =
            AggregateResults(selectedInstances, resultsById);

        var updatedUtc = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        var summaryDoc = new ValidationSummaryDocument
        {
            Suite = suiteName,
            Dataset = datasetPath,
            Manifest = manifestPath,
            VerifyWithTests = verifyWithTests,
            Concurrency = concurrency,
            Configuration = buildConfiguration,
            StartedUtc = startedUtc,
            UpdatedUtc = updatedUtc,
            TotalSelected = selectedInstances.Count,
            Passed = passedCount,
            Failed = failedCount,
            Pending = pendingCount,
            ResumedSkipped = resumedSkippedCount,
            TotalDurationMs = totalDurationMs,
            Results = orderedResults
        };

        WriteUtf8Atomic(jsonPath, JsonSerializer.Serialize(summaryDoc, WriteJsonOptions));

        var byCategory = BuildGroupBreakdown(orderedResults, static r => r.Category);
        var byLanguage = BuildGroupBreakdown(orderedResults, static r => r.Language);
        var failedResults = orderedResults.Where(r => string.Equals(r.Status, StatusFailed, StringComparison.Ordinal)).ToList();

        var md = new StringBuilder();
        md.Append($"# Golden Patch Validation Summary ({suiteName})\n\n");
        md.Append($"- **Suite:** `{suiteName}`\n");
        md.Append($"- **Dataset:** `{datasetPath}`\n");
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            md.Append($"- **Manifest:** `{manifestPath}`\n");
        }

        var modeLabel = verifyWithTests
            ? "Full containerized verification (--verify)"
            : "Patch & frontmatter only (--no-verify)";
        md.Append($"- **Mode:** {modeLabel}\n");
        md.Append($"- **Concurrency:** {concurrency}\n");
        md.Append($"- **Started (UTC):** {startedUtc}\n");
        md.Append($"- **Updated (UTC):** {updatedUtc}\n");
        md.Append($"- **Total Duration:** {FormatDurationText(totalDurationMs)}\n\n");

        md.Append("## Scorecard\n\n");
        md.Append("| Metric | Count |\n");
        md.Append("| --- | ---: |\n");
        md.Append($"| Selected | {selectedInstances.Count} |\n");
        md.Append($"| Passed | {passedCount} |\n");
        md.Append($"| Failed | {failedCount} |\n");
        md.Append($"| Pending | {pendingCount} |\n");
        md.Append($"| Resumed (skipped) | {resumedSkippedCount} |\n\n");

        md.Append("## Breakdown by Category\n\n");
        md.Append("| Category | Passed | Failed | Pending | Total |\n");
        md.Append("| --- | ---: | ---: | ---: | ---: |\n");
        foreach (var g in byCategory)
        {
            md.Append($"| {g.Key} | {g.Passed} | {g.Failed} | {g.Pending} | {g.Total} |\n");
        }

        md.Append('\n');
        md.Append("## Breakdown by Language\n\n");
        md.Append("| Language | Passed | Failed | Pending | Total |\n");
        md.Append("| --- | ---: | ---: | ---: | ---: |\n");
        foreach (var g in byLanguage)
        {
            md.Append($"| {g.Key} | {g.Passed} | {g.Failed} | {g.Pending} | {g.Total} |\n");
        }

        md.Append('\n');

        if (failedResults.Count > 0)
        {
            var failedIds = string.Join(",", failedResults.Select(f => f.InstanceId));
            md.Append($"## Failures ({failedResults.Count})\n\n");
            md.Append("| Instance ID | Category | Language | Duration | Error |\n");
            md.Append("| --- | --- | --- | ---: | --- |\n");
            foreach (var f in failedResults)
            {
                md.Append($"| `{f.InstanceId}` | {f.Category} | {f.Language} | {FormatDurationText(f.DurationMs)} | {EscapeMarkdownCell(f.Detail)} |\n");
            }

            var rerunCmd = FormatRerunCommand(
                rerunCommandPrefix,
                suiteName,
                datasetPath,
                manifestPath,
                useDatasetFlag,
                emitManifestFlag,
                verifyWithTests,
                filterCsv: failedIds,
                resumeDir: null,
                concurrency: concurrency);

            var resumeCmd = FormatRerunCommand(
                rerunCommandPrefix,
                suiteName,
                datasetPath,
                manifestPath,
                useDatasetFlag,
                emitManifestFlag,
                verifyWithTests,
                filterCsv: null,
                resumeDir: outDirectory,
                concurrency: concurrency);

            var fenceLang = IsPowerShellPrefix(rerunCommandPrefix) ? "powershell" : "bash";
            md.Append("\nRerun only failed instances:\n\n");
            md.Append($"```{fenceLang}\n{rerunCmd}\n```\n\n");
            md.Append("Or resume this validation directory (skips already-passed instances):\n\n");
            md.Append($"```{fenceLang}\n{resumeCmd}\n```\n\n");
        }

        md.Append("## Instance Results\n\n");
        md.Append("| Instance ID | Category | Language | Status | Duration | Notes |\n");
        md.Append("| --- | --- | --- | --- | ---: | --- |\n");
        foreach (var r in orderedResults)
        {
            var statusLabel = r.Resumed ? $"{r.Status} (resumed)" : r.Status;
            md.Append($"| `{r.InstanceId}` | {r.Category} | {r.Language} | {statusLabel} | {FormatDurationText(r.DurationMs)} | {EscapeMarkdownCell(r.Detail)} |\n");
        }

        WriteUtf8Atomic(markdownPath, md.ToString());

        return new ValidationSummaryStats
        {
            Passed = passedCount,
            Failed = failedCount,
            Pending = pendingCount,
            ResumedSkipped = resumedSkippedCount,
            Total = selectedInstances.Count,
            DurationMs = totalDurationMs,
            ByCategory = byCategory,
            ByLanguage = byLanguage,
            FailedResults = failedResults
        };
    }

    public static void AppendLogLines(string logPath, IEnumerable<string> lines)
    {
        var lineList = lines as IReadOnlyList<string> ?? lines.ToList();
        if (lineList.Count == 0)
        {
            return;
        }

        var text = string.Join('\n', lineList) + '\n';
        File.AppendAllText(logPath, text, Utf8NoBom);
    }

    public static string FormatDurationText(long durationMs)
    {
        if (durationMs < 0)
        {
            durationMs = 0;
        }

        if (durationMs < 1000)
        {
            return $"{durationMs} ms";
        }

        var ts = TimeSpan.FromMilliseconds(durationMs);
        if (ts.TotalHours >= 1.0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}h {1:00}m {2:00}s",
                Math.Floor(ts.TotalHours),
                ts.Minutes,
                ts.Seconds);
        }

        if (ts.TotalMinutes >= 1.0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}m {1:00}s",
                Math.Floor(ts.TotalMinutes),
                ts.Seconds);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", ts.TotalSeconds);
    }

    public static string FormatRerunCommand(
        string? rerunCommandPrefix,
        string suiteName,
        string datasetPath,
        string manifestPath,
        bool useDatasetFlag,
        bool emitManifestFlag,
        bool verifyWithTests,
        string? filterCsv,
        string? resumeDir,
        int concurrency)
    {
        var parts = new List<string>();
        if (IsPowerShellPrefix(rerunCommandPrefix))
        {
            parts.Add(rerunCommandPrefix!.Trim());
            if (!string.IsNullOrWhiteSpace(resumeDir))
            {
                parts.Add($"-Resume {QuotePowerShellDoubleQuotedArg(resumeDir)}");
            }
            else
            {
                if (useDatasetFlag || string.IsNullOrWhiteSpace(suiteName))
                {
                    parts.Add($"-Dataset {QuotePowerShellDoubleQuotedArg(datasetPath)}");
                }
                else
                {
                    parts.Add($"-Suite {FormatPowerShellSuiteArg(suiteName)}");
                }

                if (emitManifestFlag && !string.IsNullOrWhiteSpace(manifestPath))
                {
                    parts.Add($"-Manifest {QuotePowerShellDoubleQuotedArg(manifestPath)}");
                }

                if (!string.IsNullOrWhiteSpace(filterCsv))
                {
                    parts.Add($"-Filter {QuotePowerShellDoubleQuotedArg(filterCsv)}");
                }
            }

            if (concurrency > 1)
            {
                parts.Add($"-Concurrency {concurrency}");
            }

            parts.Add(verifyWithTests ? "-CleanContainers" : "-NoVerify");
            return string.Join(' ', parts);
        }

        var isBashWrapper = !string.IsNullOrWhiteSpace(rerunCommandPrefix) &&
                            rerunCommandPrefix.Trim().EndsWith(".sh", StringComparison.OrdinalIgnoreCase);

        if (isBashWrapper)
        {
            parts.Add(rerunCommandPrefix!.Trim());
        }
        else
        {
            parts.Add($"{BenchmarkCliConstants.ToolName} {BenchmarkCliConstants.CommandDataset} {BenchmarkCliConstants.SubCommandValidate}");
        }

        if (!string.IsNullOrWhiteSpace(resumeDir))
        {
            parts.Add($"{BenchmarkCliConstants.OptionResume} {QuoteShellArg(resumeDir)}");
        }
        else
        {
            if (!isBashWrapper || useDatasetFlag || string.IsNullOrWhiteSpace(suiteName))
            {
                parts.Add($"{BenchmarkCliConstants.OptionDataset} {QuoteShellArg(datasetPath)}");
            }
            else
            {
                parts.Add($"{BenchmarkCliConstants.OptionSuite} {QuoteShellArg(suiteName)}");
            }

            if (emitManifestFlag && !string.IsNullOrWhiteSpace(manifestPath))
            {
                parts.Add($"{BenchmarkCliConstants.OptionManifest} {QuoteShellArg(manifestPath)}");
            }

            if (!string.IsNullOrWhiteSpace(filterCsv))
            {
                parts.Add($"{BenchmarkCliConstants.OptionFilter} {QuoteShellArg(filterCsv)}");
            }
        }

        if (concurrency > 1)
        {
            parts.Add($"{BenchmarkCliConstants.OptionConcurrency} {concurrency}");
        }

        if (!verifyWithTests)
        {
            parts.Add(BenchmarkCliConstants.OptionNoVerify);
        }
        else if (isBashWrapper)
        {
            parts.Add("--clean-containers");
        }
        else
        {
            parts.Add(BenchmarkCliConstants.OptionVerify);
        }

        return string.Join(' ', parts);
    }

    private static bool IsPowerShellPrefix(string? rerunCommandPrefix) =>
        !string.IsNullOrWhiteSpace(rerunCommandPrefix) &&
        rerunCommandPrefix.Trim().EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

    private static string FormatPowerShellSuiteArg(string value)
    {
        if (!string.IsNullOrEmpty(value) &&
            value.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            return value;
        }

        return QuotePowerShellDoubleQuotedArg(value);
    }

    private static string QuotePowerShellDoubleQuotedArg(string value)
    {
        var escaped = value
            .Replace("`", "``", StringComparison.Ordinal)
            .Replace("\"", "`\"", StringComparison.Ordinal)
            .Replace("$", "`$", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string QuoteShellArg(string value)
    {
        if (!string.IsNullOrEmpty(value) && value.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':'))
        {
            return value;
        }

        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    private static IReadOnlyList<ValidationSummaryGroup> BuildGroupBreakdown(
        IReadOnlyList<ValidationSummaryEntry> orderedResults,
        Func<ValidationSummaryEntry, string> selector)
    {
        var groups = new Dictionary<string, ValidationSummaryGroup>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var r in orderedResults)
        {
            var rawKey = selector(r);
            var key = string.IsNullOrWhiteSpace(rawKey) ? "unknown" : rawKey.Trim();
            if (!groups.TryGetValue(key, out var group))
            {
                group = new ValidationSummaryGroup { Key = key };
                groups[key] = group;
                order.Add(key);
            }

            group.Total++;
            if (string.Equals(r.Status, StatusPassed, StringComparison.Ordinal))
            {
                group.Passed++;
            }
            else if (string.Equals(r.Status, StatusFailed, StringComparison.Ordinal))
            {
                group.Failed++;
            }
            else
            {
                group.Pending++;
            }
        }

        return order.Select(k => groups[k]).ToList();
    }

    private static string EscapeMarkdownCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
    }

    private static void WriteUtf8Atomic(string path, string content)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Failed to delete temporary summary file '{tempPath}': {ex.Message}");
            }

            throw;
        }
    }

    public sealed class ValidationSummaryDocument
    {
        [JsonPropertyName("suite")]
        public string Suite { get; set; } = string.Empty;

        [JsonPropertyName("dataset")]
        public string Dataset { get; set; } = string.Empty;

        [JsonPropertyName("manifest")]
        public string Manifest { get; set; } = string.Empty;

        [JsonPropertyName("verify_with_tests")]
        public bool? VerifyWithTests { get; set; }

        [JsonPropertyName("concurrency")]
        public int Concurrency { get; set; }

        [JsonPropertyName("configuration")]
        public string Configuration { get; set; } = string.Empty;

        [JsonPropertyName("started_utc")]
        public string StartedUtc { get; set; } = string.Empty;

        [JsonPropertyName("updated_utc")]
        public string UpdatedUtc { get; set; } = string.Empty;

        [JsonPropertyName("total_selected")]
        public int TotalSelected { get; set; }

        [JsonPropertyName("passed")]
        public int Passed { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }

        [JsonPropertyName("pending")]
        public int Pending { get; set; }

        [JsonPropertyName("resumed_skipped")]
        public int ResumedSkipped { get; set; }

        [JsonPropertyName("total_duration_ms")]
        public long TotalDurationMs { get; set; }

        [JsonPropertyName("results")]
        public List<ValidationSummaryEntry> Results { get; set; } = [];
    }

    public sealed class ValidationSummaryEntry
    {
        [JsonPropertyName("instance_id")]
        public string InstanceId { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("language")]
        public string Language { get; set; } = string.Empty;

        [JsonPropertyName("repo")]
        public string Repo { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("duration_ms")]
        public long DurationMs { get; set; }

        [JsonPropertyName("resumed")]
        public bool Resumed { get; set; }

        [JsonPropertyName("detail")]
        public string Detail { get; set; } = string.Empty;
    }

    public sealed class ValidationSummaryGroup
    {
        public required string Key { get; init; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Pending { get; set; }
        public int Total { get; set; }
    }

    public sealed class ValidationSummaryStats
    {
        public int Passed { get; init; }
        public int Failed { get; init; }
        public int Pending { get; init; }
        public int ResumedSkipped { get; init; }
        public int Total { get; init; }
        public long DurationMs { get; init; }
        public IReadOnlyList<ValidationSummaryGroup> ByCategory { get; init; } = Array.Empty<ValidationSummaryGroup>();
        public IReadOnlyList<ValidationSummaryGroup> ByLanguage { get; init; } = Array.Empty<ValidationSummaryGroup>();
        public IReadOnlyList<ValidationSummaryEntry> FailedResults { get; init; } = Array.Empty<ValidationSummaryEntry>();
    }

    public sealed class LoadedValidationResumeState
    {
        public required string ResumeDirectory { get; init; }
        public required string Suite { get; init; }
        public required string Dataset { get; init; }
        public required string Manifest { get; init; }
        public bool HasManifestProperty { get; init; }
        public bool? VerifyWithTests { get; init; }
        public required Dictionary<string, ValidationSummaryEntry> PassedById { get; init; }
    }
}
