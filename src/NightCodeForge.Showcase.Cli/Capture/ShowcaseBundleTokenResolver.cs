using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Capture;

/// <summary>
/// Resolved bundle tokens used to substitute route templates in <c>showcase-shots.json</c>.
/// </summary>
public sealed record ShowcaseBundleTokens(
    int? WorkspaceId,
    int? ReadyTaskId,
    int? RunningTaskId,
    int? ClosedTaskId,
    int? WaitingTaskId,
    int? FailedTaskId);

/// <summary>
/// Reads a curated showcase bundle's <c>nightcodeforge.db</c> strictly read-only to resolve
/// <c>{workspaceId}</c>, <c>{readyTaskId}</c>, <c>{runningTaskId}</c>, <c>{closedTaskId}</c>,
/// <c>{waitingTaskId}</c>, and <c>{failedTaskId}</c> route placeholders.
/// </summary>
public static partial class ShowcaseBundleTokenResolver
{
    public const string TokenWorkspaceId = "{workspaceId}";
    public const string TokenReadyTaskId = "{readyTaskId}";
    public const string TokenRunningTaskId = "{runningTaskId}";
    public const string TokenClosedTaskId = "{closedTaskId}";
    public const string TokenWaitingTaskId = "{waitingTaskId}";
    public const string TokenFailedTaskId = "{failedTaskId}";

    [GeneratedRegex(@"\{[a-zA-Z0-9_]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex UnresolvedTokenRegex();

    public static async Task<ShowcaseBundleTokens> ResolveFromBundleAsync(
        string bundleDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);

        var dbPath = Path.Combine(Path.GetFullPath(bundleDirectory), ShowcaseOptions.DefaultMainDbFileName);
        if (!File.Exists(dbPath))
        {
            throw new ShowcaseCliException($"Showcase bundle database was not found: '{dbPath}'.");
        }

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connStr)
            .Options;

        try
        {
            await using var db = new AppDbContext(dbOptions);

            var workspaceIds = await db.Workspaces
                .AsNoTracking()
                .OrderBy(w => w.Id)
                .Select(w => w.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var tasks = await db.Tasks
                .AsNoTracking()
                .OrderBy(t => t.Id)
                .Select(t => new TaskTokenProjection(t.Id, t.WorkspaceId, t.Status, t.HasExecutionRun, t.IsWaitingForHuman))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var runningStageTaskIds = (await db.StageExecutionRecords
                .AsNoTracking()
                .Where(r => r.Status == StageExecutionStatus.Running)
                .Select(r => r.TaskId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false)).ToHashSet();

            var runningConvTaskIds = (await db.Conversations
                .AsNoTracking()
                .Where(c => c.ConversationType == ConversationType.StageRun &&
                            c.TaskId != null &&
                            c.Status == StageExecutionStatus.Running)
                .Select(c => c.TaskId!.Value)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false)).ToHashSet();

            var pendingQuestionTaskIds = (await db.Questions
                .AsNoTracking()
                .Where(q => q.Status == QuestionStatus.Pending)
                .Select(q => q.TaskId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false)).ToHashSet();

            var runningIdeationWorkspaceIds = (await db.Conversations
                .AsNoTracking()
                .Where(c => c.ConversationType == ConversationType.Ideation &&
                            c.WorkspaceId != null &&
                            c.Status == StageExecutionStatus.Running)
                .Select(c => c.WorkspaceId!.Value)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false)).ToHashSet();

            // Pick primary workspace by curated lifecycle richness (guarantees matching workspaceId for all roles)
            var primaryWorkspaceId = workspaceIds
                .Select(id => (int?)id)
                .OrderByDescending(id => ScoreCuratedWorkspace(
                    id!.Value,
                    tasks,
                    runningStageTaskIds,
                    runningConvTaskIds,
                    pendingQuestionTaskIds,
                    runningIdeationWorkspaceIds))
                .ThenBy(id => id)
                .FirstOrDefault();

            var scopedTasks = primaryWorkspaceId.HasValue
                ? tasks.Where(t => t.WorkspaceId == primaryWorkspaceId.Value).ToList()
                : tasks;

            int? PickTask(Func<TaskTokenProjection, bool> predicate) =>
                scopedTasks.FirstOrDefault(predicate)?.Id;

            var readyTaskId = PickTask(t => t.Status == TaskOverallStatus.Ready && t.HasExecutionRun)
                ?? PickTask(t => t.Status == TaskOverallStatus.Ready);

            var runningTaskId = PickTask(t => runningStageTaskIds.Contains(t.Id) || runningConvTaskIds.Contains(t.Id))
                ?? PickTask(t => t.Status is TaskOverallStatus.Implemented or TaskOverallStatus.Reviewed && !t.IsWaitingForHuman);

            var closedTaskId = PickTask(t => t.Status == TaskOverallStatus.Closed && t.HasExecutionRun)
                ?? PickTask(t => t.Status == TaskOverallStatus.Closed);

            var waitingTaskId = PickTask(t => t.IsWaitingForHuman && pendingQuestionTaskIds.Contains(t.Id))
                ?? PickTask(t => t.IsWaitingForHuman || pendingQuestionTaskIds.Contains(t.Id));

            var failedTaskId = PickTask(t => t.Status == TaskOverallStatus.Failed);

            return new ShowcaseBundleTokens(
                WorkspaceId: primaryWorkspaceId,
                ReadyTaskId: readyTaskId,
                RunningTaskId: runningTaskId,
                ClosedTaskId: closedTaskId,
                WaitingTaskId: waitingTaskId,
                FailedTaskId: failedTaskId);
        }
        catch (SqliteException ex)
        {
            throw new ShowcaseCliException($"Failed to read showcase bundle database '{dbPath}': {ex.Message}", ex);
        }
    }

    public static string SubstituteRoute(string routeTemplate, ShowcaseBundleTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(routeTemplate);
        ArgumentNullException.ThrowIfNull(tokens);

        var resolved = routeTemplate.Trim();
        resolved = ReplaceToken(resolved, TokenWorkspaceId, tokens.WorkspaceId);
        resolved = ReplaceToken(resolved, TokenReadyTaskId, tokens.ReadyTaskId);
        resolved = ReplaceToken(resolved, TokenRunningTaskId, tokens.RunningTaskId);
        resolved = ReplaceToken(resolved, TokenClosedTaskId, tokens.ClosedTaskId);
        resolved = ReplaceToken(resolved, TokenWaitingTaskId, tokens.WaitingTaskId);
        resolved = ReplaceToken(resolved, TokenFailedTaskId, tokens.FailedTaskId);

        var leftover = UnresolvedTokenRegex().Match(resolved);
        if (leftover.Success)
        {
            throw new ShowcaseCliException(
                $"Route template '{routeTemplate}' contains unresolved token '{leftover.Value}' (resolved='{resolved}').");
        }

        if (!resolved.StartsWith('/') || resolved.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ShowcaseCliException(
                $"Resolved route '{resolved}' from template '{routeTemplate}' must be a relative path starting with a single '/'.");
        }

        return resolved;
    }

    private static int ScoreCuratedWorkspace(
        int workspaceId,
        IReadOnlyList<TaskTokenProjection> tasks,
        IReadOnlySet<int> runningStageTaskIds,
        IReadOnlySet<int> runningConvTaskIds,
        IReadOnlySet<int> pendingQuestionTaskIds,
        IReadOnlySet<int> runningIdeationWorkspaceIds)
    {
        var wsTasks = tasks.Where(t => t.WorkspaceId == workspaceId).ToList();
        var score = 0;
        if (runningIdeationWorkspaceIds.Contains(workspaceId)) score += 100;
        if (wsTasks.Any(t => runningStageTaskIds.Contains(t.Id) || runningConvTaskIds.Contains(t.Id))) score += 50;
        if (wsTasks.Any(t => t.Status == TaskOverallStatus.Ready && t.HasExecutionRun)) score += 40;
        if (wsTasks.Any(t => t.IsWaitingForHuman && pendingQuestionTaskIds.Contains(t.Id))) score += 40;
        if (wsTasks.Any(t => t.Status == TaskOverallStatus.Failed)) score += 20;
        score += wsTasks.Select(t => t.Status).Distinct().Count() * 10;
        score += wsTasks.Count;
        return score;
    }

    private static string ReplaceToken(string route, string token, int? value)
    {
        if (!route.Contains(token, StringComparison.Ordinal))
        {
            return route;
        }

        if (!value.HasValue)
        {
            throw new ShowcaseCliException(
                $"Cannot substitute route token '{token}' in '{route}': no matching entity exists in the showcase bundle.");
        }

        return route.Replace(token, value.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private sealed record TaskTokenProjection(
        int Id,
        int WorkspaceId,
        TaskOverallStatus Status,
        bool HasExecutionRun,
        bool IsWaitingForHuman);
}
