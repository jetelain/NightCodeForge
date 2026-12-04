using System.Diagnostics;
using System.Globalization;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Commands;

/// <summary>
/// Executes <c>ncf-bench dataset validate</c>, running pre-flight verification across dataset instances,
/// optionally writing resumable <c>summary.json</c>/<c>summary.md</c>/<c>validation.log</c> artifacts.
/// </summary>
public sealed class DatasetValidateCommand
{
    private const string LogPrefix = "[ncf-validate]";
    private const string DefaultSuiteForSummary = BenchmarkCliConstants.SuiteV1Full;
    private const string DefaultBuildConfiguration = "Release";

    private readonly IBenchmarkDatasetValidator _validator;
    private readonly IBenchmarkDatasetLoader _datasetLoader;

    public DatasetValidateCommand(IBenchmarkDatasetValidator validator, IBenchmarkDatasetLoader datasetLoader)
    {
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _datasetLoader = datasetLoader ?? throw new ArgumentNullException(nameof(datasetLoader));
    }

    public async Task<int> ExecuteAsync(
        DatasetValidateCommandOptions options,
        Action<string> writeLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);

        if (!RequiresOrchestrationMode(options))
        {
            if (string.IsNullOrWhiteSpace(options.DatasetPath))
            {
                throw new BenchmarkDatasetException("Dataset path cannot be empty.", options.DatasetPath);
            }

            writeLine($"[{BenchmarkCliConstants.ToolName}] Validating dataset '{Path.GetFullPath(options.DatasetPath)}'...");

            var filter = options.FilterInstanceIds.Count > 0 ? options.FilterInstanceIds.ToList() : null;
            var report = await _validator.ValidateAsync(
                options.DatasetPath,
                options.Category,
                filter,
                options.Limit,
                options.VerifyWithTests,
                writeLine,
                options.ManifestPath,
                options.Concurrency,
                cancellationToken).ConfigureAwait(false);

            var warningSuffix = report.WarningCount > 0
                ? $", {report.WarningCount} warning(s)"
                : string.Empty;
            writeLine($"[{BenchmarkCliConstants.ToolName}] Validation complete: {report.PassedCount}/{report.TotalCount} passed, {report.FailedCount} failed{warningSuffix}.");
            return report.AllPassed ? BenchmarkCliConstants.ExitSuccess : BenchmarkCliConstants.ExitFailure;
        }

        return await ExecuteOrchestratedAsync(options, writeLine, cancellationToken).ConfigureAwait(false);
    }

    internal static bool RequiresOrchestrationMode(DatasetValidateCommandOptions options) =>
        options.WriteSummary ||
        !string.IsNullOrWhiteSpace(options.OutputDirectory) ||
        !string.IsNullOrWhiteSpace(options.ResumeFrom) ||
        options.LanguageFilters.Count > 0 ||
        options.StopOnFailure ||
        !string.IsNullOrWhiteSpace(options.SuiteName);

    internal static bool ResolveEffectiveVerifyWithTests(DatasetValidateCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.VerifyFlagExplicit)
        {
            return options.VerifyWithTests;
        }

        if (!string.IsNullOrWhiteSpace(options.ResumeFrom))
        {
            var loadedResume = BenchmarkDatasetValidationSummaryWriter.LoadResumeSummary(options.ResumeFrom);
            return loadedResume.VerifyWithTests ?? options.VerifyWithTests;
        }

        return options.VerifyWithTests;
    }

    internal static ResolvedValidationContext ResolveValidationContext(DatasetValidateCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var suite = string.IsNullOrWhiteSpace(options.SuiteName)
            ? DefaultSuiteForSummary
            : options.SuiteName.Trim();
        var dataset = string.IsNullOrWhiteSpace(options.DatasetPath) ? string.Empty : options.DatasetPath.Trim();
        var manifest = string.IsNullOrWhiteSpace(options.ManifestPath) ? string.Empty : options.ManifestPath.Trim();

        var resultsById = new Dictionary<string, BenchmarkDatasetValidationSummaryWriter.ValidationSummaryEntry>(StringComparer.OrdinalIgnoreCase);
        var resumePassedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string resolvedResumeDir = string.Empty;
        bool manifestResolvedFromResume = false;
        bool? prevVerifyWithTests = null;
        BenchmarkDatasetValidationSummaryWriter.LoadedValidationResumeState? loadedResume = null;
        bool suiteChangedFromResume = false;

        if (!string.IsNullOrWhiteSpace(options.ResumeFrom))
        {
            loadedResume = BenchmarkDatasetValidationSummaryWriter.LoadResumeSummary(options.ResumeFrom);
            resolvedResumeDir = loadedResume.ResumeDirectory;
            if (!options.SuiteExplicit && !string.IsNullOrWhiteSpace(loadedResume.Suite))
            {
                suite = loadedResume.Suite;
            }
            else if (options.SuiteExplicit &&
                     !string.IsNullOrWhiteSpace(loadedResume.Suite) &&
                     !string.Equals(suite, loadedResume.Suite, StringComparison.OrdinalIgnoreCase))
            {
                suiteChangedFromResume = true;
            }

            if (!options.DatasetExplicit && !suiteChangedFromResume && !string.IsNullOrWhiteSpace(loadedResume.Dataset))
            {
                dataset = loadedResume.Dataset;
            }

            if (!options.ManifestExplicit && !options.DatasetExplicit && !suiteChangedFromResume && loadedResume.HasManifestProperty)
            {
                manifest = loadedResume.Manifest;
                manifestResolvedFromResume = true;
            }

            prevVerifyWithTests = loadedResume.VerifyWithTests;
            foreach (var kvp in loadedResume.PassedById)
            {
                resumePassedIds.Add(kvp.Key);
                resultsById[kvp.Key] = kvp.Value;
            }
        }

        bool verifyWithTests = options.VerifyFlagExplicit
            ? options.VerifyWithTests
            : prevVerifyWithTests ?? options.VerifyWithTests;

        if (prevVerifyWithTests == false && verifyWithTests)
        {
            throw new BenchmarkDatasetException(
                "Cannot resume a --no-verify validation summary with --verify; start a fresh --verify validation run instead.",
                resolvedResumeDir);
        }

        var defaultRoot = BenchmarkPaths.GetDefaultBenchmarkRoot();
        var defaultDatasetsDir = Path.Combine(defaultRoot, BenchmarkPaths.DatasetsSubdir);
        if (string.IsNullOrWhiteSpace(dataset))
        {
            dataset = Path.Combine(defaultDatasetsDir, $"{suite}{BenchmarkDatasetConstants.JsonlExtension}");
        }

        if (!File.Exists(dataset))
        {
            throw new BenchmarkDatasetException(
                $"Benchmark dataset not found: {dataset}. Materialize it locally as documented in benchmarks/datasets/README.md before running golden validation.",
                dataset);
        }

        dataset = Path.GetFullPath(dataset);
        var datasetStem = Path.GetFileNameWithoutExtension(dataset);
        if (options.DatasetExplicit && !options.SuiteExplicit &&
            (string.IsNullOrEmpty(resolvedResumeDir) ||
             (loadedResume != null && !string.IsNullOrWhiteSpace(loadedResume.Dataset) && !pathComparer.Equals(dataset, Path.GetFullPath(loadedResume.Dataset)))))
        {
            if (!string.IsNullOrWhiteSpace(datasetStem))
            {
                suite = datasetStem;
            }
        }

        var defaultSuiteDataset = Path.GetFullPath(Path.Combine(defaultDatasetsDir, $"{suite}{BenchmarkDatasetConstants.JsonlExtension}"));
        bool useDatasetFlag = options.DatasetExplicit ||
                              string.IsNullOrWhiteSpace(suite) ||
                              !pathComparer.Equals(dataset, defaultSuiteDataset);

        var manifestDir = DatasetBuildCommand.ResolveManifestDirectory(options.ManifestDirectory);
        if (string.IsNullOrWhiteSpace(manifest) && !manifestResolvedFromResume)
        {
            var manifestSuite = options.DatasetExplicit && !options.SuiteExplicit
                ? datasetStem
                : suite;
            if (!string.IsNullOrWhiteSpace(manifestSuite))
            {
                var datasetDir = Path.GetDirectoryName(dataset);
                var adjacentManifest = !string.IsNullOrWhiteSpace(datasetDir) &&
                                       (!options.SuiteExplicit || string.Equals(manifestSuite, datasetStem, StringComparison.OrdinalIgnoreCase))
                    ? Path.Combine(datasetDir, $"{manifestSuite}{BenchmarkDatasetConstants.ManifestFileSuffix}")
                    : null;

                if (!string.IsNullOrWhiteSpace(adjacentManifest) && File.Exists(adjacentManifest))
                {
                    manifest = Path.GetFullPath(adjacentManifest);
                }
                else
                {
                    var repoManifest = Path.Combine(manifestDir, $"{manifestSuite}{BenchmarkDatasetConstants.ManifestFileSuffix}");
                    if (File.Exists(repoManifest))
                    {
                        manifest = Path.GetFullPath(repoManifest);
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(manifest))
        {
            if (!File.Exists(manifest))
            {
                throw new BenchmarkDatasetException($"Benchmark manifest not found: {manifest}", manifest);
            }

            manifest = Path.GetFullPath(manifest);
        }

        var defaultRepoManifest = !string.IsNullOrWhiteSpace(suite)
            ? Path.GetFullPath(Path.Combine(manifestDir, $"{suite}{BenchmarkDatasetConstants.ManifestFileSuffix}"))
            : string.Empty;
        bool emitManifestFlag = options.ManifestExplicit ||
                                (!string.IsNullOrWhiteSpace(manifest) &&
                                 (string.IsNullOrWhiteSpace(defaultRepoManifest) || !pathComparer.Equals(manifest, defaultRepoManifest)));

        bool hasNarrowingFilter = options.Category.HasValue ||
                                  options.LanguageFilters.Count > 0 ||
                                  options.FilterInstanceIds.Count > 0 ||
                                  options.Limit.HasValue;

        bool targetChangedFromResume = loadedResume != null &&
            ((!string.IsNullOrWhiteSpace(loadedResume.Dataset) && !pathComparer.Equals(dataset, Path.GetFullPath(loadedResume.Dataset))) ||
             (loadedResume.HasManifestProperty && !pathComparer.Equals(manifest, string.IsNullOrWhiteSpace(loadedResume.Manifest) ? string.Empty : Path.GetFullPath(loadedResume.Manifest))) ||
             (loadedResume.VerifyWithTests.HasValue && loadedResume.VerifyWithTests.Value != verifyWithTests) ||
             suiteChangedFromResume ||
             (!string.IsNullOrWhiteSpace(loadedResume.Suite) && !string.Equals(suite, loadedResume.Suite, StringComparison.OrdinalIgnoreCase)));

        bool persistArtifacts = options.WriteSummary ||
                                !string.IsNullOrWhiteSpace(options.OutputDirectory) ||
                                !string.IsNullOrWhiteSpace(options.ResumeFrom);

        string outDir;
        if (!string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            outDir = Path.GetFullPath(options.OutputDirectory.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(resolvedResumeDir) && !hasNarrowingFilter && !targetChangedFromResume)
        {
            outDir = resolvedResumeDir;
        }
        else
        {
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var safeSuite = RunBenchmarkCommand.FormatSafeSlug(suite, fallback: "validation");
            outDir = Path.GetFullPath(Path.Combine(defaultRoot, BenchmarkPaths.ValidationsSubdir, $"{safeSuite}-{timestamp}"));
        }

        return new ResolvedValidationContext
        {
            Suite = suite,
            DatasetPath = dataset,
            ManifestPath = manifest,
            UseDatasetFlag = useDatasetFlag,
            EmitManifestFlag = emitManifestFlag,
            VerifyWithTests = verifyWithTests,
            PersistArtifacts = persistArtifacts,
            OutDirectory = outDir,
            BuildConfiguration = string.IsNullOrWhiteSpace(options.BuildConfiguration) ? DefaultBuildConfiguration : options.BuildConfiguration.Trim(),
            ResumePassedIds = resumePassedIds,
            ResultsById = resultsById
        };
    }

    private async Task<int> ExecuteOrchestratedAsync(
        DatasetValidateCommandOptions options,
        Action<string> writeLine,
        CancellationToken cancellationToken)
    {
        var context = ResolveValidationContext(options);

        var logPath = Path.Combine(context.OutDirectory, BenchmarkPaths.ValidationLogFileName);
        var summaryJsonPath = Path.Combine(context.OutDirectory, BenchmarkPaths.ValidationSummaryJsonFileName);
        var summaryMdPath = Path.Combine(context.OutDirectory, BenchmarkPaths.SummaryFileName);

        var syncMessages = new List<string>();
        var allInstances = !string.IsNullOrWhiteSpace(context.ManifestPath)
            ? await _datasetLoader.LoadAsync(
                context.DatasetPath,
                categoryOverride: null,
                context.ManifestPath,
                msg => syncMessages.Add(msg),
                cancellationToken).ConfigureAwait(false)
            : await _datasetLoader.LoadRawAsync(
                context.DatasetPath,
                categoryOverride: null,
                cancellationToken).ConfigureAwait(false);

        if (options.FilterInstanceIds.Count > 0)
        {
            var availableIds = allInstances.Select(i => i.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = options.FilterInstanceIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => !availableIds.Contains(id))
                .ToList();
            if (missing.Count > 0)
            {
                throw new BenchmarkDatasetException(
                    $"Requested --filter instance_id(s) not found in '{context.DatasetPath}': {string.Join(", ", missing)}.",
                    context.DatasetPath,
                    missing[0]);
            }
        }

        var filterSet = options.FilterInstanceIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var languageSet = options.LanguageFilters
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(BenchmarkLanguages.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selectedInstances = new List<BenchmarkInstance>();
        foreach (var inst in allInstances)
        {
            if (options.Category.HasValue &&
                inst.ResolveEffectiveCategory(categoryOverride: null) != options.Category.Value)
            {
                continue;
            }

            if (languageSet.Count > 0 &&
                !languageSet.Contains(BenchmarkLanguages.Normalize(inst.Language)))
            {
                continue;
            }

            if (filterSet.Count > 0 && !filterSet.Contains(inst.InstanceId))
            {
                continue;
            }

            selectedInstances.Add(inst);
            if (options.Limit.HasValue && selectedInstances.Count >= options.Limit.Value)
            {
                break;
            }
        }

        if (selectedInstances.Count == 0)
        {
            throw new BenchmarkDatasetException(
                "No dataset instances matched the requested filters (--category, --language, --filter).",
                context.DatasetPath);
        }

        var pendingInstances = new List<BenchmarkInstance>();
        int resumedSkipped = 0;
        foreach (var inst in selectedInstances)
        {
            if (context.ResumePassedIds.Contains(inst.InstanceId))
            {
                resumedSkipped++;
            }
            else
            {
                pendingInstances.Add(inst);
            }
        }

        var startedUtc = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        if (context.PersistArtifacts)
        {
            Directory.CreateDirectory(context.OutDirectory);
            writeLine($"OUT_DIR={context.OutDirectory}");
        }

        var headerLines = new[]
        {
            "========================================================================",
            $"{LogPrefix} Started UTC: {startedUtc}",
            $"{LogPrefix} Suite:       {context.Suite}",
            $"{LogPrefix} Dataset:     {context.DatasetPath}",
            $"{LogPrefix} Manifest:    {(string.IsNullOrWhiteSpace(context.ManifestPath) ? "(none)" : context.ManifestPath)}",
            $"{LogPrefix} Mode:        {(context.VerifyWithTests ? "verify (containerized tests)" : "no-verify (patch & frontmatter only)")}",
            $"{LogPrefix} Selected:    {selectedInstances.Count} | Resumed/Skipped: {resumedSkipped} | To Run: {pendingInstances.Count} | Concurrency: {options.Concurrency}",
            "========================================================================"
        };

        foreach (var hl in headerLines)
        {
            writeLine(hl);
        }

        if (context.PersistArtifacts)
        {
            BenchmarkDatasetValidationSummaryWriter.AppendLogLines(logPath, headerLines);
        }

        if (syncMessages.Count > 0)
        {
            foreach (var msg in syncMessages)
            {
                writeLine(msg);
            }

            if (context.PersistArtifacts)
            {
                BenchmarkDatasetValidationSummaryWriter.AppendLogLines(logPath, syncMessages);
            }
        }

        var latestStats = context.PersistArtifacts
            ? BenchmarkDatasetValidationSummaryWriter.WriteSummaries(
                summaryJsonPath,
                summaryMdPath,
                context.Suite,
                context.DatasetPath,
                context.ManifestPath,
                context.UseDatasetFlag,
                context.EmitManifestFlag,
                context.VerifyWithTests,
                context.BuildConfiguration,
                startedUtc,
                context.OutDirectory,
                selectedInstances,
                context.ResultsById,
                options.Concurrency,
                options.RerunCommandPrefix)
            : BenchmarkDatasetValidationSummaryWriter.BuildStats(selectedInstances, context.ResultsById);

        var stopwatch = Stopwatch.StartNew();
        object ioLock = new();

        if (pendingInstances.Count > 0)
        {
            await _validator.ValidateInstancesAsync(
                context.DatasetPath,
                pendingInstances,
                categoryOverride: null,
                context.VerifyWithTests,
                options.Concurrency,
                options.StopOnFailure,
                line =>
                {
                    lock (ioLock)
                    {
                        writeLine(line);
                        if (context.PersistArtifacts)
                        {
                            BenchmarkDatasetValidationSummaryWriter.AppendLogLines(logPath, [line]);
                        }
                    }
                },
                result =>
                {
                    lock (ioLock)
                    {
                        context.ResultsById[result.InstanceId] = new BenchmarkDatasetValidationSummaryWriter.ValidationSummaryEntry
                        {
                            InstanceId = result.InstanceId,
                            Category = result.Category.ToString(),
                            Language = result.Language,
                            Repo = result.Repo,
                            Status = result.Passed
                                ? BenchmarkDatasetValidationSummaryWriter.StatusPassed
                                : BenchmarkDatasetValidationSummaryWriter.StatusFailed,
                            DurationMs = result.DurationMs,
                            Resumed = false,
                            Detail = result.Passed ? (result.Summary ?? string.Empty) : (result.ErrorMessage ?? string.Empty)
                        };

                        latestStats = context.PersistArtifacts
                            ? BenchmarkDatasetValidationSummaryWriter.WriteSummaries(
                                summaryJsonPath,
                                summaryMdPath,
                                context.Suite,
                                context.DatasetPath,
                                context.ManifestPath,
                                context.UseDatasetFlag,
                                context.EmitManifestFlag,
                                context.VerifyWithTests,
                                context.BuildConfiguration,
                                startedUtc,
                                context.OutDirectory,
                                selectedInstances,
                                context.ResultsById,
                                options.Concurrency,
                                options.RerunCommandPrefix)
                            : BenchmarkDatasetValidationSummaryWriter.BuildStats(selectedInstances, context.ResultsById);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        stopwatch.Stop();

        bool abortedEarly = options.StopOnFailure && latestStats.Failed > 0 && latestStats.Pending > 0;
        if (abortedEarly)
        {
            var stopMsg = $"{LogPrefix} Stopping early (--stop-on-failure) after failure.";
            writeLine(stopMsg);
            if (context.PersistArtifacts)
            {
                BenchmarkDatasetValidationSummaryWriter.AppendLogLines(logPath, [stopMsg]);
            }
        }

        writeLine(string.Empty);
        writeLine("========================================================================");
        writeLine($"{LogPrefix} Validation Complete ({BenchmarkDatasetValidationSummaryWriter.FormatDurationText(stopwatch.ElapsedMilliseconds)})");
        writeLine($"  Selected: {latestStats.Total} | Passed: {latestStats.Passed} | Failed: {latestStats.Failed} | Pending: {latestStats.Pending} | Resumed: {latestStats.ResumedSkipped}");
        writeLine("  By Category:");
        foreach (var g in latestStats.ByCategory)
        {
            writeLine(string.Format(CultureInfo.InvariantCulture, "    - {0,-15} {1}/{2} passed ({3} failed, {4} pending)", g.Key, g.Passed, g.Total, g.Failed, g.Pending));
        }

        writeLine("  By Language:");
        foreach (var g in latestStats.ByLanguage)
        {
            writeLine(string.Format(CultureInfo.InvariantCulture, "    - {0,-15} {1}/{2} passed ({3} failed, {4} pending)", g.Key, g.Passed, g.Total, g.Failed, g.Pending));
        }

        if (latestStats.Failed > 0)
        {
            writeLine("  Failed Instances:");
            foreach (var f in latestStats.FailedResults)
            {
                writeLine($"    - {f.InstanceId} ({f.Category}, {f.Language}): {f.Detail}");
            }

            var failedCsv = string.Join(",", latestStats.FailedResults.Select(f => f.InstanceId));
            var rerunCmd = BenchmarkDatasetValidationSummaryWriter.FormatRerunCommand(
                options.RerunCommandPrefix,
                context.Suite,
                context.DatasetPath,
                context.ManifestPath,
                context.UseDatasetFlag,
                context.EmitManifestFlag,
                context.VerifyWithTests,
                filterCsv: failedCsv,
                resumeDir: null,
                concurrency: options.Concurrency);
            var resumeCmd = BenchmarkDatasetValidationSummaryWriter.FormatRerunCommand(
                options.RerunCommandPrefix,
                context.Suite,
                context.DatasetPath,
                context.ManifestPath,
                context.UseDatasetFlag,
                context.EmitManifestFlag,
                context.VerifyWithTests,
                filterCsv: null,
                resumeDir: context.OutDirectory,
                concurrency: options.Concurrency);

            writeLine(string.Empty);
            writeLine("  Rerun failed only:");
            writeLine($"    {rerunCmd}");
            writeLine("  Resume remaining/failed:");
            writeLine($"    {resumeCmd}");
        }

        if (context.PersistArtifacts)
        {
            writeLine($"  Summary JSON: {summaryJsonPath}");
            writeLine($"  Summary MD:   {summaryMdPath}");
            writeLine($"  Full Log:     {logPath}");
        }
        writeLine("========================================================================");

        return (latestStats.Failed > 0 || latestStats.Pending > 0 || abortedEarly)
            ? BenchmarkCliConstants.ExitFailure
            : BenchmarkCliConstants.ExitSuccess;
    }

    internal sealed class ResolvedValidationContext
    {
        public required string Suite { get; init; }
        public required string DatasetPath { get; init; }
        public required string ManifestPath { get; init; }
        public bool UseDatasetFlag { get; init; }
        public bool EmitManifestFlag { get; init; }
        public bool VerifyWithTests { get; init; }
        public bool PersistArtifacts { get; init; }
        public required string OutDirectory { get; init; }
        public required string BuildConfiguration { get; init; }
        public required HashSet<string> ResumePassedIds { get; init; }
        public required Dictionary<string, BenchmarkDatasetValidationSummaryWriter.ValidationSummaryEntry> ResultsById { get; init; }
    }
}
