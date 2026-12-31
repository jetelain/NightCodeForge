using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Infrastructure.Overwatch;

/// <summary>
/// Shared diagnostics service providing compact transcript friction digests,
/// bounded metrics rollups, strictly allowlisted redacted log tailing,
/// and Envoy blocked-egress telemetry.
/// </summary>
public sealed partial class OverwatchDiagnosticsService : IOverwatchDiagnosticsService
{
    private const string UnknownCurrency = "UNKNOWN";

    private readonly ITranscriptAnalysisService _transcriptAnalysisService;
    private readonly IEnvoyEgressAuditService _egressAuditService;
    private readonly IContainerEgressSettingsService _egressSettingsService;
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly OverwatchLogDirectoryProvider _logDirectoryProvider;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<OverwatchDiagnosticsService> _logger;

    [GeneratedRegex(@"^\[(?<ts>[^\]]+)\s+(?<lvl>[A-Z]{3})\]\s*(?<ctx>[^:]*):\s?(?<msg>.*)$")]
    private static partial Regex SerilogLineRegex();

    public OverwatchDiagnosticsService(
        ITranscriptAnalysisService transcriptAnalysisService,
        IEnvoyEgressAuditService egressAuditService,
        IContainerEgressSettingsService egressSettingsService,
        ITaskRepository taskRepository,
        IWorkspaceRepository workspaceRepository,
        OverwatchLogDirectoryProvider logDirectoryProvider,
        ISecretRedactor secretRedactor,
        ILogger<OverwatchDiagnosticsService> logger)
    {
        _transcriptAnalysisService = transcriptAnalysisService ?? throw new ArgumentNullException(nameof(transcriptAnalysisService));
        _egressAuditService = egressAuditService ?? throw new ArgumentNullException(nameof(egressAuditService));
        _egressSettingsService = egressSettingsService ?? throw new ArgumentNullException(nameof(egressSettingsService));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _logDirectoryProvider = logDirectoryProvider ?? throw new ArgumentNullException(nameof(logDirectoryProvider));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TaskFrictionDigest> GetTaskFrictionAsync(int taskId, CancellationToken cancellationToken)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken).ConfigureAwait(false)
            ?? throw new TaskNotFoundException(taskId);

        var workspace = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken).ConfigureAwait(false);
        var candidateDirs = GetCandidateTranscriptDirectories(workspace?.RepositoryPath);

        var conversationFileNames = new HashSet<string>(
            task.Conversations
                .Where(c => !string.IsNullOrWhiteSpace(c.TranscriptFileName))
                .Select(c => Path.GetFileName(c.TranscriptFileName!)),
            StringComparer.OrdinalIgnoreCase);

        var matchedFiles = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var taskFileToken = $"task-{taskId}-";

        foreach (var file in TranscriptAnalysisService.DiscoverOrderedTranscriptFiles(candidateDirs))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seenPaths.Add(file))
            {
                continue;
            }

            var fileName = Path.GetFileName(file);
            if (conversationFileNames.Contains(fileName) ||
                fileName.Contains(taskFileToken, StringComparison.OrdinalIgnoreCase))
            {
                matchedFiles.Add(file);
                continue;
            }

            // Fallback correlation by YAML frontmatter task_id when filename does not match convention.
            if (await FileFrontmatterMatchesTaskIdAsync(file, taskId, cancellationToken).ConfigureAwait(false))
            {
                matchedFiles.Add(file);
            }
        }

        var entries = new List<TranscriptFrictionEntry>();
        var categoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var affectedStages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int bashErrors = 0, editFailures = 0, toolErrors = 0, compilerErrors = 0, testFailures = 0;
        int repeatedLoops = 0, malformedTools = 0, compactionEvents = 0;

        foreach (var filePath in matchedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TranscriptAnalysis analysis;
            try
            {
                analysis = await _transcriptAnalysisService.AnalyzeFileAsync(filePath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to analyze transcript '{FilePath}' for Task #{TaskId}.", filePath, taskId);
                continue;
            }

            var stageId = analysis.Frontmatter?.StageId;
            if (!string.IsNullOrWhiteSpace(stageId))
            {
                affectedStages.Add(stageId);
            }

            var fileCategories = analysis.Recommendations
                .Select(r => r.Category.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var category in fileCategories)
            {
                categoryCounts[category] = categoryCounts.TryGetValue(category, out var existing) ? existing + 1 : 1;
            }

            var fileLoops = analysis.BehavioralSignals.RepeatedToolLoops.Sum(l => l.RepeatCount);
            bashErrors += analysis.BashErrors;
            editFailures += analysis.EditFailures;
            toolErrors += analysis.ToolErrors;
            compilerErrors += analysis.CompilerErrors;
            testFailures += analysis.TestFailures;
            repeatedLoops += fileLoops;
            malformedTools += analysis.BehavioralSignals.MalformedOrTruncatedToolCount;
            compactionEvents += analysis.CompactionEvents;

            entries.Add(new TranscriptFrictionEntry(
                FileName: analysis.FileName,
                StageId: stageId,
                Status: analysis.Frontmatter?.Status,
                TotalTurns: analysis.TotalTurns,
                BashErrors: analysis.BashErrors,
                EditFailures: analysis.EditFailures,
                ToolErrors: analysis.ToolErrors,
                CompilerErrors: analysis.CompilerErrors,
                TestFailures: analysis.TestFailures,
                CompactionEvents: analysis.CompactionEvents,
                HistoryRewrites: analysis.HistoryRewrites,
                RepeatedLoopCount: fileLoops,
                MalformedOrTruncatedToolCount: analysis.BehavioralSignals.MalformedOrTruncatedToolCount,
                FrictionCategories: fileCategories,
                FrictionPoints: analysis.FrictionPoints
                    .Select(p => _secretRedactor.Redact(p) ?? string.Empty)
                    .ToList()));
        }

        var topCategories = categoryCounts
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => kvp.Key)
            .ToList();

        return new TaskFrictionDigest(
            TaskId: task.Id,
            WorkspaceId: task.WorkspaceId,
            TaskTitle: _secretRedactor.Redact(task.Title) ?? string.Empty,
            TranscriptCount: entries.Count,
            TotalBashErrors: bashErrors,
            TotalEditFailures: editFailures,
            TotalToolErrors: toolErrors,
            TotalCompilerErrors: compilerErrors,
            TotalTestFailures: testFailures,
            TotalRepeatedLoops: repeatedLoops,
            TotalMalformedOrTruncatedToolCalls: malformedTools,
            TotalCompactionEvents: compactionEvents,
            TopFrictionCategories: topCategories,
            AffectedStages: affectedStages.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            Transcripts: entries);
    }

    public async Task<MetricsSummaryReport> GetMetricsSummaryAsync(int? workspaceId, int days, CancellationToken cancellationToken)
    {
        if (days <= 0)
        {
            throw new ArgumentException("Query parameter 'days' must be a positive integer.", nameof(days));
        }

        var effectiveDays = Math.Min(days, OverwatchConstants.MaxMetricsDays);
        var windowEndUtc = DateTimeOffset.UtcNow;
        var windowStartUtc = windowEndUtc.AddDays(-effectiveDays);

        var tasks = new List<ForgeTask>();
        if (workspaceId.HasValue)
        {
            if (workspaceId.Value <= 0)
            {
                throw new ArgumentException("Workspace ID must be a positive integer.", nameof(workspaceId));
            }

            _ = await _workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(workspaceId.Value);

            tasks.AddRange(await _taskRepository.GetByWorkspaceIdAsync(workspaceId.Value, cancellationToken).ConfigureAwait(false));
        }
        else
        {
            var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            foreach (var ws in workspaces)
            {
                tasks.AddRange(await _taskRepository.GetByWorkspaceIdAsync(ws.Id, cancellationToken).ConfigureAwait(false));
            }
        }

        var outcomeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long promptTokens = 0;
        long cachedInputTokens = 0;
        long completionTokens = 0;
        var costsByCurrency = new Dictionary<string, (double Cost, double Cloud, double Elec, double Savings)>(StringComparer.OrdinalIgnoreCase);
        var stageFailures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var retryTracker = new Dictionary<(int TaskId, string StageId), (int WorkspaceId, string Title, int Attempts, int Failures)>();
        var tasksInWindow = 0;

        foreach (var task in tasks)
        {
            var inWindowRecords = task.ExecutionRecords
                .Where(r => ToUtcOffset(r.CompletedAt ?? r.StartedAt) >= windowStartUtc)
                .ToList();

            var taskTouchedInWindow = ToUtcOffset(task.UpdatedAt) >= windowStartUtc || inWindowRecords.Count > 0;
            if (!taskTouchedInWindow)
            {
                continue;
            }

            tasksInWindow++;
            var outcomeKey = task.Status.ToString();
            outcomeCounts[outcomeKey] = outcomeCounts.TryGetValue(outcomeKey, out var oc) ? oc + 1 : 1;

            foreach (var record in inWindowRecords)
            {
                promptTokens += Math.Max(0, record.PromptTokens);
                cachedInputTokens += Math.Max(0, record.CachedInputTokens ?? 0);
                completionTokens += Math.Max(0, record.CompletionTokens);

                if (record.Cost.HasValue || record.ActualCloudCost.HasValue || record.ElectricityCost.HasValue || record.CloudSavings.HasValue)
                {
                    var currency = string.IsNullOrWhiteSpace(record.Currency)
                        ? UnknownCurrency
                        : record.Currency.Trim().ToUpperInvariant();
                    var current = costsByCurrency.TryGetValue(currency, out var agg) ? agg : (0.0, 0.0, 0.0, 0.0);
                    costsByCurrency[currency] = (
                        current.Item1 + (record.Cost ?? 0.0),
                        current.Item2 + (record.ActualCloudCost ?? 0.0),
                        current.Item3 + (record.ElectricityCost ?? 0.0),
                        current.Item4 + (record.CloudSavings ?? 0.0));
                }

                var stageId = string.IsNullOrWhiteSpace(record.StageId) ? "unknown" : record.StageId;
                var isFailed = record.Status == StageExecutionStatus.Failed;
                if (isFailed)
                {
                    stageFailures[stageId] = stageFailures.TryGetValue(stageId, out var fc) ? fc + 1 : 1;
                }

                var retryKey = (task.Id, stageId);
                var existingRetry = retryTracker.TryGetValue(retryKey, out var rt)
                    ? rt
                    : (task.WorkspaceId, _secretRedactor.Redact(task.Title) ?? string.Empty, 0, 0);
                retryTracker[retryKey] = (existingRetry.Item1, existingRetry.Item2, existingRetry.Item3 + 1, existingRetry.Item4 + (isFailed ? 1 : 0));
            }
        }

        var currencySummaries = costsByCurrency
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new CurrencyCostSummary(kvp.Key, kvp.Value.Cost, kvp.Value.Cloud, kvp.Value.Elec, kvp.Value.Savings))
            .ToList();

        var orderedStageFailures = stageFailures
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new StageFailureCount(kvp.Key, kvp.Value))
            .ToList();

        var hotspots = retryTracker
            .Where(kvp => kvp.Value.Attempts > 1 || kvp.Value.Failures > 0)
            .OrderByDescending(kvp => kvp.Value.Failures)
            .ThenByDescending(kvp => kvp.Value.Attempts)
            .ThenBy(kvp => kvp.Key.TaskId)
            .Take(OverwatchConstants.MaxRetryHotspots)
            .Select(kvp => new RetryHotspot(
                TaskId: kvp.Key.TaskId,
                WorkspaceId: kvp.Value.WorkspaceId,
                TaskTitle: kvp.Value.Title,
                StageId: kvp.Key.StageId,
                AttemptCount: kvp.Value.Attempts,
                FailureCount: kvp.Value.Failures))
            .ToList();

        return new MetricsSummaryReport(
            WorkspaceId: workspaceId,
            Days: effectiveDays,
            WindowStartUtc: windowStartUtc,
            WindowEndUtc: windowEndUtc,
            TotalTasksInWindow: tasksInWindow,
            TaskCountsByOutcome: outcomeCounts,
            PromptTokens: promptTokens,
            CachedInputTokens: cachedInputTokens,
            CompletionTokens: completionTokens,
            CostsByCurrency: currencySummaries,
            StageFailures: orderedStageFailures,
            RetryHotspots: hotspots);
    }

    public async Task<OverwatchLogsReport> GetLogsAsync(string source, string? level, int tail, CancellationToken cancellationToken)
    {
        var normalizedSource = (source ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedSource != OverwatchConstants.LogSourceApp && normalizedSource != OverwatchConstants.LogSourceHangfire)
        {
            throw new InvalidLogSourceException(source ?? string.Empty, OverwatchConstants.AllowedLogSources);
        }

        if (tail <= 0)
        {
            throw new ArgumentException("Query parameter 'tail' must be a positive integer.", nameof(tail));
        }

        var effectiveTail = Math.Min(tail, OverwatchConstants.MaxLogTail);
        var minRank = ParseLogLevelRank(level);
        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? null : level.Trim();

        var logsDir = _logDirectoryProvider.LogsDirectory;
        if (string.IsNullOrWhiteSpace(logsDir) || !Directory.Exists(logsDir))
        {
            return new OverwatchLogsReport(normalizedSource, normalizedLevel, effectiveTail, null, 0, []);
        }

        var latestFile = Directory.GetFiles(logsDir, OverwatchConstants.LogFileSearchPattern, SearchOption.TopDirectoryOnly)
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (latestFile is null)
        {
            return new OverwatchLogsReport(normalizedSource, normalizedLevel, effectiveTail, null, 0, []);
        }

        var bounded = new Queue<OverwatchLogEntry>(effectiveTail);
        var totalMatchedCount = 0;

        void ProcessEntry(OverwatchLogEntry entry)
        {
            if (normalizedSource == OverwatchConstants.LogSourceHangfire)
            {
                if (string.IsNullOrWhiteSpace(entry.SourceContext) ||
                    !entry.SourceContext.StartsWith(OverwatchConstants.HangfireSourceContextToken, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            if (minRank.HasValue && GetShortLevelRank(entry.Level) < minRank.Value)
            {
                return;
            }

            totalMatchedCount++;
            if (bounded.Count >= effectiveTail)
            {
                bounded.Dequeue();
            }

            bounded.Enqueue(entry);
        }

        await using (var fs = new FileStream(latestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
        {
            OverwatchLogEntry? current = null;
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                var match = SerilogLineRegex().Match(line);
                if (match.Success)
                {
                    if (current is not null)
                    {
                        ProcessEntry(current);
                    }

                    var ts = match.Groups["ts"].Value;
                    var lvlShort = match.Groups["lvl"].Value;
                    var ctx = match.Groups["ctx"].Value.Trim();
                    var msg = match.Groups["msg"].Value;
                    current = new OverwatchLogEntry(ts, lvlShort, ctx, msg);
                }
                else if (current is not null)
                {
                    current = current with { Message = current.Message + "\n" + line };
                }
                else
                {
                    current = new OverwatchLogEntry(null, null, null, line);
                }
            }

            if (current is not null)
            {
                ProcessEntry(current);
            }
        }

        var tailed = bounded
            .Select(e => new OverwatchLogEntry(
                Timestamp: e.Timestamp,
                Level: e.Level,
                SourceContext: e.SourceContext is null ? null : _secretRedactor.Redact(e.SourceContext),
                Message: _secretRedactor.Redact(e.Message) ?? string.Empty))
            .ToList();

        return new OverwatchLogsReport(
            Source: normalizedSource,
            Level: normalizedLevel,
            Tail: effectiveTail,
            LogFileName: Path.GetFileName(latestFile),
            TotalMatchedCount: totalMatchedCount,
            Entries: tailed);
    }

    public BlockedEgressReport GetBlockedEgress(int? workspaceId, int? taskId, int tail)
    {
        if (tail <= 0)
        {
            throw new ArgumentException("Query parameter 'tail' must be a positive integer.", nameof(tail));
        }

        var effectiveTail = Math.Min(tail, OverwatchConstants.MaxBlockedEgressTail);
        var config = _egressSettingsService.GetConfig();
        var profileName = config.Profile.ToString();

        var queryCount = Math.Max(ContainerEgressConstants.DefaultAuditRingBufferCapacity, effectiveTail * 4);
        var recent = _egressAuditService.GetRecentEntries(workspaceId, taskId, queryCount);

        var blocked = recent
            .Where(e => string.Equals(e.Action, ContainerEgressConstants.ActionBlocked, StringComparison.OrdinalIgnoreCase))
            .Take(effectiveTail)
            .Select(e =>
            {
                var (host, port) = SplitHostAndPort(e.Sni, e.Destination);
                return new BlockedEgressEntry(
                    EntryId: e.EntryId,
                    TimestampUtc: e.Timestamp.ToUniversalTime(),
                    WorkspaceId: e.WorkspaceId,
                    TaskId: e.TaskId,
                    DestinationHost: _secretRedactor.Redact(host) ?? string.Empty,
                    Port: port,
                    Protocol: e.Protocol,
                    Profile: profileName,
                    Reason: ContainerEgressConstants.BlockedResponseBody,
                    SidecarContainerName: e.SidecarContainerName);
            })
            .ToList();

        return new BlockedEgressReport(
            EgressEnabled: config.IsFilteringActive,
            Profile: profileName,
            WorkspaceId: workspaceId,
            TaskId: taskId,
            Tail: effectiveTail,
            Entries: blocked);
    }

    private IReadOnlyList<string> GetCandidateTranscriptDirectories(string? workspacePath)
    {
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            dirs.Add(Path.Combine(workspacePath, "docs", "transcripts"));
            dirs.Add(Path.Combine(workspacePath, ".nightcodeforge", "transcripts"));

            var worktreesRoot = Path.Combine(workspacePath, ".nightcodeforge", "worktrees");
            if (Directory.Exists(worktreesRoot))
            {
                try
                {
                    foreach (var wt in Directory.GetDirectories(worktreesRoot))
                    {
                        var wtDir = Path.Combine(wt, "docs", "transcripts");
                        if (Directory.Exists(wtDir))
                        {
                            dirs.Add(wtDir);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to enumerate worktree transcript directories under '{WorktreesRoot}'.", worktreesRoot);
                }
            }
        }

        dirs.Add(Path.Combine(Directory.GetCurrentDirectory(), "docs", "transcripts"));
        dirs.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs", "transcripts"));

        return dirs
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<bool> FileFrontmatterMatchesTaskIdAsync(string filePath, int taskId, CancellationToken cancellationToken)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var firstLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(firstLine?.Trim(), "---", StringComparison.Ordinal))
            {
                return false;
            }

            for (var i = 0; i < 40; i++)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null || string.Equals(line.Trim(), "---", StringComparison.Ordinal))
                {
                    return false;
                }

                var trimmed = line.Trim();
                if (trimmed.StartsWith("task_id:", StringComparison.OrdinalIgnoreCase))
                {
                    var val = trimmed["task_id:".Length..].Trim();
                    return int.TryParse(val, out var parsed) && parsed == taskId;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }

        return false;
    }

    private static DateTimeOffset ToUtcOffset(DateTime dt) =>
        dt.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(dt),
            DateTimeKind.Local => new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero),
            _ => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero)
        };

    private static (string Host, int? Port) SplitHostAndPort(string? sni, string destination)
    {
        var raw = string.IsNullOrWhiteSpace(destination) ? (sni ?? string.Empty) : destination.Trim();
        int? port = null;
        var host = raw;

        if (!string.IsNullOrWhiteSpace(destination))
        {
            var lastColon = destination.LastIndexOf(':');
            if (lastColon > 0 && lastColon < destination.Length - 1 &&
                int.TryParse(destination[(lastColon + 1)..], out var parsedPort))
            {
                port = parsedPort;
                host = destination[..lastColon].Trim('[', ']');
            }
        }

        if (!string.IsNullOrWhiteSpace(sni))
        {
            host = sni.Trim();
        }

        return (host, port);
    }

    private static int? ParseLogLevelRank(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return null;
        }

        return level.Trim().ToLowerInvariant() switch
        {
            "verbose" or "vrb" or "trace" => 0,
            "debug" or "dbg" => 1,
            "information" or "info" or "inf" => 2,
            "warning" or "warn" or "wrn" => 3,
            "error" or "err" => 4,
            "fatal" or "ftl" or "critical" => 5,
            _ => throw new ArgumentException($"Invalid log level '{level}'. Expected: Verbose, Debug, Information, Warning, Error, or Fatal.", nameof(level))
        };
    }

    private static int GetShortLevelRank(string? shortLevel) =>
        (shortLevel ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "VRB" => 0,
            "DBG" => 1,
            "INF" => 2,
            "WRN" => 3,
            "ERR" => 4,
            "FTL" => 5,
            _ => -1
        };
}
