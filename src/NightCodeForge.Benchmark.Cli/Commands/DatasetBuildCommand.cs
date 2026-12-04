using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Commands;

/// <summary>
/// Executes <c>ncf-bench dataset build</c>, downloading (and caching) upstream HuggingFace
/// benchmark datasets, converting CSV/Parquet to canonical JSONL, and importing/merging suites.
/// </summary>
public sealed class DatasetBuildCommand
{
    private const string LogPrefix = "[ncf-datasets]";

    private readonly IBenchmarkDatasetImporterRegistry _importerRegistry;
    private readonly IBenchmarkDatasetLoader _datasetLoader;
    private readonly IBenchmarkDatasetFileDownloader _downloader;

    public DatasetBuildCommand(
        IBenchmarkDatasetImporterRegistry importerRegistry,
        IBenchmarkDatasetLoader datasetLoader,
        IBenchmarkDatasetFileDownloader downloader)
    {
        _importerRegistry = importerRegistry ?? throw new ArgumentNullException(nameof(importerRegistry));
        _datasetLoader = datasetLoader ?? throw new ArgumentNullException(nameof(datasetLoader));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
    }

    public async Task<int> ExecuteAsync(
        DatasetBuildCommandOptions options,
        Action<string> writeLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);

        if (options.RefreshRaw && options.NoDownload)
        {
            throw new BenchmarkDatasetException(
                $"Options '{BenchmarkCliConstants.OptionRefreshRaw}' and '{BenchmarkCliConstants.OptionNoDownload}' are mutually exclusive.");
        }

        var targetSuites = ResolveTargetSuites(options.Suite);
        var manifestDir = ResolveManifestDirectory(options.ManifestDirectory);

        var loadedManifests = new Dictionary<string, (string Path, BenchmarkDatasetManifest Manifest)>(StringComparer.OrdinalIgnoreCase);
        foreach (var suite in targetSuites)
        {
            var manifestPath = Path.Combine(manifestDir, $"{suite}{BenchmarkDatasetConstants.ManifestFileSuffix}");
            if (!File.Exists(manifestPath))
            {
                throw new BenchmarkDatasetException($"Manifest not found: '{manifestPath}'.", manifestPath);
            }

            var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            loadedManifests[suite] = (manifestPath, manifest);
        }

        var defaultRoot = BenchmarkPaths.GetDefaultBenchmarkRoot();
        var rawDir = string.IsNullOrWhiteSpace(options.RawDirectory)
            ? Path.Combine(defaultRoot, BenchmarkPaths.RawDatasetsSubdir)
            : Path.GetFullPath(options.RawDirectory.Trim());
        var outDir = string.IsNullOrWhiteSpace(options.OutputDirectory)
            ? Path.Combine(defaultRoot, BenchmarkPaths.DatasetsSubdir)
            : Path.GetFullPath(options.OutputDirectory.Trim());

        Directory.CreateDirectory(rawDir);
        Directory.CreateDirectory(outDir);

        var neededSources = new List<string>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var suite in targetSuites)
        {
            foreach (var src in GetImplementationSources(loadedManifests[suite].Manifest))
            {
                if (seenSources.Add(src))
                {
                    neededSources.Add(src);
                }
            }
        }

        foreach (var src in neededSources)
        {
            await EnsureRawJsonlAsync(src, rawDir, options.RefreshRaw, options.NoDownload, writeLine, cancellationToken)
                .ConfigureAwait(false);
        }

        var importCommand = new DatasetImportCommand(_importerRegistry);
        var mergeCommand = new DatasetMergeCommand(_datasetLoader);
        var builtFiles = new List<string>(targetSuites.Count);

        foreach (var suite in targetSuites)
        {
            var (manifestPath, manifest) = loadedManifests[suite];
            var mergeOptions = new DatasetMergeCommandOptions
            {
                ManifestPath = manifestPath,
                OutputPath = Path.Combine(outDir, $"{suite}{BenchmarkDatasetConstants.JsonlExtension}")
            };

            foreach (var src in GetImplementationSources(manifest))
            {
                if (!BenchmarkCliArgumentParser.TryParseDatasetSource(src, out var parsedSource))
                {
                    throw new BenchmarkDatasetException($"Unsupported external dataset source '{src}' in manifest '{manifestPath}'.", manifestPath);
                }

                var suffix = GetSplitSuffixForSource(src);
                var splitOut = Path.Combine(outDir, $"{suite}-{suffix}{BenchmarkDatasetConstants.JsonlExtension}");
                var rawInput = Path.Combine(rawDir, $"{src}{BenchmarkDatasetConstants.JsonlExtension}");

                writeLine($"{LogPrefix} Importing '{src}' for '{suite}' -> '{splitOut}'...");
                await importCommand.ExecuteAsync(
                    new DatasetImportCommandOptions
                    {
                        Source = parsedSource,
                        InputPath = rawInput,
                        ManifestPath = manifestPath,
                        OutputPath = splitOut
                    },
                    writeLine,
                    cancellationToken).ConfigureAwait(false);

                mergeOptions.InputPaths.Add(splitOut);
            }

            writeLine($"{LogPrefix} Merging suite '{suite}' -> '{mergeOptions.OutputPath}'...");
            await mergeCommand.ExecuteAsync(mergeOptions, writeLine, cancellationToken).ConfigureAwait(false);
            builtFiles.Add(mergeOptions.OutputPath);
        }

        writeLine($"{LogPrefix} Materialized datasets:");
        foreach (var builtFile in builtFiles)
        {
            var lineCount = File.ReadLines(builtFile).Count();
            writeLine($"{LogPrefix}   {builtFile} ({lineCount} instances)");
        }

        return BenchmarkCliConstants.ExitSuccess;
    }

    internal static IReadOnlyList<string> ResolveTargetSuites(string? rawSuite)
    {
        var suite = string.IsNullOrWhiteSpace(rawSuite)
            ? BenchmarkCliConstants.SuiteAll
            : rawSuite.Trim().ToLowerInvariant();

        return suite switch
        {
            BenchmarkCliConstants.SuiteAll => [BenchmarkCliConstants.SuiteV1Smoke, BenchmarkCliConstants.SuiteV1Full],
            BenchmarkCliConstants.SuiteV1Smoke => [BenchmarkCliConstants.SuiteV1Smoke],
            BenchmarkCliConstants.SuiteV1Full => [BenchmarkCliConstants.SuiteV1Full],
            _ => throw new BenchmarkDatasetException(
                $"Invalid suite '{rawSuite}'. Expected '{BenchmarkCliConstants.SuiteV1Smoke}', '{BenchmarkCliConstants.SuiteV1Full}', or '{BenchmarkCliConstants.SuiteAll}'.")
        };
    }

    internal static string ResolveManifestDirectory(string? explicitManifestDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitManifestDirectory))
        {
            var fullDir = Path.GetFullPath(explicitManifestDirectory.Trim());
            if (!Directory.Exists(fullDir))
            {
                throw new BenchmarkDatasetException($"Manifest directory not found: '{fullDir}'.", fullDir);
            }

            return fullDir;
        }

        foreach (var startDir in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var discovered = SearchUpwardForManifestDirectory(startDir);
            if (discovered != null)
            {
                return discovered;
            }
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), BenchmarkPaths.DefaultRootSubdir, BenchmarkPaths.DatasetsSubdir));
    }

    private static string? SearchUpwardForManifestDirectory(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        var current = new DirectoryInfo(startDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, BenchmarkPaths.DefaultRootSubdir, BenchmarkPaths.DatasetsSubdir);
            if (Directory.Exists(candidate) &&
                Directory.EnumerateFiles(candidate, "*" + BenchmarkDatasetConstants.ManifestFileSuffix).Any())
            {
                return candidate;
            }

            current = current.Parent;
        }

        return null;
    }

    internal static IReadOnlyList<string> GetImplementationSources(BenchmarkDatasetManifest manifest)
    {
        var sources = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            if (entry.Category is not (null or BenchmarkProblemCategory.Implementation))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Source))
            {
                continue;
            }

            var trimmed = entry.Source.Trim();
            if (seen.Add(trimmed))
            {
                sources.Add(trimmed);
            }
        }

        return sources;
    }

    internal static string GetSplitSuffixForSource(string sourceName) => sourceName switch
    {
        BenchmarkDatasetConstants.SourceSweSharpBench => BenchmarkDatasetConstants.SplitSuffixCSharp,
        BenchmarkDatasetConstants.SourceSweBenchMultilingual => BenchmarkDatasetConstants.SplitSuffixMultilingual,
        BenchmarkDatasetConstants.SourceSweBenchVerified => BenchmarkDatasetConstants.SplitSuffixPython,
        _ => sourceName
    };

    private async Task EnsureRawJsonlAsync(
        string sourceName,
        string rawDir,
        bool refreshRaw,
        bool noDownload,
        Action<string> writeLine,
        CancellationToken cancellationToken)
    {
        var rawJsonl = Path.Combine(rawDir, $"{sourceName}{BenchmarkDatasetConstants.JsonlExtension}");
        if (IsNonEmptyFile(rawJsonl) && !refreshRaw)
        {
            writeLine($"{LogPrefix} Using cached raw dataset '{rawJsonl}'.");
            return;
        }

        if (noDownload)
        {
            throw new BenchmarkDatasetException(
                $"Cached raw dataset missing and {BenchmarkCliConstants.OptionNoDownload} specified: '{rawJsonl}'.",
                rawJsonl);
        }

        switch (sourceName)
        {
            case BenchmarkDatasetConstants.SourceSweSharpBench:
            {
                var rawCsv = Path.Combine(rawDir, $"{sourceName}{BenchmarkDatasetConstants.CsvExtension}");
                if (!IsNonEmptyFile(rawCsv) || refreshRaw)
                {
                    writeLine($"{LogPrefix} Downloading {BenchmarkDatasetConstants.UpstreamSweSharpBenchUrl}...");
                    await _downloader.DownloadFileAsync(BenchmarkDatasetConstants.UpstreamSweSharpBenchUrl, rawCsv, cancellationToken)
                        .ConfigureAwait(false);
                }

                writeLine($"{LogPrefix} Converting '{rawCsv}' -> '{rawJsonl}'...");
                var rows = await CsvToJsonlConverter.ConvertAsync(rawCsv, rawJsonl, cancellationToken).ConfigureAwait(false);
                writeLine($"{LogPrefix} Converted {rows} rows from CSV -> '{rawJsonl}'.");
                break;
            }
            case BenchmarkDatasetConstants.SourceSweBenchMultilingual:
            {
                var rawParquet = Path.Combine(rawDir, $"{sourceName}{BenchmarkDatasetConstants.ParquetExtension}");
                if (!IsNonEmptyFile(rawParquet) || refreshRaw)
                {
                    writeLine($"{LogPrefix} Downloading {BenchmarkDatasetConstants.UpstreamSweBenchMultilingualUrl}...");
                    await _downloader.DownloadFileAsync(BenchmarkDatasetConstants.UpstreamSweBenchMultilingualUrl, rawParquet, cancellationToken)
                        .ConfigureAwait(false);
                }

                writeLine($"{LogPrefix} Converting '{rawParquet}' -> '{rawJsonl}'...");
                var rows = await ParquetToJsonlConverter.ConvertAsync(rawParquet, rawJsonl, cancellationToken).ConfigureAwait(false);
                writeLine($"{LogPrefix} Converted {rows} rows from Parquet -> '{rawJsonl}'.");
                break;
            }
            case BenchmarkDatasetConstants.SourceSweBenchVerified:
            {
                var rawParquet = Path.Combine(rawDir, $"{sourceName}{BenchmarkDatasetConstants.ParquetExtension}");
                if (!IsNonEmptyFile(rawParquet) || refreshRaw)
                {
                    writeLine($"{LogPrefix} Downloading {BenchmarkDatasetConstants.UpstreamSweBenchVerifiedUrl}...");
                    await _downloader.DownloadFileAsync(BenchmarkDatasetConstants.UpstreamSweBenchVerifiedUrl, rawParquet, cancellationToken)
                        .ConfigureAwait(false);
                }

                writeLine($"{LogPrefix} Converting '{rawParquet}' -> '{rawJsonl}'...");
                var rows = await ParquetToJsonlConverter.ConvertAsync(rawParquet, rawJsonl, cancellationToken).ConfigureAwait(false);
                writeLine($"{LogPrefix} Converted {rows} rows from Parquet -> '{rawJsonl}'.");
                break;
            }
            default:
                throw new BenchmarkDatasetException(
                    $"No automatic upstream download configured for dataset source '{sourceName}'. Place '{rawJsonl}' manually or use {BenchmarkCliConstants.OptionNoDownload} after providing it.",
                    rawJsonl);
        }
    }

    private static bool IsNonEmptyFile(string path) =>
        File.Exists(path) && new FileInfo(path).Length > 0;
}
