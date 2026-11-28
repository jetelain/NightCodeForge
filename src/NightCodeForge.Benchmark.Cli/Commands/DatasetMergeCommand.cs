using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;

namespace NightCodeForge.Benchmark.Cli.Commands;

/// <summary>
/// Executes <c>ncf-bench dataset merge</c>, assembling multiple clean JSONL dataset inputs (plus
/// sibling crafted review files in the manifest directory) in exact manifest order and writing UTF-8
/// without BOM output after verifying zero mojibake corruption.
/// </summary>
public sealed class DatasetMergeCommand
{
    private readonly IBenchmarkDatasetLoader _datasetLoader;

    public DatasetMergeCommand(IBenchmarkDatasetLoader datasetLoader)
    {
        _datasetLoader = datasetLoader ?? throw new ArgumentNullException(nameof(datasetLoader));
    }

    public async Task<int> ExecuteAsync(
        DatasetMergeCommandOptions options,
        Action<string> writeLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);

        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            throw new BenchmarkDatasetException("Output dataset path cannot be empty.", options.OutputPath);
        }

        if (options.InputPaths.Count == 0)
        {
            throw new BenchmarkDatasetException("At least one merge input path must be specified.", options.ManifestPath);
        }

        var manifest = await BenchmarkDatasetManifestLoader.LoadAsync(options.ManifestPath, cancellationToken).ConfigureAwait(false);
        var manifestFullPath = Path.GetFullPath(options.ManifestPath);
        var manifestDir = Path.GetDirectoryName(manifestFullPath) ?? Directory.GetCurrentDirectory();

        var instancesById = new Dictionary<string, (BenchmarkInstance Instance, string SourcePath)>(StringComparer.OrdinalIgnoreCase);
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var loadedPaths = new HashSet<string>(pathComparer);

        foreach (var rawInputPath in options.InputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawInputPath))
            {
                throw new BenchmarkDatasetException("Merge input path cannot be empty.", rawInputPath);
            }

            var fullInputPath = Path.GetFullPath(rawInputPath.Trim());
            if (!loadedPaths.Add(fullInputPath))
            {
                continue;
            }

            var loaded = await _datasetLoader.LoadRawAsync(
                fullInputPath,
                categoryOverride: null,
                cancellationToken).ConfigureAwait(false);

            foreach (var instance in loaded)
            {
                if (!instancesById.TryAdd(instance.InstanceId, (instance, fullInputPath)))
                {
                    throw new BenchmarkDatasetException(
                        $"Duplicate instance_id '{instance.InstanceId}' found across explicit merge inputs (while loading '{fullInputPath}').",
                        fullInputPath,
                        instance.InstanceId);
                }
            }
        }

        var craftedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var craftedFileName in new[]
                 {
                     BenchmarkDatasetConstants.CraftedCodeReviewFileName,
                     BenchmarkDatasetConstants.CraftedTaskReviewFileName
                 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var siblingPath = Path.GetFullPath(Path.Combine(manifestDir, craftedFileName));
            if (!File.Exists(siblingPath) || !loadedPaths.Add(siblingPath))
            {
                continue;
            }

            var craftedInstances = await _datasetLoader.LoadRawAsync(
                siblingPath,
                categoryOverride: null,
                cancellationToken).ConfigureAwait(false);

            foreach (var instance in craftedInstances)
            {
                if (!craftedIds.Add(instance.InstanceId))
                {
                    throw new BenchmarkDatasetException(
                        $"Duplicate instance_id '{instance.InstanceId}' found across sibling crafted dataset files (while loading '{siblingPath}').",
                        siblingPath,
                        instance.InstanceId);
                }

                instancesById.TryAdd(instance.InstanceId, (instance, siblingPath));
            }
        }

        var merged = new List<BenchmarkInstance>(manifest.Entries.Count);
        var missingIds = new List<string>();

        foreach (var entry in manifest.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!instancesById.TryGetValue(entry.InstanceId, out var loadedEntry))
            {
                missingIds.Add(entry.InstanceId);
                continue;
            }

            var (raw, sourcePath) = loadedEntry;
            var effective = BenchmarkDatasetLoader.ApplyManifestEntryOverrides(raw, entry);
            var validationSourcePath = ReferenceEquals(effective, raw) ? sourcePath : options.ManifestPath;

            BenchmarkDatasetLoader.ValidateCategoryRequirements(
                effective.ResolveEffectiveCategory(categoryOverride: null),
                validationSourcePath,
                effective.InstanceId,
                effective.CandidatePatch,
                effective.TaskSpecification,
                effective.ExpectedVerdict,
                effective.ExpectedDifficulty);
            BenchmarkDatasetEncodingGuard.ValidateOrThrow(effective, validationSourcePath);
            merged.Add(effective);
        }

        if (missingIds.Count > 0)
        {
            throw new BenchmarkDatasetException(
                $"Manifest '{manifest.SuiteName}' references {missingIds.Count} instance_id(s) missing from merge inputs: {string.Join(", ", missingIds)}.",
                options.ManifestPath,
                missingIds[0]);
        }

        await BenchmarkDatasetJsonlWriter.WriteAsync(options.OutputPath, merged, cancellationToken).ConfigureAwait(false);

        writeLine($"[{BenchmarkCliConstants.ToolName}] Merged {merged.Count} instance(s) for manifest '{manifest.SuiteName}' -> {Path.GetFullPath(options.OutputPath)}");
        return BenchmarkCliConstants.ExitSuccess;
    }
}
