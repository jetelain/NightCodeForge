using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Human-readable and compact NDJSON formatters for Step 12.68E overwatch CLI commands.
/// </summary>
public static class OverwatchOutputFormatter
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly ControlPlaneJsonContext CompactJsonContext = new(CompactJsonOptions);

    public static string FormatQueueSnapshot(QueueSnapshotDto s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Queue snapshot at {s.CapturedAtUtc:O}");
        AppendBucket(sb, "Urgent", s.Urgent);
        AppendBucket(sb, "CodeReview", s.CodeReview);
        AppendBucket(sb, "Implementation", s.Implementation);
        AppendBucket(sb, "TaskReview", s.TaskReview);
        if (s.Legacy.Count > 0)
        {
            AppendBucket(sb, "Legacy (llm-inference)", s.Legacy);
        }
        AppendBucket(sb, "Utility", s.Utility);
        AppendBucket(sb, "Processing", s.Processing);
        AppendBucket(sb, "Failed", s.Failed);
        return sb.ToString().TrimEnd();
    }

    private static void AppendBucket(StringBuilder sb, string label, IReadOnlyList<QueueJobDto> jobs)
    {
        sb.AppendLine($"  {label} ({jobs.Count}):");
        foreach (var j in jobs)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    - [{j.JobId}] Task #{j.TaskId} P{j.Priority} ({j.StageId}) {j.TaskTitle} [age {j.AgeSeconds}s]");
        }
    }

    public static string FormatLlmStatus(LlmStatusDto s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Provider: {s.ProviderType} | Connected: {s.IsConnected} | Endpoint: {s.Endpoint}");
        if (!string.IsNullOrWhiteSpace(s.Version))
        {
            sb.AppendLine($"Version: {s.Version}");
        }
        if (!string.IsNullOrWhiteSpace(s.DiagnosticWarning))
        {
            sb.AppendLine($"Warning: {s.DiagnosticWarning}");
        }
        sb.AppendLine($"Resident VRAM models ({s.ResidentModels.Count}):");
        foreach (var m in s.ResidentModels)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {m.Name} ({m.VramPercent:F0}% VRAM, expires: {m.ExpiresAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "indefinite"})");
        }
        if (s.Nodes.Count > 0)
        {
            sb.AppendLine($"Nodes ({s.Nodes.Count}):");
            foreach (var n in s.Nodes)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {n.Name} [{n.State}/{n.Liveness}] {n.Endpoint ?? ""} inflight={n.InFlightRequests} model={n.ActiveModel ?? "-"}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatLlmModels(LlmModelsResponseDto r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Provider: {r.ProviderType} | Models: {r.TotalCount}" + (string.IsNullOrWhiteSpace(r.Search) ? string.Empty : $" (search: '{r.Search}')"));
        foreach (var m in r.Models)
        {
            var ctx = m.ContextWindowTokens.HasValue ? $"{m.ContextWindowTokens.Value} ctx" : "-";
            var caps = new List<string>();
            if (m.SupportsVision) caps.Add("vision");
            if (m.SupportsReasoning) caps.Add("thinking");
            if (m.SupportsTools == true) caps.Add("tools");
            var capStr = caps.Count > 0 ? string.Join(",", caps) : "-";
            sb.AppendLine($"  - {m.ModelId} [{m.Group}] {ctx} caps={capStr}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatBlockedEgress(BlockedEgressResponseDto r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Egress filtering active: {r.EgressEnabled} | Profile: {r.Profile} | Blocked entries: {r.Entries.Count}");
        foreach (var e in r.Entries)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {e.TimestampUtc:O} {e.Protocol} {e.DestinationHost}{(e.Port.HasValue ? $":{e.Port}" : "")} (ws={e.WorkspaceId}, task={e.TaskId}) {e.Reason}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkflows(WorkflowsResponseDto r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workflows ({r.Workflows.Count}):");
        foreach (var wf in r.Workflows)
        {
            sb.AppendLine($"  - {wf.Code} ({wf.Name}) [{wf.ExecutionMode}]{(wf.IsDefault ? " [default]" : "")} — {wf.Stages.Count} stage(s)");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkflow(WorkflowDto wf)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{wf.Icon} {wf.Name} ({wf.Code}) [{wf.ExecutionMode}]{(wf.IsDefault ? " [default]" : "")}");
        if (!string.IsNullOrWhiteSpace(wf.Description))
        {
            sb.AppendLine(wf.Description);
        }
        sb.AppendLine("Stages:");
        foreach (var s in wf.Stages)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {s.Order}. {s.StageId} ({s.Name}) [{s.Kind}/{s.QueueTier}]");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskFriction(TaskFrictionDigestDto d)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Friction digest for Task #{d.TaskId}: {d.TaskTitle}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Transcripts: {d.TranscriptCount} | BashErr={d.TotalBashErrors} EditFail={d.TotalEditFailures} ToolErr={d.TotalToolErrors} CompilerErr={d.TotalCompilerErrors} TestFail={d.TotalTestFailures} Loops={d.TotalRepeatedLoops} Trunc={d.TotalMalformedOrTruncatedToolCalls}");
        if (d.TopFrictionCategories.Count > 0)
        {
            sb.AppendLine($"  Top categories: {string.Join(", ", d.TopFrictionCategories)}");
        }
        if (d.AffectedStages.Count > 0)
        {
            sb.AppendLine($"  Affected stages: {string.Join(", ", d.AffectedStages)}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatMetricsSummary(MetricsSummaryDto m)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Metrics summary ({m.Days}d: {m.WindowStartUtc:u} → {m.WindowEndUtc:u}) | Tasks: {m.TotalTasksInWindow}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Tokens: prompt={m.PromptTokens} cached={m.CachedInputTokens} completion={m.CompletionTokens}");
        foreach (var c in m.CostsByCurrency)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  Cost [{c.Currency}]: total={c.TotalCost:F4} cloud={c.TotalActualCloudCost:F4} elec={c.TotalElectricityCost:F4} savings={c.TotalCloudSavings:F4}");
        }
        if (m.StageFailures.Count > 0)
        {
            sb.AppendLine("  Stage failures: " + string.Join(", ", m.StageFailures.Select(s => $"{s.StageId}={s.FailureCount}")));
        }
        if (m.RetryHotspots.Count > 0)
        {
            sb.AppendLine("  Retry hotspots:");
            foreach (var h in m.RetryHotspots)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    - Task #{h.TaskId} ({h.StageId}): attempts={h.AttemptCount} failures={h.FailureCount}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatLogs(OverwatchLogsResponseDto r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Logs [source={r.Source}{(string.IsNullOrWhiteSpace(r.Level) ? "" : $", level>={r.Level}")}, file={r.LogFileName ?? "none"}] ({r.Entries.Count}/{r.TotalMatchedCount})");
        foreach (var e in r.Entries)
        {
            sb.AppendLine($"  [{e.Timestamp ?? "-"} {e.Level ?? "---"}] {e.SourceContext ?? ""}: {e.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWatchEventJson(string eventType, string rawData)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawData);
            return JsonSerializer.Serialize(doc.RootElement, CompactJsonOptions);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(
                new ControlPlaneWatchEventDto(eventType, DateTimeOffset.UtcNow, null, null, null, rawData),
                CompactJsonContext.ControlPlaneWatchEventDto);
        }
    }

    public static string FormatWatchEventText(string eventType, string rawData)
    {
        try
        {
            var ev = JsonSerializer.Deserialize(rawData, ControlPlaneJsonContext.Default.ControlPlaneWatchEventDto);
            if (ev is not null)
            {
                var scope = ev.TaskId.HasValue ? $" task=#{ev.TaskId}" : (ev.WorkspaceId.HasValue ? $" ws=#{ev.WorkspaceId}" : string.Empty);
                return $"[{ev.TimestampUtc:HH:mm:ss}] {ev.EventType}{scope}: {ev.Summary}";
            }
        }
        catch (JsonException)
        {
            // Fallback to raw event payload.
        }

        return $"[{eventType}] {rawData}";
    }
}
