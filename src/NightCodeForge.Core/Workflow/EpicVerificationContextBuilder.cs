using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Builds structured Epic verification context (child task ledger, integrated baseline results,
/// commit diff stats, and prior verification rounds) for Stage 2 business-goal auditing and Ideation maturation.
/// </summary>
public static class EpicVerificationContextBuilder
{
    public const int MaxDiffStatFiles = 12;
    public const int MaxSummaryChars = 320;
    public const int ShortShaLength = 10;
    private const int MaxBaselineDiagnosticLines = 25;

    public static async Task<IReadOnlyList<EpicChildTaskLedgerEntry>> BuildChildLedgerAsync(
        ForgeTask epic,
        Workspace workspace,
        ITaskRepository taskRepository,
        Func<Workspace, string, CancellationToken, Task<string>>? commitDiffFetcher,
        ILogger? logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(epic);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(taskRepository);

        var workspaceTasks = await taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken)
            ?? Array.Empty<ForgeTask>();
        var children = workspaceTasks
            .Where(t => t.ParentTaskId == epic.Id)
            .OrderBy(t => t.Id)
            .ToList();

        var entries = new List<EpicChildTaskLedgerEntry>(children.Count);
        foreach (var child in children)
        {
            var summary = ExtractConciseSummary(child);
            var diffStat = string.Empty;

            if (commitDiffFetcher != null && !string.IsNullOrWhiteSpace(child.SquashCommitSha))
            {
                try
                {
                    var rawDiff = await commitDiffFetcher(workspace, child.SquashCommitSha, cancellationToken);
                    diffStat = SummarizeCommitDiffStat(rawDiff);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogDebug(ex, "Failed computing commit diff stat for child task #{ChildTaskId} (SHA: {Sha})", child.Id, child.SquashCommitSha);
                    diffStat = "(diff stat unavailable)";
                }
            }

            entries.Add(new EpicChildTaskLedgerEntry(
                child.Id,
                child.Title,
                child.Status,
                child.MergeMode,
                child.SquashCommitSha,
                summary,
                diffStat));
        }

        return entries;
    }

    public static Task<IReadOnlyList<EpicChildTaskLedgerEntry>> BuildChildLedgerAsync(
        ForgeTask epic,
        Workspace workspace,
        ITaskRepository taskRepository,
        IGitWorkspaceManager? gitWorkspaceManager,
        ILogger? logger,
        CancellationToken cancellationToken = default) =>
        BuildChildLedgerAsync(
            epic,
            workspace,
            taskRepository,
            gitWorkspaceManager != null ? gitWorkspaceManager.GetCommitDiffAsync : null,
            logger,
            cancellationToken);

    public static void PopulateDataBag(
        PipelineDataBag dataBag,
        IReadOnlyList<EpicChildTaskLedgerEntry> childLedger)
    {
        ArgumentNullException.ThrowIfNull(dataBag);
        ArgumentNullException.ThrowIfNull(childLedger);

        var round = dataBag.Get<int?>(PipelineDataBagKeys.EpicVerificationRound) ?? 1;
        if (round < 1)
        {
            round = 1;
        }
        dataBag.Set(PipelineDataBagKeys.EpicVerificationRound, round);
        dataBag.Set(PipelineDataBagKeys.EpicChildLedger, childLedger.ToList());

        var buildFailure = dataBag.Get<string>(PipelineDataBagKeys.BuildFailureReason);
        var buildSucceeded = string.IsNullOrWhiteSpace(buildFailure);
        dataBag.Set(PipelineDataBagKeys.EpicBaselineBuildSucceeded, buildSucceeded);

        var baselineSummary = FormatBaselineResultsMarkdown(dataBag);
        dataBag.Set(PipelineDataBagKeys.EpicBaselineSummary, baselineSummary);

        var ledgerMarkdown = FormatChildLedgerMarkdown(childLedger);
        var priorRounds = dataBag.Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds)
            ?? new List<EpicVerificationRoundRecord>();
        var priorMarkdown = FormatPriorRoundsMarkdown(priorRounds);

        var combined = new StringBuilder();
        combined.AppendLine($"### Verification Round #{round}");
        if (!string.IsNullOrWhiteSpace(ledgerMarkdown))
        {
            combined.AppendLine().AppendLine("#### Child Task Ledger").AppendLine(ledgerMarkdown);
        }
        if (!string.IsNullOrWhiteSpace(baselineSummary))
        {
            combined.AppendLine().AppendLine("#### Integrated Baseline Results").AppendLine(baselineSummary);
        }
        if (!string.IsNullOrWhiteSpace(priorMarkdown))
        {
            combined.AppendLine().AppendLine("#### Prior Verification Rounds").AppendLine(priorMarkdown);
        }

        dataBag.Set(PipelineDataBagKeys.EpicVerificationContext, combined.ToString().Trim());
    }

    public static EpicVerificationRoundRecord BuildRoundRecord(
        PipelineDataBag dataBag,
        string stageId,
        string? modelId,
        string reportBody,
        IReadOnlyList<int> proposedTaskIds,
        DateTime? completedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(dataBag);

        var roundIndex = Math.Max(1, dataBag.Get<int?>(PipelineDataBagKeys.EpicVerificationRound) ?? 1);
        var buildFailure = dataBag.Get<string>(PipelineDataBagKeys.BuildFailureReason);
        var buildSucceeded = dataBag.Get<bool?>(PipelineDataBagKeys.EpicBaselineBuildSucceeded)
            ?? string.IsNullOrWhiteSpace(buildFailure);

        var testsTotal = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentTotal)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsTotal)
            ?? 0;
        var testsPassed = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentPassed)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsPassed)
            ?? 0;
        var testsFailed = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentFailed)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsFailed)
            ?? 0;

        var baselineSummary = dataBag.Get<string>(PipelineDataBagKeys.EpicBaselineSummary)
            ?? FormatBaselineResultsMarkdown(dataBag);

        var verdict = proposedTaskIds is { Count: > 0 }
            ? EpicVerificationVerdict.GapsFound
            : EpicVerificationVerdict.Passed;

        return new EpicVerificationRoundRecord(
            RoundIndex: roundIndex,
            CompletedAtUtc: completedAtUtc ?? DateTime.UtcNow,
            StageId: stageId,
            ModelId: modelId,
            BuildSucceeded: buildSucceeded,
            TestsTotal: testsTotal,
            TestsPassed: testsPassed,
            TestsFailed: testsFailed,
            BaselineSummary: baselineSummary,
            Verdict: verdict,
            ReportBody: reportBody ?? string.Empty,
            ProposedTaskIds: proposedTaskIds?.ToList() ?? new List<int>());
    }

    public static string FormatChildLedgerMarkdown(IReadOnlyList<EpicChildTaskLedgerEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
        {
            return "No child tasks are linked to this Epic yet.";
        }

        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            sb.Append($"- **#{entry.Id}** {entry.Title} — Status: `{entry.Status}`, MergeMode: `{entry.MergeMode}`");
            if (!string.IsNullOrWhiteSpace(entry.SquashCommitSha))
            {
                var shortSha = entry.SquashCommitSha.Length > ShortShaLength ? entry.SquashCommitSha[..ShortShaLength] : entry.SquashCommitSha;
                sb.Append($", SquashCommit: `{shortSha}`");
            }
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(entry.DiffStat))
            {
                sb.AppendLine($"  - Changed files: {entry.DiffStat}");
            }
            if (!string.IsNullOrWhiteSpace(entry.Summary))
            {
                sb.AppendLine($"  - Summary: {entry.Summary}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatBaselineResultsMarkdown(PipelineDataBag dataBag)
    {
        ArgumentNullException.ThrowIfNull(dataBag);

        var buildFailure = dataBag.Get<string>(PipelineDataBagKeys.BuildFailureReason);
        var testFailure = dataBag.Get<string>(PipelineDataBagKeys.TestFailureReason);
        var buildSucceeded = string.IsNullOrWhiteSpace(buildFailure);
        var testsTotal = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentTotal)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsTotal)
            ?? 0;
        var testsPassed = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentPassed)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsPassed)
            ?? 0;
        var testsFailed = dataBag.Get<int?>(PipelineDataBagKeys.TestsCurrentFailed)
            ?? dataBag.Get<int?>(PipelineDataBagKeys.TestsFailed)
            ?? 0;

        var sb = new StringBuilder();
        sb.AppendLine($"- Build: {(buildSucceeded ? "Succeeded" : "Failed")}");
        if (!buildSucceeded)
        {
            sb.AppendLine($"  - Build Diagnostics: {buildFailure}");
        }

        if (!string.IsNullOrWhiteSpace(testFailure) &&
            testFailure.Contains(DeterministicStageConstants.SkippedDueToBuildFailureMessage, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"- Tests: {testFailure}");
        }
        else
        {
            sb.AppendLine($"- Tests: Total={testsTotal}, Passed={testsPassed}, Failed={testsFailed}");
            if (!string.IsNullOrWhiteSpace(testFailure))
            {
                sb.AppendLine($"  - Test Diagnostics: {testFailure}");
            }
        }

        var compilerErrors = dataBag.Get<List<string>>(PipelineDataBagKeys.CompilerErrors);
        if (compilerErrors is { Count: > 0 })
        {
            sb.AppendLine("- Compiler Errors:");
            foreach (var err in compilerErrors.Take(MaxBaselineDiagnosticLines))
            {
                sb.AppendLine($"  - {err}");
            }
        }

        var failedTests = dataBag.Get<List<string>>(PipelineDataBagKeys.FailedTests);
        if (failedTests is { Count: > 0 })
        {
            sb.AppendLine("- Failed Tests:");
            foreach (var failed in failedTests.Take(MaxBaselineDiagnosticLines))
            {
                sb.AppendLine($"  - {failed}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatPriorRoundsMarkdown(IReadOnlyList<EpicVerificationRoundRecord>? rounds)
    {
        if (rounds == null || rounds.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var round in rounds.OrderBy(r => r.RoundIndex))
        {
            var proposed = round.ProposedTaskIds.Count > 0
                ? string.Join(", ", round.ProposedTaskIds.Select(id => $"#{id}"))
                : "none";
            sb.AppendLine($"- **Round #{round.RoundIndex}** ({round.CompletedAtUtc:yyyy-MM-dd HH:mm} UTC) — Verdict: `{round.Verdict}`, Build: `{(round.BuildSucceeded ? "Passed" : "Failed")}`, Tests: `{round.TestsPassed}/{round.TestsTotal}` (Failed: {round.TestsFailed}), Proposed Follow-ups: {proposed}");
            if (!string.IsNullOrWhiteSpace(round.ReportBody))
            {
                var snippet = TruncateSingleLine(round.ReportBody, MaxSummaryChars * 2);
                sb.AppendLine($"  - Report: {snippet}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string SummarizeCommitDiffStat(string? rawDiff)
    {
        if (string.IsNullOrWhiteSpace(rawDiff))
        {
            return string.Empty;
        }

        var files = new List<(string Path, int Added, int Removed)>();
        string? currentPath = null;
        int added = 0;
        int removed = 0;

        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(currentPath))
            {
                files.Add((currentPath, added, removed));
            }
        }

        using var reader = new StringReader(rawDiff);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                added = 0;
                removed = 0;
                var bIdx = line.LastIndexOf(" b/", StringComparison.Ordinal);
                currentPath = bIdx >= 0 ? line[(bIdx + 3)..].Trim() : line["diff --git ".Length..].Trim();
                continue;
            }

            if (currentPath == null)
            {
                continue;
            }

            if (line.StartsWith('+') && !line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                added++;
            }
            else if (line.StartsWith('-') && !line.StartsWith("--- ", StringComparison.Ordinal))
            {
                removed++;
            }
        }

        Flush();

        if (files.Count == 0)
        {
            return string.Empty;
        }

        var shown = files.Take(MaxDiffStatFiles)
            .Select(f => $"{f.Path} (+{f.Added}/-{f.Removed})");
        var remainder = files.Count > MaxDiffStatFiles ? $" ... (+{files.Count - MaxDiffStatFiles} more)" : string.Empty;
        return $"{files.Count} file(s): {string.Join(", ", shown)}{remainder}";
    }

    public static IReadOnlyList<EpicVerificationRoundRecord> ReadPriorRounds(ForgeTask epic)
    {
        ArgumentNullException.ThrowIfNull(epic);
        var bag = PipelineDataBag.FromJson(epic.PipelineDataJson);
        return bag.Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds)
            ?? new List<EpicVerificationRoundRecord>();
    }

    private static string ExtractConciseSummary(ForgeTask child)
    {
        var bag = PipelineDataBag.FromJson(child.PipelineDataJson);
        var candidate = bag.Get<string>(PipelineDataBagKeys.StageSummary(StandardStageIds.CodeReviewAndFix))
            ?? bag.Get<string>(PipelineDataBagKeys.StageSummary(StandardStageIds.Implementation))
            ?? bag.Get<string>(PipelineDataBagKeys.ApprovedPlan)
            ?? child.Description;

        return TruncateSingleLine(candidate, MaxSummaryChars);
    }

    private static string TruncateSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var singleLine = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (singleLine.Length <= maxLength)
        {
            return singleLine;
        }

        return singleLine[..(maxLength - 3)] + "...";
    }
}
