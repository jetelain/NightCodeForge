using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Resolved task and conversation IDs guaranteeing all 8 representative showcase states.
/// </summary>
public sealed record ShowcaseCuratedRoles(
    int PrimaryWorkspaceId,
    IReadOnlyList<int> SuggestedTaskIds,
    IReadOnlyList<int> OpenTaskIds,
    int DagParentTaskId,
    int DagChildTaskId,
    int RunningTaskId,
    int WaitingForHumanTaskId,
    int ReadyTaskId,
    IReadOnlyList<int> ClosedTaskIds,
    int FailedTaskId,
    int IdeationConversationId);

/// <summary>
/// Curates the primary showcase workspace so all representative lifecycle states, DAG dependencies,
/// HITL clarifications, review diffs, failure diagnostics, and an active ideation session coexist cleanly.
/// </summary>
public static class ShowcaseLifecycleCurator
{
    private const string DefaultAgentProfileId = StandardStageIds.TaskReview;
    private const string DefaultSquashCommitSha = "7a9d4e2f1b8c6035a2f9e1d4c8b7a6054e3d2c1b";
    private const string DefaultLocalTarget = "Local";
    private const string DefaultBaseBranch = "main";
    private const string DefaultCurrency = "USD";
    private const string MemoryCleanupTitleFragment = "Memory Cleanup";
    private const string MemoryStageFragment = "memory";

    private const int StageOrderTriage = 0;
    private const int StageOrderTaskReview = 1;
    private const int StageOrderPreImplementation = 2;
    private const int StageOrderImplementation = 3;
    private const int StageOrderPostImplementationGates = 4;
    private const int StageOrderCodeReview = 5;
    private const int StageOrderPostReviewVerification = 6;
    private const int StageOrderMerge = 7;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<ShowcaseCuratedRoles> CurateAsync(
        AppDbContext db,
        int primaryWorkspaceId,
        ShowcaseRecipe recipe,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(recipe);

        var refNow = EnsureUtc(referenceNowUtc);

        var workspace = await db.Workspaces
            .FirstAsync(w => w.Id == primaryWorkspaceId, cancellationToken)
            .ConfigureAwait(false);

        var tasks = await db.Tasks
            .Include(t => t.ExecutionRecords)
            .Include(t => t.Conversations)
                .ThenInclude(c => c.Turns)
            .Include(t => t.Questions)
            .Include(t => t.ExecutionLogs)
            .Include(t => t.Dependencies)
            .Where(t => t.WorkspaceId == primaryWorkspaceId)
            .OrderBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var allEdges = await db.TaskDependencies
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var assignedIds = new HashSet<int>();
        var pins = recipe.RolePins;

        // Pass 1: Pre-claim explicit pins and natural role matches so a later role never steals
        // a task that already cleanly satisfies an earlier/later lifecycle state (e.g. Closed/Failed).
        var readyTask = TryPreClaim(tasks, assignedIds, pins.ReadyTaskId,
            t => t.Status == TaskOverallStatus.Ready && t.HasExecutionRun && !t.IsWaitingForHuman && HasFrozenReviewFiles(t))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.HasExecutionRun &&
                     HasFrozenReviewFiles(t) &&
                     !HasDependentClosedOrReadyTask(t.Id, tasks, allEdges) &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.HasExecutionRun &&
                     HasFrozenReviewFiles(t) &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Ready && t.HasExecutionRun && !t.IsWaitingForHuman);

        var waitingTask = TryPreClaim(tasks, assignedIds, pins.WaitingForHumanTaskId,
            t => t.Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
                 t.IsWaitingForHuman &&
                 t.Questions.Any(q => q.Status == QuestionStatus.Pending))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
                     t.Questions.Count > 0)
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.Questions.Count > 0 &&
                     !HasDependentClosedOrReadyTask(t.Id, tasks, allEdges) &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.Questions.Count > 0 &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id));

        var runningTask = TryPreClaim(tasks, assignedIds, pins.RunningTaskId,
            t => t.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented &&
                 !t.IsWaitingForHuman &&
                 (t.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Running) ||
                  t.Conversations.Any(c => c.ConversationType == ConversationType.StageRun && c.Status == StageExecutionStatus.Running)))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented or TaskOverallStatus.Open &&
                     !t.IsWaitingForHuman &&
                     HasAgenticStageTurns(t))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.HasExecutionRun &&
                     HasAgenticStageTurns(t) &&
                     !HasDependentClosedOrReadyTask(t.Id, tasks, allEdges) &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id))
            ?? TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed &&
                     t.HasExecutionRun &&
                     HasAgenticStageTurns(t) &&
                     HasAnotherAvailableClosedTask(tasks, assignedIds, t.Id));

        var failedTask = TryPreClaim(tasks, assignedIds, pins.FailedTaskId,
            t => t.Status == TaskOverallStatus.Failed);

        var closedTasks = new List<ForgeTask>();
        foreach (var pinnedClosedId in pins.ClosedTaskIds)
        {
            var pinned = ClaimPinnedIfAvailable(tasks, assignedIds, pinnedClosedId);
            if (pinned != null) closedTasks.Add(pinned);
        }
        if (closedTasks.Count == 0)
        {
            var naturalClosed = TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Closed && t.HasExecutionRun);
            if (naturalClosed != null) closedTasks.Add(naturalClosed);
        }

        var dagParent = TryPreClaim(tasks, assignedIds, pins.DagParentTaskId ?? pins.OpenTaskIds.FirstOrDefault(),
            t => t.Status == TaskOverallStatus.Open && !t.IsWaitingForHuman);
        var dagChild = TryPreClaim(tasks, assignedIds, pins.DagChildTaskId ?? pins.OpenTaskIds.Skip(1).FirstOrDefault(),
            t => t.Status == TaskOverallStatus.Open && !t.IsWaitingForHuman);

        var suggestedTasks = new List<ForgeTask>();
        foreach (var pinnedSuggestedId in pins.SuggestedTaskIds)
        {
            var pinned = ClaimPinnedIfAvailable(tasks, assignedIds, pinnedSuggestedId);
            if (pinned != null) suggestedTasks.Add(pinned);
        }
        if (suggestedTasks.Count == 0)
        {
            var naturalSuggested = TryPreClaim(tasks, assignedIds, null,
                t => t.Status == TaskOverallStatus.Suggested);
            if (naturalSuggested != null) suggestedTasks.Add(naturalSuggested);
        }

        // Pass 2: Fill any missing roles from remaining unassigned tasks or supplementary creations.
        readyTask ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Add structured retry telemetry to gateway client",
                "Expose per-attempt latency and backoff metrics in gateway status reports and monitoring UI.",
                TaskOverallStatus.Ready, TaskPriority.High, hasExecutionRun: true, StandardStageIds.PostReviewVerification, refNow, cancellationToken))
            .ConfigureAwait(false);
        EnsureReadyTaskState(db, workspace, readyTask, refNow);

        runningTask ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Implement streaming diff hunk virtualization",
                "Virtualize large file diff hunks in the Review Room so multi-thousand-line patches scroll at 60fps.",
                TaskOverallStatus.Implemented, TaskPriority.Critical, hasExecutionRun: true, StandardStageIds.Implementation, refNow, cancellationToken))
            .ConfigureAwait(false);
        await EnsureRunningTaskStateAsync(db, runningTask, refNow, cancellationToken).ConfigureAwait(false);

        waitingTask ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Define graceful timeout fallback for routing target probes",
                "Confirm whether degraded health probes should trigger immediate circuit-breaking or bounded retries.",
                TaskOverallStatus.Reviewed, TaskPriority.High, hasExecutionRun: true, StandardStageIds.TaskReview, refNow, cancellationToken))
            .ConfigureAwait(false);
        EnsureWaitingForHumanState(db, waitingTask, refNow);

        failedTask ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Migrate legacy container entrypoint healthcheck",
                "Replace legacy polling script with deterministic TCP readiness probe inside sandbox image.",
                TaskOverallStatus.Failed, TaskPriority.Normal, hasExecutionRun: true, StandardStageIds.PostImplementationGates, refNow, cancellationToken))
            .ConfigureAwait(false);
        EnsureFailedTaskState(db, failedTask, refNow);

        if (closedTasks.Count == 0)
        {
            var closed = await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
                CreateSupplementaryTaskAsync(db, workspace, "Harden SQLite WAL checkpoint scheduler",
                    "Prevent long-running read transactions from stalling WAL truncation under burst queue load.",
                    TaskOverallStatus.Closed, TaskPriority.High, hasExecutionRun: true, StandardStageIds.Merge, refNow, cancellationToken))
                .ConfigureAwait(false);
            closedTasks.Add(closed);
        }
        foreach (var closed in closedTasks)
        {
            await EnsureClosedTaskStateAsync(db, closed, refNow, cancellationToken).ConfigureAwait(false);
        }

        dagParent ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Extract shared queue priority comparator",
                "Unify stage queue tier ordering between Hangfire dispatchers and DevQueue snapshot sorting.",
                TaskOverallStatus.Open, TaskPriority.High, hasExecutionRun: false, string.Empty, refNow, cancellationToken))
            .ConfigureAwait(false);
        EnsureOpenTaskState(dagParent);

        dagChild ??= await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
            CreateSupplementaryTaskAsync(db, workspace, "Add adaptive queue starvation guardrails",
                "Ensure Tier 3 task-review items age into higher priority after configurable SLA threshold.",
                TaskOverallStatus.Open, TaskPriority.Normal, hasExecutionRun: false, string.Empty, refNow, cancellationToken))
            .ConfigureAwait(false);
        EnsureOpenTaskState(dagChild);

        var (effectiveDagParentId, effectiveDagChildId) = await EnsureDependencyEdgeAsync(
            db,
            dagChild.Id,
            dagParent.Id,
            cancellationToken).ConfigureAwait(false);

        var openTaskIds = new List<int> { dagParent.Id, dagChild.Id };
        foreach (var extraOpenId in pins.OpenTaskIds)
        {
            var t = ClaimPinnedIfAvailable(tasks, assignedIds, extraOpenId);
            if (t != null)
            {
                EnsureOpenTaskState(t);
                openTaskIds.Add(t.Id);
            }
        }

        if (suggestedTasks.Count == 0)
        {
            var suggested = await ClaimFallbackOrCreateAsync(tasks, assignedIds, () =>
                CreateSupplementaryTaskAsync(db, workspace, "Add keyboard navigation shortcuts to Review Room",
                    "Support j/k file traversal and r to open inline review feedback drawer.",
                    TaskOverallStatus.Suggested, TaskPriority.Low, hasExecutionRun: false, string.Empty, refNow, cancellationToken))
                .ConfigureAwait(false);
            suggestedTasks.Add(suggested);
        }
        foreach (var suggested in suggestedTasks)
        {
            suggested.Status = TaskOverallStatus.Suggested;
            suggested.IsWaitingForHuman = false;
            suggested.IsDeferredByPause = false;
        }

        // Normalize remaining unpinned tasks AND clear stale Running/Pending flags on non-designated tasks
        // across ALL retained workspaces so ShowcaseBundleTokenResolver and /inbox remain consistent.
        foreach (var other in tasks.Where(t => !assignedIds.Contains(t.Id)))
        {
            other.IsDeferredByPause = false;
            if (other.Status == TaskOverallStatus.Ready && !HasFrozenReviewFiles(other))
            {
                other.Status = other.HasExecutionRun ? TaskOverallStatus.Closed : TaskOverallStatus.Open;
                other.IsWaitingForHuman = false;
            }
            else if (other.Status is not (TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented))
            {
                other.IsWaitingForHuman = false;
            }
            else if (other.Status == TaskOverallStatus.Open && other.IsWaitingForHuman)
            {
                other.IsWaitingForHuman = false;
            }
        }

        await NormalizeNonDesignatedRunningAndQuestionStatesAsync(
            db,
            runningTask.Id,
            waitingTask.Id,
            refNow,
            cancellationToken).ConfigureAwait(false);

        await RemoveContradictoryDependenciesAsync(db, tasks, runningTask.Id, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // 8. Ensure active Ideation conversation with turns & proposals referencing curated tasks
        var ideationConv = await EnsureActiveIdeationSessionAsync(
            db,
            workspace,
            pins.IdeationConversationId,
            [dagParent, dagChild, suggestedTasks[0]],
            refNow,
            cancellationToken).ConfigureAwait(false);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new ShowcaseCuratedRoles(
            PrimaryWorkspaceId: primaryWorkspaceId,
            SuggestedTaskIds: suggestedTasks.Select(t => t.Id).ToList(),
            OpenTaskIds: openTaskIds,
            DagParentTaskId: effectiveDagParentId,
            DagChildTaskId: effectiveDagChildId,
            RunningTaskId: runningTask.Id,
            WaitingForHumanTaskId: waitingTask.Id,
            ReadyTaskId: readyTask.Id,
            ClosedTaskIds: closedTasks.Select(t => t.Id).ToList(),
            FailedTaskId: failedTask.Id,
            IdeationConversationId: ideationConv.Id);
    }

    private static async Task NormalizeNonDesignatedRunningAndQuestionStatesAsync(
        AppDbContext db,
        int designatedRunningTaskId,
        int designatedWaitingTaskId,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken)
    {
        var staleRunningRecords = await db.StageExecutionRecords
            .Where(r => r.TaskId != designatedRunningTaskId && r.Status == StageExecutionStatus.Running)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var rec in staleRunningRecords)
        {
            rec.Status = StageExecutionStatus.Completed;
            rec.CompletedAt ??= ClampAtOrBefore(EnsureUtc(rec.StartedAt).AddMinutes(2), referenceNowUtc);
        }

        var staleRunningStageConvs = await db.Conversations
            .Where(c => c.ConversationType == ConversationType.StageRun &&
                        c.TaskId != designatedRunningTaskId &&
                        c.Status == StageExecutionStatus.Running)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var conv in staleRunningStageConvs)
        {
            conv.Status = StageExecutionStatus.Completed;
            conv.CompletedAt ??= ClampAtOrBefore(EnsureUtc(conv.StartedAt).AddMinutes(2), referenceNowUtc);
        }

        var orphanPendingQuestions = await db.Questions
            .Where(q => q.TaskId != designatedWaitingTaskId && q.Status == QuestionStatus.Pending)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var q in orphanPendingQuestions)
        {
            q.Status = QuestionStatus.Skipped;
        }
    }

    private static ForgeTask? ClaimPinnedIfAvailable(List<ForgeTask> tasks, HashSet<int> assignedIds, int? pinnedId)
    {
        if (!pinnedId.HasValue)
        {
            return null;
        }

        var match = tasks.FirstOrDefault(t => t.Id == pinnedId.Value && !assignedIds.Contains(t.Id));
        if (match != null)
        {
            assignedIds.Add(match.Id);
        }
        return match;
    }

    private static ForgeTask? TryPreClaim(
        List<ForgeTask> tasks,
        HashSet<int> assignedIds,
        int? preferredId,
        Func<ForgeTask, bool> naturalPredicate)
    {
        ForgeTask? chosen = null;

        if (preferredId.HasValue && preferredId.Value > 0)
        {
            chosen = tasks.FirstOrDefault(t => t.Id == preferredId.Value && !assignedIds.Contains(t.Id));
        }

        chosen ??= tasks
            .Where(t => !assignedIds.Contains(t.Id) && naturalPredicate(t))
            .OrderByDescending(t => t.HasExecutionRun)
            .ThenBy(t => t.Priority)
            .ThenByDescending(t => t.UpdatedAt)
            .FirstOrDefault();

        if (chosen != null)
        {
            assignedIds.Add(chosen.Id);
        }

        return chosen;
    }

    private static async Task<ForgeTask> ClaimFallbackOrCreateAsync(
        List<ForgeTask> tasks,
        HashSet<int> assignedIds,
        Func<Task<ForgeTask>> createFallbackAsync)
    {
        var chosen = tasks
            .Where(t => !assignedIds.Contains(t.Id))
            .OrderBy(t => t.HasExecutionRun ? 1 : 0)
            .ThenByDescending(t => t.Priority)
            .ThenByDescending(t => t.UpdatedAt)
            .FirstOrDefault();

        if (chosen == null)
        {
            chosen = await createFallbackAsync().ConfigureAwait(false);
            tasks.Add(chosen);
        }

        assignedIds.Add(chosen.Id);
        return chosen;
    }

    private static async Task<ForgeTask> CreateSupplementaryTaskAsync(
        AppDbContext db,
        Workspace workspace,
        string title,
        string description,
        TaskOverallStatus status,
        int priority,
        bool hasExecutionRun,
        string currentStageId,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken)
    {
        var task = new ForgeTask
        {
            WorkspaceId = workspace.Id,
            Title = title,
            Description = description,
            Status = status,
            Origin = TaskOrigin.Manual,
            HasExecutionRun = hasExecutionRun,
            MaxExecutedStageOrder = hasExecutionRun ? StageOrderImplementation : 0,
            MergeMode = MergeMode.ManualReviewRequired,
            Difficulty = TaskDifficulty.Standard,
            Priority = priority,
            BaseBranch = string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ? DefaultBaseBranch : workspace.DefaultBaseBranch,
            CurrentStageId = currentStageId,
            CreatedAt = referenceNowUtc.AddHours(-2),
            UpdatedAt = referenceNowUtc.AddMinutes(-10)
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        task.FeatureBranch = $"feature/task-{task.Id}";
        return task;
    }

    private static void EnsureOpenTaskState(ForgeTask task)
    {
        task.Status = TaskOverallStatus.Open;
        task.IsWaitingForHuman = false;
        task.IsDeferredByPause = false;
        if (string.IsNullOrWhiteSpace(task.BaseBranch))
        {
            task.BaseBranch = DefaultBaseBranch;
        }
        if (string.IsNullOrWhiteSpace(task.FeatureBranch))
        {
            task.FeatureBranch = $"feature/task-{task.Id}";
        }
    }

    private static bool HasFrozenReviewFiles(ForgeTask task)
    {
        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        return bag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var files) &&
               files != null &&
               files.Count > 0;
    }

    private static bool HasAgenticStageTurns(ForgeTask task) =>
        task.Conversations.Any(c =>
            c.ConversationType == ConversationType.StageRun &&
            c.StageKind != WorkflowStageKind.Deterministic &&
            c.Turns.Count > 0);

    private static bool HasDependentClosedOrReadyTask(
        int taskId,
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlyList<TaskDependency> edges)
    {
        var tasksById = tasks.ToDictionary(t => t.Id);
        return edges.Any(e =>
            e.DependsOnTaskId == taskId &&
            tasksById.TryGetValue(e.TaskId, out var dependent) &&
            dependent.Status is TaskOverallStatus.Closed or TaskOverallStatus.Ready);
    }

    private static async Task RemoveContradictoryDependenciesAsync(
        AppDbContext db,
        IReadOnlyList<ForgeTask> tasks,
        int runningTaskId,
        CancellationToken cancellationToken)
    {
        var tasksById = tasks.ToDictionary(t => t.Id);
        var workspaceTaskIds = tasksById.Keys.ToHashSet();

        var workspaceEdges = await db.TaskDependencies
            .Where(d => workspaceTaskIds.Contains(d.TaskId) && workspaceTaskIds.Contains(d.DependsOnTaskId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var edge in workspaceEdges)
        {
            if (tasksById.TryGetValue(edge.TaskId, out var dependent) &&
                tasksById.TryGetValue(edge.DependsOnTaskId, out var prereq) &&
                (dependent.Status is TaskOverallStatus.Closed or TaskOverallStatus.Ready || dependent.Id == runningTaskId) &&
                prereq.Status != TaskOverallStatus.Closed)
            {
                db.TaskDependencies.Remove(edge);
            }
        }
    }

    private static int ResolveStageOrder(string? stageId) => stageId switch
    {
        StandardStageIds.Triage => StageOrderTriage,
        StandardStageIds.TaskReview => StageOrderTaskReview,
        StandardStageIds.PreImplementationBaseline => StageOrderPreImplementation,
        StandardStageIds.Implementation => StageOrderImplementation,
        StandardStageIds.PostImplementationGates => StageOrderPostImplementationGates,
        StandardStageIds.CodeReviewAndFix => StageOrderCodeReview,
        StandardStageIds.PostReviewVerification => StageOrderPostReviewVerification,
        StandardStageIds.Merge => StageOrderMerge,
        _ => StageOrderImplementation
    };

    private static bool HasAnotherAvailableClosedTask(
        IReadOnlyList<ForgeTask> tasks,
        IReadOnlySet<int> assignedIds,
        int candidateId) =>
        tasks.Any(t =>
            t.Id != candidateId &&
            !assignedIds.Contains(t.Id) &&
            t.Status == TaskOverallStatus.Closed &&
            t.HasExecutionRun);

    private static void EnsureReadyTaskState(
        AppDbContext db,
        Workspace workspace,
        ForgeTask task,
        DateTime referenceNowUtc)
    {
        task.Status = TaskOverallStatus.Ready;
        task.HasExecutionRun = true;
        task.IsWaitingForHuman = false;
        task.IsDeferredByPause = false;
        task.SquashCommitSha = null;
        task.MaxExecutedStageOrder = Math.Max(task.MaxExecutedStageOrder, StageOrderPostReviewVerification);
        task.CurrentStageId = StandardStageIds.PostReviewVerification;
        if (string.IsNullOrWhiteSpace(task.BaseBranch)) task.BaseBranch = DefaultBaseBranch;
        if (string.IsNullOrWhiteSpace(task.FeatureBranch)) task.FeatureBranch = $"feature/task-{task.Id}";

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        if (!bag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var existingFiles) ||
            existingFiles == null ||
            existingFiles.Count == 0)
        {
            var safeNamespace = BuildSafeNamespacePrefix(workspace.Name);
            var safeSummary = SanitizeInlineComment(task.Title);
            var addedContent = $"namespace {safeNamespace};\n\n// {safeSummary}\npublic sealed record Task{task.Id}Telemetry(string Operation, double ElapsedMs, bool Succeeded);";
            var oldModifiedContent = "return await ExecuteCoreAsync(request, cancellationToken);";
            var newModifiedContent = $"// Instrumented for ForgeTask #{task.Id}: {safeSummary}\nvar result = await ExecuteCoreAsync(request, cancellationToken);\nreturn result;";

            var fallbackFiles = new List<FileDiffSummary>
            {
                new(
                    Path: $"src/{safeNamespace}/Task{task.Id}Handler.cs",
                    ChangeType: FileChangeType.Added,
                    Additions: CountLines(addedContent),
                    Deletions: 0,
                    OldContent: string.Empty,
                    NewContent: addedContent),
                new(
                    Path: $"src/{safeNamespace}/PipelineCoordinator.cs",
                    ChangeType: FileChangeType.Modified,
                    Additions: CountLines(newModifiedContent),
                    Deletions: CountLines(oldModifiedContent),
                    OldContent: oldModifiedContent,
                    NewContent: newModifiedContent)
            };
            bag.Set(PipelineDataBagKeys.ReviewFiles, fallbackFiles);
        }

        if (!bag.TryGet<int>(PipelineDataBagKeys.TestsCurrentTotal, out var totalTests) || totalTests <= 0)
        {
            bag.Set(PipelineDataBagKeys.TestsCurrentTotal, 148);
            bag.Set(PipelineDataBagKeys.TestsCurrentPassed, 148);
            bag.Set(PipelineDataBagKeys.TestsCurrentFailed, 0);
            bag.Set(PipelineDataBagKeys.TestsCurrentDurationMs, 4280);
            bag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.874);
            bag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.859);
            bag.Set(PipelineDataBagKeys.WarningsCurrentTotal, 0);
            bag.Set(PipelineDataBagKeys.WarningsBaselineTotal, 0);
        }

        task.PipelineDataJson = bag.ToJson();

        if (!task.ExecutionRecords.Any())
        {
            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = StandardStageIds.PostReviewVerification,
                StageKind = nameof(WorkflowStageKind.Deterministic),
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = ShowcaseFixtureDefaults.FallbackModelId,
                StartedAt = referenceNowUtc.AddMinutes(-14),
                CompletedAt = referenceNowUtc.AddMinutes(-12),
                DurationMs = 18_400,
                PromptTokens = 0,
                CompletionTokens = 0,
                TotalTokens = 0,
                Status = StageExecutionStatus.Completed
            });
        }
    }

    private static async Task EnsureRunningTaskStateAsync(
        AppDbContext db,
        ForgeTask task,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken)
    {
        task.HasExecutionRun = true;
        task.IsWaitingForHuman = false;
        task.IsDeferredByPause = false;
        task.SquashCommitSha = null;
        if (string.IsNullOrWhiteSpace(task.BaseBranch)) task.BaseBranch = DefaultBaseBranch;
        if (string.IsNullOrWhiteSpace(task.FeatureBranch)) task.FeatureBranch = $"feature/task-{task.Id}";

        var runningConv = task.Conversations.FirstOrDefault(c =>
            c.ConversationType == ConversationType.StageRun && c.Status == StageExecutionStatus.Running);
        if (runningConv == null)
        {
            var realStageConv = task.Conversations
                .Where(c => c.ConversationType == ConversationType.StageRun &&
                            c.StageKind != WorkflowStageKind.Deterministic &&
                            c.Turns.Count > 0)
                .OrderByDescending(c => string.Equals(c.StageId, StandardStageIds.Implementation, StringComparison.Ordinal))
                .ThenByDescending(c => c.Turns.Count)
                .ThenByDescending(c => c.StartedAt)
                .FirstOrDefault();

            if (realStageConv != null)
            {
                realStageConv.Status = StageExecutionStatus.Running;
                realStageConv.CompletedAt = null;
                runningConv = realStageConv;
                task.CurrentStageId = string.IsNullOrWhiteSpace(realStageConv.StageId)
                    ? StandardStageIds.Implementation
                    : realStageConv.StageId;
            }
        }

        if (string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            task.CurrentStageId = StandardStageIds.Implementation;
        }

        var activeStageId = task.CurrentStageId;
        var activeStageOrder = ResolveStageOrder(activeStageId);
        task.MaxExecutedStageOrder = activeStageOrder;
        task.Status = activeStageOrder <= StageOrderPreImplementation
            ? TaskOverallStatus.Reviewed
            : TaskOverallStatus.Implemented;

        // Remove future stage runs & conversations strictly after activeStageOrder
        var futureRecords = task.ExecutionRecords
            .Where(r => ResolveStageOrder(r.StageId) > activeStageOrder)
            .ToList();
        if (futureRecords.Count > 0)
        {
            db.StageExecutionRecords.RemoveRange(futureRecords);
            foreach (var r in futureRecords)
            {
                task.ExecutionRecords.Remove(r);
            }
        }

        var futureConversations = task.Conversations
            .Where(c => c.ConversationType == ConversationType.StageRun &&
                        ResolveStageOrder(c.StageId) > activeStageOrder)
            .ToList();
        if (futureConversations.Count > 0)
        {
            db.Conversations.RemoveRange(futureConversations);
            foreach (var c in futureConversations)
            {
                task.Conversations.Remove(c);
            }
        }

        var activeModel = !string.IsNullOrWhiteSpace(runningConv?.ModelName)
            ? runningConv.ModelName
            : task.ExecutionRecords
                .OrderByDescending(r => r.StartedAt)
                .Select(r => r.ModelName)
                .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))
              ?? ShowcaseFixtureDefaults.FallbackModelId;

        // Synthesize an earlier completed TaskReview stage only when activeStageOrder is strictly past TaskReview
        if (activeStageOrder > StageOrderTaskReview &&
            !task.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Completed && ResolveStageOrder(r.StageId) < activeStageOrder))
        {
            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = StandardStageIds.TaskReview,
                StageKind = nameof(WorkflowStageKind.Agentic),
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = activeModel,
                StartedAt = referenceNowUtc.AddMinutes(-8),
                CompletedAt = referenceNowUtc.AddMinutes(-6),
                DurationMs = 112_000,
                PromptTokens = 14_200,
                CompletionTokens = 1_450,
                TotalTokens = 15_650,
                CachedInputTokens = 9_600,
                Cost = 0.018,
                TargetRouting = DefaultLocalTarget,
                Status = StageExecutionStatus.Completed
            });
        }

        // Demote any Running record belonging to a different stage before ensuring the active stage has one Running record
        foreach (var mismatch in task.ExecutionRecords.Where(r =>
            r.Status == StageExecutionStatus.Running &&
            !string.Equals(r.StageId, activeStageId, StringComparison.Ordinal)))
        {
            mismatch.Status = StageExecutionStatus.Completed;
            mismatch.CompletedAt ??= ClampAtOrBefore(EnsureUtc(mismatch.StartedAt).AddMinutes(2), referenceNowUtc);
        }

        var runningStage = task.ExecutionRecords.FirstOrDefault(r =>
            r.Status == StageExecutionStatus.Running &&
            string.Equals(r.StageId, activeStageId, StringComparison.Ordinal));
        if (runningStage == null)
        {
            var matchingRecord = task.ExecutionRecords
                .Where(r => string.Equals(r.StageId, activeStageId, StringComparison.Ordinal))
                .OrderByDescending(r => r.StartedAt)
                .FirstOrDefault();

            if (matchingRecord != null)
            {
                matchingRecord.Status = StageExecutionStatus.Running;
                matchingRecord.CompletedAt = null;
                matchingRecord.DurationMs = 0;
                if (string.IsNullOrWhiteSpace(matchingRecord.TargetRouting))
                {
                    matchingRecord.TargetRouting = DefaultLocalTarget;
                }
            }
            else
            {
                runningStage = new StageExecutionRecord
                {
                    TaskId = task.Id,
                    StageId = activeStageId,
                    StageKind = nameof(WorkflowStageKind.Agentic),
                    AgentProfileId = DefaultAgentProfileId,
                    HarnessId = StandardHarnessIds.Crucible,
                    ModelName = activeModel,
                    StartedAt = referenceNowUtc.AddMinutes(-2),
                    DurationMs = 0,
                    PromptTokens = runningConv?.InputTokens ?? 18_420,
                    CompletionTokens = runningConv?.OutputTokens ?? 940,
                    TotalTokens = (runningConv?.InputTokens ?? 18_420) + (runningConv?.OutputTokens ?? 940),
                    CachedInputTokens = runningConv?.CachedInputTokens ?? 12_800,
                    TargetRouting = DefaultLocalTarget,
                    Status = StageExecutionStatus.Running
                };
                db.StageExecutionRecords.Add(runningStage);
            }
        }

        if (runningConv == null)
        {
            runningConv = new Conversation
            {
                WorkspaceId = task.WorkspaceId,
                TaskId = task.Id,
                ConversationType = ConversationType.StageRun,
                Title = $"Stage {activeStageId} — {task.Title}",
                StageId = activeStageId,
                StageKind = WorkflowStageKind.Agentic,
                AttemptIndex = 1,
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = activeModel,
                StartedAt = referenceNowUtc.AddMinutes(-2),
                Status = StageExecutionStatus.Running,
                InputTokens = 18_420,
                OutputTokens = 940,
                CachedInputTokens = 12_800,
                Cost = 0.024,
                Currency = DefaultCurrency
            };
            db.Conversations.Add(runningConv);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            db.ConversationTurns.AddRange(
                new ConversationTurn
                {
                    ConversationId = runningConv.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.User,
                    Content = $"Implement task #{task.Id}: {task.Title}",
                    Timestamp = referenceNowUtc.AddMinutes(-2)
                },
                new ConversationTurn
                {
                    ConversationId = runningConv.Id,
                    TurnIndex = 2,
                    Role = StageTurnRole.Assistant,
                    ThinkingTrace = $"Reviewing acceptance criteria and affected modules for #{task.Id}.",
                    Content = $"Implementing changes for #{task.Id} ({task.Title}) and preparing targeted test coverage.",
                    DurationMs = 2_450,
                    Timestamp = referenceNowUtc.AddSeconds(-40)
                });
        }
    }

    private static void EnsureWaitingForHumanState(
        AppDbContext db,
        ForgeTask task,
        DateTime referenceNowUtc)
    {
        if (task.Status is not (TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented))
        {
            task.Status = TaskOverallStatus.Reviewed;
        }
        task.IsWaitingForHuman = true;
        task.HasExecutionRun = true;
        task.IsDeferredByPause = false;
        task.SquashCommitSha = null;

        var pendingQuestion = task.Questions
            .Where(q => q.Status == QuestionStatus.Pending)
            .OrderByDescending(q => q.AskedAt)
            .FirstOrDefault();

        if (pendingQuestion == null)
        {
            var existingQuestion = task.Questions
                .OrderByDescending(q => q.AskedAt)
                .FirstOrDefault();

            if (existingQuestion != null)
            {
                existingQuestion.Status = QuestionStatus.Pending;
                existingQuestion.Answer = null;
                existingQuestion.AnsweredAt = null;
                existingQuestion.AskedAt = referenceNowUtc.AddMinutes(-18);
                if (!string.IsNullOrWhiteSpace(existingQuestion.StageId))
                {
                    task.CurrentStageId = existingQuestion.StageId;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(task.CurrentStageId))
                {
                    task.CurrentStageId = StandardStageIds.TaskReview;
                }

                var optionsJson = JsonSerializer.Serialize(new[]
                {
                    "Preserve strict validation and emit explicit error diagnostics (Recommended)",
                    "Degrade gracefully to fallback behavior with a warning log",
                    "Defer until an explicit configuration flag enables the behavior"
                });

                db.Questions.Add(new Question
                {
                    TaskId = task.Id,
                    StageId = task.CurrentStageId,
                    Prompt = $"For task #{task.Id} ({task.Title}), how should edge cases and backward compatibility be handled?",
                    Rationale = $"Confirming expectations for \"{task.Title}\" before autonomous implementation proceeds.",
                    QuestionType = QuestionType.SingleChoice,
                    OptionsJson = optionsJson,
                    AskedAt = referenceNowUtc.AddMinutes(-18),
                    Status = QuestionStatus.Pending,
                    AgentProfileId = DefaultAgentProfileId,
                    BatchId = $"batch-{task.Id}-1"
                });
            }
        }

        if (string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            task.CurrentStageId = pendingQuestion?.StageId ?? StandardStageIds.TaskReview;
        }
    }

    private static void EnsureFailedTaskState(
        AppDbContext db,
        ForgeTask task,
        DateTime referenceNowUtc)
    {
        task.Status = TaskOverallStatus.Failed;
        task.HasExecutionRun = true;
        task.IsWaitingForHuman = false;
        task.IsDeferredByPause = false;
        if (string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            task.CurrentStageId = StandardStageIds.PostImplementationGates;
        }

        if (!task.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Failed))
        {
            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = task.CurrentStageId,
                StageKind = nameof(WorkflowStageKind.Deterministic),
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = ShowcaseFixtureDefaults.FallbackModelId,
                StartedAt = referenceNowUtc.AddMinutes(-45),
                CompletedAt = referenceNowUtc.AddMinutes(-43),
                DurationMs = 24_800,
                Status = StageExecutionStatus.Failed,
                OutputDataJson = "{\"exitCode\":1,\"reason\":\"Container probe timed out on port 8080\"}"
            });
        }

        if (!task.ExecutionLogs.Any(l => l.Level >= LogLevel.Error))
        {
            db.ExecutionLogs.Add(new ExecutionLog
            {
                TaskId = task.Id,
                StageId = task.CurrentStageId,
                Timestamp = referenceNowUtc.AddMinutes(-43),
                Level = LogLevel.Error,
                Source = "DeterministicGateRunner",
                Message = "Healthcheck command exited with code 1: timed out waiting for readiness endpoint."
            });
        }
    }

    private static async Task EnsureClosedTaskStateAsync(
        AppDbContext db,
        ForgeTask task,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken)
    {
        task.Status = TaskOverallStatus.Closed;
        task.HasExecutionRun = true;
        task.IsWaitingForHuman = false;
        task.IsDeferredByPause = false;
        task.MaxExecutedStageOrder = Math.Max(task.MaxExecutedStageOrder, StageOrderPostReviewVerification);
        if (string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            task.CurrentStageId = StandardStageIds.Merge;
        }
        if (string.IsNullOrWhiteSpace(task.SquashCommitSha))
        {
            task.SquashCommitSha = DefaultSquashCommitSha;
        }
        if (string.IsNullOrWhiteSpace(task.BaseBranch)) task.BaseBranch = DefaultBaseBranch;
        if (string.IsNullOrWhiteSpace(task.FeatureBranch)) task.FeatureBranch = $"feature/task-{task.Id}";

        if (!task.ExecutionRecords.Any(r => r.Status == StageExecutionStatus.Completed))
        {
            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = task.Id,
                StageId = StandardStageIds.Implementation,
                StageKind = nameof(WorkflowStageKind.Agentic),
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = ShowcaseFixtureDefaults.FallbackModelId,
                StartedAt = referenceNowUtc.AddHours(-3),
                CompletedAt = referenceNowUtc.AddHours(-2).AddMinutes(-45),
                DurationMs = 95_000,
                PromptTokens = 21_500,
                CompletionTokens = 3_120,
                TotalTokens = 24_620,
                CachedInputTokens = 14_900,
                Cost = 0.039,
                ActualCloudCost = 0.042,
                ElectricityCost = 0.004,
                CloudSavings = 0.038,
                Currency = DefaultCurrency,
                TargetRouting = DefaultLocalTarget,
                Status = StageExecutionStatus.Completed
            });
        }

        var hasConvWithTurns = task.Conversations.Any(c => c.Turns.Count > 0);
        if (!hasConvWithTurns)
        {
            var closedConv = new Conversation
            {
                WorkspaceId = task.WorkspaceId,
                TaskId = task.Id,
                ConversationType = ConversationType.StageRun,
                Title = $"Stage {StandardStageIds.Implementation} — {task.Title}",
                StageId = StandardStageIds.Implementation,
                StageKind = WorkflowStageKind.Agentic,
                AttemptIndex = 1,
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = ShowcaseFixtureDefaults.FallbackModelId,
                StartedAt = referenceNowUtc.AddHours(-3),
                CompletedAt = referenceNowUtc.AddHours(-2).AddMinutes(-45),
                Status = StageExecutionStatus.Completed,
                InputTokens = 21_500,
                OutputTokens = 3_120,
                CachedInputTokens = 14_900,
                Cost = 0.039,
                ActualCloudCost = 0.042,
                ElectricityCost = 0.004,
                CloudSavings = 0.038,
                Currency = DefaultCurrency
            };
            db.Conversations.Add(closedConv);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            db.ConversationTurns.AddRange(
                new ConversationTurn
                {
                    ConversationId = closedConv.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.User,
                    Content = $"Execute implementation for task #{task.Id}: {task.Title}",
                    Timestamp = referenceNowUtc.AddHours(-3)
                },
                new ConversationTurn
                {
                    ConversationId = closedConv.Id,
                    TurnIndex = 2,
                    Role = StageTurnRole.Assistant,
                    ThinkingTrace = "Verified checkpoint truncation behavior under concurrent readers.",
                    Content = "Added bounded retry before PRAGMA wal_checkpoint(TRUNCATE) and verified zero regressions across integration tests.",
                    DurationMs = 3_180,
                    Timestamp = referenceNowUtc.AddHours(-2).AddMinutes(-46)
                });
        }
    }

    private static async Task<(int ParentTaskId, int ChildTaskId)> EnsureDependencyEdgeAsync(
        AppDbContext db,
        int dependentTaskId,
        int prerequisiteTaskId,
        CancellationToken cancellationToken)
    {
        if (dependentTaskId == prerequisiteTaskId)
        {
            return (prerequisiteTaskId, dependentTaskId);
        }

        var allEdges = await db.TaskDependencies
            .AsNoTracking()
            .Select(d => new { d.TaskId, d.DependsOnTaskId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (allEdges.Any(e => e.TaskId == dependentTaskId && e.DependsOnTaskId == prerequisiteTaskId))
        {
            return (prerequisiteTaskId, dependentTaskId);
        }

        // Prevent introducing a dependency cycle when the prerequisite already transitively depends on the child.
        if (HasDependencyPath(allEdges.Select(e => (e.TaskId, e.DependsOnTaskId)), prerequisiteTaskId, dependentTaskId))
        {
            return (dependentTaskId, prerequisiteTaskId);
        }

        db.TaskDependencies.Add(new TaskDependency
        {
            TaskId = dependentTaskId,
            DependsOnTaskId = prerequisiteTaskId
        });

        return (prerequisiteTaskId, dependentTaskId);
    }

    private static bool HasDependencyPath(
        IEnumerable<(int TaskId, int DependsOnTaskId)> edges,
        int startTaskId,
        int targetTaskId)
    {
        var lookup = edges
            .GroupBy(e => e.TaskId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.DependsOnTaskId).ToList());

        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(startTaskId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current) || !lookup.TryGetValue(current, out var prereqs))
            {
                continue;
            }

            foreach (var prereq in prereqs)
            {
                if (prereq == targetTaskId)
                {
                    return true;
                }

                queue.Enqueue(prereq);
            }
        }

        return false;
    }

    private static async Task<Conversation> EnsureActiveIdeationSessionAsync(
        AppDbContext db,
        Workspace workspace,
        int? pinnedConversationId,
        IReadOnlyList<ForgeTask> curatedTasks,
        DateTime referenceNowUtc,
        CancellationToken cancellationToken)
    {
        var ideationConvs = await db.Conversations
            .Include(c => c.Turns)
            .Where(c => c.WorkspaceId == workspace.Id && c.ConversationType == ConversationType.Ideation)
            .OrderByDescending(c => c.StartedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        Conversation? chosen = null;
        if (pinnedConversationId.HasValue)
        {
            chosen = ideationConvs.FirstOrDefault(c => c.Id == pinnedConversationId.Value);
        }

        chosen ??= ideationConvs
            .OrderByDescending(c => !IsMemoryMaintenanceSession(c))
            .ThenByDescending(HasProposalMetadata)
            .ThenByDescending(c => c.Turns.Count > 0)
            .ThenByDescending(c => c.Status == StageExecutionStatus.Running)
            .ThenByDescending(c => c.StartedAt)
            .FirstOrDefault();

        if (chosen == null)
        {
            chosen = new Conversation
            {
                WorkspaceId = workspace.Id,
                ConversationType = ConversationType.Ideation,
                Title = "Architecture & Backlog Discovery",
                StageId = StandardStageIds.Ideation,
                StageKind = WorkflowStageKind.Agentic,
                AttemptIndex = 1,
                AgentProfileId = DefaultAgentProfileId,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = ShowcaseFixtureDefaults.FallbackModelId,
                StartedAt = referenceNowUtc.AddMinutes(-25),
                Status = StageExecutionStatus.Running,
                InputTokens = 11_400,
                OutputTokens = 1_890,
                CachedInputTokens = 7_200,
                Cost = 0.015,
                Currency = DefaultCurrency
            };
            db.Conversations.Add(chosen);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            chosen.Status = StageExecutionStatus.Running;
            chosen.CompletedAt = null;
            if (string.IsNullOrWhiteSpace(chosen.Title))
            {
                chosen.Title = "Architecture & Backlog Discovery";
            }

            foreach (var other in ideationConvs.Where(c => c.Id != chosen.Id))
            {
                if (other.Status == StageExecutionStatus.Running)
                {
                    other.Status = StageExecutionStatus.Completed;
                    var maxTurn = other.Turns.Count > 0
                        ? other.Turns.Max(t => EnsureUtc(t.Timestamp))
                        : EnsureUtc(other.StartedAt);
                    var candidateEnd = EnsureUtc(other.StartedAt).AddMinutes(10);
                    other.CompletedAt ??= ClampAtOrBefore(candidateEnd > maxTurn ? candidateEnd : maxTurn, referenceNowUtc);
                }
            }
        }

        var hasTurns = chosen.Turns.Count > 0;
        var hasProposalsMetadata = HasProposalMetadata(chosen);

        if (!hasTurns)
        {
            var proposalsJson = SerializeProposals(curatedTasks.Take(3));

            db.ConversationTurns.AddRange(
                new ConversationTurn
                {
                    ConversationId = chosen.Id,
                    TurnIndex = 1,
                    Role = StageTurnRole.User,
                    Content = $"Analyze {workspace.Name} scheduling bottlenecks and propose ordered follow-up tasks.",
                    Timestamp = referenceNowUtc.AddMinutes(-24)
                },
                new ConversationTurn
                {
                    ConversationId = chosen.Id,
                    TurnIndex = 2,
                    Role = StageTurnRole.Tool,
                    ToolName = CanonicalToolNames.Read,
                    ToolArguments = "{\"path\":\"README.md\"}",
                    ToolResult = $"Inspected {workspace.Name} architecture and backlog context.",
                    DurationMs = 45,
                    Timestamp = referenceNowUtc.AddMinutes(-23)
                },
                new ConversationTurn
                {
                    ConversationId = chosen.Id,
                    TurnIndex = 3,
                    Role = StageTurnRole.Assistant,
                    ThinkingTrace = "Mapped dependency order across proposed follow-up work.",
                    Content = "I audited the repository structure and formulated ordered backlog proposals ready to promote or inspect.",
                    MetadataJson = proposalsJson,
                    DurationMs = 2_890,
                    Timestamp = referenceNowUtc.AddMinutes(-22)
                });
        }
        else if (!hasProposalsMetadata && curatedTasks.Count > 0)
        {
            var proposalsJson = SerializeProposals(curatedTasks.Take(2));
            var lastAssistant = chosen.Turns
                .Where(t => t.Role == StageTurnRole.Assistant)
                .OrderByDescending(t => t.TurnIndex)
                .FirstOrDefault();

            if (lastAssistant != null)
            {
                lastAssistant.MetadataJson = proposalsJson;
            }
            else
            {
                var nextTurnIndex = chosen.Turns.Max(t => t.TurnIndex) + 1;
                var latestTs = chosen.Turns.Max(t => EnsureUtc(t.Timestamp));
                var assistantTs = ClampAtOrBefore(latestTs.AddMinutes(1), referenceNowUtc);
                db.ConversationTurns.Add(new ConversationTurn
                {
                    ConversationId = chosen.Id,
                    TurnIndex = nextTurnIndex,
                    Role = StageTurnRole.Assistant,
                    Content = "Formulated structured backlog proposals ready for review.",
                    MetadataJson = proposalsJson,
                    DurationMs = 1_850,
                    Timestamp = assistantTs
                });
            }
        }

        return chosen;
    }

    private static string SerializeProposals(IEnumerable<ForgeTask> tasks)
    {
        var proposals = tasks
            .Select(t => new IdeationProposal(
                Title: t.Title,
                Description: t.Description,
                Priority: t.Priority,
                TaskId: t.Id,
                Difficulty: t.Difficulty.ToString()))
            .ToList();
        return JsonSerializer.Serialize(proposals, JsonOptions);
    }

    private static bool IsMemoryMaintenanceSession(Conversation conversation) =>
        (!string.IsNullOrWhiteSpace(conversation.Title) &&
         conversation.Title.Contains(MemoryCleanupTitleFragment, StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrWhiteSpace(conversation.StageId) &&
         conversation.StageId.Contains(MemoryStageFragment, StringComparison.OrdinalIgnoreCase));

    private static bool HasProposalMetadata(Conversation conversation)
    {
        foreach (var turn in conversation.Turns)
        {
            if (turn.Role != StageTurnRole.Assistant || string.IsNullOrWhiteSpace(turn.MetadataJson))
            {
                continue;
            }

            var trimmed = turn.MetadataJson.TrimStart();
            if (!trimmed.StartsWith('['))
            {
                continue;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<List<IdeationProposal>>(trimmed, JsonOptions);
                if (parsed != null && parsed.Any(p => !string.IsNullOrWhiteSpace(p.Title)))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // Ignore non-proposal metadata arrays/JSON.
            }
        }

        return false;
    }

    private static int CountLines(string text) =>
        string.IsNullOrEmpty(text) ? 0 : text.Split('\n').Length;

    private static string BuildSafeNamespacePrefix(string workspaceName)
    {
        var chars = (workspaceName ?? "Workspace")
            .Where(char.IsLetterOrDigit)
            .ToArray();
        return chars.Length > 0 ? new string(chars) : "Workspace";
    }

    private static string SanitizeInlineComment(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? "Task changes"
            : text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static DateTime ClampAtOrBefore(DateTime value, DateTime maxUtc) =>
        value > maxUtc ? maxUtc : value;

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
