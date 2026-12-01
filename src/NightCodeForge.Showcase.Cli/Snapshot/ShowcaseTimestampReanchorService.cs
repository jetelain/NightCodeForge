using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Uniformly re-anchors timestamps forward to <c>referenceNow</c> while preserving chronological ordering,
/// stage durations, active running duration recency, and the 7-day Backlog retention window for curated
/// <see cref="TaskOverallStatus.Closed"/> tasks.
/// </summary>
public static class ShowcaseTimestampReanchorService
{
    private const int RetentionWindowDays = 7;
    private const int ClosedRetentionTargetMaxDays = 6;
    private const int ClosedRetentionSpacingHours = 6;
    private const int ClosedRetentionInitialOffsetHours = 2;
    private const int RunningStageBufferMinutes = 2;
    private const int RecentHighlightWindowHours = 24;
    private const int ReadyRecencyOffsetMinutes = 18;
    private const int WaitingRecencyOffsetMinutes = 16;
    private const int WaitingQuestionBufferMinutes = 2;

    public static DateTime ResolveReferenceNowUtc(
        ShowcaseRecipe recipe,
        DateTime? cliReferenceNowUtc,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var bufferMinutes = recipe.ReferenceNowBufferMinutes >= 0
            ? recipe.ReferenceNowBufferMinutes
            : ShowcaseCliConstants.DefaultReferenceNowBufferMinutes;

        return EnsureUtc(
            cliReferenceNowUtc
            ?? recipe.ReferenceNowUtc
            ?? timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-bufferMinutes));
    }

    public static async Task<DateTime> ReanchorAsync(
        AppDbContext db,
        ShowcaseRecipe recipe,
        ShowcaseCuratedRoles curatedRoles,
        DateTime? cliReferenceNowUtc,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(curatedRoles);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var referenceNow = ResolveReferenceNowUtc(recipe, cliReferenceNowUtc, timeProvider);
        await ReanchorGlobalTimelineAsync(db, referenceNow, cancellationToken).ConfigureAwait(false);
        await EnforcePostCurationWindowsAsync(db, curatedRoles, referenceNow, cancellationToken).ConfigureAwait(false);
        return referenceNow;
    }

    /// <summary>
    /// Shifts all authentic source entities uniformly forward so the latest historical activity aligns
    /// with <paramref name="referenceNowUtc"/>. Run before <see cref="ShowcaseLifecycleCurator"/> creates
    /// supplementary records so synthetic timestamps never mask the real source maximum.
    /// </summary>
    public static async Task ReanchorGlobalTimelineAsync(
        AppDbContext db,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        var referenceNow = EnsureUtc(referenceNowUtc);

        var workspaces = await db.Workspaces.ToListAsync(cancellationToken).ConfigureAwait(false);
        var tasks = await db.Tasks.ToListAsync(cancellationToken).ConfigureAwait(false);
        var stages = await db.StageExecutionRecords.ToListAsync(cancellationToken).ConfigureAwait(false);
        var checkpoints = await db.StageCheckpoints.ToListAsync(cancellationToken).ConfigureAwait(false);
        var conversations = await db.Conversations.ToListAsync(cancellationToken).ConfigureAwait(false);
        var turns = await db.ConversationTurns.ToListAsync(cancellationToken).ConfigureAwait(false);
        var histories = await db.TaskHistories.ToListAsync(cancellationToken).ConfigureAwait(false);
        var questions = await db.Questions.ToListAsync(cancellationToken).ConfigureAwait(false);
        var logs = await db.ExecutionLogs.ToListAsync(cancellationToken).ConfigureAwait(false);
        var attachments = await db.TaskAttachments.ToListAsync(cancellationToken).ConfigureAwait(false);
        var workflows = await db.WorkflowDefinitions.ToListAsync(cancellationToken).ConfigureAwait(false);
        var stageDefinitions = await db.StageDefinitions.ToListAsync(cancellationToken).ConfigureAwait(false);
        var settings = await db.SystemSettings.ToListAsync(cancellationToken).ConfigureAwait(false);

        var maxTimestamp = FindMaxTimestamp(
            tasks, stages, checkpoints, conversations, turns, histories, questions, logs, attachments);

        if (maxTimestamp.HasValue)
        {
            var delta = referenceNow - EnsureUtc(maxTimestamp.Value);
            ShiftAllEntities(
                delta,
                referenceNow,
                workspaces, tasks, stages, checkpoints, conversations, turns, histories, questions, logs, attachments, workflows, stageDefinitions, settings);
        }
    }

    /// <summary>
    /// Enforces the 7-day Backlog retention window on <c>Closed</c> tasks and keeps <c>Running</c>,
    /// <c>Ready</c>, and <c>WaitingForHuman</c> highlights anchored shortly before <paramref name="referenceNowUtc"/>.
    /// </summary>
    public static async Task EnforcePostCurationWindowsAsync(
        AppDbContext db,
        ShowcaseCuratedRoles curatedRoles,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(curatedRoles);

        var referenceNow = EnsureUtc(referenceNowUtc);

        var tasks = await db.Tasks.ToListAsync(cancellationToken).ConfigureAwait(false);
        var stages = await db.StageExecutionRecords.ToListAsync(cancellationToken).ConfigureAwait(false);
        var checkpoints = await db.StageCheckpoints.ToListAsync(cancellationToken).ConfigureAwait(false);
        var conversations = await db.Conversations.ToListAsync(cancellationToken).ConfigureAwait(false);
        var turns = await db.ConversationTurns.ToListAsync(cancellationToken).ConfigureAwait(false);
        var histories = await db.TaskHistories.ToListAsync(cancellationToken).ConfigureAwait(false);
        var questions = await db.Questions.ToListAsync(cancellationToken).ConfigureAwait(false);
        var logs = await db.ExecutionLogs.ToListAsync(cancellationToken).ConfigureAwait(false);

        // Enforce 7-day Backlog retention window on curated Closed tasks
        var cutoffLimit = referenceNow.AddDays(-RetentionWindowDays).AddHours(1);
        var curatedClosedSet = curatedRoles.ClosedTaskIds.ToHashSet();
        var closedTasks = tasks
            .Where(t => curatedClosedSet.Contains(t.Id) ||
                        (t.WorkspaceId == curatedRoles.PrimaryWorkspaceId && t.Status == TaskOverallStatus.Closed))
            .ToList();

        for (int idx = 0; idx < closedTasks.Count; idx++)
        {
            var closedTask = closedTasks[idx];
            var currentUpdated = EnsureUtc(closedTask.UpdatedAt);
            if (currentUpdated < cutoffLimit || currentUpdated > referenceNow)
            {
                var targetAgeHours = Math.Min(ClosedRetentionTargetMaxDays * 24, ClosedRetentionInitialOffsetHours + (idx * ClosedRetentionSpacingHours));
                var targetUpdatedAt = referenceNow.AddHours(-targetAgeHours);
                var taskDelta = targetUpdatedAt - currentUpdated;
                ShiftSingleTaskSubtree(closedTask, taskDelta, stages, checkpoints, conversations, turns, histories, questions, logs);
            }
        }

        // Keep the active Running task/stage anchored shortly before referenceNow without inverting earlier stages or collapsing turns
        var runningTask = tasks.FirstOrDefault(t => t.Id == curatedRoles.RunningTaskId);
        if (runningTask != null)
        {
            var latestCompletedEnd = stages
                .Where(r => r.TaskId == runningTask.Id && r.Status == StageExecutionStatus.Completed)
                .Select(r => EnsureUtc(r.CompletedAt ?? r.StartedAt))
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            var targetStartedAt = referenceNow.AddMinutes(-RunningStageBufferMinutes);
            if (latestCompletedEnd != DateTime.MinValue && latestCompletedEnd > targetStartedAt)
            {
                targetStartedAt = latestCompletedEnd <= referenceNow
                    ? latestCompletedEnd
                    : referenceNow;
            }

            var runningStage = stages.FirstOrDefault(r => r.TaskId == runningTask.Id && r.Status == StageExecutionStatus.Running);
            if (runningStage != null)
            {
                runningStage.StartedAt = targetStartedAt;
                runningStage.CompletedAt = null;
            }

            var runningConv = conversations.FirstOrDefault(c =>
                c.TaskId == runningTask.Id &&
                c.ConversationType == ConversationType.StageRun &&
                c.Status == StageExecutionStatus.Running);
            if (runningConv != null)
            {
                var convDelta = targetStartedAt - EnsureUtc(runningConv.StartedAt);
                runningConv.StartedAt = Shift(runningConv.StartedAt, convDelta);
                runningConv.CompletedAt = null;

                var convTurns = turns.Where(t => t.ConversationId == runningConv.Id).ToList();
                DateTime? maxTurnTs = null;
                foreach (var turn in convTurns)
                {
                    var shifted = Shift(turn.Timestamp, convDelta);
                    turn.Timestamp = shifted;
                    if (!maxTurnTs.HasValue || shifted > maxTurnTs.Value)
                    {
                        maxTurnTs = shifted;
                    }
                }

                // If shifting puts a multi-minute turn past referenceNow, shift the entire conversation back
                // together so relative turn spacing and StartedAt <= turn ordering remain intact.
                if (maxTurnTs.HasValue && maxTurnTs.Value > referenceNow)
                {
                    var pullback = referenceNow - maxTurnTs.Value;
                    runningConv.StartedAt = Shift(runningConv.StartedAt, pullback);
                    foreach (var turn in convTurns)
                    {
                        turn.Timestamp = Shift(turn.Timestamp, pullback);
                    }
                    if (runningStage != null && EnsureUtc(runningStage.StartedAt) > EnsureUtc(runningConv.StartedAt))
                    {
                        runningStage.StartedAt = runningConv.StartedAt;
                    }
                }
            }

            if (EnsureUtc(runningTask.CreatedAt) > EnsureUtc(targetStartedAt))
            {
                runningTask.CreatedAt = targetStartedAt.AddMinutes(-1);
            }
            runningTask.UpdatedAt = referenceNow;
        }

        // Keep curated Ready & WaitingForHuman tasks recent (within 24h of referenceNow) so Home cards match live activity
        var readyTask = tasks.FirstOrDefault(t => t.Id == curatedRoles.ReadyTaskId);
        if (readyTask != null)
        {
            var currentReadyUpdated = EnsureUtc(readyTask.UpdatedAt);
            if (currentReadyUpdated < referenceNow.AddHours(-RecentHighlightWindowHours) || currentReadyUpdated > referenceNow)
            {
                var targetReadyAt = referenceNow.AddMinutes(-ReadyRecencyOffsetMinutes);
                ShiftSingleTaskSubtree(readyTask, targetReadyAt - currentReadyUpdated, stages, checkpoints, conversations, turns, histories, questions, logs);
            }
        }

        var waitingTask = tasks.FirstOrDefault(t => t.Id == curatedRoles.WaitingForHumanTaskId);
        if (waitingTask != null)
        {
            var currentWaitingUpdated = EnsureUtc(waitingTask.UpdatedAt);
            if (currentWaitingUpdated < referenceNow.AddHours(-RecentHighlightWindowHours) || currentWaitingUpdated > referenceNow)
            {
                var targetWaitingAt = referenceNow.AddMinutes(-WaitingRecencyOffsetMinutes);
                ShiftSingleTaskSubtree(waitingTask, targetWaitingAt - currentWaitingUpdated, stages, checkpoints, conversations, turns, histories, questions, logs);
            }

            var waitingUpdated = EnsureUtc(waitingTask.UpdatedAt);
            foreach (var pendingQuestion in questions.Where(q => q.TaskId == waitingTask.Id && q.Status == QuestionStatus.Pending))
            {
                var askedUtc = EnsureUtc(pendingQuestion.AskedAt);
                if (askedUtc < referenceNow.AddHours(-RecentHighlightWindowHours) || askedUtc > waitingUpdated)
                {
                    pendingQuestion.AskedAt = waitingUpdated.AddMinutes(-WaitingQuestionBufferMinutes);
                }
            }
        }
    }

    private static DateTime? FindMaxTimestamp(
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlyList<StageExecutionRecord> stages,
        IReadOnlyList<StageCheckpoint> checkpoints,
        IReadOnlyList<Conversation> conversations,
        IReadOnlyList<ConversationTurn> turns,
        IReadOnlyList<ForgeTaskHistory> histories,
        IReadOnlyList<Question> questions,
        IReadOnlyList<ExecutionLog> logs,
        IReadOnlyList<TaskAttachment> attachments)
    {
        DateTime? max = null;

        void Consider(DateTime? dt)
        {
            if (!dt.HasValue || dt.Value == DateTime.MinValue || dt.Value == DateTime.MaxValue) return;
            var utc = EnsureUtc(dt.Value);
            if (!max.HasValue || utc > max.Value)
            {
                max = utc;
            }
        }

        foreach (var t in tasks) { Consider(t.CreatedAt); Consider(t.UpdatedAt); }
        foreach (var s in stages) { Consider(s.StartedAt); Consider(s.CompletedAt); }
        foreach (var cp in checkpoints) { Consider(cp.CreatedAt); }
        foreach (var c in conversations) { Consider(c.StartedAt); Consider(c.CompletedAt); }
        foreach (var turn in turns) { Consider(turn.Timestamp); }
        foreach (var h in histories) { Consider(h.ChangedAt); }
        foreach (var q in questions) { Consider(q.AskedAt); Consider(q.AnsweredAt); }
        foreach (var l in logs) { Consider(l.Timestamp); }
        foreach (var a in attachments) { Consider(a.CreatedAt); }

        return max;
    }

    private static void ShiftAllEntities(
        TimeSpan delta,
        DateTime referenceNowUtc,
        IReadOnlyList<Workspace> workspaces,
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlyList<StageExecutionRecord> stages,
        IReadOnlyList<StageCheckpoint> checkpoints,
        IReadOnlyList<Conversation> conversations,
        IReadOnlyList<ConversationTurn> turns,
        IReadOnlyList<ForgeTaskHistory> histories,
        IReadOnlyList<Question> questions,
        IReadOnlyList<ExecutionLog> logs,
        IReadOnlyList<TaskAttachment> attachments,
        IReadOnlyList<WorkflowDefinition> workflows,
        IReadOnlyList<StageDefinition> stageDefinitions,
        IReadOnlyList<SystemSetting> settings)
    {
        foreach (var w in workspaces)
        {
            var shifted = Shift(w.CreatedAt, delta);
            w.CreatedAt = shifted > referenceNowUtc ? referenceNowUtc : shifted;
        }
        foreach (var t in tasks)
        {
            t.CreatedAt = Shift(t.CreatedAt, delta);
            t.UpdatedAt = Shift(t.UpdatedAt, delta);
        }
        foreach (var s in stages)
        {
            s.StartedAt = Shift(s.StartedAt, delta);
            if (s.CompletedAt.HasValue) s.CompletedAt = Shift(s.CompletedAt.Value, delta);
        }
        foreach (var cp in checkpoints) cp.CreatedAt = Shift(cp.CreatedAt, delta);
        foreach (var c in conversations)
        {
            c.StartedAt = Shift(c.StartedAt, delta);
            if (c.CompletedAt.HasValue) c.CompletedAt = Shift(c.CompletedAt.Value, delta);
        }
        foreach (var turn in turns) turn.Timestamp = Shift(turn.Timestamp, delta);
        foreach (var h in histories) h.ChangedAt = Shift(h.ChangedAt, delta);
        foreach (var q in questions)
        {
            q.AskedAt = Shift(q.AskedAt, delta);
            if (q.AnsweredAt.HasValue) q.AnsweredAt = Shift(q.AnsweredAt.Value, delta);
        }
        foreach (var l in logs) l.Timestamp = Shift(l.Timestamp, delta);
        foreach (var a in attachments)
        {
            var shifted = Shift(a.CreatedAt, delta);
            a.CreatedAt = shifted > referenceNowUtc ? referenceNowUtc : shifted;
        }
        foreach (var wf in workflows)
        {
            var c = Shift(wf.CreatedAt, delta);
            var u = Shift(wf.UpdatedAt, delta);
            wf.CreatedAt = c > referenceNowUtc ? referenceNowUtc : c;
            wf.UpdatedAt = u > referenceNowUtc ? referenceNowUtc : u;
        }
        foreach (var sd in stageDefinitions)
        {
            var c = Shift(sd.CreatedAt, delta);
            sd.CreatedAt = c > referenceNowUtc ? referenceNowUtc : c;
        }
        foreach (var s in settings)
        {
            var shifted = ShiftOffset(s.UpdatedAt, delta);
            var refOffset = new DateTimeOffset(referenceNowUtc, TimeSpan.Zero);
            s.UpdatedAt = shifted > refOffset ? refOffset : shifted;
        }
    }

    private static void ShiftSingleTaskSubtree(
        ForgeTask task,
        TimeSpan delta,
        IReadOnlyList<StageExecutionRecord> stages,
        IReadOnlyList<StageCheckpoint> checkpoints,
        IReadOnlyList<Conversation> conversations,
        IReadOnlyList<ConversationTurn> turns,
        IReadOnlyList<ForgeTaskHistory> histories,
        IReadOnlyList<Question> questions,
        IReadOnlyList<ExecutionLog> logs)
    {
        task.CreatedAt = Shift(task.CreatedAt, delta);
        task.UpdatedAt = Shift(task.UpdatedAt, delta);

        foreach (var s in stages.Where(r => r.TaskId == task.Id))
        {
            s.StartedAt = Shift(s.StartedAt, delta);
            if (s.CompletedAt.HasValue) s.CompletedAt = Shift(s.CompletedAt.Value, delta);
        }
        foreach (var cp in checkpoints.Where(c => c.TaskId == task.Id))
        {
            cp.CreatedAt = Shift(cp.CreatedAt, delta);
        }
        var taskConvIds = conversations.Where(c => c.TaskId == task.Id).Select(c => c.Id).ToHashSet();
        foreach (var c in conversations.Where(c => c.TaskId == task.Id))
        {
            c.StartedAt = Shift(c.StartedAt, delta);
            if (c.CompletedAt.HasValue) c.CompletedAt = Shift(c.CompletedAt.Value, delta);
        }
        foreach (var turn in turns.Where(t => taskConvIds.Contains(t.ConversationId)))
        {
            turn.Timestamp = Shift(turn.Timestamp, delta);
        }
        foreach (var h in histories.Where(h => h.TaskId == task.Id))
        {
            h.ChangedAt = Shift(h.ChangedAt, delta);
        }
        foreach (var q in questions.Where(q => q.TaskId == task.Id))
        {
            q.AskedAt = Shift(q.AskedAt, delta);
            if (q.AnsweredAt.HasValue) q.AnsweredAt = Shift(q.AnsweredAt.Value, delta);
        }
        foreach (var l in logs.Where(l => l.TaskId == task.Id))
        {
            l.Timestamp = Shift(l.Timestamp, delta);
        }
    }

    private static DateTime Shift(DateTime value, TimeSpan delta)
    {
        var utc = EnsureUtc(value);
        if (utc == DateTime.MinValue || utc == DateTime.MaxValue)
        {
            return utc;
        }

        var ticks = utc.Ticks + delta.Ticks;
        if (ticks <= DateTime.MinValue.Ticks) return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        if (ticks >= DateTime.MaxValue.Ticks) return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    private static DateTimeOffset ShiftOffset(DateTimeOffset value, TimeSpan delta)
    {
        var utc = value.ToUniversalTime();
        var ticks = utc.UtcTicks + delta.Ticks;
        if (ticks <= DateTimeOffset.MinValue.UtcTicks) return DateTimeOffset.MinValue;
        if (ticks >= DateTimeOffset.MaxValue.UtcTicks) return DateTimeOffset.MaxValue;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
