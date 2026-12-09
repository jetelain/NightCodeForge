using System.Globalization;
using System.Text.RegularExpressions;
using NightCodeForge.Benchmark.Cli.Cli;
using NightCodeForge.Benchmark.Cli.Datasets;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Reporting;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Benchmark.Cli.Commands;

/// <summary>
/// Executes <c>ncf-bench run</c>, invoking <see cref="ICrucibleBenchmarkRunner"/> and writing
/// <c>results.json</c>, <c>summary.md</c>, transcripts, and <c>predictions.jsonl</c>.
/// </summary>
public sealed class RunBenchmarkCommand
{
    private const string DefaultModelSlug = "model";
    private const int MaxModelSlugLength = 48;
    private const int MultiModelPrimarySlugMaxLength = 38;
    private const string CandidatesFileSuffix = ".candidates";
    private const string TimestampFormat = "yyyyMMdd-HHmmss";

    private readonly ICrucibleBenchmarkRunner _runner;
    private readonly Func<string, string?> _getEnvironmentVariable;

    public RunBenchmarkCommand(ICrucibleBenchmarkRunner runner)
        : this(runner, Environment.GetEnvironmentVariable)
    {
    }

    internal RunBenchmarkCommand(ICrucibleBenchmarkRunner runner, Func<string, string?> getEnvironmentVariable)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
    }

    public async Task<int> ExecuteAsync(
        RunCommandOptions options,
        IReadOnlyList<BenchmarkModelCandidate> candidates,
        Action<string> writeLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(writeLine);

        var suiteName = ResolveSuiteName(options);
        var endpoint = ResolveEndpoint(options.Provider, options.Endpoint, options.ProviderDefaultEndpoint);
        var outputDir = ResolveOutputDirectory(options, suiteName);
        var judgeConfig = BuildJudgeConfig(options, endpoint);

        var request = new BenchmarkRunRequest
        {
            SuiteName = suiteName,
            DatasetPath = Path.GetFullPath(options.DatasetPath),
            ManifestPath = string.IsNullOrWhiteSpace(options.ManifestPath) ? null : Path.GetFullPath(options.ManifestPath),
            OutputDirectory = outputDir,
            CategoryOverride = options.Category,
            InstanceIdFilter = options.FilterInstanceIds.Count > 0 ? options.FilterInstanceIds.ToList() : null,
            MaxInstances = options.Limit,
            Candidates = candidates,
            IncludeHints = options.IncludeHints,
            VerifyWithTests = options.VerifyWithTests,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            Concurrency = options.Concurrency,
            JudgeConfig = judgeConfig,
            ResumeFromDir = string.IsNullOrWhiteSpace(options.ResumeFromDir) ? null : Path.GetFullPath(options.ResumeFromDir),
            ProviderType = options.Provider,
            Endpoint = endpoint,
            DisqualifyOnAntiCheat = options.DisqualifyOnAntiCheat,
            ProgressCallback = writeLine
        };

        writeLine($"OUT_DIR={outputDir}");
        writeLine($"[{BenchmarkCliConstants.ToolName}] Running suite '{suiteName}' against {candidates.Count} candidate(s) using {options.Provider} ({endpoint})...");

        var report = await _runner.RunAsync(request, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(outputDir);
        var summaryMarkdown = BenchmarkReportFormatter.FormatSingleRun(report, ReportOutputFormat.Markdown);
        var summaryPath = Path.Combine(outputDir, BenchmarkPaths.SummaryFileName);
        await File.WriteAllTextAsync(summaryPath, summaryMarkdown + Environment.NewLine, cancellationToken).ConfigureAwait(false);

        writeLine(string.Empty);
        writeLine(summaryMarkdown);
        writeLine(string.Empty);
        writeLine($"[{BenchmarkCliConstants.ToolName}] Results written to: {Path.Combine(outputDir, BenchmarkPaths.ResultsFileName)}");
        writeLine($"[{BenchmarkCliConstants.ToolName}] Summary written to: {summaryPath}");

        return BenchmarkCliConstants.ExitSuccess;
    }

    public static string ResolveSuiteName(RunCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.SuiteName))
        {
            return options.SuiteName.Trim();
        }

        var stem = Path.GetFileNameWithoutExtension(options.DatasetPath);
        return string.IsNullOrWhiteSpace(stem) ? BenchmarkCliConstants.DefaultSuiteName : stem.Trim();
    }

    public static string ResolveEndpoint(LlmProviderType providerType, string? explicitEndpoint) =>
        ResolveEndpoint(providerType, explicitEndpoint, providerDefaultEndpoint: null);

    public static string ResolveEndpoint(
        LlmProviderType providerType,
        string? explicitEndpoint,
        string? providerDefaultEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(explicitEndpoint))
        {
            return explicitEndpoint.Trim();
        }

        if (!string.IsNullOrWhiteSpace(providerDefaultEndpoint))
        {
            return providerDefaultEndpoint.Trim();
        }

        return providerType == LlmProviderType.OpenAiCompatible
            ? BenchmarkCliConstants.DefaultOpenAiEndpoint
            : BenchmarkCliConstants.DefaultOllamaEndpoint;
    }

    public static bool IsOpenRouterEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals(BenchmarkCliConstants.OpenRouterHost, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith("." + BenchmarkCliConstants.OpenRouterHost, StringComparison.OrdinalIgnoreCase);
    }

    public static void ResolveRunPaths(RunCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            var trimmedConfig = options.ConfigPath.Trim();
            if (!File.Exists(trimmedConfig))
            {
                throw new BenchmarkException($"Candidate config file not found: '{Path.GetFullPath(trimmedConfig)}'.");
            }

            options.ConfigPath = Path.GetFullPath(trimmedConfig);
        }

        var defaultDatasetsDir = Path.Combine(BenchmarkPaths.GetDefaultBenchmarkRoot(), BenchmarkPaths.DatasetsSubdir);
        if (string.IsNullOrWhiteSpace(options.DatasetPath))
        {
            var suite = string.IsNullOrWhiteSpace(options.SuiteName)
                ? BenchmarkCliConstants.SuiteV1Smoke
                : options.SuiteName.Trim();
            options.DatasetPath = Path.Combine(defaultDatasetsDir, $"{suite}{BenchmarkDatasetConstants.JsonlExtension}");
        }
        else
        {
            options.DatasetPath = options.DatasetPath.Trim();
        }

        if (!File.Exists(options.DatasetPath))
        {
            throw new BenchmarkDatasetException($"Benchmark dataset not found: {options.DatasetPath}", options.DatasetPath);
        }

        options.DatasetPath = Path.GetFullPath(options.DatasetPath);

        if (string.IsNullOrWhiteSpace(options.ManifestPath))
        {
            var datasetStem = Path.GetFileNameWithoutExtension(options.DatasetPath);
            var manifestSuite = (options.DatasetExplicit && !options.SuiteExplicit)
                ? datasetStem
                : options.SuiteName?.Trim();
            if (!string.IsNullOrWhiteSpace(manifestSuite))
            {
                var datasetDir = Path.GetDirectoryName(options.DatasetPath);
                var adjacentManifest = !string.IsNullOrWhiteSpace(datasetDir) &&
                                       (!options.SuiteExplicit || string.Equals(manifestSuite, datasetStem, StringComparison.OrdinalIgnoreCase))
                    ? Path.Combine(datasetDir, $"{manifestSuite}{BenchmarkDatasetConstants.ManifestFileSuffix}")
                    : null;

                if (!string.IsNullOrWhiteSpace(adjacentManifest) && File.Exists(adjacentManifest))
                {
                    options.ManifestPath = Path.GetFullPath(adjacentManifest);
                }
                else
                {
                    var manifestDir = DatasetBuildCommand.ResolveManifestDirectory(options.ManifestDirectory);
                    var repoManifest = Path.Combine(manifestDir, $"{manifestSuite}{BenchmarkDatasetConstants.ManifestFileSuffix}");
                    if (File.Exists(repoManifest))
                    {
                        options.ManifestPath = Path.GetFullPath(repoManifest);
                    }
                }
            }
        }
        else
        {
            var trimmedManifest = options.ManifestPath.Trim();
            if (!File.Exists(trimmedManifest))
            {
                throw new BenchmarkDatasetException($"Benchmark manifest not found: {trimmedManifest}", trimmedManifest);
            }

            options.ManifestPath = Path.GetFullPath(trimmedManifest);
        }

        if (!string.IsNullOrWhiteSpace(options.ResumeFromDir))
        {
            var resumeDir = options.ResumeFromDir.Trim();
            if (!Directory.Exists(resumeDir))
            {
                throw new BenchmarkDatasetException($"Benchmark resume directory not found: {resumeDir}", resumeDir);
            }

            var resolvedResumeDir = Path.GetFullPath(resumeDir);
            var resultsPath = Path.Combine(resolvedResumeDir, BenchmarkPaths.ResultsFileName);
            if (!File.Exists(resultsPath))
            {
                throw new BenchmarkDatasetException(
                    $"Benchmark resume directory does not contain {BenchmarkPaths.ResultsFileName}: {resolvedResumeDir}",
                    resolvedResumeDir);
            }

            options.ResumeFromDir = resolvedResumeDir;
        }
    }

    public static string FormatSafeSlug(
        string? rawText,
        int maxLength = MaxModelSlugLength,
        string fallback = DefaultModelSlug)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return fallback;
        }

        var slug = Regex.Replace(rawText, @"[^A-Za-z0-9._-]+", "-").Trim('-', '.');
        if (string.IsNullOrWhiteSpace(slug) || slug.All(c => c == '.'))
        {
            return fallback;
        }

        if (slug.Length > maxLength)
        {
            slug = slug[..maxLength].TrimEnd('-', '.');
        }

        if (string.IsNullOrWhiteSpace(slug) || slug.All(c => c == '.'))
        {
            return fallback;
        }

        return slug;
    }

    public static string ResolveOutputDirectory(RunCommandOptions options, string suiteName)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            return Path.GetFullPath(options.OutputDirectory.Trim());
        }

        if (!string.IsNullOrWhiteSpace(options.ResumeFromDir))
        {
            return Path.GetFullPath(options.ResumeFromDir.Trim());
        }

        if (!string.IsNullOrWhiteSpace(options.ResultsRoot))
        {
            string safeModel;
            if (!string.IsNullOrWhiteSpace(options.ConfigPath))
            {
                var configStem = Path.GetFileNameWithoutExtension(options.ConfigPath.Trim());
                if (configStem.EndsWith(CandidatesFileSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    configStem = configStem[..^CandidatesFileSuffix.Length];
                }

                safeModel = FormatSafeSlug(configStem, MaxModelSlugLength);
            }
            else
            {
                var models = (options.ModelsCsv ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .ToList();

                if (models.Count > 1)
                {
                    var firstSlug = FormatSafeSlug(models[0], MultiModelPrimarySlugMaxLength);
                    safeModel = FormatSafeSlug($"{firstSlug}-plus{models.Count - 1}", MaxModelSlugLength);
                }
                else
                {
                    safeModel = FormatSafeSlug(models.FirstOrDefault(), MaxModelSlugLength);
                }
            }

            var safeSuite = FormatSafeSlug(suiteName, MaxModelSlugLength, BenchmarkCliConstants.DefaultSuiteName);
            var localStamp = DateTime.Now.ToString(TimestampFormat, CultureInfo.InvariantCulture);
            return Path.GetFullPath(Path.Combine(options.ResultsRoot.Trim(), $"{safeSuite}-{safeModel}-{localStamp}"));
        }

        var slug = BenchmarkWorkspaceManager.SanitizePathSegment(suiteName);
        var stamp = DateTime.UtcNow.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        return Path.Combine(
            Directory.GetCurrentDirectory(),
            BenchmarkCliConstants.DefaultResultsDirectoryName,
            $"{slug}-{stamp}");
    }

    public static string? ResolveApiKeyFromEnvironment() =>
        ResolveApiKeyFromEnvironment(endpoint: null, Environment.GetEnvironmentVariable);

    public static string? ResolveApiKeyFromEnvironment(string? endpoint) =>
        ResolveApiKeyFromEnvironment(endpoint, Environment.GetEnvironmentVariable);

    internal static string? ResolveApiKeyFromEnvironment(Func<string, string?> getEnvironmentVariable) =>
        ResolveApiKeyFromEnvironment(endpoint: null, getEnvironmentVariable);

    internal static string? ResolveApiKeyFromEnvironment(string? endpoint, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var benchKey = getEnvironmentVariable(BenchmarkCliConstants.BenchmarkApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(benchKey))
        {
            return benchKey.Trim();
        }

        if (IsOpenRouterEndpoint(endpoint))
        {
            var openRouterKey = getEnvironmentVariable(BenchmarkCliConstants.OpenRouterApiKeyEnvVar);
            if (!string.IsNullOrWhiteSpace(openRouterKey))
            {
                return openRouterKey.Trim();
            }
        }

        var openAiKey = getEnvironmentVariable(BenchmarkCliConstants.OpenAiApiKeyEnvVar);
        return string.IsNullOrWhiteSpace(openAiKey) ? null : openAiKey.Trim();
    }

    internal static string ResolveJudgeEndpoint(RunCommandOptions options, string mainEndpoint)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(options.JudgeEndpoint))
        {
            return options.JudgeEndpoint.Trim();
        }

        if (!options.JudgeProvider.HasValue)
        {
            return mainEndpoint;
        }

        var judgeProvider = options.JudgeProvider.Value;
        if (judgeProvider == options.Provider &&
            string.Equals(options.JudgeProviderDefaultEndpoint, options.ProviderDefaultEndpoint, StringComparison.OrdinalIgnoreCase))
        {
            return mainEndpoint;
        }

        return ResolveEndpoint(judgeProvider, null, options.JudgeProviderDefaultEndpoint);
    }

    private BenchmarkJudgeConfig? BuildJudgeConfig(RunCommandOptions options, string mainEndpoint)
    {
        if (string.IsNullOrWhiteSpace(options.JudgeModel))
        {
            return null;
        }

        var judgeProvider = options.JudgeProvider ?? options.Provider;
        var judgeEndpoint = ResolveJudgeEndpoint(options, mainEndpoint);

        return new BenchmarkJudgeConfig
        {
            ModelName = options.JudgeModel.Trim(),
            ProviderType = judgeProvider,
            Endpoint = judgeEndpoint,
            ApiKey = judgeProvider == LlmProviderType.OpenAiCompatible
                ? ResolveApiKeyFromEnvironment(judgeEndpoint, _getEnvironmentVariable)
                : null
        };
    }
}
