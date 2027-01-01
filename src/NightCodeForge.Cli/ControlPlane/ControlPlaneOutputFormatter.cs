using System.Text;
using System.Text.Json;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Formats control-plane responses as deterministic camelCase JSON (via <see cref="ControlPlaneJsonContext"/>)
/// or concise human-readable terminal summaries.
/// </summary>
public static class ControlPlaneOutputFormatter
{
    private const int ShortCommitShaDisplayLength = 8;
    private const int MaxInlineTailPreviewLength = 240;

    public static string FormatJson(StatusResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.StatusResponseDto);

    public static string FormatJson(WorkspacesResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.WorkspacesResponseDto);

    public static string FormatJson(WorkspaceDetailDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.WorkspaceDetailDto);

    public static string FormatJson(TasksResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TasksResponseDto);

    public static string FormatJson(TaskDetailDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskDetailDto);

    public static string FormatJson(TaskLogsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskLogsResponseDto);

    public static string FormatJson(TaskDiffResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskDiffResponseDto);

    public static string FormatJson(TaskConversationsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskConversationsResponseDto);

    public static string FormatJson(DoctorResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.DoctorResponseDto);

    public static string FormatJson(QueueSnapshotDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.QueueSnapshotDto);

    public static string FormatJson(PromoteUrgentResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.PromoteUrgentResponseDto);

    public static string FormatJson(QueueReorderResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.QueueReorderResponseDto);

    public static string FormatJson(LlmStatusDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.LlmStatusDto);

    public static string FormatJson(LlmModelsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.LlmModelsResponseDto);

    public static string FormatJson(LlmPreloadResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.LlmPreloadResponseDto);

    public static string FormatJson(BlockedEgressResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.BlockedEgressResponseDto);

    public static string FormatJson(WorkflowsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.WorkflowsResponseDto);

    public static string FormatJson(WorkflowDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.WorkflowDto);

    public static string FormatJson(TaskFrictionDigestDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskFrictionDigestDto);

    public static string FormatJson(TaskShowWithFrictionDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskShowWithFrictionDto);

    public static string FormatJson(MetricsSummaryDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.MetricsSummaryDto);

    public static string FormatJson(OverwatchLogsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.OverwatchLogsResponseDto);

    public static string FormatJson(SandboxActionResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.SandboxActionResponseDto);

    public static string FormatJson(WorkspaceProbeResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.WorkspaceProbeResponseDto);

    public static string FormatJson(RemoveWorkspaceResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.RemoveWorkspaceResponseDto);

    public static string FormatJson(VerifyWorkspaceResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.VerifyWorkspaceResponseDto);

    public static string FormatJson(GitHubStatusResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.GitHubStatusResponseDto);

    public static string FormatJson(GitHubTestResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.GitHubTestResponseDto);

    public static string FormatJson(SettingsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.SettingsResponseDto);

    public static string FormatJson(MemoryListResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.MemoryListResponseDto);

    public static string FormatJson(MemoryFileResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.MemoryFileResponseDto);

    public static string FormatJson(SetMemoryResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.SetMemoryResponseDto);

    public static string FormatJson(DeleteMemoryResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.DeleteMemoryResponseDto);

    public static string FormatJson(ConfigExportResultDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.ConfigExportResultDto);

    public static string FormatJson(SyncTasksResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.SyncTasksResponseDto);

    public static string FormatJson(PromoteResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.PromoteResponseDto);

    public static string FormatJson(TaskMutationResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.TaskMutationResponseDto);

    public static string FormatJson(DemoteTaskResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.DemoteTaskResponseDto);

    public static string FormatJson(ApproveTaskResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.ApproveTaskResponseDto);

    public static string FormatJson(PurgeGitLocksResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.PurgeGitLocksResponseDto);

    public static string FormatJson(RecreateContainerResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.RecreateContainerResponseDto);

    public static string FormatJson(PruneStackImagesResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.PruneStackImagesResponseDto);

    public static string FormatJson(ResetRouterAffinityResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.ResetRouterAffinityResponseDto);

    public static string FormatJson(OperationsResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.OperationsResponseDto);

    public static string FormatJson(ConcurrencySnapshotDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.ConcurrencySnapshotDto);

    public static string FormatJson(SetConcurrencyResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.SetConcurrencyResponseDto);

    public static string FormatJson(CancelConcurrencyResponseDto dto) =>
        JsonSerializer.Serialize(dto, ControlPlaneJsonContext.Default.CancelConcurrencyResponseDto);

    public static string FormatSyncTasks(SyncTasksResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workspace #{dto.WorkspaceId} sync complete: {dto.Created.Count} created, {dto.Updated.Count} updated, {dto.UnchangedCount} unchanged ({dto.WrittenCount} mirrored).");
        foreach (var item in dto.Created)
        {
            sb.AppendLine($"  + #{item.Id} [{item.Status}] {item.Title} ({item.MarkdownPath})");
        }
        foreach (var item in dto.Updated)
        {
            sb.AppendLine($"  ~ #{item.Id} [{item.Status}] {item.Title} ({item.MarkdownPath})");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatPromote(PromoteResponseDto dto)
    {
        var prefix = dto.DryRun ? "[dry-run] " : string.Empty;
        if (dto.Items.Count == 0)
        {
            return $"{prefix}No tasks matched promotion criteria.";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{prefix}Promotion result ({dto.PromotedTaskIds.Count} task(s)):");
        foreach (var item in dto.Items)
        {
            var reason = string.IsNullOrWhiteSpace(item.Reason) ? string.Empty : $" — {item.Reason}";
            sb.AppendLine($"  - #{item.TaskId} [{item.Action}] {item.Title}{reason}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskMutation(TaskMutationResponseDto dto) =>
        $"Task #{dto.TaskId}: {dto.Message} (status={dto.Status}, actor={dto.Actor})";

    public static string FormatDemote(DemoteTaskResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.Append($"Task #{dto.Id} returned to {dto.Status}");
        if (dto.DiscardedWork)
        {
            sb.Append(" (discarded started execution state)");
        }
        if (dto.ClearedPullRequestNumber.HasValue)
        {
            sb.Append($" (unlinked PR #{dto.ClearedPullRequestNumber.Value} — close manually on GitHub if needed)");
        }
        if (dto.SkippedQuestionCount > 0)
        {
            sb.Append($" (skipped {dto.SkippedQuestionCount} question(s))");
        }
        if (dto.DependentTaskIds.Count > 0)
        {
            sb.AppendLine();
            sb.Append($"  Dependent task(s) remain blocked: {string.Join(", ", dto.DependentTaskIds.Select(id => $"#{id}"))}");
        }
        return sb.ToString();
    }

    public static string FormatApprove(ApproveTaskResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Task #{dto.TaskId}: {dto.Outcome} (status={dto.TaskStatus})");
        if (!string.IsNullOrWhiteSpace(dto.CommitSha))
        {
            sb.AppendLine($"  Commit SHA: {dto.CommitSha}");
        }
        if (dto.PullRequestNumber.HasValue)
        {
            sb.AppendLine($"  PR: #{dto.PullRequestNumber} {dto.PullRequestUrl}");
        }
        if (dto.ConflictFiles is { Count: > 0 })
        {
            sb.AppendLine($"  Conflicts: {string.Join(", ", dto.ConflictFiles)}");
        }
        if (!string.IsNullOrWhiteSpace(dto.Message))
        {
            sb.AppendLine($"  {dto.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatPurgeGitLocks(PurgeGitLocksResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Purged {dto.RemovedLockPaths.Count} stale Git lock(s) for workspace #{dto.WorkspaceId}" + (dto.TaskId.HasValue ? $" (task #{dto.TaskId})" : string.Empty) + ".");
        foreach (var path in dto.RemovedLockPaths)
        {
            sb.AppendLine($"  - {path}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatRecreateContainer(RecreateContainerResponseDto dto) =>
        $"Recreated container ({dto.ScopeKind}, workspace={dto.WorkspaceId?.ToString() ?? "system"}, task={dto.TaskId?.ToString() ?? "-"}): name={dto.ContainerName ?? "-"} running={dto.IsContainerRunning?.ToString() ?? "unknown"}";

    public static string FormatPruneStackImages(PruneStackImagesResponseDto dto)
    {
        var sb = new StringBuilder();
        var mode = dto.DryRun ? "Dry-run preview" : "Prune completed";
        sb.AppendLine($"{mode}: total={dto.TotalStackImages} kept={dto.KeptCount} candidates={dto.CandidateCount} removed={dto.RemovedCount}");
        sb.AppendLine(dto.DryRun
            ? $"Reclaimable space: {FormatByteSize(dto.ReclaimableBytes)}"
            : $"Reclaimed space: {FormatByteSize(dto.ReclaimedBytes)} (of {FormatByteSize(dto.ReclaimableBytes)} reclaimable)");

        if (dto.Candidates.Count > 0)
        {
            sb.AppendLine(dto.DryRun ? "Candidates for removal:" : "Removed candidates:");
            foreach (var candidate in dto.Candidates)
            {
                sb.AppendLine($"  - {candidate.ImageTag} ({candidate.ImageId}, {FormatByteSize(candidate.SizeBytes)})");
            }
        }

        if (dto.Kept.Count > 0)
        {
            sb.AppendLine("Kept (protected):");
            foreach (var kept in dto.Kept)
            {
                var reason = string.IsNullOrWhiteSpace(kept.ProtectionReason) ? "protected" : kept.ProtectionReason;
                sb.AppendLine($"  - {kept.ImageTag} ({kept.ImageId}, {FormatByteSize(kept.SizeBytes)}) [{reason}]");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatByteSize(long bytes)
    {
        const double k = 1024d;
        if (bytes >= k * k * k) return $"{bytes / (k * k * k):F2} GiB";
        if (bytes >= k * k) return $"{bytes / (k * k):F1} MiB";
        if (bytes >= k) return $"{bytes / k:F1} KiB";
        return $"{bytes} B";
    }

    public static string FormatResetRouterAffinity(ResetRouterAffinityResponseDto dto) =>
        $"Router session affinity for '{dto.SessionId}': {(dto.Released ? "released" : "not found / already released")}.";

    public static string FormatOperations(OperationsResponseDto dto) =>
        $"{dto.Message} (paused={dto.IsPaused}, changed={dto.Changed}, reclaim={dto.ReclaimStatus}, actor={dto.Actor})";

    public static string FormatConcurrencySnapshot(ConcurrencySnapshotDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Inference Workers: active={dto.ActiveWorkerCount} configured={dto.ConfiguredWorkerCount} range={dto.MinWorkerCount}..{dto.MaxWorkerCount}");
        sb.AppendLine($"Queue State:       processing={dto.ProcessingJobCount} enqueued={dto.EnqueuedJobCount} canApplyImmediately={dto.CanApplyImmediately} standby={dto.IsStandby}");
        if (dto.PendingTargetWorkerCount.HasValue)
        {
            var requestedBy = string.IsNullOrWhiteSpace(dto.PendingRequestedBy) ? "unknown" : dto.PendingRequestedBy;
            sb.AppendLine($"Pending Scaling:   {dto.ActiveWorkerCount} -> {dto.PendingTargetWorkerCount.Value} (requestedBy={requestedBy})");
        }
        else
        {
            sb.AppendLine("Pending Scaling:   none");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatSetConcurrency(SetConcurrencyResponseDto dto) =>
        $"{dto.Message} (status={dto.Status}, mode={dto.Mode}, previous={dto.PreviousWorkerCount}, target={dto.TargetWorkerCount})";

    public static string FormatCancelConcurrency(CancelConcurrencyResponseDto dto) =>
        $"{dto.Message} (cancelled={dto.Cancelled}, cancelledTarget={dto.CancelledTargetWorkerCount?.ToString() ?? "none"})";

    public static string FormatStatus(StatusResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NightCodeForge v{dto.Version} ({dto.ListeningUrl})");
        sb.AppendLine($"Ownership: {dto.OwnershipState} | Operations Paused: {dto.OperationsPaused} | Air-Gapped: {dto.AirGappedMode}");
        sb.AppendLine($"Workers: {dto.ActiveWorkerCount} (Hangfire Available: {dto.HangfireAvailable}) | In-Flight: {dto.InFlightCount} | Waiting: {dto.WaitingForHumanCount}");

        if (dto.Queues.Count > 0)
        {
            sb.AppendLine("Queues:");
            foreach (var q in dto.Queues)
            {
                sb.AppendLine($"  - {q.Name,-20} enqueued={q.Enqueued} processing={q.Processing} scheduled={q.Scheduled}");
            }
        }

        sb.AppendLine($"Backlog: {FormatCounts(dto.StatusCounts)}");
        if (dto.InternalCounts.Values.Any(v => v > 0))
        {
            sb.AppendLine($"Internal: {FormatCounts(dto.InternalCounts)}");
        }

        AppendCompactTaskSection(sb, "In-Flight Tasks", dto.InFlightTasks);
        AppendCompactTaskSection(sb, "Waiting For Human", dto.WaitingForHumanTasks);
        AppendCompactTaskSection(sb, "Failed Tasks", dto.FailedTasks);
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkspaces(WorkspacesResponseDto dto)
    {
        if (dto.Workspaces.Count == 0)
        {
            return "No workspaces registered.";
        }

        var sb = new StringBuilder();
        sb.AppendLine("ID   NAME                 IN-FLIGHT  REVIEW  WAITING  MODE              REPO PATH");
        foreach (var w in dto.Workspaces)
        {
            sb.AppendLine($"{w.Id,-4} {Truncate(w.Name, 20),-20} {w.InFlightCount,-10} {w.PendingReviewTaskCount,-7} {w.WaitingForHumanTaskCount,-8} {Truncate(w.ExecutionMode, 17),-17} {w.RepositoryPath}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkspaceDetail(WorkspaceDetailDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workspace #{dto.Id}: {dto.Name}");
        sb.AppendLine($"  Repository:  {dto.RepositoryPath}");
        sb.AppendLine($"  Base Branch: {dto.DefaultBaseBranch}");
        sb.AppendLine($"  Mode:        {dto.ExecutionMode} | Skills: {dto.GlobalSkillsInjectionMode}");
        if (!string.IsNullOrWhiteSpace(dto.ContainerImage))
        {
            sb.AppendLine($"  Container:   {dto.ContainerImage} ({dto.ContainerName ?? "auto"})");
        }
        sb.AppendLine($"  Timeouts:    build={dto.BuildTimeoutSeconds?.ToString() ?? "default"}s test={dto.TestTimeoutSeconds?.ToString() ?? "default"}s");
        sb.AppendLine($"  GitHub:      enabled={dto.GitHub.Enabled} repo={dto.GitHub.RepositoryOwner ?? "-"}/{dto.GitHub.RepositoryName ?? "-"} triage={dto.GitHub.IssueTriageEnabled} pr={dto.GitHub.PullRequestDeliveryEnabled} mirror={dto.GitHub.TaskMirroringEnabled}");
        sb.AppendLine($"  Tasks:       in-flight={dto.InFlightCount} review={dto.PendingReviewTaskCount} waiting={dto.WaitingForHumanTaskCount} | {FormatCounts(dto.StatusCounts)}");
        if (dto.Verification is not null)
        {
            var sha = !string.IsNullOrWhiteSpace(dto.Verification.VerifiedCommitSha)
                ? dto.Verification.VerifiedCommitSha[..Math.Min(ShortCommitShaDisplayLength, dto.Verification.VerifiedCommitSha.Length)]
                : "-";
            var stale = dto.Verification.IsVerificationStale == true ? " (stale)" : string.Empty;
            sb.AppendLine($"  Verified:    {dto.Verification.Status}{stale} | sha={sha} | at={dto.Verification.VerifiedAtUtc?.ToString("u") ?? "-"}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkspaceVerification(VerifyWorkspaceResponseDto dto)
    {
        var sb = new StringBuilder();
        var sha = !string.IsNullOrWhiteSpace(dto.VerifiedCommitSha)
            ? dto.VerifiedCommitSha[..Math.Min(ShortCommitShaDisplayLength, dto.VerifiedCommitSha.Length)]
            : "-";
        sb.AppendLine($"Workspace #{dto.WorkspaceId} ({dto.WorkspaceName}) Verification: {dto.Status}");
        sb.AppendLine($"  Branch:    {dto.BaseBranch ?? "-"} | Commit: {sha} | Duration: {dto.TotalDurationMs}ms");
        sb.AppendLine($"  Sandbox:   {dto.ExecutionMode} | Image: {dto.ContainerImage ?? "default"} | Container: {dto.ContainerName ?? "-"}");
        sb.AppendLine($"  Summary:   {dto.Summary}");
        if (dto.TestSummary is not null)
        {
            sb.AppendLine($"  Tests:     {dto.TestSummary.Passed}/{dto.TestSummary.Total} passed, {dto.TestSummary.Failed} failed (allowNoTests={dto.TestSummary.AllowNoTests}, fastFilter={dto.TestSummary.UsedFastCategoryFilter})");
        }

        sb.AppendLine("  Phases:");
        foreach (var phase in dto.Phases)
        {
            var exit = phase.ExitCode.HasValue ? $" exit={phase.ExitCode.Value}" : string.Empty;
            sb.AppendLine($"    [{phase.Status}] {phase.Name} ({phase.DurationMs}ms{exit}): {phase.Summary}");
            if (!string.IsNullOrWhiteSpace(phase.StderrTail))
            {
                sb.AppendLine($"      stderr: {Truncate(phase.StderrTail.Replace('\n', ' ').Trim(), MaxInlineTailPreviewLength)}");
            }
            else if (string.Equals(phase.Status, "Failed", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(phase.StdoutTail))
            {
                sb.AppendLine($"      stdout: {Truncate(phase.StdoutTail.Replace('\n', ' ').Trim(), MaxInlineTailPreviewLength)}");
            }
        }

        if (dto.RemediationHints.Count > 0)
        {
            sb.AppendLine("  Remediation Hints:");
            foreach (var hint in dto.RemediationHints)
            {
                sb.AppendLine($"    - {hint}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatTasks(TasksResponseDto dto)
    {
        if (dto.Tasks.Count == 0)
        {
            return "No matching tasks.";
        }

        var sb = new StringBuilder();
        sb.AppendLine("ID    WS   KIND  STATUS       STAGE              WAIT  TITLE");
        foreach (var t in dto.Tasks)
        {
            var wait = t.IsWaitingForHuman ? "yes" : "no";
            sb.AppendLine($"{t.Id,-5} {t.WorkspaceId,-4} {t.Kind,-5} {t.Status,-12} {Truncate(t.CurrentStageId, 18),-18} {wait,-5} {Truncate(t.Title, 60)}");
        }
        if (dto.TotalCount > dto.Tasks.Count)
        {
            sb.AppendLine($"Showing {dto.Tasks.Count} of {dto.TotalCount} tasks (limit={dto.Limit}).");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskDetail(TaskDetailDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Task #{dto.Id} [{dto.Kind}]: {dto.Title}");
        sb.AppendLine($"  Workspace: #{dto.WorkspaceId} ({dto.WorkspaceName ?? "-"}) | Status: {dto.Status} | Executed: {dto.HasExecutionRun} | Waiting: {dto.IsWaitingForHuman}");
        sb.AppendLine($"  Workflow:  {dto.WorkflowCode ?? "-"} (#{dto.WorkflowId?.ToString() ?? "-"}) | Stage: {dto.CurrentStageId} | Retries: {dto.Retries.WorkflowRetryCount}/{dto.Retries.MaxRetries?.ToString() ?? "-"}");
        sb.AppendLine($"  Branches:  {dto.BaseBranch} <- {dto.FeatureBranch}" + (dto.SquashCommitSha != null ? $" (squash: {dto.SquashCommitSha})" : string.Empty));
        if (dto.ParentTaskId.HasValue) sb.AppendLine($"  Parent:    #{dto.ParentTaskId.Value}");
        if (dto.ChildTaskIds.Count > 0) sb.AppendLine($"  Children:  {string.Join(", ", dto.ChildTaskIds.Select(id => $"#{id}"))} (blocking={dto.BlockingChildCount})");
        if (dto.DependsOn.Count > 0) sb.AppendLine($"  DependsOn: {string.Join(", ", dto.DependsOn.Select(id => $"#{id}"))}");
        if (dto.BlockedByTaskIds.Count > 0) sb.AppendLine($"  BlockedBy: {string.Join(", ", dto.BlockedByTaskIds.Select(id => $"#{id}"))}");

        var m = dto.QualityGateMetrics;
        sb.AppendLine($"  Coverage:  {m.Coverage.BaselinePercent:0.00}% -> {m.Coverage.CurrentPercent:0.00}% (raw: {m.Coverage.BaselineLineRate?.ToString() ?? "-"} -> {m.Coverage.CurrentLineRate?.ToString() ?? "-"}, delta: {m.Coverage.Delta?.ToString() ?? "-"})");
        sb.AppendLine($"  Tests:     total={m.Tests.CurrentTotal} (baseline={m.Tests.BaselineTotal?.ToString() ?? "-"}) passed={m.Tests.Passed} failed={m.Tests.Failed} duration={m.Tests.DurationMs}ms");
        sb.AppendLine($"  Warnings:  {m.Warnings.Baseline} -> {m.Warnings.Current} (delta={m.Warnings.Delta})");
        sb.AppendLine($"  SAST:      {m.Sast.GateStatus ?? m.Sast.OverallStatus} (blocking={m.Sast.BlockingCount}, advisory={m.Sast.AdvisoryCount})");

        if (dto.StageExecutions.Count > 0)
        {
            sb.AppendLine("  Stage Executions:");
            foreach (var r in dto.StageExecutions)
            {
                sb.AppendLine($"    - {r.StageId} [{r.StageKind}] {r.Status} ({r.DurationMs}ms, model={r.ModelName}, tokens={r.TotalTokens})");
            }
        }

        if (dto.Questions.Count > 0)
        {
            sb.AppendLine("  Questions:");
            foreach (var q in dto.Questions)
            {
                sb.AppendLine($"    - Q#{q.Id} [{q.Status}] ({q.StageId}): {Truncate(q.Prompt, 100)}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskLogs(TaskLogsResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Task #{dto.TaskId} Logs ({dto.Logs.Count}/{dto.TotalMatching}):");
        foreach (var l in dto.Logs)
        {
            sb.AppendLine($"[{l.Timestamp:O}] [{l.Level}] [{l.StageId ?? "-"}] {l.Message}");
        }

        if (dto.StageOutputs.Count > 0)
        {
            sb.AppendLine("Deterministic Stage Outputs:");
            foreach (var s in dto.StageOutputs)
            {
                sb.AppendLine($"  [{s.StageId}] cmd={s.Command ?? string.Join("; ", s.Commands)} (truncated={s.Truncated})");
                if (!string.IsNullOrEmpty(s.Output))
                {
                    sb.AppendLine(s.Output);
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskDiff(TaskDiffResponseDto dto, bool statOnly)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Task #{dto.TaskId} Diff ({dto.Provenance}, base={dto.BaseBranch}, +{dto.TotalAdditions}/-{dto.TotalDeletions}, {dto.Files.Count} files)");
        foreach (var f in dto.Files)
        {
            sb.AppendLine($"  {f.ChangeType,-8} +{f.Additions,-4} -{f.Deletions,-4} {f.Path}");
            if (!statOnly)
            {
                if (!string.IsNullOrEmpty(f.OldContent))
                {
                    sb.AppendLine("    --- old ---");
                    sb.AppendLine(Indent(f.OldContent, "    - "));
                }
                if (!string.IsNullOrEmpty(f.NewContent))
                {
                    sb.AppendLine("    +++ new +++");
                    sb.AppendLine(Indent(f.NewContent, "    + "));
                }
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatTaskConversations(TaskConversationsResponseDto dto)
    {
        if (dto.Conversations.Count == 0)
        {
            return $"No stage conversations recorded for task #{dto.TaskId}.";
        }

        var sb = new StringBuilder();
        foreach (var c in dto.Conversations)
        {
            sb.AppendLine($"Conversation #{c.ConversationId} stage={c.StageId} attempt={c.AttemptIndex} status={c.Status} model={c.ModelName ?? "-"} turns={c.Turns.Count}/{c.TotalTurns}");
            foreach (var t in c.Turns)
            {
                var summary = !string.IsNullOrWhiteSpace(t.ToolName)
                    ? $"tool={t.ToolName} err={t.IsError}"
                    : Truncate(t.Text ?? string.Empty, 120);
                sb.AppendLine($"  [{t.TurnIndex}] {t.Role}: {summary}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatDoctor(DoctorResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Environment Doctor ({dto.ScopeKind}) — {(dto.IsHealthy ? "HEALTHY" : "UNHEALTHY")}");
        foreach (var c in dto.Checks)
        {
            sb.AppendLine($"  [{c.Status,-7}] {c.Category} / {c.Name}: {c.Summary}");
            if (!string.IsNullOrWhiteSpace(c.RemediationHint))
            {
                sb.AppendLine($"            Hint: {c.RemediationHint}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatWorkspaceProbe(WorkspaceProbeResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Probe: {dto.CanonicalPath ?? "(invalid)"}");
        sb.AppendLine($"  Exists: {dto.Exists} | Git Repo: {dto.IsGitRepository} | Unborn HEAD: {dto.HasUnbornHead}");
        sb.AppendLine($"  Suggested Name: {dto.SuggestedName ?? "-"} | Tech Stack: {dto.DetectedTechStack}");
        sb.AppendLine($"  Base Branch: {dto.DetectedBaseBranch} | Branches: {(dto.AvailableBranches.Count > 0 ? string.Join(", ", dto.AvailableBranches) : "-")}");
        sb.AppendLine($"  AGENTS.md: {dto.HasAgentsMarkdown}");
        if (!string.IsNullOrWhiteSpace(dto.OriginRemoteUrl))
        {
            sb.AppendLine($"  Origin: {dto.OriginRemoteUrl}");
        }
        if (dto.RemoteUrls.Count > 0)
        {
            sb.AppendLine($"  Remotes: {string.Join(", ", dto.RemoteUrls)}");
        }
        if (dto.HasSubmodules || dto.SubmoduleCount > 0)
        {
            sb.AppendLine($"  Submodules: {dto.SubmoduleCount} declared | Uninitialized: {dto.UninitializedSubmoduleCount} | Dirty/Mismatched: {dto.DirtySubmoduleCount}");
        }
        if (!string.IsNullOrWhiteSpace(dto.SubmoduleWarning))
        {
            sb.AppendLine($"  Submodule Warning: {dto.SubmoduleWarning}");
        }
        if (!string.IsNullOrWhiteSpace(dto.WarningMessage))
        {
            sb.AppendLine($"  Warning: {dto.WarningMessage}");
        }
        if (!string.IsNullOrWhiteSpace(dto.LineEndingRecommendation))
        {
            sb.AppendLine($"  Line Endings: {dto.LineEndingRecommendation}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatGitHubTest(GitHubTestResponseDto dto)
    {
        var sb = new StringBuilder();
        var repo = string.IsNullOrWhiteSpace(dto.RepositoryFullName) ? "(unconfigured)" : dto.RepositoryFullName;
        var outcome = dto.Success ? "OK" : "FAILED";
        sb.AppendLine($"GitHub Access Probe [{outcome}]: {repo}");
        sb.AppendLine($"  Push Access:  {dto.HasPushAccess} | Admin Access: {dto.HasAdminAccess}");
        if (!string.IsNullOrWhiteSpace(dto.ErrorMessage))
        {
            sb.AppendLine($"  Error:        {dto.ErrorMessage}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatSettingsResponse(SettingsResponseDto dto)
    {
        var sb = new StringBuilder();
        var scopeLabel = dto.WorkspaceId.HasValue ? $"workspace #{dto.WorkspaceId.Value}" : "global";
        sb.AppendLine($"Settings [{dto.Section}] ({scopeLabel}):");
        sb.AppendLine(dto.Settings.ToString());
        if (dto.RestartRequired == true)
        {
            sb.AppendLine("NOTE: restartRequired=true — restart the NightCodeForge host to apply these changes.");
        }
        if (!string.IsNullOrWhiteSpace(dto.Message))
        {
            sb.AppendLine(dto.Message);
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatMemoryList(MemoryListResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workspace #{dto.WorkspaceId} Agent Memory:");
        if (dto.PinnedBudget is not null)
        {
            var health = dto.PinnedBudget.IsOverBudget
                ? "OVER BUDGET"
                : dto.PinnedBudget.IsNearBudget ? "NEAR BUDGET" : "OK";
            sb.AppendLine($"  MEMORY.md Budget: {dto.PinnedBudget.Lines}/{dto.PinnedBudget.MaxLines} lines ({dto.PinnedBudget.LinesPercent:0.0}%), {dto.PinnedBudget.Bytes}/{dto.PinnedBudget.MaxBytes} bytes ({dto.PinnedBudget.BytesPercent:0.0}%) [{health}]");
        }

        sb.AppendLine($"  Shared (Tier 1, read-only) [{dto.Shared.Count}]:");
        foreach (var entry in dto.Shared)
        {
            sb.AppendLine($"    - {entry.RelativePath} ({entry.LineCount} lines, {entry.SizeBytes} B) {Truncate(entry.Summary, 60)}");
        }

        sb.AppendLine($"  Local (Tier 2, read-write) [{dto.Local.Count}]:");
        foreach (var entry in dto.Local)
        {
            var pin = entry.IsPinned ? " [pinned]" : string.Empty;
            sb.AppendLine($"    - {entry.RelativePath}{pin} ({entry.LineCount} lines, {entry.SizeBytes} B) {Truncate(entry.Summary, 60)}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatMemoryFile(MemoryFileResponseDto dto)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# [{dto.Entry.Scope}] {dto.Entry.RelativePath} (workspace #{dto.WorkspaceId}, {dto.Entry.LineCount} lines, {dto.Entry.SizeBytes} B)");
        sb.Append(dto.Content);
        return sb.ToString();
    }

    private static string FormatCounts(IReadOnlyDictionary<string, int> counts) =>
        string.Join(" ", counts.Select(kvp => $"{kvp.Key}={kvp.Value}"));

    private static void AppendCompactTaskSection(StringBuilder sb, string title, IReadOnlyList<CompactTaskDto> tasks)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        sb.AppendLine($"{title}:");
        foreach (var t in tasks)
        {
            sb.AppendLine($"  - #{t.Id} [{t.WorkspaceName}] {t.Status} ({t.CurrentStageId}): {Truncate(t.Title, 70)}");
        }
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..(maxLen - 1)] + "…";

    private static string Indent(string text, string prefix) =>
        string.Join(Environment.NewLine, text.Split('\n').Select(line => prefix + line.TrimEnd('\r')));
}
