using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Immutable baseline snapshot captured before stage execution to detect concurrent changes and agent modifications.
/// </summary>
public record TaskBaselineEntry(
    int TaskId,
    int Version,
    DateTime UpdatedAt,
    string ContentHash,
    string FilePath,
    TaskFrontmatter Frontmatter,
    string Description);

/// <summary>
/// Result of syncing all workspace tasks to disk.
/// </summary>
public record SyncAllToDiskResult(
    IReadOnlyDictionary<int, string> WrittenPaths,
    IReadOnlyDictionary<int, TaskBaselineEntry> Baseline);

/// <summary>
/// Describes a single task created or updated during synchronous disk-to-database markdown ingestion.
/// </summary>
public sealed record TaskMarkdownSyncItem(
    ForgeTask Task,
    string MarkdownPath);

/// <summary>
/// Structured outcome of ingesting <c>docs/tasks/*.md</c> files from disk into the database,
/// distinguishing newly created tasks, updated tasks, and unchanged task files.
/// </summary>
public sealed record TaskMarkdownSyncReport(
    IReadOnlyList<TaskMarkdownSyncItem> Created,
    IReadOnlyList<TaskMarkdownSyncItem> Updated,
    int UnchangedCount,
    IReadOnlyList<ForgeTask> RefreshedTasks)
{
    public static TaskMarkdownSyncReport Empty { get; } = new(
        Array.Empty<TaskMarkdownSyncItem>(),
        Array.Empty<TaskMarkdownSyncItem>(),
        0,
        Array.Empty<ForgeTask>());
}
