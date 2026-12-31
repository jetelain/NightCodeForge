using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Showcase <see cref="ITaskMarkdownSyncService"/> preserving pure markdown rendering/parsing
/// while suppressing all disk reads/writes, DB ingestion, and file-system watchers.
/// </summary>
public sealed class ShowcaseTaskMarkdownSyncService : ITaskMarkdownSyncService
{
    private readonly TaskMarkdownSyncService _pureFormatter;
    private readonly ILogger<ShowcaseTaskMarkdownSyncService> _logger;

    [ActivatorUtilitiesConstructor]
    public ShowcaseTaskMarkdownSyncService(
        IServiceScopeFactory scopeFactory,
        IWorkspacePathResolver pathResolver,
        ILogger<TaskMarkdownSyncService> innerLogger,
        ILogger<ShowcaseTaskMarkdownSyncService> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(innerLogger);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pureFormatter = new TaskMarkdownSyncService(scopeFactory, pathResolver, StaticActiveInstanceOwnershipStore.Instance, innerLogger);
    }

    public ShowcaseTaskMarkdownSyncService(
        TaskMarkdownSyncService pureFormatter,
        ILogger<ShowcaseTaskMarkdownSyncService> logger)
    {
        _pureFormatter = pureFormatter ?? throw new ArgumentNullException(nameof(pureFormatter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GenerateMarkdown(ForgeTask task, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null) =>
        _pureFormatter.GenerateMarkdown(task, dependencies, agentProfileId);

    public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent) =>
        _pureFormatter.ParseMarkdown(markdownContent);

    public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent, string? filePath) =>
        _pureFormatter.ParseMarkdown(markdownContent, filePath);

    public string ComputeContentHash(string content) =>
        _pureFormatter.ComputeContentHash(content);

    public void SuppressContentHash(string content)
    {
        _logger.LogDebug("Suppressed markdown content hash tracking in showcase mode.");
    }

    public Task<string> SyncTaskToDiskAsync(
        ForgeTask task,
        string workspacePath,
        IReadOnlyList<int>? dependencies = null,
        string? agentProfileId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncTaskToDiskAsync for Task #{TaskId} in showcase mode.", task?.Id);
        return Task.FromResult(string.Empty);
    }

    public Task<string> SyncTaskToDiskAsync(
        ForgeTask task,
        string workspacePath,
        IReadOnlyList<int>? dependencies,
        string? agentProfileId,
        string? cloneDirectory,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncTaskToDiskAsync (with clone) for Task #{TaskId} in showcase mode.", task?.Id);
        return Task.FromResult(string.Empty);
    }

    public Task<SyncAllToDiskResult> SyncAllTasksToDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncAllTasksToDiskAsync for Workspace #{WorkspaceId} in showcase mode.", workspace?.Id);
        return Task.FromResult(new SyncAllToDiskResult(new Dictionary<int, string>(), new Dictionary<int, TaskBaselineEntry>()));
    }

    public Task<SyncAllToDiskResult> SyncAllTasksToDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        string? cloneDirectory,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncAllTasksToDiskAsync (with clone) for Workspace #{WorkspaceId} in showcase mode.", workspace?.Id);
        return Task.FromResult(new SyncAllToDiskResult(new Dictionary<int, string>(), new Dictionary<int, TaskBaselineEntry>()));
    }

    public string? ResolveCloneTasksDirectory(int workspaceId, Workspace? workspace = null, string? workspacePath = null) => null;

    public Task<string?> ResolveCloneTasksDirectoryAsync(int workspaceId, Workspace? workspace = null, string? workspacePath = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<IReadOnlyList<ForgeTask>> SyncAllTasksFromDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        IReadOnlyDictionary<int, TaskBaselineEntry>? baselineSnapshot,
        string changeActor,
        string? changeReason,
        int? currentTaskId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncAllTasksFromDiskAsync for Workspace #{WorkspaceId} in showcase mode.", workspace?.Id);
        return Task.FromResult<IReadOnlyList<ForgeTask>>(Array.Empty<ForgeTask>());
    }

    public Task<TaskMarkdownSyncReport> SyncAllTasksFromDiskWithReportAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        IReadOnlyDictionary<int, TaskBaselineEntry>? baselineSnapshot,
        string changeActor,
        string? changeReason,
        int? currentTaskId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SyncAllTasksFromDiskWithReportAsync for Workspace #{WorkspaceId} in showcase mode.", workspace?.Id);
        return Task.FromResult(TaskMarkdownSyncReport.Empty);
    }

    public Task ProcessFileContentAsync(string filePath, string content, int workspaceId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ProcessFileContentAsync for '{FilePath}' in showcase mode.", filePath);
        return Task.CompletedTask;
    }

    public Task ProcessFileContentAsync(string filePath, string content, int workspaceId, int? expectedTaskId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ProcessFileContentAsync for '{FilePath}' in showcase mode.", filePath);
        return Task.CompletedTask;
    }

    public Task ProcessFileChangedAsync(string filePath, int workspaceId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ProcessFileChangedAsync for '{FilePath}' in showcase mode.", filePath);
        return Task.CompletedTask;
    }

    public Task ProcessFileChangedAsync(string filePath, int workspaceId, int? expectedTaskId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ProcessFileChangedAsync for '{FilePath}' in showcase mode.", filePath);
        return Task.CompletedTask;
    }

    public Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive = true, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ArchiveOrCleanupTaskFileAsync for Task #{TaskId} in showcase mode.", task?.Id);
        return Task.CompletedTask;
    }

    public Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive, string? cloneDirectory, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ArchiveOrCleanupTaskFileAsync (with clone) for Task #{TaskId} in showcase mode.", task?.Id);
        return Task.CompletedTask;
    }

    public void StartWatching(int workspaceId, string workspacePath)
    {
        _logger.LogInformation("Suppressed StartWatching for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
    }

    public void StopWatching(int workspaceId)
    {
    }

    public void Dispose()
    {
        _pureFormatter.Dispose();
    }
}
