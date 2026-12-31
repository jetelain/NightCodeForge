using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Implements bidirectional mirroring of active and closed tasks to docs/tasks/*.md with debouncing,
/// echo loop suppression, atomic history tracking, and strict fail-fast validation.
/// </summary>
public partial class TaskMarkdownSyncService : ITaskMarkdownSyncService
{
    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-")]
    private static partial Regex DatePrefixRegex();

    private const int MaxCommonMarkIndentSpaces = 3;
    private const int MinCodeFenceLength = 3;
    private const int WatcherInternalBufferSizeBytes = 32_768;
    private const string MarkdownFileExtension = ".md";
    private const string DatabaseVersionNewerThanDiskLogTemplate =
        "Task #{TaskId} database version ({DbVersion}) is more recent than disk version ({DiskVersion}). Retaining authoritative database state.";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private volatile bool _disposed;

    public static bool IsArchivedStatus(TaskOverallStatus status) =>
        status is TaskOverallStatus.Closed or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected;

    public static bool IsNonSyncedStatus(TaskOverallStatus status) =>
        status == TaskOverallStatus.Triage;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<TaskMarkdownSyncService> _logger;
    private readonly IDeserializer _yamlDeserializer;
    private readonly ISerializer _yamlSerializer;
    private readonly ConcurrentDictionary<string, byte> _suppressedHashes = new();
    private readonly ConcurrentDictionary<string, (int WorkspaceId, CancellationTokenSource Cts)> _debounceTokens = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _workspaceSyncLocks = new();
    private readonly ConcurrentDictionary<int, FileSystemWatcher> _watchers = new();
    private readonly TimeSpan _debounceWindow = TimeSpan.FromMilliseconds(300);

    [ActivatorUtilitiesConstructor]
    public TaskMarkdownSyncService(
        IServiceScopeFactory scopeFactory,
        IWorkspacePathResolver pathResolver,
        IInstanceOwnershipStore ownershipStore,
        ILogger<TaskMarkdownSyncService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _yamlDeserializer = CreateYamlDeserializer();
        _yamlSerializer = CreateYamlSerializer();
        _ownershipStore.OwnershipChanged += OnOwnershipChanged;
    }

    private void OnOwnershipChanged(InstanceOwnershipRecord record)
    {
        if (record.State == InstanceOwnershipState.Standby)
        {
            _logger.LogInformation("Stopping all task markdown filesystem watchers because instance entered Standby mode.");
            StopAllWatching();
        }
    }

    public static IDeserializer CreateYamlDeserializer() =>
        new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithTypeConverter(new TaskDependencyReferenceListYamlConverter())
            .IgnoreUnmatchedProperties()
            .Build();

    private static ISerializer CreateYamlSerializer() =>
        new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithTypeConverter(new TaskDependencyReferenceListYamlConverter())
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();

    private (ITaskRepository TaskRepo, IDependencyResolutionEngine DepEngine, ITaskDependencyStore DepStore, IServiceScope Scope) ResolveDependencies()
    {
        var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var depEngine = scope.ServiceProvider.GetRequiredService<IDependencyResolutionEngine>();
        var depStore = scope.ServiceProvider.GetRequiredService<ITaskDependencyStore>();
        return (taskRepo, depEngine, depStore, scope);
    }

    public string GenerateMarkdown(ForgeTask task, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null)
    {
        return GenerateMarkdownWithFrontmatter(task, dependencies, agentProfileId).Markdown;
    }

    internal (string Markdown, TaskFrontmatter Frontmatter) GenerateMarkdownWithFrontmatter(
        ForgeTask task,
        IReadOnlyList<int>? dependencies = null,
        string? agentProfileId = null,
        IReadOnlyList<int>? attachmentIds = null,
        string? workflowCode = null)
    {
        var depList = dependencies != null
            ? dependencies.ToList()
            : task.Dependencies?.Select(d => d.DependsOnTaskId).ToList() ?? new List<int>();

        var resolvedAttachmentIds = attachmentIds != null
            ? attachmentIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList()
            : task.AttachmentLinks?
                .Select(l => l.TaskAttachmentId)
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList();

        var resolvedWorkflowCode = !string.IsNullOrWhiteSpace(workflowCode)
            ? workflowCode.Trim()
            : (task.Workflow is { IsDefault: false } && (!task.WorkflowId.HasValue || task.Workflow.Id == task.WorkflowId.Value)
                ? task.Workflow.Code
                : null);

        var frontmatter = new TaskFrontmatter
        {
            Id = task.Id > 0 ? task.Id : null,
            Title = task.Title,
            Workspace = task.Workspace?.Name,
            Status = task.Status.ToString(),
            Kind = task.Kind == TaskKind.Epic ? TaskHierarchyValidator.EpicKindToken : null,
            Parent = task.ParentTaskId,
            Origin = FormatOrigin(task.Origin),
            CurrentStage = task.CurrentStageId,
            Priority = task.Priority,
            MergeMode = FormatMergeMode(task.MergeMode),
            Difficulty = FormatDifficulty(task.Difficulty),
            Workflow = string.IsNullOrWhiteSpace(resolvedWorkflowCode) ? null : resolvedWorkflowCode,
            WaitingForHuman = task.IsWaitingForHuman,
            Version = task.Version > 0 ? task.Version : 1,
            BaseBranch = task.BaseBranch,
            FeatureBranch = string.IsNullOrWhiteSpace(task.FeatureBranch) ? null : task.FeatureBranch,
            ExternalSource = string.IsNullOrWhiteSpace(task.ExternalSource) ? null : task.ExternalSource,
            ExternalReferenceId = string.IsNullOrWhiteSpace(task.ExternalReferenceId) ? null : task.ExternalReferenceId,
            PullRequestNumber = task.PullRequestNumber,
            PullRequestUrl = string.IsNullOrWhiteSpace(task.PullRequestUrl) ? null : task.PullRequestUrl,
            DependsOn = new TaskDependencyReferenceList(depList),
            AttachmentIds = resolvedAttachmentIds is { Count: > 0 } ? resolvedAttachmentIds : null,
            AgentProfile = agentProfileId,
            CreatedAt = task.CreatedAt,
            UpdatedAt = task.UpdatedAt
        };

        var bodySb = new StringBuilder();
        bodySb.Append($"# {task.Title}\n\n");
        bodySb.Append($"{TaskSyncConstants.RequirementsSectionHeading}\n");
        bodySb.Append(task.Description).Append('\n');

        if (task.Questions != null && task.Questions.Count > 0)
        {
            bodySb.Append($"\n{TaskSyncConstants.HumanClarificationsStartMarker}\n");
            bodySb.Append($"{TaskSyncConstants.HumanClarificationsSectionHeading}\n");
            int qIndex = 1;
            foreach (var q in task.Questions)
            {
                bodySb.Append($"### Question {qIndex++} (Asked during Stage: {q.StageId} on {q.AskedAt:yyyy-MM-dd HH:mm:ss})\n");
                bodySb.Append($"**Prompt:** {q.Prompt}\n");
                bodySb.Append($"**Answer:** {q.Answer ?? "_Awaiting response_"}\n\n");
            }
            bodySb.Append($"{TaskSyncConstants.HumanClarificationsEndMarker}\n");
        }

        var bodyText = bodySb.ToString().Replace("\r\n", "\n");
        var extractedDescription = ExtractDescriptionFromBody(bodyText);
        frontmatter.ContentHash = ComputeTaskContentHash(frontmatter, extractedDescription);

        var yaml = _yamlSerializer.Serialize(frontmatter).Replace("\r\n", "\n");
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append(yaml);
        if (!yaml.EndsWith('\n'))
        {
            sb.Append('\n');
        }
        sb.Append("---\n\n");
        sb.Append(bodyText);

        var markdown = sb.ToString().Replace("\r\n", "\n");
        return (markdown, frontmatter);
    }

    public static string ComputeTaskContentHash(TaskFrontmatter frontmatter, string? description)
    {
        ArgumentNullException.ThrowIfNull(frontmatter);
        var deps = frontmatter.DependsOn != null && frontmatter.DependsOn.Count > 0
            ? string.Join(",", frontmatter.DependsOn.Select(d => d?.ToString()?.Trim() ?? string.Empty))
            : string.Empty;
        var normDesc = (NormalizeLineEndings(description) ?? string.Empty).Trim();
        var lines = new List<string>(16)
        {
            $"id:{frontmatter.Id}",
            $"title:{(frontmatter.Title ?? string.Empty).Trim()}",
            $"status:{(frontmatter.Status ?? string.Empty).Trim()}",
            $"origin:{(frontmatter.Origin ?? string.Empty).Trim()}",
            $"priority:{frontmatter.Priority}",
            $"merge_mode:{(frontmatter.MergeMode ?? string.Empty).Trim()}",
            $"difficulty:{(frontmatter.Difficulty ?? string.Empty).Trim()}",
            $"base_branch:{(frontmatter.BaseBranch ?? string.Empty).Trim()}",
            $"feature_branch:{(frontmatter.FeatureBranch ?? string.Empty).Trim()}",
            $"agent_profile:{(frontmatter.AgentProfile ?? string.Empty).Trim()}",
            $"depends_on:{deps}",
            $"description:{normDesc}"
        };

        if (!string.IsNullOrWhiteSpace(frontmatter.Workflow))
        {
            lines.Add($"workflow:{frontmatter.Workflow.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(frontmatter.Kind) &&
            !string.Equals(frontmatter.Kind.Trim(), TaskHierarchyValidator.TaskKindToken, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"kind:{frontmatter.Kind.Trim().ToLowerInvariant()}");
        }
        if (frontmatter.Parent != null && !string.IsNullOrWhiteSpace(frontmatter.Parent.ToString()))
        {
            lines.Add($"parent:{frontmatter.Parent.ToString()!.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(frontmatter.ExternalSource))
        {
            lines.Add($"external_source:{frontmatter.ExternalSource.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(frontmatter.ExternalReferenceId))
        {
            lines.Add($"external_reference_id:{frontmatter.ExternalReferenceId.Trim()}");
        }
        if (frontmatter.PullRequestNumber.HasValue)
        {
            lines.Add($"pull_request_number:{frontmatter.PullRequestNumber.Value}");
        }
        if (!string.IsNullOrWhiteSpace(frontmatter.PullRequestUrl))
        {
            lines.Add($"pull_request_url:{frontmatter.PullRequestUrl.Trim()}");
        }
        if (frontmatter.AttachmentIds is { Count: > 0 })
        {
            var attIds = string.Join(",", frontmatter.AttachmentIds.Distinct().OrderBy(id => id));
            lines.Add($"attachment_ids:{attIds}");
        }

        var payload = string.Join("\n", lines);
        return ComputeSha256Hash(payload);
    }

    public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent) => ParseMarkdown(markdownContent, null);

    public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(markdownContent))
        {
            return (new TaskFrontmatter(), string.Empty);
        }

        var normalized = markdownContent.TrimStart('\uFEFF').Replace("\r\n", "\n");
        if (normalized.StartsWith("---"))
        {
            var secondFence = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (secondFence == -1)
            {
                throw new TaskMarkdownSyncException(
                    $"Malformed markdown file '{filePath ?? "content"}': missing closing frontmatter fence ('---').",
                    filePath);
            }

            var yamlPart = normalized.Substring(3, secondFence - 3).Trim();
            var bodyPart = normalized.Substring(secondFence + 4).TrimStart('\r', '\n');

            try
            {
                var frontmatter = _yamlDeserializer.Deserialize<TaskFrontmatter>(yamlPart) ?? new TaskFrontmatter();
                return (frontmatter, bodyPart);
            }
            catch (Exception ex)
            {
                throw new TaskMarkdownSyncException(
                    $"Failed to parse YAML frontmatter in '{filePath ?? "task markdown"}': {ex.Message}",
                    ex,
                    filePath);
            }
        }

        return (new TaskFrontmatter(), markdownContent);
    }

    public string ComputeContentHash(string content) => ComputeSha256Hash(content);

    private static string ComputeSha256Hash(string content)
    {
        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n");
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    public static string FormatOrigin(TaskOrigin origin) => origin switch
    {
        TaskOrigin.UntrustedIntake => "untrusted_intake",
        TaskOrigin.Ideation => "ideation",
        TaskOrigin.Import => "import",
        TaskOrigin.GitHubIssue => "github_issue",
        _ => "manual"
    };

    public static TaskOrigin ParseOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return TaskOrigin.Manual;
        return origin.Trim().ToLowerInvariant() switch
        {
            "untrusted_intake" or "untrustedintake" => TaskOrigin.UntrustedIntake,
            "ideation" => TaskOrigin.Ideation,
            "import" => TaskOrigin.Import,
            "github_issue" or "githubissue" or "github" => TaskOrigin.GitHubIssue,
            _ => TaskOrigin.Manual
        };
    }

    public static string GenerateSlug(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "task";
        var slug = NonAlphaNumericRegex().Replace(title.ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "task" : slug;
    }

    public static string NormalizeDependencyKey(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var trimmed = input.Trim();
        if (trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3];
        }
        if (DatePrefixRegex().IsMatch(trimmed))
        {
            trimmed = trimmed.Substring(11);
        }
        return GenerateSlug(trimmed);
    }

    public static DateTime? TryExtractDateFromPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var fileName = Path.GetFileName(filePath.Replace('\\', '/'));
        if (fileName.Length >= 10 && DatePrefixRegex().IsMatch(fileName) &&
            DateTime.TryParseExact(fileName[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }
        return null;
    }

    private static string NormalizeCloneTasksDirectory(string cloneDirectory)
    {
        var trimmed = cloneDirectory.TrimEnd('/', '\\');
        var leaf = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed);
        var parentLeaf = !string.IsNullOrEmpty(parent) ? Path.GetFileName(parent) : null;

        if (leaf.Equals(TaskSyncConstants.TasksSegment, StringComparison.OrdinalIgnoreCase) &&
            parentLeaf?.Equals(TaskSyncConstants.DocsSegment, StringComparison.OrdinalIgnoreCase) == true)
        {
            return trimmed;
        }

        return Path.Combine(trimmed, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
    }

    public string? ResolveCloneTasksDirectory(int workspaceId, Workspace? workspace = null, string? workspacePath = null)
    {
        return ResolveCloneTasksDirectoryAsync(workspaceId, workspace, workspacePath).GetAwaiter().GetResult();
    }

    public async Task<string?> ResolveCloneTasksDirectoryAsync(int workspaceId, Workspace? workspace = null, string? workspacePath = null, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0) return null;

        // Try to resolve workspace from repository if null
        if (workspace == null)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var wsRepo = scope.ServiceProvider.GetService<IWorkspaceRepository>();
                if (wsRepo != null)
                {
                    workspace = await wsRepo.GetByIdAsync(workspaceId, cancellationToken);
                }
            }
            catch (Exception)
            {
                // Best-effort workspace lookup; continues with path resolver fallbacks
            }
        }

        if (workspace != null && workspace.ExecutionMode == ExecutionMode.BareHost && string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            return null;
        }

        var wslDistro = string.IsNullOrWhiteSpace(workspace?.WslDistribution)
            ? null
            : workspace.WslDistribution.Trim();

        // 1. If explicit Ext4MirrorPath is present on workspace
        if (workspace != null && !string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            var hostMirror = wslDistro != null
                ? _pathResolver.ToHostPath(workspace.Ext4MirrorPath, wslDistro)
                : _pathResolver.ToHostPath(workspace.Ext4MirrorPath);
            if (!string.IsNullOrWhiteSpace(hostMirror) && Directory.Exists(hostMirror))
            {
                return NormalizeCloneTasksDirectory(hostMirror);
            }
        }

        // 2. Canonical working clone path
        try
        {
            var canonicalClone = wslDistro != null
                ? _pathResolver.GetAgentWorkingClonePath(workspaceId, wslDistro)
                : _pathResolver.GetAgentWorkingClonePath(workspaceId);
            if (!string.IsNullOrWhiteSpace(canonicalClone))
            {
                var hostClone = wslDistro != null
                    ? _pathResolver.ToHostPath(canonicalClone, wslDistro)
                    : _pathResolver.ToHostPath(canonicalClone);
                if (!string.IsNullOrWhiteSpace(hostClone) && Directory.Exists(hostClone))
                {
                    return NormalizeCloneTasksDirectory(hostClone);
                }
            }
        }
        catch (Exception)
        {
            // Ignore path resolution failure if environment metadata is inaccessible
        }

        // 3. Fallback: Crucible path resolver targeting the clone (taskId = null)
        try
        {
            var cruciblePath = wslDistro != null
                ? _pathResolver.ResolveCruciblePath(workspaceId, string.Empty, null, wslDistro)
                : _pathResolver.ResolveCruciblePath(workspaceId, string.Empty, null);
            if (!string.IsNullOrWhiteSpace(cruciblePath) && Directory.Exists(cruciblePath))
            {
                return NormalizeCloneTasksDirectory(cruciblePath);
            }
        }
        catch (Exception)
        {
            // Ignore if crucible resolution cannot map the directory
        }

        // 4. Fallback: Check if given workspacePath is an agent worktree / repo copy with sibling clone
        // Note: Sibling clone applies when workspacePath is an isolated worktree or working copy (e.g. leaf is 'repo', 'task-*', 'wt-*', 'mirror')
        var targetCandidate = !string.IsNullOrWhiteSpace(workspacePath) ? workspacePath : workspace?.RepositoryPath;
        if (!string.IsNullOrWhiteSpace(targetCandidate))
        {
            try
            {
                var normPath = Path.GetFullPath(targetCandidate).TrimEnd('/', '\\');
                var leafName = Path.GetFileName(normPath);
                if (leafName.StartsWith("task-", StringComparison.OrdinalIgnoreCase) ||
                    leafName.StartsWith("wt-", StringComparison.OrdinalIgnoreCase) ||
                    leafName.Equals("repo", StringComparison.OrdinalIgnoreCase) ||
                    leafName.Equals("mirror", StringComparison.OrdinalIgnoreCase))
                {
                    var parentDir = Path.GetDirectoryName(normPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        var siblingClone = Path.Combine(parentDir, "clone");
                        if (Directory.Exists(siblingClone))
                        {
                            return NormalizeCloneTasksDirectory(siblingClone);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Ignore invalid path formats
            }
        }

        return null;
    }

    public Task<string> SyncTaskToDiskAsync(
        ForgeTask task,
        string workspacePath,
        IReadOnlyList<int>? dependencies = null,
        string? agentProfileId = null,
        CancellationToken cancellationToken = default)
    {
        return SyncTaskToDiskAsync(task, workspacePath, dependencies, agentProfileId, cloneDirectory: null, cancellationToken);
    }

    public async Task<string> SyncTaskToDiskAsync(
        ForgeTask task,
        string workspacePath,
        IReadOnlyList<int>? dependencies,
        string? agentProfileId,
        string? cloneDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (IsNonSyncedStatus(task.Status))
        {
            return string.Empty;
        }

        var tasksDir = Path.Combine(workspacePath, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
        var archiveDir = Path.Combine(tasksDir, TaskSyncConstants.ArchiveSegment);
        var isArchived = IsArchivedStatus(task.Status);
        var effectiveTasksDir = isArchived ? archiveDir : tasksDir;
        var oppositeTasksDir = isArchived ? tasksDir : archiveDir;

        Directory.CreateDirectory(effectiveTasksDir);

        var effectiveTargetIndexTask = DirectoryTaskIndex.CreateAsync(effectiveTasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: true, cancellationToken);
        var oppositeTargetIndexTask = DirectoryTaskIndex.CreateAsync(oppositeTasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);

        await Task.WhenAll(effectiveTargetIndexTask, oppositeTargetIndexTask);
        var effectiveTargetIndex = await effectiveTargetIndexTask;
        var oppositeTargetIndex = await oppositeTargetIndexTask;

        var targetFile = ResolveTargetFilePathFromIndex(effectiveTargetIndex, task, oppositeTargetIndex);
        CleanupOtherFilesForTaskId(effectiveTargetIndex, oppositeTargetIndex, task.Id, targetFile);

        var attachmentIds = await ResolvePersistedAttachmentIdsForTaskAsync(task, cancellationToken);
        var workflowCode = await ResolveNonDefaultWorkflowCodeAsync(serviceProvider: null, task, cancellationToken);
        var markdown = GenerateMarkdownWithFrontmatter(task, dependencies, agentProfileId, attachmentIds, workflowCode).Markdown;
        var normalizedMarkdown = markdown.Replace("\r\n", "\n");
        var hash = ComputeContentHash(normalizedMarkdown);
        _suppressedHashes[hash] = 1;

        await File.WriteAllTextAsync(targetFile, normalizedMarkdown, Utf8NoBom, cancellationToken);

        // Keep issues in sync into clone/docs/tasks (or clone/docs/tasks/archive for terminal tasks)
        var cloneTasksDir = !string.IsNullOrWhiteSpace(cloneDirectory)
            ? NormalizeCloneTasksDirectory(cloneDirectory)
            : await ResolveCloneTasksDirectoryAsync(task.WorkspaceId, task.Workspace, workspacePath, cancellationToken);

        if (!string.IsNullOrWhiteSpace(cloneTasksDir))
        {
            try
            {
                var normClone = Path.GetFullPath(cloneTasksDir).TrimEnd('/', '\\');
                var normTasks = Path.GetFullPath(tasksDir).TrimEnd('/', '\\');
                if (!string.Equals(normClone, normTasks, StringComparison.OrdinalIgnoreCase))
                {
                    var cloneArchiveDir = Path.Combine(cloneTasksDir, TaskSyncConstants.ArchiveSegment);
                    var effectiveCloneDir = isArchived ? cloneArchiveDir : cloneTasksDir;
                    var oppositeCloneDir = isArchived ? cloneTasksDir : cloneArchiveDir;

                    Directory.CreateDirectory(effectiveCloneDir);
                    var effectiveCloneIndexTask = DirectoryTaskIndex.CreateAsync(effectiveCloneDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: true, failFast: false, cancellationToken);
                    var oppositeCloneIndexTask = DirectoryTaskIndex.CreateAsync(oppositeCloneDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: true, failFast: false, cancellationToken);

                    await Task.WhenAll(effectiveCloneIndexTask, oppositeCloneIndexTask);
                    var effectiveCloneIndex = await effectiveCloneIndexTask;
                    var oppositeCloneIndex = await oppositeCloneIndexTask;

                    var hostFileName = Path.GetFileName(targetFile);
                    var cloneTargetFile = !string.IsNullOrWhiteSpace(hostFileName)
                        ? Path.Combine(effectiveCloneDir, hostFileName)
                        : ResolveTargetFilePathFromIndex(effectiveCloneIndex, task, oppositeCloneIndex);

                    CleanupOtherFilesForTaskId(effectiveCloneIndex, oppositeCloneIndex, task.Id, cloneTargetFile);

                    bool cloneMatches = effectiveCloneIndex.TryGetEntryByPath(cloneTargetFile, out var existingCloneEntry) &&
                        string.Equals(existingCloneEntry.ContentHash, hash, StringComparison.Ordinal);

                    if (!cloneMatches)
                    {
                        _suppressedHashes[hash] = 1;
                        await File.WriteAllTextAsync(cloneTargetFile, normalizedMarkdown, Utf8NoBom, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Best-effort clone mirror write failed for task #{TaskId}; primary workspace path already succeeded", task.Id);
            }
        }

        return targetFile;
    }

    public Task<SyncAllToDiskResult> SyncAllTasksToDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath = null,
        CancellationToken cancellationToken = default)
    {
        return SyncAllTasksToDiskAsync(workspace, targetDirectory, hostRepositoryPath, cloneDirectory: null, cancellationToken);
    }

    public async Task<SyncAllToDiskResult> SyncAllTasksToDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        string? cloneDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new ArgumentException("Target directory cannot be null or empty.", nameof(targetDirectory));

        var (taskRepo, _, _, scope) = ResolveDependencies();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tasksDir = Path.Combine(targetDirectory, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
            var archiveDir = Path.Combine(tasksDir, TaskSyncConstants.ArchiveSegment);
            Directory.CreateDirectory(tasksDir);
            Directory.CreateDirectory(archiveDir);

            string? hostTasksDir = null;
            string? hostArchiveDir = null;
            if (!string.IsNullOrWhiteSpace(hostRepositoryPath) &&
                !string.Equals(hostRepositoryPath, targetDirectory, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(hostRepositoryPath))
            {
                hostTasksDir = Path.Combine(hostRepositoryPath, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
                hostArchiveDir = Path.Combine(hostTasksDir, TaskSyncConstants.ArchiveSegment);
                Directory.CreateDirectory(hostTasksDir);
                Directory.CreateDirectory(hostArchiveDir);
            }

            var cloneTasksDir = !string.IsNullOrWhiteSpace(cloneDirectory)
                ? NormalizeCloneTasksDirectory(cloneDirectory)
                : await ResolveCloneTasksDirectoryAsync(workspace.Id, workspace, targetDirectory, cancellationToken);

            string? normalizedCloneTasksDir = null;
            string? cloneArchiveDir = null;
            bool mirrorToClone = false;

            if (!string.IsNullOrWhiteSpace(cloneTasksDir))
            {
                try
                {
                    normalizedCloneTasksDir = Path.GetFullPath(cloneTasksDir).TrimEnd('/', '\\');
                    var normTasksDir = Path.GetFullPath(tasksDir).TrimEnd('/', '\\');
                    var normHostTasksDir = hostTasksDir != null ? Path.GetFullPath(hostTasksDir).TrimEnd('/', '\\') : null;

                    mirrorToClone = !string.Equals(normalizedCloneTasksDir, normTasksDir, StringComparison.OrdinalIgnoreCase) &&
                                    (normHostTasksDir == null || !string.Equals(normalizedCloneTasksDir, normHostTasksDir, StringComparison.OrdinalIgnoreCase));

                    if (mirrorToClone)
                    {
                        Directory.CreateDirectory(cloneTasksDir);
                        cloneArchiveDir = Path.Combine(cloneTasksDir, TaskSyncConstants.ArchiveSegment);
                        Directory.CreateDirectory(cloneArchiveDir);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Could not prepare clone directory '{CloneTasksDir}' for workspace #{WorkspaceId}", cloneTasksDir, workspace.Id);
                    mirrorToClone = false;
                }
            }

            // Upfront single-pass directory indexing
            var tasksIndexTask = DirectoryTaskIndex.CreateAsync(tasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: true, cancellationToken);
            var archiveIndexTask = DirectoryTaskIndex.CreateAsync(archiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: true, cancellationToken);

            Task<DirectoryTaskIndex>? hostTasksIndexTask = null;
            Task<DirectoryTaskIndex>? hostArchiveIndexTask = null;
            if (hostTasksDir != null && hostArchiveDir != null)
            {
                hostTasksIndexTask = DirectoryTaskIndex.CreateAsync(hostTasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
                hostArchiveIndexTask = DirectoryTaskIndex.CreateAsync(hostArchiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
            }

            Task<DirectoryTaskIndex>? cloneTasksIndexTask = null;
            Task<DirectoryTaskIndex>? cloneArchiveIndexTask = null;
            if (mirrorToClone && normalizedCloneTasksDir != null && cloneArchiveDir != null)
            {
                cloneTasksIndexTask = DirectoryTaskIndex.CreateAsync(normalizedCloneTasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: true, failFast: false, cancellationToken);
                cloneArchiveIndexTask = DirectoryTaskIndex.CreateAsync(cloneArchiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: true, failFast: false, cancellationToken);
            }

            await Task.WhenAll(
                tasksIndexTask,
                archiveIndexTask,
                hostTasksIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!,
                hostArchiveIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!,
                cloneTasksIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!,
                cloneArchiveIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!
            );

            var tasksIndex = await tasksIndexTask;
            var archiveIndex = await archiveIndexTask;
            var hostTasksIndex = hostTasksIndexTask != null ? await hostTasksIndexTask : null;
            var hostArchiveIndex = hostArchiveIndexTask != null ? await hostArchiveIndexTask : null;
            var cloneTasksIndex = cloneTasksIndexTask != null ? await cloneTasksIndexTask : null;
            var cloneArchiveIndex = cloneArchiveIndexTask != null ? await cloneArchiveIndexTask : null;

            var allTasks = await taskRepo.GetByWorkspaceIdAsync(workspace.Id, cancellationToken);
            var workspaceDeps = await taskRepo.GetWorkspaceDependenciesAsync(workspace.Id, cancellationToken);
            var scopedAttachmentRepo = scope.ServiceProvider.GetService<ITaskAttachmentRepository>();

            var writtenPaths = new Dictionary<int, string>();
            var baseline = new Dictionary<int, TaskBaselineEntry>();

            foreach (var task in allTasks)
            {
                if (IsNonSyncedStatus(task.Status))
                {
                    continue;
                }

                IReadOnlyList<int> depIds;
                if (task.Dependencies != null && task.Dependencies.Count > 0)
                {
                    depIds = task.Dependencies.Select(d => d.DependsOnTaskId).ToList();
                }
                else if (workspaceDeps.TryGetValue(task.Id, out var loadedDeps))
                {
                    depIds = loadedDeps;
                }
                else
                {
                    depIds = await taskRepo.GetDependenciesAsync(task.Id, cancellationToken);
                }

                var isArchived = IsArchivedStatus(task.Status);
                var effectiveTargetIndex = isArchived ? archiveIndex : tasksIndex;
                var oppositeTargetIndex = isArchived ? tasksIndex : archiveIndex;
                var effectiveHostIndex = hostTasksDir != null ? (isArchived ? hostArchiveIndex : hostTasksIndex) : null;
                var oppositeHostIndex = hostTasksDir != null ? (isArchived ? hostTasksIndex : hostArchiveIndex) : null;
                var effectiveCloneIndex = mirrorToClone ? (isArchived ? cloneArchiveIndex : cloneTasksIndex) : null;
                var oppositeCloneIndex = mirrorToClone ? (isArchived ? cloneTasksIndex : cloneArchiveIndex) : null;

                var targetFile = ResolveTargetFilePathFromIndex(
                    effectiveTargetIndex,
                    task,
                    oppositeTargetIndex,
                    effectiveHostIndex,
                    oppositeHostIndex);

                CleanupOtherFilesForTaskId(effectiveTargetIndex, oppositeTargetIndex, task.Id, targetFile);

                var taskAttachmentIds = await ResolvePersistedAttachmentIdsForTaskAsync(task, scopedAttachmentRepo, cancellationToken);
                var taskWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, task, cancellationToken);
                var (markdown, frontmatter) = GenerateMarkdownWithFrontmatter(task, depIds, attachmentIds: taskAttachmentIds, workflowCode: taskWorkflowCode);
                var normalizedMarkdown = markdown.Replace("\r\n", "\n");
                var hash = ComputeContentHash(normalizedMarkdown);

                bool matchesExisting = effectiveTargetIndex.TryGetEntryByPath(targetFile, out var existingTargetEntry) &&
                    string.Equals(existingTargetEntry.ContentHash, hash, StringComparison.Ordinal);

                if (matchesExisting)
                {
                    writtenPaths[task.Id] = targetFile;
                    baseline[task.Id] = new TaskBaselineEntry(
                        task.Id,
                        task.Version,
                        task.UpdatedAt,
                        hash,
                        targetFile,
                        frontmatter,
                        task.Description);
                }
                else
                {
                    _suppressedHashes[hash] = 1;
                    await File.WriteAllTextAsync(targetFile, normalizedMarkdown, Utf8NoBom, cancellationToken);
                    writtenPaths[task.Id] = targetFile;
                    baseline[task.Id] = new TaskBaselineEntry(
                        task.Id,
                        task.Version,
                        task.UpdatedAt,
                        hash,
                        targetFile,
                        frontmatter,
                        task.Description);

                    effectiveTargetIndex.UpsertEntry(new DirectoryTaskEntry
                    {
                        FilePath = targetFile,
                        FileName = Path.GetFileName(targetFile),
                        TaskId = task.Id,
                        Version = task.Version,
                        ContentHash = hash,
                        Frontmatter = frontmatter,
                        PreferredSlug = GenerateSlug(task.Title)
                    });
                }

                if (effectiveHostIndex != null && oppositeHostIndex != null)
                {
                    var hostFile = Path.Combine(effectiveHostIndex.DirectoryPath, Path.GetFileName(targetFile));
                    CleanupOtherFilesForTaskId(effectiveHostIndex, oppositeHostIndex, task.Id, hostFile);

                    bool hostMatches = effectiveHostIndex.TryGetEntryByPath(hostFile, out var existingHostEntry) &&
                        string.Equals(existingHostEntry.ContentHash, hash, StringComparison.Ordinal);

                    if (!hostMatches)
                    {
                        _suppressedHashes[hash] = 1;
                        await File.WriteAllTextAsync(hostFile, normalizedMarkdown, Utf8NoBom, cancellationToken);
                        effectiveHostIndex.UpsertEntry(new DirectoryTaskEntry
                        {
                            FilePath = hostFile,
                            FileName = Path.GetFileName(hostFile),
                            TaskId = task.Id,
                            Version = task.Version,
                            ContentHash = hash,
                            Frontmatter = frontmatter,
                            PreferredSlug = GenerateSlug(task.Title)
                        });
                    }
                }

                if (mirrorToClone && effectiveCloneIndex != null && oppositeCloneIndex != null)
                {
                    try
                    {
                        var cloneFile = Path.Combine(effectiveCloneIndex.DirectoryPath, Path.GetFileName(targetFile));
                        CleanupOtherFilesForTaskId(effectiveCloneIndex, oppositeCloneIndex, task.Id, cloneFile);

                        bool cloneMatches = effectiveCloneIndex.TryGetEntryByPath(cloneFile, out var existingCloneEntry) &&
                            string.Equals(existingCloneEntry.ContentHash, hash, StringComparison.Ordinal);

                        if (!cloneMatches)
                        {
                            _suppressedHashes[hash] = 1;
                            await File.WriteAllTextAsync(cloneFile, normalizedMarkdown, Utf8NoBom, cancellationToken);
                            effectiveCloneIndex.UpsertEntry(new DirectoryTaskEntry
                            {
                                FilePath = cloneFile,
                                FileName = Path.GetFileName(cloneFile),
                                TaskId = task.Id,
                                Version = task.Version,
                                ContentHash = hash,
                                Frontmatter = frontmatter,
                                PreferredSlug = GenerateSlug(task.Title)
                            });
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "Best-effort mirror to clone failed for task #{TaskId}", task.Id);
                    }
                }
            }

            return new SyncAllToDiskResult(writtenPaths, baseline);
        }
        finally
        {
            scope.Dispose();
        }
    }

    private static string ResolveTargetFilePathFromIndex(
        DirectoryTaskIndex targetIndex,
        ForgeTask task,
        params DirectoryTaskIndex?[] fallbackIndices)
    {
        var datePrefix = (task.CreatedAt != default ? task.CreatedAt : DateTime.UtcNow).ToString("yyyy-MM-dd");
        var slug = GenerateSlug(task.Title);
        var preferredFileName = $"{datePrefix}-{slug}{TaskSyncConstants.MarkdownExtension}";

        var candidates = new List<(string FilePath, int Version, bool MatchesPreferredName, bool IsInTargetDir, TaskFrontmatter? Frontmatter)>();

        // 1. Check if an existing file already holds this task's ID in the primary target directory
        if (task.Id > 0)
        {
            var existingInTarget = targetIndex.GetFilesByTaskId(task.Id);
            foreach (var entry in existingInTarget)
            {
                var isPreferred = string.Equals(entry.FileName, preferredFileName, StringComparison.OrdinalIgnoreCase);
                candidates.Add((entry.FilePath, entry.Version ?? 0, isPreferred, true, entry.Frontmatter));
            }

            // 2. Check fallback directories (e.g. opposite active/archive directory or host directory)
            if (fallbackIndices != null)
            {
                foreach (var fallbackIndex in fallbackIndices)
                {
                    if (fallbackIndex == null) continue;
                    var fallbackEntries = fallbackIndex.GetFilesByTaskId(task.Id);
                    foreach (var entry in fallbackEntries)
                    {
                        if (!targetIndex.TryGetEntryByFileName(entry.FileName, out var existingInTargetEntry) ||
                            existingInTargetEntry.TaskId == task.Id)
                        {
                            var candidateInTarget = Path.Combine(targetIndex.DirectoryPath, entry.FileName);
                            var isPreferred = string.Equals(entry.FileName, preferredFileName, StringComparison.OrdinalIgnoreCase);
                            candidates.Add((candidateInTarget, entry.Version ?? 0, isPreferred, false, entry.Frontmatter));
                        }
                    }
                }
            }
        }

        if (candidates.Count > 0)
        {
            var chosen = candidates
                .OrderByDescending(c => c.Version)
                .ThenByDescending(c => c.MatchesPreferredName)
                .ThenByDescending(c => c.IsInTargetDir)
                .ThenBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
                .First();

            if (!targetIndex.TryGetEntryByPath(chosen.FilePath, out _))
            {
                targetIndex.UpsertEntry(new DirectoryTaskEntry
                {
                    FilePath = chosen.FilePath,
                    FileName = Path.GetFileName(chosen.FilePath),
                    TaskId = task.Id > 0 ? task.Id : null,
                    Version = chosen.Version,
                    ContentHash = string.Empty,
                    Frontmatter = chosen.Frontmatter ?? new TaskFrontmatter { Id = task.Id > 0 ? task.Id : null, Version = task.Version, Title = task.Title },
                    PreferredSlug = slug
                });
            }

            return chosen.FilePath;
        }

        var targetFile = Path.Combine(targetIndex.DirectoryPath, preferredFileName);
        int suffix = 2;

        while (targetIndex.TryGetEntryByFileName(Path.GetFileName(targetFile), out var existingEntry))
        {
            if (task.Id > 0 && existingEntry.TaskId == task.Id)
            {
                break;
            }
            targetFile = Path.Combine(targetIndex.DirectoryPath, $"{datePrefix}-{slug}-{suffix++}{TaskSyncConstants.MarkdownExtension}");
        }

        if (!targetIndex.TryGetEntryByPath(targetFile, out _))
        {
            targetIndex.UpsertEntry(new DirectoryTaskEntry
            {
                FilePath = targetFile,
                FileName = Path.GetFileName(targetFile),
                TaskId = task.Id > 0 ? task.Id : null,
                Version = task.Version,
                ContentHash = string.Empty,
                Frontmatter = new TaskFrontmatter { Id = task.Id > 0 ? task.Id : null, Version = task.Version, Title = task.Title },
                PreferredSlug = slug
            });
        }

        return targetFile;
    }

    private void CleanupOtherFilesForTaskId(
        DirectoryTaskIndex targetIndex,
        DirectoryTaskIndex? oppositeIndex,
        int taskId,
        string keepFilePath)
    {
        if (taskId <= 0) return;

        var normalizedKeepPath = Path.GetFullPath(keepFilePath);

        void CleanupInIndex(DirectoryTaskIndex? index)
        {
            if (index == null) return;
            var entries = index.GetFilesByTaskId(taskId).ToList();
            foreach (var entry in entries)
            {
                if (string.Equals(Path.GetFullPath(entry.FilePath), normalizedKeepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (File.Exists(entry.FilePath))
                    {
                        File.Delete(entry.FilePath);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Ignored error deleting duplicate file '{FilePath}' for task #{TaskId}", entry.FilePath, taskId);
                }

                index.RemoveEntry(entry.FilePath);
            }
        }

        CleanupInIndex(targetIndex);
        CleanupInIndex(oppositeIndex);
    }

    public async Task<IReadOnlyList<ForgeTask>> SyncAllTasksFromDiskAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        IReadOnlyDictionary<int, TaskBaselineEntry>? baselineSnapshot,
        string changeActor,
        string? changeReason,
        int? currentTaskId = null,
        CancellationToken cancellationToken = default)
    {
        var report = await SyncAllTasksFromDiskWithReportAsync(
            workspace,
            targetDirectory,
            hostRepositoryPath,
            baselineSnapshot,
            changeActor,
            changeReason,
            currentTaskId,
            cancellationToken);
        return report.RefreshedTasks;
    }

    public async Task<TaskMarkdownSyncReport> SyncAllTasksFromDiskWithReportAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        IReadOnlyDictionary<int, TaskBaselineEntry>? baselineSnapshot,
        string changeActor,
        string? changeReason,
        int? currentTaskId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new ArgumentException("Target directory cannot be null or empty.", nameof(targetDirectory));

        cancellationToken.ThrowIfCancellationRequested();

        // Cancel pending watcher debounce events before waiting so stale delayed events do not race synchronous sync.
        CancelPendingDebounceForWorkspace(workspace.Id);

        var wsLock = _workspaceSyncLocks.GetOrAdd(workspace.Id, static _ => new SemaphoreSlim(1, 1));
        await wsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Cancel any debounce events that arrived while waiting for the per-workspace lock.
            CancelPendingDebounceForWorkspace(workspace.Id);

            var report = await SyncAllTasksFromDiskCoreAsync(
                workspace,
                targetDirectory,
                hostRepositoryPath,
                baselineSnapshot,
                changeActor,
                changeReason,
                currentTaskId,
                cancellationToken).ConfigureAwait(false);

            // Cancel any watcher debounce events queued during synchronous ingestion.
            CancelPendingDebounceForWorkspace(workspace.Id);
            return report;
        }
        finally
        {
            wsLock.Release();
        }
    }

    private async Task<TaskMarkdownSyncReport> SyncAllTasksFromDiskCoreAsync(
        Workspace workspace,
        string targetDirectory,
        string? hostRepositoryPath,
        IReadOnlyDictionary<int, TaskBaselineEntry>? baselineSnapshot,
        string changeActor,
        string? changeReason,
        int? currentTaskId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tasksDir = Path.Combine(targetDirectory, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
        if (!Directory.Exists(tasksDir))
        {
            return TaskMarkdownSyncReport.Empty;
        }

        var archiveDir = Path.Combine(tasksDir, TaskSyncConstants.ArchiveSegment);

        string? hostTasksDir = null;
        string? hostArchiveDir = null;
        if (!string.IsNullOrWhiteSpace(hostRepositoryPath) &&
            !string.Equals(hostRepositoryPath, targetDirectory, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(hostRepositoryPath))
        {
            hostTasksDir = Path.Combine(hostRepositoryPath, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
            hostArchiveDir = Path.Combine(hostTasksDir, TaskSyncConstants.ArchiveSegment);
            Directory.CreateDirectory(hostTasksDir);
            Directory.CreateDirectory(hostArchiveDir);
        }

        var tasksIndexTask = DirectoryTaskIndex.CreateAsync(tasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: true, cancellationToken);
        var archiveIndexTask = DirectoryTaskIndex.CreateAsync(archiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);

        Task<DirectoryTaskIndex>? hostTasksIndexTask = null;
        Task<DirectoryTaskIndex>? hostArchiveIndexTask = null;
        if (hostTasksDir != null && hostArchiveDir != null)
        {
            hostTasksIndexTask = DirectoryTaskIndex.CreateAsync(hostTasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
            hostArchiveIndexTask = DirectoryTaskIndex.CreateAsync(hostArchiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
        }

        await Task.WhenAll(
            tasksIndexTask,
            archiveIndexTask,
            hostTasksIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!,
            hostArchiveIndexTask ?? Task.FromResult<DirectoryTaskIndex?>(null)!
        );

        var tasksIndex = await tasksIndexTask;
        var archiveIndex = await archiveIndexTask;
        var hostTasksIndex = hostTasksIndexTask != null ? await hostTasksIndexTask : null;
        var hostArchiveIndex = hostArchiveIndexTask != null ? await hostArchiveIndexTask : null;

        var (taskRepo, depEngine, depStore, scope) = ResolveDependencies();
        try
        {
            var dbTasksList = await taskRepo.GetByWorkspaceIdAsync(workspace.Id, cancellationToken);
            var dbTasks = dbTasksList.ToDictionary(t => t.Id);

            var parsedFiles = tasksIndex.AllEntries
                .OrderBy(e => e.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(e => (
                    e.FilePath,
                    e.TaskContentHash,
                    e.Content,
                    Hash: e.ContentHash,
                    e.Frontmatter,
                    e.Body,
                    e.Description
                ))
                .Where(p =>
                {
                    if (p.Frontmatter.Id is > 0 &&
                        dbTasks.TryGetValue(p.Frontmatter.Id.Value, out var existingDbTask) &&
                        IsNonSyncedStatus(existingDbTask.Status))
                    {
                        return false;
                    }

                    if ((p.Frontmatter.Id is null or <= 0 || !dbTasks.ContainsKey(p.Frontmatter.Id.Value)) &&
                        !string.IsNullOrWhiteSpace(p.Frontmatter.Status) &&
                        Enum.TryParse<TaskOverallStatus>(p.Frontmatter.Status.Trim(), ignoreCase: true, out var fmStatus) &&
                        IsNonSyncedStatus(fmStatus))
                    {
                        return false;
                    }

                    return true;
                })
                .ToList();

            // 1. Validate Existing and New Tasks (auto-cleaning stale untouched snapshots first)
            static bool IsUntouchedSnapshot((string FilePath, string TaskContentHash, string Content, string Hash, TaskFrontmatter Frontmatter, string Body, string Description) p) =>
                !string.IsNullOrWhiteSpace(p.Frontmatter.ContentHash) &&
                string.Equals(p.Frontmatter.ContentHash.Trim(), p.TaskContentHash, StringComparison.OrdinalIgnoreCase);

            static bool MatchesPreferredSlug((string FilePath, string TaskContentHash, string Content, string Hash, TaskFrontmatter Frontmatter, string Body, string Description) p)
            {
                var slug = GenerateSlug(p.Frontmatter.Title);
                var fileNameWithoutExt = Path.GetFileNameWithoutExtension(p.FilePath);
                return fileNameWithoutExt.EndsWith($"-{slug}", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(fileNameWithoutExt, slug, StringComparison.OrdinalIgnoreCase);
            }

            var duplicateGroups = parsedFiles
                .Where(p => p.Frontmatter.Id.HasValue && p.Frontmatter.Id.Value > 0)
                .GroupBy(p => p.Frontmatter.Id!.Value)
                .Where(g => g.Count() > 1)
                .ToList();

            foreach (var group in duplicateGroups)
            {
                var ordered = group
                    .OrderByDescending(p => p.Frontmatter.Version ?? 0)
                    .ToList();
                var maxVersion = ordered[0].Frontmatter.Version ?? 0;

                if (maxVersion > 0)
                {
                    var staleItems = ordered.Where(p =>
                        p.Frontmatter.Version.HasValue &&
                        p.Frontmatter.Version.Value < maxVersion &&
                        IsUntouchedSnapshot(p))
                        .ToList();

                    var remaining = ordered.Except(staleItems).ToList();
                    if (remaining.Count > 1)
                    {
                        var modifiedRemaining = remaining.Where(p => !IsUntouchedSnapshot(p)).ToList();
                        var untouchedRemaining = remaining.Where(IsUntouchedSnapshot).ToList();

                        if (modifiedRemaining.Count == 1 && untouchedRemaining.Count == remaining.Count - 1)
                        {
                            staleItems.AddRange(untouchedRemaining);
                        }
                        else if (untouchedRemaining.Count == remaining.Count &&
                                 untouchedRemaining.Select(p => p.TaskContentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                        {
                            var keep = untouchedRemaining
                                .OrderByDescending(MatchesPreferredSlug)
                                .ThenBy(p => p.FilePath, StringComparer.OrdinalIgnoreCase)
                                .First();
                            staleItems.AddRange(untouchedRemaining.Where(p => !ReferenceEquals(p.FilePath, keep.FilePath) && !string.Equals(p.FilePath, keep.FilePath, StringComparison.OrdinalIgnoreCase)));
                        }
                    }

                    if (staleItems.Count == ordered.Count - 1)
                    {
                        foreach (var stale in staleItems)
                        {
                            try
                            {
                                if (File.Exists(stale.FilePath))
                                {
                                    File.Delete(stale.FilePath);
                                }
                                tasksIndex.RemoveEntry(stale.FilePath);

                                if (hostTasksDir != null)
                                {
                                    var staleHostFile = Path.Combine(hostTasksDir, Path.GetFileName(stale.FilePath));
                                    if (File.Exists(staleHostFile))
                                    {
                                        File.Delete(staleHostFile);
                                    }
                                    hostTasksIndex?.RemoveEntry(staleHostFile);
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger.LogDebug(ex, "Best-effort cleanup of stale duplicate file '{FilePath}' failed", stale.FilePath);
                            }
                            parsedFiles.Remove(stale);
                        }
                    }
                }
            }

            var duplicateId = parsedFiles
                .Where(p => p.Frontmatter.Id.HasValue && p.Frontmatter.Id.Value > 0)
                .GroupBy(p => p.Frontmatter.Id!.Value)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicateId != null)
            {
                throw new TaskMarkdownSyncException(
                    $"Task #{duplicateId.Key} is declared by multiple markdown files: {string.Join(", ", duplicateId.Select(p => Path.GetFileName(p.FilePath)))}.",
                    duplicateId.First().FilePath,
                    duplicateId.Key);
            }

            var untouchedOrStaleTaskIds = new HashSet<int>();

            foreach (var item in parsedFiles)
            {
                if (item.Frontmatter.Id.HasValue && item.Frontmatter.Id.Value > 0)
                {
                    var taskId = item.Frontmatter.Id.Value;
                    if (!dbTasks.TryGetValue(taskId, out var dbTask))
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task #{taskId} referenced in '{item.FilePath}' does not exist in workspace #{workspace.Id}.",
                            item.FilePath,
                            taskId);
                    }

                    bool contentHashMatches = !string.IsNullOrWhiteSpace(item.Frontmatter.ContentHash) &&
                        string.Equals(item.Frontmatter.ContentHash.Trim(), item.TaskContentHash, StringComparison.OrdinalIgnoreCase);

                    // 1. Untouched file detection against baseline snapshot or embedded content_hash:
                    // If the disk content has not changed since the file was generated, skip all validation checks and updates.
                    if (baselineSnapshot != null && baselineSnapshot.TryGetValue(taskId, out var baseline))
                    {
                        bool diskDiffersFromBaseline = !string.Equals(item.Hash, baseline.ContentHash, StringComparison.Ordinal) && !contentHashMatches;
                        if (!diskDiffersFromBaseline)
                        {
                            untouchedOrStaleTaskIds.Add(taskId);
                            continue;
                        }

                        // Sibling stale file detection when currentTaskId is known
                        if (currentTaskId.HasValue && taskId != currentTaskId.Value &&
                            item.Frontmatter.Version.HasValue && dbTask.Version > item.Frontmatter.Version.Value)
                        {
                            _logger.LogInformation(
                                DatabaseVersionNewerThanDiskLogTemplate,
                                taskId, dbTask.Version, item.Frontmatter.Version.Value);
                            untouchedOrStaleTaskIds.Add(taskId);
                            continue;
                        }

                        // Concurrency check for modified files:
                        if (dbTask.Version != baseline.Version)
                        {
                            // 3-way check: A true conflict exists only if both DB and disk concurrently modified
                            // the same core specification fields (Title or Description) to conflicting values.
                            // Independent modifications to maintainer-controlled fields (e.g. MergeMode, Priority,
                            // Dependencies) are reconciled by giving authority to the database.
                            bool titleConflict = HasTitleConflict(dbTask, baseline, item.Frontmatter);
                            bool descConflict = HasDescriptionConflict(dbTask, baseline, item.Description);

                            if (titleConflict || descConflict)
                            {
                                throw new TaskConcurrencyException(taskId, baseline.Version, dbTask.Version);
                            }
                        }
                    }
                    else if (baselineSnapshot == null)
                    {
                        if (contentHashMatches)
                        {
                            untouchedOrStaleTaskIds.Add(taskId);
                            continue;
                        }

                        // Stale file detection: When syncing without baseline (e.g. host sync or stage resume),
                        // if DB version is strictly newer than the markdown file's version, the file is stale
                        // (e.g. another task completed/closed concurrently while this task was paused).
                        // For sibling tasks, the database is authoritative: ignore the stale file without throwing status tamper errors.
                        if (item.Frontmatter.Version.HasValue && dbTask.Version > item.Frontmatter.Version.Value)
                        {
                            if (currentTaskId.HasValue && taskId == currentTaskId.Value)
                            {
                                // Current task exception: User/maintainer updated task in DB (e.g. changed merge mode),
                                // but agent worked on disk refining the specification.
                                // Do not skip: preserve agent spec refinements.
                            }
                            else
                            {
                                _logger.LogInformation(
                                    DatabaseVersionNewerThanDiskLogTemplate,
                                    taskId, dbTask.Version, item.Frontmatter.Version.Value);
                                untouchedOrStaleTaskIds.Add(taskId);
                                continue;
                            }
                        }
                    }

                    // Protected status check: When syncing from an agent worktree (baselineSnapshot != null),
                    // status transitions are strictly governed by workflow gates and the orchestrator, not the agent.
                    // If an agent modified the frontmatter status (e.g. setting 'In_Review' or 'Completed'),
                    // we ignore the frontmatter status change rather than aborting the pipeline execution.
                    // For direct manual host edits (baselineSnapshot == null), status cannot be altered via markdown.
                    if (!string.IsNullOrWhiteSpace(item.Frontmatter.Status))
                    {
                        if (baselineSnapshot == null)
                        {
                            var referenceStatus = dbTask.Status.ToString();
                            if (!string.Equals(item.Frontmatter.Status.Trim(), referenceStatus, StringComparison.OrdinalIgnoreCase))
                            {
                                if (currentTaskId.HasValue && taskId == currentTaskId.Value)
                                {
                                    _logger.LogInformation(
                                        "Task #{TaskId} markdown frontmatter specifies status '{MarkdownStatus}', which differs from authoritative status '{DbStatus}'. Retaining database status as workflow gates govern lifecycle.",
                                        taskId,
                                        item.Frontmatter.Status.Trim(),
                                        referenceStatus);
                                }
                                else
                                {
                                    throw new TaskMarkdownSyncException(
                                        $"Modifying task status via markdown is forbidden. Task #{taskId} status is '{referenceStatus}', but markdown specifies '{item.Frontmatter.Status}'. Status transitions must go through workflow gates.",
                                        item.FilePath,
                                        taskId);
                                }
                            }
                        }
                        else
                        {
                            var referenceStatus = baselineSnapshot.TryGetValue(taskId, out var statusBaseline) &&
                                                  !string.IsNullOrWhiteSpace(statusBaseline.Frontmatter.Status)
                                ? statusBaseline.Frontmatter.Status.Trim()
                                : dbTask.Status.ToString();

                            if (!string.Equals(item.Frontmatter.Status.Trim(), referenceStatus, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogInformation(
                                    "Task #{TaskId} markdown frontmatter specifies status '{MarkdownStatus}', which differs from authoritative status '{DbStatus}'. Ignoring frontmatter status as workflow gates govern lifecycle.",
                                    taskId,
                                    item.Frontmatter.Status.Trim(),
                                    referenceStatus);
                            }
                        }
                    }
                }
                else
                {
                    // New task: Title must not be blank
                    if (string.IsNullOrWhiteSpace(item.Frontmatter.Title))
                    {
                        throw new TaskMarkdownSyncException(
                            $"New task in '{item.FilePath}' must specify a non-blank title in YAML frontmatter.",
                            item.FilePath);
                    }
                }
            }

            // 2. Validate Dependencies & Detect Cycles across the combined graph
            // Build lookup index for existing tasks in workspace
            var existingTaskLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (dbId, dbTask) in dbTasks)
            {
                existingTaskLookup[dbId.ToString()] = dbId;
                if (!string.IsNullOrWhiteSpace(dbTask.Title))
                {
                    existingTaskLookup[dbTask.Title.Trim()] = dbId;
                    var slug = NormalizeDependencyKey(dbTask.Title);
                    if (!string.IsNullOrEmpty(slug))
                    {
                        existingTaskLookup[slug] = dbId;
                    }
                }
            }

            var existingFiles = parsedFiles
                .Where(p => p.Frontmatter.Id.HasValue && p.Frontmatter.Id.Value > 0)
                .ToList();

            // Also map existing files on disk to their task IDs
            foreach (var p in existingFiles)
            {
                var id = p.Frontmatter.Id!.Value;
                var fileName = Path.GetFileName(p.FilePath);
                existingTaskLookup[fileName] = id;
                existingTaskLookup[Path.GetFileNameWithoutExtension(p.FilePath)] = id;
                var fileSlug = NormalizeDependencyKey(fileName);
                if (!string.IsNullOrEmpty(fileSlug))
                {
                    existingTaskLookup[fileSlug] = id;
                }
            }

            // Also index archived task files in docs/tasks/archive so filename references to closed/archived tasks resolve
            foreach (var archivedEntry in archiveIndex.AllEntries)
            {
                if (archivedEntry.TaskId.HasValue && archivedEntry.TaskId.Value > 0 && dbTasks.ContainsKey(archivedEntry.TaskId.Value))
                {
                    var id = archivedEntry.TaskId.Value;
                    var fileName = archivedEntry.FileName;
                    existingTaskLookup.TryAdd(fileName, id);
                    existingTaskLookup.TryAdd(Path.GetFileNameWithoutExtension(fileName), id);
                    var fileSlug = NormalizeDependencyKey(fileName);
                    if (!string.IsNullOrEmpty(fileSlug))
                    {
                        existingTaskLookup.TryAdd(fileSlug, id);
                    }
                }
            }

            // Index new tasks in current batch
            var newTasks = parsedFiles
                .Where(p => !p.Frontmatter.Id.HasValue || p.Frontmatter.Id.Value <= 0)
                .Select((item, idx) => (Index: idx, Item: item))
                .ToList();

            var newTasksLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var nt in newTasks)
            {
                var fileName = Path.GetFileName(nt.Item.FilePath);
                newTasksLookup[fileName] = nt.Index;
                newTasksLookup[Path.GetFileNameWithoutExtension(nt.Item.FilePath)] = nt.Index;
                var fileSlug = NormalizeDependencyKey(fileName);
                if (!string.IsNullOrEmpty(fileSlug))
                {
                    newTasksLookup[fileSlug] = nt.Index;
                }
                if (!string.IsNullOrWhiteSpace(nt.Item.Frontmatter.Title))
                {
                    newTasksLookup[nt.Item.Frontmatter.Title.Trim()] = nt.Index;
                    var titleSlug = NormalizeDependencyKey(nt.Item.Frontmatter.Title);
                    if (!string.IsNullOrEmpty(titleSlug))
                    {
                        newTasksLookup[titleSlug] = nt.Index;
                    }
                }
            }

            (int? ExistingTaskId, int? NewTaskIndex) ResolveBatchReference(object rawRef, string taskTitle, string filePath, string relationLabel = "depends on")
            {
                if (rawRef == null) return (null, null);

                if (rawRef is int intId)
                {
                    if (dbTasks.ContainsKey(intId)) return (intId, null);
                    if (existingTaskLookup.TryGetValue(intId.ToString(), out var mappedId)) return (mappedId, null);
                    throw new TaskMarkdownSyncException(
                        $"Task '{taskTitle}' in '{filePath}' {relationLabel} #{intId}, which does not exist in workspace #{workspace.Id}.",
                        filePath,
                        intId);
                }

                var str = rawRef.ToString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(str)) return (null, null);

                if (TaskHierarchyValidator.TryParseNumericTaskId(str, out var parsedId))
                {
                    if (dbTasks.ContainsKey(parsedId)) return (parsedId, null);
                    if (existingTaskLookup.TryGetValue(parsedId.ToString(CultureInfo.InvariantCulture), out var mappedId)) return (mappedId, null);
                    throw new TaskMarkdownSyncException(
                        $"Task '{taskTitle}' in '{filePath}' {relationLabel} #{parsedId}, which does not exist in workspace #{workspace.Id}.",
                        filePath,
                        parsedId);
                }

                if (existingTaskLookup.TryGetValue(str, out var matchedExistingId) ||
                    existingTaskLookup.TryGetValue(NormalizeDependencyKey(str), out matchedExistingId))
                {
                    return (matchedExistingId, null);
                }

                if (newTasksLookup.TryGetValue(str, out var matchedNewIndex) ||
                    newTasksLookup.TryGetValue(NormalizeDependencyKey(str), out matchedNewIndex))
                {
                    return (null, matchedNewIndex);
                }

                throw new TaskMarkdownSyncException(
                    $"Task '{taskTitle}' in '{filePath}' {relationLabel} '{str}', which could not be resolved to any existing or pending task in workspace #{workspace.Id}.",
                    filePath);
            }

            var combinedGraph = new Dictionary<int, List<int>>();
            foreach (var (dbId, dbTask) in dbTasks)
            {
                combinedGraph[dbId] = dbTask.Dependencies.Select(d => d.DependsOnTaskId).ToList();
            }

            var resolvedExistingDeps = new Dictionary<int, (List<int> ExistingDepIds, List<int> NewDepIndices)>();
            foreach (var item in existingFiles)
            {
                var taskId = item.Frontmatter.Id!.Value;
                if (untouchedOrStaleTaskIds.Contains(taskId))
                {
                    continue;
                }

                if (item.Frontmatter.DependsOn != null)
                {
                    var existingDepIds = new List<int>();
                    var newDepIndices = new List<int>();
                    var graphEdges = new List<int>();

                    foreach (var rawRef in item.Frontmatter.DependsOn)
                    {
                        var (resId, resNewIdx) = ResolveBatchReference(rawRef, item.Frontmatter.Title, item.FilePath);
                        if (resId.HasValue)
                        {
                            if (resId.Value == taskId)
                            {
                                throw new TaskMarkdownSyncException($"Task #{taskId} cannot depend on itself.", item.FilePath, taskId);
                            }
                            existingDepIds.Add(resId.Value);
                            graphEdges.Add(resId.Value);
                        }
                        else if (resNewIdx.HasValue)
                        {
                            newDepIndices.Add(resNewIdx.Value);
                            graphEdges.Add(-(resNewIdx.Value + 1));
                        }
                    }

                    resolvedExistingDeps[taskId] = (existingDepIds.Distinct().ToList(), newDepIndices.Distinct().ToList());
                    combinedGraph[taskId] = graphEdges.Distinct().ToList();
                }
            }

            var resolvedNewDeps = new Dictionary<int, (List<int> ExistingDepIds, List<int> NewDepIndices)>();
            foreach (var nt in newTasks)
            {
                var myNodeId = -(nt.Index + 1);
                var existingDepIds = new List<int>();
                var newDepIndices = new List<int>();
                var graphEdges = new List<int>();

                if (nt.Item.Frontmatter.DependsOn != null)
                {
                    foreach (var rawRef in nt.Item.Frontmatter.DependsOn)
                    {
                        var (resId, resNewIdx) = ResolveBatchReference(rawRef, nt.Item.Frontmatter.Title, nt.Item.FilePath);
                        if (resId.HasValue)
                        {
                            existingDepIds.Add(resId.Value);
                            graphEdges.Add(resId.Value);
                        }
                        else if (resNewIdx.HasValue)
                        {
                            if (resNewIdx.Value == nt.Index)
                            {
                                throw new TaskMarkdownSyncException(
                                    $"New task '{nt.Item.Frontmatter.Title}' in '{nt.Item.FilePath}' cannot depend on itself.",
                                    nt.Item.FilePath);
                            }
                            newDepIndices.Add(resNewIdx.Value);
                            graphEdges.Add(-(resNewIdx.Value + 1));
                        }
                    }
                }

                resolvedNewDeps[nt.Index] = (existingDepIds.Distinct().ToList(), newDepIndices.Distinct().ToList());
                combinedGraph[myNodeId] = graphEdges.Distinct().ToList();
            }

            // Cycle detection across the unified graph
            var visited = new Dictionary<int, int>();
            foreach (var nodeId in combinedGraph.Keys)
            {
                if (!visited.TryGetValue(nodeId, out var state) || state == 0)
                {
                    var stack = new List<int>();
                    if (HasCycleDfs(nodeId, combinedGraph, visited, stack))
                    {
                        string FormatNodeName(int nId)
                        {
                            if (nId > 0)
                            {
                                return dbTasks.TryGetValue(nId, out var t) ? $"#{nId} ('{t.Title}')" : $"#{nId}";
                            }
                            var idx = -(nId + 1);
                            return $"'{newTasks[idx].Item.Frontmatter.Title}'";
                        }

                        var cyclePath = string.Join(" -> ", stack.Select(FormatNodeName));
                        string? matchingFile = null;
                        int? cycleTaskId = null;
                        if (nodeId > 0)
                        {
                            cycleTaskId = nodeId;
                            matchingFile = parsedFiles.FirstOrDefault(p => p.Frontmatter.Id == nodeId).FilePath;
                        }
                        else
                        {
                            var newIdx = -(nodeId + 1);
                            matchingFile = newTasks[newIdx].Item.FilePath;
                        }

                        throw new TaskMarkdownSyncException(
                            $"Circular dependency detected in workspace #{workspace.Id}: {cyclePath}",
                            matchingFile,
                            cycleTaskId);
                    }
                }
            }

            // Parse kinds and resolve parent references for new & modified existing tasks before persistence
            var newTaskKinds = new Dictionary<int, TaskKind>(newTasks.Count);
            var resolvedNewParents = new Dictionary<int, (int? ExistingParentId, int? NewParentIndex)>(newTasks.Count);
            foreach (var nt in newTasks)
            {
                var parsedKind = ParseKindForSync(nt.Item.Frontmatter.Kind, nt.Item.FilePath, taskId: null) ?? TaskKind.Task;
                newTaskKinds[nt.Index] = parsedKind;

                if (nt.Item.Frontmatter.Parent != null && !string.IsNullOrWhiteSpace(nt.Item.Frontmatter.Parent.ToString()))
                {
                    var (parentExistingId, parentNewIdx) = ResolveBatchReference(
                        nt.Item.Frontmatter.Parent,
                        nt.Item.Frontmatter.Title,
                        nt.Item.FilePath,
                        relationLabel: "references parent");
                    if (parentNewIdx == nt.Index)
                    {
                        throw new TaskMarkdownSyncException(
                            $"New task '{nt.Item.Frontmatter.Title}' in '{nt.Item.FilePath}' cannot reference itself as its parent.",
                            nt.Item.FilePath);
                    }
                    if (parsedKind == TaskKind.Epic)
                    {
                        throw new TaskMarkdownSyncException(
                            $"Epic '{nt.Item.Frontmatter.Title}' in '{nt.Item.FilePath}' cannot have a parent task. Only 1-level Epic hierarchies are supported.",
                            nt.Item.FilePath);
                    }
                    resolvedNewParents[nt.Index] = (parentExistingId, parentNewIdx);
                }
                else
                {
                    resolvedNewParents[nt.Index] = (null, null);
                }
            }

            // Pre-project Kind, ParentTaskId, and WorkflowId across BOTH existingFiles and newTasks BEFORE any DB writes or disk rewrites!
            var preProjectedKinds = dbTasks.ToDictionary(kv => kv.Key, kv => kv.Value.Kind);
            var preProjectedExistingParents = dbTasks.ToDictionary(kv => kv.Key, kv => kv.Value.ParentTaskId);
            var preProjectedExistingNewParentIdx = new Dictionary<int, int>();
            var preValidatedExistingWorkflowIds = new Dictionary<int, int?>();

            foreach (var item in existingFiles)
            {
                var taskId = item.Frontmatter.Id!.Value;
                if (untouchedOrStaleTaskIds.Contains(taskId))
                {
                    continue;
                }

                var task = dbTasks[taskId];
                var projKind = task.Kind;
                var projWorkflowId = task.WorkflowId;
                bool hasBaselineForProj = baselineSnapshot != null && baselineSnapshot.TryGetValue(taskId, out var bProj) && bProj != null;
                TaskBaselineEntry? baselineForProj = hasBaselineForProj ? baselineSnapshot![taskId] : null;

                if (baselineForProj != null)
                {
                    var diskKindProj = ParseKindForSync(item.Frontmatter.Kind, item.FilePath, taskId) ?? TaskKind.Task;
                    var baselineKindProj = ParseKindForSync(baselineForProj.Frontmatter.Kind, item.FilePath, taskId) ?? TaskKind.Task;
                    bool diskKindChangedProj = diskKindProj != baselineKindProj;
                    if (diskKindChangedProj)
                    {
                        projKind = diskKindProj;
                        preProjectedKinds[taskId] = diskKindProj;
                    }

                    bool diskWorkflowChangedProj = !string.Equals(
                        item.Frontmatter.Workflow?.Trim(),
                        baselineForProj.Frontmatter.Workflow?.Trim(),
                        StringComparison.OrdinalIgnoreCase);
                    if (diskWorkflowChangedProj)
                    {
                        projWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                            scope.ServiceProvider,
                            workspace.Id,
                            projKind,
                            item.Frontmatter.Workflow,
                            item.FilePath,
                            taskId,
                            requireEpicDefault: projKind == TaskKind.Epic && string.IsNullOrWhiteSpace(item.Frontmatter.Workflow),
                            cancellationToken);
                    }
                    else if (diskKindChangedProj)
                    {
                        if (projKind == TaskKind.Epic && !projWorkflowId.HasValue)
                        {
                            projWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                                scope.ServiceProvider,
                                workspace.Id,
                                projKind,
                                workflowCode: null,
                                item.FilePath,
                                taskId,
                                requireEpicDefault: true,
                                cancellationToken);
                        }
                        else if (projWorkflowId.HasValue)
                        {
                            await ValidateExistingWorkflowCompatibilityForSyncAsync(
                                scope.ServiceProvider,
                                projKind,
                                projWorkflowId.Value,
                                item.FilePath,
                                taskId,
                                cancellationToken);
                        }
                    }

                    var diskParentStrProj = item.Frontmatter.Parent?.ToString()?.Trim();
                    var baselineParentStrProj = baselineForProj.Frontmatter.Parent?.ToString()?.Trim();
                    if (!string.Equals(diskParentStrProj, baselineParentStrProj, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(diskParentStrProj))
                        {
                            preProjectedExistingParents[taskId] = null;
                        }
                        else
                        {
                            var (pExId, pNewIdx) = ResolveBatchReference(
                                item.Frontmatter.Parent!,
                                item.Frontmatter.Title ?? string.Empty,
                                item.FilePath,
                                relationLabel: "references parent");
                            preProjectedExistingParents[taskId] = pExId;
                            if (pNewIdx.HasValue)
                            {
                                preProjectedExistingNewParentIdx[taskId] = pNewIdx.Value;
                            }
                        }
                    }
                }
                else
                {
                    bool isAuthoritativeDbVersionNewer = currentTaskId.HasValue && taskId == currentTaskId.Value &&
                                                         item.Frontmatter.Version.HasValue && task.Version > item.Frontmatter.Version.Value;
                    if (!isAuthoritativeDbVersionNewer)
                    {
                        var parsedDiskKindProj = ParseKindForSync(item.Frontmatter.Kind, item.FilePath, taskId);
                        if (parsedDiskKindProj.HasValue)
                        {
                            projKind = parsedDiskKindProj.Value;
                            preProjectedKinds[taskId] = parsedDiskKindProj.Value;
                        }

                        if (!string.IsNullOrWhiteSpace(item.Frontmatter.Workflow))
                        {
                            projWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                                scope.ServiceProvider,
                                workspace.Id,
                                projKind,
                                item.Frontmatter.Workflow,
                                item.FilePath,
                                taskId,
                                requireEpicDefault: false,
                                cancellationToken);
                        }
                        else if (projKind != task.Kind && projWorkflowId.HasValue)
                        {
                            await ValidateExistingWorkflowCompatibilityForSyncAsync(
                                scope.ServiceProvider,
                                projKind,
                                projWorkflowId.Value,
                                item.FilePath,
                                taskId,
                                cancellationToken);
                        }
                        else if (projKind == TaskKind.Epic && !projWorkflowId.HasValue)
                        {
                            projWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                                scope.ServiceProvider,
                                workspace.Id,
                                projKind,
                                workflowCode: null,
                                item.FilePath,
                                taskId,
                                requireEpicDefault: true,
                                cancellationToken);
                        }

                        if (item.Frontmatter.Parent != null)
                        {
                            if (string.IsNullOrWhiteSpace(item.Frontmatter.Parent.ToString()))
                            {
                                preProjectedExistingParents[taskId] = null;
                            }
                            else
                            {
                                var (pExId, pNewIdx) = ResolveBatchReference(
                                    item.Frontmatter.Parent,
                                    item.Frontmatter.Title ?? string.Empty,
                                    item.FilePath,
                                    relationLabel: "references parent");
                                preProjectedExistingParents[taskId] = pExId;
                                if (pNewIdx.HasValue)
                                {
                                    preProjectedExistingNewParentIdx[taskId] = pNewIdx.Value;
                                }
                            }
                        }
                    }
                }

                preValidatedExistingWorkflowIds[taskId] = projWorkflowId;
            }

            // Validate ALL new tasks' parent references against the combined projected state (existing promotions/demotions + new Epics).
            foreach (var nt in newTasks)
            {
                var (parentExistingId, parentNewIdx) = resolvedNewParents[nt.Index];
                if (parentExistingId.HasValue)
                {
                    var projectedParentKind = preProjectedKinds.TryGetValue(parentExistingId.Value, out var pk)
                        ? pk
                        : dbTasks[parentExistingId.Value].Kind;
                    if (projectedParentKind != TaskKind.Epic)
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task '{nt.Item.Frontmatter.Title}' in '{nt.Item.FilePath}' references parent #{parentExistingId.Value}, which has projected kind '{projectedParentKind}'. Only tasks with kind 'Epic' may be parents.",
                            nt.Item.FilePath,
                            parentExistingId.Value);
                    }
                }
                else if (parentNewIdx.HasValue && newTaskKinds[parentNewIdx.Value] != TaskKind.Epic)
                {
                    throw new TaskMarkdownSyncException(
                        $"Task '{nt.Item.Frontmatter.Title}' in '{nt.Item.FilePath}' references parent '{newTasks[parentNewIdx.Value].Item.Frontmatter.Title}', which has kind '{newTaskKinds[parentNewIdx.Value]}'. Only tasks with kind 'Epic' may be parents.",
                        nt.Item.FilePath);
                }
            }

            // Validate ALL active existing files' kind transitions & parent references against combined projected state BEFORE Pass 1 writes.
            foreach (var item in existingFiles)
            {
                var taskId = item.Frontmatter.Id!.Value;
                if (untouchedOrStaleTaskIds.Contains(taskId))
                {
                    continue;
                }

                var task = dbTasks[taskId];
                var projectedKind = preProjectedKinds[taskId];
                var projectedParentId = preProjectedExistingParents[taskId];
                bool hasNewParent = preProjectedExistingNewParentIdx.TryGetValue(taskId, out var newParentIdxForExisting);

                if (projectedKind != task.Kind)
                {
                    var combinedChildCount = preProjectedExistingParents.Values.Count(pid => pid == taskId)
                                             + resolvedNewParents.Values.Count(p => p.ExistingParentId == taskId);
                    try
                    {
                        TaskHierarchyValidator.ValidateKindTransition(
                            taskId,
                            task.Kind,
                            projectedKind,
                            hasNewParent ? -1 : projectedParentId,
                            combinedChildCount);
                    }
                    catch (TaskHierarchyValidationException ex)
                    {
                        throw new TaskMarkdownSyncException(ex.Message, ex, item.FilePath, taskId);
                    }
                }

                if (hasNewParent)
                {
                    if (projectedKind == TaskKind.Epic)
                    {
                        throw new TaskMarkdownSyncException(
                            $"Epic #{taskId} in '{item.FilePath}' cannot have a parent task. Only 1-level Epic hierarchies are supported.",
                            item.FilePath,
                            taskId);
                    }
                    if (newTaskKinds[newParentIdxForExisting] != TaskKind.Epic)
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task #{taskId} in '{item.FilePath}' references parent '{newTasks[newParentIdxForExisting].Item.Frontmatter.Title}', which has kind '{newTaskKinds[newParentIdxForExisting]}'. Only tasks with kind 'Epic' may be parents.",
                            item.FilePath,
                            taskId);
                    }
                }
                else if (projectedParentId != task.ParentTaskId || projectedKind != task.Kind)
                {
                    ForgeTask? projectedParent = null;
                    if (projectedParentId.HasValue && dbTasks.TryGetValue(projectedParentId.Value, out var rawP))
                    {
                        projectedParent = new ForgeTask
                        {
                            Id = rawP.Id,
                            WorkspaceId = rawP.WorkspaceId,
                            Kind = preProjectedKinds[rawP.Id]
                        };
                    }
                    ValidateParentForSync(taskId, workspace.Id, projectedKind, projectedParentId, projectedParent, item.FilePath);
                }
            }

            // 3. 2-pass creation for new tasks:
            // Pass 1 persists Epics before children (with ParentTaskId resolved) and defers depends_on edges
            // so even an Epic depending on a child created in the same batch cannot deadlock.
            var orderedNewTaskIndices = newTasks
                .OrderBy(nt => newTaskKinds[nt.Index] == TaskKind.Epic ? 0 : 1)
                .ThenBy(nt => nt.Index)
                .Select(nt => nt.Index)
                .ToList();

            var refreshedTasks = new List<ForgeTask>();
            var createdItems = new List<TaskMarkdownSyncItem>();
            var updatedItems = new List<TaskMarkdownSyncItem>();
            var unchangedCount = 0;
            var newTaskIdMap = new Dictionary<int, int>();
            var createdNewTasks = new List<(int NewIndex, ForgeTask Task, List<int> FinalDepIds, IReadOnlyList<int> AttachmentIds, string? WorkflowCode)>();

            // Pre-parse difficulty & pre-resolve/validate workflow IDs for ALL new tasks BEFORE creating Pass 1 rows (zero partial writes).
            var newTaskDifficulties = new Dictionary<int, TaskDifficulty>(newTasks.Count);
            var newTaskWorkflowIds = new Dictionary<int, int?>(newTasks.Count);
            var newTaskMergeModes = new Dictionary<int, Domain.MergeMode>(newTasks.Count);
            foreach (var newIdx in orderedNewTaskIndices)
            {
                var nt = newTasks[newIdx];
                var kind = newTaskKinds[newIdx];
                newTaskMergeModes[newIdx] = ParseMergeMode(nt.Item.Frontmatter.MergeMode) ?? Domain.MergeMode.ManualReviewRequired;
                newTaskDifficulties[newIdx] = ParseDifficulty(nt.Item.Frontmatter.Difficulty, nt.Item.FilePath) ?? TaskDifficulty.Standard;
                newTaskWorkflowIds[newIdx] = await ResolveAndValidateWorkflowIdForSyncAsync(
                    scope.ServiceProvider,
                    workspace.Id,
                    kind,
                    nt.Item.Frontmatter.Workflow,
                    nt.Item.FilePath,
                    taskId: null,
                    requireEpicDefault: kind == TaskKind.Epic,
                    cancellationToken);
            }

            // Pass 1: Create new tasks (Epics first) with resolved ParentTaskId and pre-validated workflow mode
            foreach (var newIdx in orderedNewTaskIndices)
            {
                var nt = newTasks[newIdx];
                var kind = newTaskKinds[newIdx];
                var (parentExistingId, parentNewIdx) = resolvedNewParents[newIdx];
                int? resolvedParentId = parentExistingId ?? (parentNewIdx.HasValue ? newTaskIdMap[parentNewIdx.Value] : null);
                ForgeTask? parentTask = null;
                if (resolvedParentId.HasValue)
                {
                    if (dbTasks.TryGetValue(resolvedParentId.Value, out var existingP))
                    {
                        parentTask = new ForgeTask
                        {
                            Id = existingP.Id,
                            WorkspaceId = existingP.WorkspaceId,
                            Kind = preProjectedKinds.TryGetValue(existingP.Id, out var ppk) ? ppk : existingP.Kind
                        };
                    }
                    else
                    {
                        parentTask = createdNewTasks.FirstOrDefault(c => c.Task.Id == resolvedParentId.Value).Task;
                    }
                }

                ValidateParentForSync(taskId: null, workspace.Id, kind, resolvedParentId, parentTask, nt.Item.FilePath);

                var mergeMode = newTaskMergeModes[newIdx];
                var difficulty = newTaskDifficulties[newIdx];
                var resolvedWorkflowId = newTaskWorkflowIds[newIdx];
                var newTaskDescription = !string.IsNullOrWhiteSpace(nt.Item.Description) ? nt.Item.Description : nt.Item.Body;

                var resolvedAttachmentIds = await ResolveMarkdownAttachmentsTolerantlyAsync(
                    scope.ServiceProvider,
                    workspace.Id,
                    nt.Item.Frontmatter.AttachmentIds,
                    newTaskDescription,
                    cancellationToken);

                var newTask = new ForgeTask
                {
                    WorkspaceId = workspace.Id,
                    Title = nt.Item.Frontmatter.Title.Trim(),
                    Description = newTaskDescription,
                    Priority = nt.Item.Frontmatter.Priority > 0 ? nt.Item.Frontmatter.Priority : TaskSyncConstants.DefaultPriority,
                    MergeMode = mergeMode,
                    Difficulty = difficulty,
                    Kind = kind,
                    ParentTaskId = resolvedParentId,
                    WorkflowId = resolvedWorkflowId,
                    IsWaitingForHuman = nt.Item.Frontmatter.WaitingForHuman,
                    BaseBranch = !string.IsNullOrWhiteSpace(nt.Item.Frontmatter.BaseBranch) ? nt.Item.Frontmatter.BaseBranch : (workspace.DefaultBaseBranch ?? WorkflowDefaults.DefaultBaseBranch),
                    FeatureBranch = nt.Item.Frontmatter.FeatureBranch ?? string.Empty,
                    ExternalSource = string.IsNullOrWhiteSpace(nt.Item.Frontmatter.ExternalSource) ? null : nt.Item.Frontmatter.ExternalSource.Trim(),
                    ExternalReferenceId = string.IsNullOrWhiteSpace(nt.Item.Frontmatter.ExternalReferenceId) ? null : nt.Item.Frontmatter.ExternalReferenceId.Trim(),
                    PullRequestNumber = nt.Item.Frontmatter.PullRequestNumber,
                    PullRequestUrl = string.IsNullOrWhiteSpace(nt.Item.Frontmatter.PullRequestUrl) ? null : nt.Item.Frontmatter.PullRequestUrl.Trim(),
                    Status = TaskOverallStatus.Suggested,
                    Origin = ParseOrigin(nt.Item.Frontmatter.Origin),
                    CurrentStageId = string.Empty,
                    CreatedAt = nt.Item.Frontmatter.CreatedAt ?? TryExtractDateFromPath(nt.Item.FilePath) ?? DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    Version = 1
                };

                var created = await taskRepo.CreateWithBaselineAsync(
                    newTask,
                    dependsOn: null,
                    changeActor,
                    changeReason ?? TaskSyncConstants.TaskCreatedFromDisk,
                    cancellationToken);

                await depStore.UpdateTaskStatusAsync(created.Id, created.Status, cancellationToken);
                await depStore.SetWaitingForHumanAsync(created.Id, created.IsWaitingForHuman, cancellationToken);

                if (resolvedAttachmentIds.Count > 0)
                {
                    var attachmentRepo = ResolveAttachmentRepository(scope.ServiceProvider, taskRepo);
                    await AttachmentCitationParser.SetExistingTaskAttachmentLinksAsync(
                        attachmentRepo,
                        workspace.Id,
                        created.Id,
                        resolvedAttachmentIds,
                        _logger,
                        cancellationToken);
                }

                newTaskIdMap[newIdx] = created.Id;
                dbTasks[created.Id] = created;

                var createdWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, created, cancellationToken);
                createdNewTasks.Add((newIdx, created, new List<int>(), resolvedAttachmentIds, createdWorkflowCode));
            }

            // Pass 2: Persist depends_on edges for all newly created tasks, then normalize markdown on disk
            for (int cIdx = 0; cIdx < createdNewTasks.Count; cIdx++)
            {
                var entry = createdNewTasks[cIdx];
                var nt = newTasks[entry.NewIndex];
                var created = entry.Task;

                var (existingDepIds, newDepIndices) = resolvedNewDeps[entry.NewIndex];
                var finalDepIds = new List<int>(existingDepIds);
                foreach (var prereqNewIdx in newDepIndices)
                {
                    finalDepIds.Add(newTaskIdMap[prereqNewIdx]);
                }
                finalDepIds = finalDepIds.Distinct().ToList();

                if (finalDepIds.Count > 0)
                {
                    await taskRepo.UpdateWithHistoryAsync(
                        created,
                        finalDepIds,
                        changeActor,
                        changeReason ?? TaskSyncConstants.TaskCreatedFromDisk,
                        cancellationToken);

                    created.Dependencies = finalDepIds.Select(depId => new TaskDependency
                    {
                        TaskId = created.Id,
                        DependsOnTaskId = depId
                    }).ToList();
                    await depStore.SetTaskDependenciesAsync(workspace.Id, created.Id, finalDepIds, cancellationToken);
                }

                nt.Item.Frontmatter.Id = created.Id;
                nt.Item.Frontmatter.CreatedAt = created.CreatedAt;
                nt.Item.Frontmatter.Status = created.Status.ToString();
                nt.Item.Frontmatter.Kind = created.Kind == TaskKind.Epic ? TaskHierarchyValidator.EpicKindToken : null;
                nt.Item.Frontmatter.Parent = created.ParentTaskId;
                nt.Item.Frontmatter.Origin = FormatOrigin(created.Origin);
                nt.Item.Frontmatter.MergeMode = FormatMergeMode(created.MergeMode);
                nt.Item.Frontmatter.Difficulty = FormatDifficulty(created.Difficulty);
                nt.Item.Frontmatter.WaitingForHuman = created.IsWaitingForHuman;
                nt.Item.Frontmatter.CurrentStage = created.CurrentStageId;
                nt.Item.Frontmatter.ExternalSource = created.ExternalSource;
                nt.Item.Frontmatter.ExternalReferenceId = created.ExternalReferenceId;
                nt.Item.Frontmatter.PullRequestNumber = created.PullRequestNumber;
                nt.Item.Frontmatter.PullRequestUrl = created.PullRequestUrl;
                nt.Item.Frontmatter.DependsOn = new TaskDependencyReferenceList(finalDepIds);
                nt.Item.Frontmatter.AttachmentIds = entry.AttachmentIds.Count > 0 ? entry.AttachmentIds.ToList() : null;
                nt.Item.Frontmatter.Workflow = entry.WorkflowCode;

                var rewrittenMarkdown = GenerateMarkdownWithFrontmatter(created, finalDepIds, nt.Item.Frontmatter.AgentProfile, entry.AttachmentIds, entry.WorkflowCode).Markdown;
                var rewrittenHash = ComputeContentHash(rewrittenMarkdown);
                _suppressedHashes[rewrittenHash] = 1;

                var datePrefix = (created.CreatedAt != default ? created.CreatedAt : DateTime.UtcNow).ToString("yyyy-MM-dd");
                var slug = GenerateSlug(created.Title);
                var newFileName = $"{datePrefix}-{slug}{TaskSyncConstants.MarkdownExtension}";
                var newFilePath = Path.Combine(tasksDir, newFileName);

                int suffix = 2;
                while (tasksIndex.TryGetEntryByFileName(Path.GetFileName(newFilePath), out _) &&
                       !string.Equals(newFilePath, nt.Item.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    newFilePath = Path.Combine(tasksDir, $"{datePrefix}-{slug}-{suffix++}{TaskSyncConstants.MarkdownExtension}");
                }

                if (!string.Equals(newFilePath, nt.Item.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(nt.Item.FilePath))
                    {
                        File.Delete(nt.Item.FilePath);
                    }
                    tasksIndex.RemoveEntry(nt.Item.FilePath);
                }

                await File.WriteAllTextAsync(newFilePath, rewrittenMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
                tasksIndex.UpsertEntry(new DirectoryTaskEntry
                {
                    FilePath = newFilePath,
                    FileName = Path.GetFileName(newFilePath),
                    TaskId = created.Id,
                    Version = created.Version,
                    ContentHash = rewrittenHash,
                    Frontmatter = nt.Item.Frontmatter,
                    PreferredSlug = slug
                });

                if (hostTasksDir != null && hostTasksIndex != null)
                {
                    var oldHostFile = Path.Combine(hostTasksDir, Path.GetFileName(nt.Item.FilePath));
                    if (File.Exists(oldHostFile) && !string.Equals(oldHostFile, Path.Combine(hostTasksDir, Path.GetFileName(newFilePath)), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(oldHostFile);
                        hostTasksIndex.RemoveEntry(oldHostFile);
                    }

                    var newHostFile = Path.Combine(hostTasksDir, Path.GetFileName(newFilePath));
                    _suppressedHashes[rewrittenHash] = 1;
                    await File.WriteAllTextAsync(newHostFile, rewrittenMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
                    hostTasksIndex.UpsertEntry(new DirectoryTaskEntry
                    {
                        FilePath = newHostFile,
                        FileName = Path.GetFileName(newHostFile),
                        TaskId = created.Id,
                        Version = created.Version,
                        ContentHash = rewrittenHash,
                        Frontmatter = nt.Item.Frontmatter,
                        PreferredSlug = slug
                    });
                }

                refreshedTasks.Add(created);
                createdItems.Add(new TaskMarkdownSyncItem(created, newFilePath));
            }

            // 5. Stage updates for existing tasks so hierarchy invariants are validated against projected final state (order-independent!)
            var stagedExistingUpdates = new List<(
                int OriginalIndex,
                (string FilePath, string TaskContentHash, string Content, string Hash, TaskFrontmatter Frontmatter, string Body, string Description) Item,
                ForgeTask Task,
                ResolvedFrontmatterFields ResolvedFields,
                List<int>? FinalDepIds)>();

            for (var exIdx = 0; exIdx < existingFiles.Count; exIdx++)
            {
                var item = existingFiles[exIdx];
                var taskId = item.Frontmatter.Id!.Value;
                var task = dbTasks[taskId];

                // If the file has not changed on disk or is a stale sibling file, retain authoritative database state.
                if (untouchedOrStaleTaskIds.Contains(taskId))
                {
                    if (IsArchivedStatus(task.Status))
                    {
                        Directory.CreateDirectory(archiveDir);
                        var archivedDeps = task.Dependencies?.Select(d => d.DependsOnTaskId).ToList() ?? new List<int>();
                        var archivedTargetFile = ResolveTargetFilePathFromIndex(
                            archiveIndex,
                            task,
                            tasksIndex,
                            hostArchiveIndex,
                            hostTasksIndex);
                        CleanupOtherFilesForTaskId(archiveIndex, tasksIndex, task.Id, archivedTargetFile);

                        var archivedAttachmentIds = await ResolvePersistedAttachmentIdsForTaskAsync(task, cancellationToken);
                        var archivedWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, task, cancellationToken);
                        var authoritativeMarkdown = GenerateMarkdownWithFrontmatter(task, archivedDeps, item.Frontmatter.AgentProfile, archivedAttachmentIds, archivedWorkflowCode).Markdown;
                        var authHash = ComputeContentHash(authoritativeMarkdown);

                        bool archMatches = archiveIndex.TryGetEntryByPath(archivedTargetFile, out var exArch) &&
                            string.Equals(exArch.ContentHash, authHash, StringComparison.Ordinal);

                        if (!archMatches)
                        {
                            _suppressedHashes[authHash] = 1;
                            await File.WriteAllTextAsync(archivedTargetFile, authoritativeMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
                            archiveIndex.UpsertEntry(new DirectoryTaskEntry
                            {
                                FilePath = archivedTargetFile,
                                FileName = Path.GetFileName(archivedTargetFile),
                                TaskId = task.Id,
                                Version = task.Version,
                                ContentHash = authHash,
                                Frontmatter = item.Frontmatter,
                                PreferredSlug = GenerateSlug(task.Title)
                            });
                        }

                        if (hostTasksDir != null && hostArchiveDir != null && hostArchiveIndex != null && hostTasksIndex != null)
                        {
                            Directory.CreateDirectory(hostArchiveDir);
                            var hostArchivedFile = Path.Combine(hostArchiveDir, Path.GetFileName(archivedTargetFile));
                            CleanupOtherFilesForTaskId(hostArchiveIndex, hostTasksIndex, task.Id, hostArchivedFile);

                            bool hostArchMatches = hostArchiveIndex.TryGetEntryByPath(hostArchivedFile, out var exHostArch) &&
                                string.Equals(exHostArch.ContentHash, authHash, StringComparison.Ordinal);

                            if (!hostArchMatches)
                            {
                                _suppressedHashes[authHash] = 1;
                                await File.WriteAllTextAsync(hostArchivedFile, authoritativeMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
                                hostArchiveIndex.UpsertEntry(new DirectoryTaskEntry
                                {
                                    FilePath = hostArchivedFile,
                                    FileName = Path.GetFileName(hostArchivedFile),
                                    TaskId = task.Id,
                                    Version = task.Version,
                                    ContentHash = authHash,
                                    Frontmatter = item.Frontmatter,
                                    PreferredSlug = GenerateSlug(task.Title)
                                });
                            }
                        }
                    }

                    refreshedTasks.Add(task);
                    unchangedCount++;
                    continue;
                }

                string newTitle;
                string newDesc;
                int newPriority;
                Domain.MergeMode newMergeMode;
                TaskDifficulty newDifficulty;
                TaskKind newKind = task.Kind;
                int? newParentTaskId = task.ParentTaskId;
                int? newWorkflowId = task.WorkflowId;
                string newBaseBranch;
                List<int>? finalDepIds = null;

                if (resolvedExistingDeps.TryGetValue(taskId, out var resolved))
                {
                    finalDepIds = new List<int>(resolved.ExistingDepIds);
                    foreach (var newIdx in resolved.NewDepIndices)
                    {
                        finalDepIds.Add(newTaskIdMap[newIdx]);
                    }
                    finalDepIds = finalDepIds.Distinct().ToList();
                }

                int? ResolveExistingDiskParentId()
                {
                    if (item.Frontmatter.Parent == null || string.IsNullOrWhiteSpace(item.Frontmatter.Parent.ToString()))
                    {
                        return null;
                    }
                    var (pExistingId, pNewIdx) = ResolveBatchReference(
                        item.Frontmatter.Parent,
                        item.Frontmatter.Title ?? string.Empty,
                        item.FilePath,
                        relationLabel: "references parent");
                    return pExistingId ?? (pNewIdx.HasValue ? newTaskIdMap[pNewIdx.Value] : null);
                }

                bool hasBaseline = baselineSnapshot != null && baselineSnapshot.TryGetValue(taskId, out var baselineEntryForMerge) && baselineEntryForMerge != null;
                TaskBaselineEntry? baseline = hasBaseline ? baselineSnapshot![taskId] : null;

                if (baseline != null)
                {
                    // 3-way merge between Baseline, DB (authoritative maintainer fields), and Disk (agent modifications):
                    // 1. Title: disk modification takes effect only if disk altered it relative to baseline
                    bool diskTitleChanged = !string.IsNullOrWhiteSpace(item.Frontmatter.Title) &&
                        !string.Equals(item.Frontmatter.Title.Trim(), baseline.Frontmatter.Title?.Trim(), StringComparison.Ordinal);
                    newTitle = diskTitleChanged ? item.Frontmatter.Title!.Trim() : (task.Title ?? string.Empty);

                    // 2. Description: disk modification takes effect only if disk altered it relative to baseline
                    bool diskDescChanged = !string.IsNullOrWhiteSpace(item.Description) &&
                        !string.Equals(NormalizeLineEndings(item.Description)?.Trim(), NormalizeLineEndings(baseline.Description)?.Trim(), StringComparison.Ordinal);
                    newDesc = diskDescChanged ? item.Description : task.Description;

                    // 3. Priority: DB takes precedence if DB modified priority; otherwise disk modification takes effect if disk altered it relative to baseline
                    bool dbPriorityChanged = task.Priority != baseline.Frontmatter.Priority;
                    bool diskPriorityChanged = item.Frontmatter.Priority > 0 &&
                        item.Frontmatter.Priority != baseline.Frontmatter.Priority;
                    newPriority = dbPriorityChanged ? task.Priority : (diskPriorityChanged ? item.Frontmatter.Priority : task.Priority);

                    // 4. MergeMode: disk modification takes effect only if disk altered it relative to baseline
                    var diskMergeMode = ParseMergeMode(item.Frontmatter.MergeMode);
                    var baselineMergeMode = ParseMergeMode(baseline.Frontmatter.MergeMode) ?? Domain.MergeMode.ManualReviewRequired;
                    bool diskMergeModeChanged = diskMergeMode.HasValue && diskMergeMode != baselineMergeMode;
                    newMergeMode = diskMergeModeChanged && diskMergeMode.HasValue ? diskMergeMode.Value : task.MergeMode;

                    // 5. Difficulty: disk modification takes effect only if disk altered it relative to baseline
                    var diskDifficulty = ParseDifficulty(item.Frontmatter.Difficulty, item.FilePath, taskId);
                    var baselineDifficulty = ParseDifficulty(baseline.Frontmatter.Difficulty, item.FilePath, taskId) ?? TaskDifficulty.Standard;
                    bool diskDifficultyChanged = diskDifficulty.HasValue && diskDifficulty.Value != baselineDifficulty;
                    newDifficulty = diskDifficultyChanged ? diskDifficulty!.Value : task.Difficulty;

                    // 5a. Kind & Parent: disk modification takes effect only if disk altered it relative to baseline
                    var diskKind = ParseKindForSync(item.Frontmatter.Kind, item.FilePath, taskId) ?? TaskKind.Task;
                    var baselineKind = ParseKindForSync(baseline.Frontmatter.Kind, item.FilePath, taskId) ?? TaskKind.Task;
                    bool diskKindChanged = diskKind != baselineKind;
                    newKind = diskKindChanged ? diskKind : task.Kind;

                    var diskParentStr = item.Frontmatter.Parent?.ToString()?.Trim();
                    var baselineParentStr = baseline.Frontmatter.Parent?.ToString()?.Trim();
                    bool diskParentChanged = !string.Equals(diskParentStr, baselineParentStr, StringComparison.OrdinalIgnoreCase);
                    if (diskParentChanged)
                    {
                        newParentTaskId = ResolveExistingDiskParentId();
                    }

                    // 5b. Workflow: already pre-resolved and validated against projected Kind prior to Pass 1 writes
                    newWorkflowId = preValidatedExistingWorkflowIds[taskId];

                    // 6. BaseBranch: DB takes precedence if DB modified base branch; otherwise disk modification takes effect if disk altered it relative to baseline
                    var fallbackBaseBranch = task.BaseBranch ?? workspace.DefaultBaseBranch ?? WorkflowDefaults.DefaultBaseBranch;
                    bool dbBaseBranchChanged = !string.Equals(task.BaseBranch?.Trim(), baseline.Frontmatter.BaseBranch?.Trim(), StringComparison.Ordinal);
                    bool diskBaseBranchChanged = !string.IsNullOrWhiteSpace(item.Frontmatter.BaseBranch) &&
                        !string.Equals(item.Frontmatter.BaseBranch.Trim(), baseline.Frontmatter.BaseBranch?.Trim(), StringComparison.Ordinal);
                    newBaseBranch = dbBaseBranchChanged ? fallbackBaseBranch : (diskBaseBranchChanged ? item.Frontmatter.BaseBranch!.Trim() : fallbackBaseBranch);

                    // 7. Dependencies: if disk frontmatter did not alter dependencies relative to baseline, preserve DB dependencies
                    if (finalDepIds != null)
                    {
                        var baselineDepIds = baseline.Frontmatter.DependsOn?
                            .Select(r => r is int i ? i : (int.TryParse(r.ToString(), out var parsed) ? parsed : (int?)null))
                            .Where(id => id.HasValue)
                            .Select(id => id!.Value)
                            .OrderBy(x => x)
                            .ToList() ?? new List<int>();

                        bool diskDepsChanged = !finalDepIds.OrderBy(x => x).SequenceEqual(baselineDepIds);
                        if (!diskDepsChanged)
                        {
                            finalDepIds = null;
                        }
                    }
                }
                else
                {
                    if (currentTaskId.HasValue && taskId == currentTaskId.Value &&
                        item.Frontmatter.Version.HasValue && task.Version > item.Frontmatter.Version.Value)
                    {
                        // Maintainer updated DB while agent refined task on disk:
                        // Keep authoritative DB values for maintainer fields (MergeMode, Priority, Difficulty, BaseBranch, Kind, ParentTaskId),
                        // but take the agent's refined description and title from disk!
                        bool diskDescChanged = !string.IsNullOrWhiteSpace(item.Description) &&
                            !string.Equals(NormalizeLineEndings(item.Description)?.Trim(), NormalizeLineEndings(task.Description)?.Trim(), StringComparison.Ordinal);
                        newDesc = diskDescChanged ? item.Description : task.Description;

                        bool diskTitleChanged = !string.IsNullOrWhiteSpace(item.Frontmatter.Title) &&
                            !string.Equals(item.Frontmatter.Title.Trim(), task.Title?.Trim(), StringComparison.Ordinal);
                        newTitle = diskTitleChanged ? item.Frontmatter.Title!.Trim() : (task.Title ?? string.Empty);

                        newPriority = task.Priority;
                        newMergeMode = task.MergeMode;
                        newDifficulty = task.Difficulty;
                        newBaseBranch = task.BaseBranch ?? workspace.DefaultBaseBranch ?? WorkflowDefaults.DefaultBaseBranch;
                    }
                    else
                    {
                        newTitle = !string.IsNullOrWhiteSpace(item.Frontmatter.Title) ? item.Frontmatter.Title.Trim() : (task.Title ?? string.Empty);
                        newDesc = !string.IsNullOrWhiteSpace(item.Description) ? item.Description : task.Description;
                        newPriority = item.Frontmatter.Priority > 0 ? item.Frontmatter.Priority : task.Priority;
                        newMergeMode = ParseMergeMode(item.Frontmatter.MergeMode) ?? task.MergeMode;
                        newDifficulty = ParseDifficulty(item.Frontmatter.Difficulty, item.FilePath, taskId) ?? task.Difficulty;

                        var parsedDiskKind = ParseKindForSync(item.Frontmatter.Kind, item.FilePath, taskId);
                        if (parsedDiskKind.HasValue)
                        {
                            newKind = parsedDiskKind.Value;
                        }
                        if (item.Frontmatter.Parent != null)
                        {
                            newParentTaskId = ResolveExistingDiskParentId();
                        }

                        // Already pre-resolved and validated against projected Kind prior to Pass 1 writes
                        newWorkflowId = preValidatedExistingWorkflowIds[taskId];

                        newBaseBranch = !string.IsNullOrWhiteSpace(item.Frontmatter.BaseBranch) ? item.Frontmatter.BaseBranch.Trim() : task.BaseBranch;
                    }
                }

                var newOrigin = ParseOrigin(item.Frontmatter.Origin);
                var newExternalSource = !string.IsNullOrWhiteSpace(item.Frontmatter.ExternalSource) ? item.Frontmatter.ExternalSource.Trim() : task.ExternalSource;
                var newExternalRefId = !string.IsNullOrWhiteSpace(item.Frontmatter.ExternalReferenceId) ? item.Frontmatter.ExternalReferenceId.Trim() : task.ExternalReferenceId;
                var newPrNumber = item.Frontmatter.PullRequestNumber ?? task.PullRequestNumber;
                var newPrUrl = !string.IsNullOrWhiteSpace(item.Frontmatter.PullRequestUrl) ? item.Frontmatter.PullRequestUrl.Trim() : task.PullRequestUrl;

                var resolvedFields = new ResolvedFrontmatterFields(
                    newTitle,
                    newDesc,
                    newPriority,
                    newMergeMode,
                    newDifficulty,
                    newKind,
                    newParentTaskId,
                    newWorkflowId,
                    newBaseBranch,
                    newOrigin,
                    newExternalSource,
                    newExternalRefId,
                    newPrNumber,
                    newPrUrl);

                stagedExistingUpdates.Add((exIdx, item, task, resolvedFields, finalDepIds));
            }

            // Validate hierarchy invariants across the projected final state (order-independent across batch).
            var projectedKinds = dbTasks.ToDictionary(kv => kv.Key, kv => kv.Value.Kind);
            var projectedParents = dbTasks.ToDictionary(kv => kv.Key, kv => kv.Value.ParentTaskId);
            foreach (var staged in stagedExistingUpdates)
            {
                projectedKinds[staged.Task.Id] = staged.ResolvedFields.Kind;
                projectedParents[staged.Task.Id] = staged.ResolvedFields.ParentTaskId;
            }

            foreach (var staged in stagedExistingUpdates)
            {
                var task = staged.Task;
                var taskId = task.Id;
                var resolvedFields = staged.ResolvedFields;

                if (resolvedFields.Kind != task.Kind)
                {
                    var projectedChildCount = projectedParents.Values.Count(pid => pid == taskId);
                    try
                    {
                        TaskHierarchyValidator.ValidateKindTransition(
                            taskId,
                            task.Kind,
                            resolvedFields.Kind,
                            resolvedFields.ParentTaskId,
                            projectedChildCount);
                    }
                    catch (TaskHierarchyValidationException ex)
                    {
                        throw new TaskMarkdownSyncException(ex.Message, ex, staged.Item.FilePath, taskId);
                    }
                }

                if (resolvedFields.ParentTaskId != task.ParentTaskId || resolvedFields.Kind != task.Kind)
                {
                    ForgeTask? projectedParent = null;
                    if (resolvedFields.ParentTaskId.HasValue && dbTasks.TryGetValue(resolvedFields.ParentTaskId.Value, out var rawParent))
                    {
                        projectedParent = new ForgeTask
                        {
                            Id = rawParent.Id,
                            WorkspaceId = rawParent.WorkspaceId,
                            Kind = projectedKinds.TryGetValue(rawParent.Id, out var pk) ? pk : rawParent.Kind
                        };
                    }

                    ValidateParentForSync(taskId, workspace.Id, resolvedFields.Kind, resolvedFields.ParentTaskId, projectedParent, staged.Item.FilePath);
                }
            }

            // Apply DB updates in dependency-safe order:
            // 0 = promotions (Task -> Epic) & child detachments (clearing parent),
            // 1 = general updates & reparenting onto Epics,
            // 2 = demotions (Epic -> Task).
            int GetApplyOrder(ForgeTask t, in ResolvedFrontmatterFields rf)
            {
                if (t.Kind == TaskKind.Epic && rf.Kind == TaskKind.Task) return 2;
                if (t.Kind == TaskKind.Task && rf.Kind == TaskKind.Epic) return 0;
                if (t.ParentTaskId.HasValue && !rf.ParentTaskId.HasValue) return 0;
                return 1;
            }

            var orderedStagedUpdates = stagedExistingUpdates
                .OrderBy(s => GetApplyOrder(s.Task, in s.ResolvedFields))
                .ThenBy(s => s.OriginalIndex)
                .ToList();

            foreach (var staged in orderedStagedUpdates)
            {
                var item = staged.Item;
                var task = staged.Task;
                var taskId = task.Id;
                var resolvedFields = staged.ResolvedFields;
                var finalDepIds = staged.FinalDepIds;
                var newDesc = resolvedFields.Description;

                var currentDeps = task.Dependencies?.Select(d => d.DependsOnTaskId).OrderBy(x => x).ToList() ?? new List<int>();
                bool depsChanged = finalDepIds != null && !finalDepIds.OrderBy(x => x).SequenceEqual(currentDeps);

                IReadOnlyList<int>? baselineAttachmentIds = null;
                if (baselineSnapshot != null && baselineSnapshot.TryGetValue(taskId, out var baselineEntryForAtt) && baselineEntryForAtt != null)
                {
                    baselineAttachmentIds = baselineEntryForAtt.Frontmatter.AttachmentIds;
                }

                var attachmentUpdate = await ResolveExistingTaskAttachmentUpdateAsync(
                    scope.ServiceProvider,
                    taskRepo,
                    workspace.Id,
                    task,
                    item.Frontmatter.AttachmentIds,
                    baselineAttachmentIds,
                    newDesc,
                    cancellationToken);

                bool anyFieldChanged = HasScalarMetadataChanges(task, in resolvedFields) ||
                                       depsChanged ||
                                       attachmentUpdate.Changed;
                if (anyFieldChanged)
                {
                    ApplyResolvedMetadataChanges(task, in resolvedFields, item.Frontmatter.FeatureBranch);

                    await taskRepo.UpdateWithHistoryAsync(
                        task,
                        finalDepIds,
                        changeActor,
                        changeReason ?? TaskSyncConstants.DiskModificationsSync,
                        cancellationToken);

                    if (attachmentUpdate.Changed)
                    {
                        var attachmentRepo = ResolveAttachmentRepository(scope.ServiceProvider, taskRepo);
                        var appliedAttachmentIds = await AttachmentCitationParser.SetExistingTaskAttachmentLinksAsync(
                            attachmentRepo,
                            workspace.Id,
                            task.Id,
                            attachmentUpdate.TargetAttachmentIds,
                            _logger,
                            cancellationToken);
                        task.AttachmentLinks = appliedAttachmentIds
                            .Select(attId => new TaskAttachmentLink
                            {
                                TaskId = task.Id,
                                TaskAttachmentId = attId
                            })
                            .ToList();
                    }

                    if (finalDepIds != null)
                    {
                        task.Dependencies = finalDepIds.Select(depId => new TaskDependency
                        {
                            TaskId = task.Id,
                            DependsOnTaskId = depId
                        }).ToList();
                        await depStore.SetTaskDependenciesAsync(workspace.Id, task.Id, finalDepIds, cancellationToken);
                    }
                }

                // In-place normalization for existing files if fields changed (to update version and content_hash),
                // depends_on changed, agent tampered with status, or maintainer fields were reconciled
                bool statusTampered = !string.IsNullOrWhiteSpace(item.Frontmatter.Status) &&
                                      !string.Equals(item.Frontmatter.Status.Trim(), task.Status.ToString(), StringComparison.OrdinalIgnoreCase);

                var effectiveDiskMergeMode = ParseMergeMode(item.Frontmatter.MergeMode) ?? Domain.MergeMode.ManualReviewRequired;
                var effectiveDiskDifficulty = ParseDifficulty(item.Frontmatter.Difficulty, item.FilePath, taskId) ?? TaskDifficulty.Standard;
                var effectiveDiskPriority = item.Frontmatter.Priority > 0 ? item.Frontmatter.Priority : TaskSyncConstants.DefaultPriority;
                var effectiveDiskBaseBranch = !string.IsNullOrWhiteSpace(item.Frontmatter.BaseBranch) ? item.Frontmatter.BaseBranch.Trim() : (workspace.DefaultBaseBranch ?? WorkflowDefaults.DefaultBaseBranch);

                var currentDbDepIds = task.Dependencies?.Select(d => d.DependsOnTaskId).OrderBy(x => x).ToList() ?? new List<int>();
                var currentDiskDepIds = (finalDepIds ?? (resolvedExistingDeps.TryGetValue(taskId, out var resDeps)
                    ? resDeps.ExistingDepIds
                    : new List<int>())).OrderBy(x => x).ToList();
                bool depsDifferFromDisk = !currentDiskDepIds.SequenceEqual(currentDbDepIds);

                bool maintainerFieldsSynced = (baselineSnapshot != null || (currentTaskId.HasValue && taskId == currentTaskId.Value)) &&
                                              (task.MergeMode != effectiveDiskMergeMode ||
                                               task.Difficulty != effectiveDiskDifficulty ||
                                               task.Kind != (ParseKindForSync(item.Frontmatter.Kind, item.FilePath, taskId) ?? TaskKind.Task) ||
                                               !string.Equals(task.ParentTaskId?.ToString(), item.Frontmatter.Parent?.ToString()?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                               task.Priority != effectiveDiskPriority ||
                                               !string.Equals(task.BaseBranch, effectiveDiskBaseBranch, StringComparison.Ordinal) ||
                                               !string.Equals(task.Title?.Trim(), item.Frontmatter.Title?.Trim(), StringComparison.Ordinal) ||
                                               depsDifferFromDisk);

                var isArchived = IsArchivedStatus(task.Status);
                var effectiveTargetIndex = isArchived ? archiveIndex : tasksIndex;
                var oppositeTargetIndex = isArchived ? tasksIndex : archiveIndex;
                var effectiveHostIndex = hostTasksDir != null ? (isArchived ? hostArchiveIndex : hostTasksIndex) : null;
                var oppositeHostIndex = hostTasksDir != null ? (isArchived ? hostTasksIndex : hostArchiveIndex) : null;
                var targetWritePath = isArchived
                    ? Path.Combine(archiveDir, Path.GetFileName(item.FilePath))
                    : item.FilePath;

                bool parentWasNonNumeric = IsNonCanonicalParentReference(item.Frontmatter.Parent);

                if (anyFieldChanged || finalDepIds != null || statusTampered || maintainerFieldsSynced || parentWasNonNumeric || isArchived)
                {
                    Directory.CreateDirectory(effectiveTargetIndex.DirectoryPath);
                    var effectiveDeps = finalDepIds ?? task.Dependencies?.Select(d => d.DependsOnTaskId).ToList() ?? new List<int>();
                    item.Frontmatter.Kind = task.Kind == TaskKind.Epic ? TaskHierarchyValidator.EpicKindToken : null;
                    item.Frontmatter.Parent = task.ParentTaskId;
                    item.Frontmatter.AttachmentIds = attachmentUpdate.TargetAttachmentIds.Count > 0
                        ? attachmentUpdate.TargetAttachmentIds.ToList()
                        : null;
                    var normalizedWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, task, cancellationToken);
                    item.Frontmatter.Workflow = normalizedWorkflowCode;
                    var normalizedMarkdown = GenerateMarkdownWithFrontmatter(
                        task,
                        effectiveDeps,
                        item.Frontmatter.AgentProfile,
                        attachmentUpdate.TargetAttachmentIds,
                        normalizedWorkflowCode).Markdown;
                    var normHash = ComputeContentHash(normalizedMarkdown);
                    CleanupOtherFilesForTaskId(effectiveTargetIndex, oppositeTargetIndex, task.Id, targetWritePath);
                    _suppressedHashes[normHash] = 1;
                    await File.WriteAllTextAsync(targetWritePath, normalizedMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);

                    effectiveTargetIndex.UpsertEntry(new DirectoryTaskEntry
                    {
                        FilePath = targetWritePath,
                        FileName = Path.GetFileName(targetWritePath),
                        TaskId = task.Id,
                        Version = task.Version,
                        ContentHash = normHash,
                        Frontmatter = item.Frontmatter,
                        PreferredSlug = GenerateSlug(task.Title ?? string.Empty)
                    });

                    if (effectiveHostIndex != null && oppositeHostIndex != null)
                    {
                        Directory.CreateDirectory(effectiveHostIndex.DirectoryPath);
                        var hostFile = Path.Combine(effectiveHostIndex.DirectoryPath, Path.GetFileName(targetWritePath));
                        CleanupOtherFilesForTaskId(effectiveHostIndex, oppositeHostIndex, task.Id, hostFile);

                        bool hostMatches = effectiveHostIndex.TryGetEntryByPath(hostFile, out var existingHost) &&
                            string.Equals(existingHost.ContentHash, normHash, StringComparison.Ordinal);

                        if (!hostMatches)
                        {
                            _suppressedHashes[normHash] = 1;
                            await File.WriteAllTextAsync(hostFile, normalizedMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);

                            effectiveHostIndex.UpsertEntry(new DirectoryTaskEntry
                            {
                                FilePath = hostFile,
                                FileName = Path.GetFileName(hostFile),
                                TaskId = task.Id,
                                Version = task.Version,
                                ContentHash = normHash,
                                Frontmatter = item.Frontmatter,
                                PreferredSlug = GenerateSlug(task.Title ?? string.Empty)
                            });
                        }
                    }
                }
                else if (effectiveHostIndex != null && oppositeHostIndex != null)
                {
                    Directory.CreateDirectory(effectiveHostIndex.DirectoryPath);
                    var hostFile = Path.Combine(effectiveHostIndex.DirectoryPath, Path.GetFileName(targetWritePath));
                    CleanupOtherFilesForTaskId(effectiveHostIndex, oppositeHostIndex, task.Id, hostFile);

                    bool hostMatches = effectiveHostIndex.TryGetEntryByPath(hostFile, out var existingHost) &&
                        string.Equals(existingHost.ContentHash, item.Hash, StringComparison.Ordinal);

                    if (!hostMatches)
                    {
                        _suppressedHashes[item.Hash] = 1;
                        await File.WriteAllTextAsync(hostFile, item.Content.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);

                        effectiveHostIndex.UpsertEntry(new DirectoryTaskEntry
                        {
                            FilePath = hostFile,
                            FileName = Path.GetFileName(hostFile),
                            TaskId = task.Id,
                            Version = task.Version,
                            ContentHash = item.Hash,
                            Frontmatter = item.Frontmatter,
                            PreferredSlug = GenerateSlug(task.Title ?? string.Empty)
                        });
                    }
                }

                refreshedTasks.Add(task);
                if (anyFieldChanged)
                {
                    updatedItems.Add(new TaskMarkdownSyncItem(task, targetWritePath));
                }
                else
                {
                    unchangedCount++;
                }
            }

            return new TaskMarkdownSyncReport(createdItems, updatedItems, unchangedCount, refreshedTasks);
        }
        finally
        {
            scope.Dispose();
        }
    }

    private static bool HasCycleDfs(int node, Dictionary<int, List<int>> graph, Dictionary<int, int> visited, List<int> stack)
    {
        visited[node] = 1;
        stack.Add(node);

        if (graph.TryGetValue(node, out var neighbors))
        {
            foreach (var neighbor in neighbors)
            {
                if (!visited.TryGetValue(neighbor, out var state) || state == 0)
                {
                    if (HasCycleDfs(neighbor, graph, visited, stack))
                    {
                        return true;
                    }
                }
                else if (state == 1)
                {
                    stack.Add(neighbor);
                    return true;
                }
            }
        }

        visited[node] = 2;
        stack.RemoveAt(stack.Count - 1);
        return false;
    }

    public void SuppressContentHash(string content)
    {
        var hash = ComputeContentHash(content);
        _suppressedHashes[hash] = 1;
    }

    public Task ProcessFileChangedAsync(string filePath, int workspaceId, CancellationToken cancellationToken = default)
        => ProcessFileChangedAsync(filePath, workspaceId, expectedTaskId: null, cancellationToken: cancellationToken);

    public async Task ProcessFileChangedAsync(string filePath, int workspaceId, int? expectedTaskId, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) return;

        var wsLock = _workspaceSyncLocks.GetOrAdd(workspaceId, static _ => new SemaphoreSlim(1, 1));
        await wsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(filePath)) return;

            string content;
            try
            {
                content = await File.ReadAllTextAsync(filePath, cancellationToken);
            }
            catch (Exception ex)
            {
                throw new TaskMarkdownSyncException($"Failed to read task markdown file '{filePath}': {ex.Message}", ex, filePath);
            }

            await ProcessFileContentAsync(filePath, content, workspaceId, expectedTaskId, cancellationToken);
        }
        finally
        {
            wsLock.Release();
        }
    }

    public Task ProcessFileContentAsync(string filePath, string content, int workspaceId, CancellationToken cancellationToken = default)
        => ProcessFileContentAsync(filePath, content, workspaceId, expectedTaskId: null, cancellationToken: cancellationToken);

    private async Task<List<int>> ResolveDependencyReferencesAsync(
        ITaskRepository taskRepo,
        int workspaceId,
        IEnumerable<object> dependsOn,
        string taskTitle,
        string filePath,
        int? currentTaskId,
        CancellationToken cancellationToken)
    {
        var dbTasksList = await taskRepo.GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        var dbTasks = dbTasksList.ToDictionary(t => t.Id);

        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dbId, dbTask) in dbTasks)
        {
            if (IsNonSyncedStatus(dbTask.Status))
            {
                continue;
            }

            lookup[dbId.ToString()] = dbId;
            if (!string.IsNullOrWhiteSpace(dbTask.Title))
            {
                lookup[dbTask.Title.Trim()] = dbId;
                var slug = NormalizeDependencyKey(dbTask.Title);
                if (!string.IsNullOrEmpty(slug))
                {
                    lookup[slug] = dbId;
                }
            }
        }

        // If filePath is provided and in a directory, index existing files in the same directory and archive directory
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                var archiveSubDir = Path.Combine(dir, TaskSyncConstants.ArchiveSegment);
                var activeIndexTask = DirectoryTaskIndex.CreateAsync(dir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
                var archiveIndexTask = DirectoryTaskIndex.CreateAsync(archiveSubDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);

                await Task.WhenAll(activeIndexTask, archiveIndexTask);
                DirectoryTaskIndex[] indices = [await activeIndexTask, await archiveIndexTask];

                var normalizedCurrentFilePath = Path.GetFullPath(filePath).TrimEnd('/', '\\');
                foreach (var idx in indices)
                {
                    if (idx == null) continue;
                    foreach (var entry in idx.AllEntries)
                    {
                        if (string.Equals(entry.FilePath, normalizedCurrentFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (entry.TaskId.HasValue && entry.TaskId.Value > 0 &&
                            dbTasks.TryGetValue(entry.TaskId.Value, out var entryTask) &&
                            !IsNonSyncedStatus(entryTask.Status))
                        {
                            var id = entry.TaskId.Value;
                            var fileName = entry.FileName;
                            lookup.TryAdd(fileName, id);
                            lookup.TryAdd(Path.GetFileNameWithoutExtension(fileName), id);
                            var fileSlug = NormalizeDependencyKey(fileName);
                            if (!string.IsNullOrEmpty(fileSlug))
                            {
                                lookup.TryAdd(fileSlug, id);
                            }
                        }
                    }
                }
            }
        }

        var resolvedIds = new List<int>();
        foreach (var rawRef in dependsOn)
        {
            if (rawRef == null) continue;

            if (rawRef is int intId)
            {
                if (currentTaskId.HasValue && intId == currentTaskId.Value)
                {
                    throw new TaskMarkdownSyncException($"Task #{currentTaskId.Value} cannot depend on itself.", filePath, currentTaskId.Value);
                }
                if (dbTasks.TryGetValue(intId, out var targetTask))
                {
                    if (IsNonSyncedStatus(targetTask.Status))
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task '{taskTitle}' in '{filePath}' cannot depend on #{intId} because its status is {targetTask.Status}.",
                            filePath,
                            intId);
                    }
                    resolvedIds.Add(intId);
                    continue;
                }
                if (lookup.TryGetValue(intId.ToString(), out var mappedId))
                {
                    if (currentTaskId.HasValue && mappedId == currentTaskId.Value)
                    {
                        throw new TaskMarkdownSyncException($"Task #{currentTaskId.Value} cannot depend on itself.", filePath, currentTaskId.Value);
                    }
                    resolvedIds.Add(mappedId);
                    continue;
                }
                throw new TaskMarkdownSyncException(
                    $"Task '{taskTitle}' in '{filePath}' depends on #{intId}, which does not exist in workspace #{workspaceId}.",
                    filePath,
                    intId);
            }

            var str = rawRef.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(str)) continue;

            // Check self-dependency by title or filename
            if (!string.IsNullOrWhiteSpace(taskTitle) &&
                (string.Equals(str, taskTitle, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(NormalizeDependencyKey(str), NormalizeDependencyKey(taskTitle), StringComparison.OrdinalIgnoreCase)))
            {
                throw new TaskMarkdownSyncException(
                    currentTaskId.HasValue ? $"Task #{currentTaskId.Value} cannot depend on itself." : $"New task '{taskTitle}' in '{filePath}' cannot depend on itself.",
                    filePath,
                    currentTaskId);
            }
            if (!string.IsNullOrWhiteSpace(filePath) &&
                (string.Equals(str, Path.GetFileName(filePath), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(str, Path.GetFileNameWithoutExtension(filePath), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(NormalizeDependencyKey(str), NormalizeDependencyKey(Path.GetFileName(filePath)), StringComparison.OrdinalIgnoreCase)))
            {
                throw new TaskMarkdownSyncException(
                    currentTaskId.HasValue ? $"Task #{currentTaskId.Value} cannot depend on itself." : $"New task '{taskTitle}' in '{filePath}' cannot depend on itself.",
                    filePath,
                    currentTaskId);
            }

            if (int.TryParse(str, out var parsedId))
            {
                if (currentTaskId.HasValue && parsedId == currentTaskId.Value)
                {
                    throw new TaskMarkdownSyncException($"Task #{currentTaskId.Value} cannot depend on itself.", filePath, currentTaskId.Value);
                }
                if (dbTasks.TryGetValue(parsedId, out var parsedTarget))
                {
                    if (IsNonSyncedStatus(parsedTarget.Status))
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task '{taskTitle}' in '{filePath}' cannot depend on #{parsedId} because its status is {parsedTarget.Status}.",
                            filePath,
                            parsedId);
                    }
                    resolvedIds.Add(parsedId);
                    continue;
                }
                if (lookup.TryGetValue(str, out var mappedId))
                {
                    if (currentTaskId.HasValue && mappedId == currentTaskId.Value)
                    {
                        throw new TaskMarkdownSyncException($"Task #{currentTaskId.Value} cannot depend on itself.", filePath, currentTaskId.Value);
                    }
                    resolvedIds.Add(mappedId);
                    continue;
                }
                throw new TaskMarkdownSyncException(
                    $"Task '{taskTitle}' in '{filePath}' depends on #{parsedId}, which does not exist in workspace #{workspaceId}.",
                    filePath,
                    parsedId);
            }

            if (lookup.TryGetValue(str, out var matchedId) ||
                lookup.TryGetValue(NormalizeDependencyKey(str), out matchedId))
            {
                if (currentTaskId.HasValue && matchedId == currentTaskId.Value)
                {
                    throw new TaskMarkdownSyncException($"Task #{currentTaskId.Value} cannot depend on itself.", filePath, currentTaskId.Value);
                }
                resolvedIds.Add(matchedId);
                continue;
            }

            throw new TaskMarkdownSyncException(
                $"Task '{taskTitle}' in '{filePath}' depends on '{str}', which could not be resolved to any existing task in workspace #{workspaceId}.",
                filePath);
        }

        return resolvedIds.Distinct().ToList();
    }

    public async Task ProcessFileContentAsync(string filePath, string content, int workspaceId, int? expectedTaskId, CancellationToken cancellationToken = default)
    {
        var hash = ComputeContentHash(content);
        if (_suppressedHashes.TryRemove(hash, out _))
        {
            return;
        }

        var (frontmatter, body) = ParseMarkdown(content, filePath);
        var description = ExtractDescriptionFromBody(body);

        if (!string.IsNullOrWhiteSpace(frontmatter.ContentHash) &&
            string.Equals(frontmatter.ContentHash.Trim(), ComputeTaskContentHash(frontmatter, description), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var targetTaskId = frontmatter.Id.HasValue && frontmatter.Id.Value > 0
            ? frontmatter.Id.Value
            : (expectedTaskId.HasValue && expectedTaskId.Value > 0 ? expectedTaskId.Value : (int?)null);

        var (taskRepo, depEngine, depStore, scope) = ResolveDependencies();
        try
        {
            if (targetTaskId.HasValue)
            {
                var task = await taskRepo.GetByIdAsync(targetTaskId.Value, cancellationToken);
                if (task != null)
                {
                    if (IsNonSyncedStatus(task.Status))
                    {
                        return;
                    }

                    if (task.WorkspaceId != workspaceId)
                    {
                        throw new TaskMarkdownSyncException(
                            $"Task #{task.Id} belongs to workspace #{task.WorkspaceId}, not #{workspaceId}.",
                            filePath,
                            task.Id);
                    }

                    if (frontmatter.Version.HasValue && task.Version > frontmatter.Version.Value)
                    {
                        _logger.LogInformation(
                            DatabaseVersionNewerThanDiskLogTemplate,
                            task.Id, task.Version, frontmatter.Version.Value);
                        return;
                    }

                    // Enforce protected status
                    if (!string.IsNullOrWhiteSpace(frontmatter.Status) &&
                        !string.Equals(frontmatter.Status.Trim(), task.Status.ToString(), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new TaskMarkdownSyncException(
                            $"Modifying task status via markdown is forbidden. Task #{task.Id} status is '{task.Status}', but markdown specifies '{frontmatter.Status}'. Status transitions must go through workflow gates.",
                            filePath,
                            task.Id);
                    }

                    var newTitle = !string.IsNullOrWhiteSpace(frontmatter.Title) ? frontmatter.Title.Trim() : task.Title;
                    var newDesc = !string.IsNullOrWhiteSpace(description) ? description : task.Description;
                    var newPriority = frontmatter.Priority > 0 ? frontmatter.Priority : task.Priority;

                    List<int>? resolvedDeps = null;
                    if (frontmatter.DependsOn != null)
                    {
                        resolvedDeps = await ResolveDependencyReferencesAsync(
                            taskRepo,
                            workspaceId,
                            frontmatter.DependsOn,
                            newTitle,
                            filePath,
                            currentTaskId: task.Id,
                            cancellationToken);
                    }

                    if (depEngine != null && resolvedDeps != null)
                    {
                        var workspaceDeps = await taskRepo.GetWorkspaceDependenciesAsync(workspaceId, cancellationToken);
                        var candidatePairs = new List<(int TaskId, int DependsOnTaskId)>();
                        foreach (var (tId, dIds) in workspaceDeps)
                        {
                            if (tId == task.Id) continue;
                            foreach (var d in dIds)
                            {
                                candidatePairs.Add((tId, d));
                            }
                        }
                        foreach (var d in resolvedDeps)
                        {
                            candidatePairs.Add((task.Id, d));
                        }

                        if (depEngine.HasCycle(workspaceId, candidatePairs))
                        {
                            throw new TaskMarkdownSyncException(
                                $"Circular dependency detected when updating task #{task.Id}.",
                                filePath,
                                task.Id);
                        }
                    }

                    var effectiveMergeMode = ParseMergeMode(frontmatter.MergeMode);
                    var newMergeMode = effectiveMergeMode ?? task.MergeMode;
                    var newDifficulty = ParseDifficulty(frontmatter.Difficulty, filePath, task.Id) ?? task.Difficulty;
                    var parsedKind = ParseKindForSync(frontmatter.Kind, filePath, task.Id);
                    var updatedKind = parsedKind ?? task.Kind;
                    int? updatedParentTaskId = task.ParentTaskId;
                    bool parentReferenceProvided = frontmatter.Parent != null;
                    bool parentWasNonNumeric = IsNonCanonicalParentReference(frontmatter.Parent);
                    if (parentReferenceProvided)
                    {
                        updatedParentTaskId = await ResolveSingleParentReferenceAsync(
                            taskRepo,
                            workspaceId,
                            frontmatter.Parent,
                            newTitle,
                            filePath,
                            currentTaskId: task.Id,
                            cancellationToken);
                    }

                    if (updatedKind != task.Kind)
                    {
                        var wsTasksForChildCheck = await taskRepo.GetByWorkspaceIdAsync(workspaceId, cancellationToken) ?? Array.Empty<ForgeTask>();
                        var existingChildCount = wsTasksForChildCheck.Count(t => t.ParentTaskId == task.Id);
                        try
                        {
                            TaskHierarchyValidator.ValidateKindTransition(task.Id, task.Kind, updatedKind, updatedParentTaskId, existingChildCount);
                        }
                        catch (TaskHierarchyValidationException ex)
                        {
                            throw new TaskMarkdownSyncException(ex.Message, ex, filePath, task.Id);
                        }
                    }

                    if (updatedParentTaskId != task.ParentTaskId || updatedKind != task.Kind)
                    {
                        var parentEntity = updatedParentTaskId.HasValue
                            ? await taskRepo.GetByIdAsync(updatedParentTaskId.Value, cancellationToken)
                            : null;
                        ValidateParentForSync(task.Id, workspaceId, updatedKind, updatedParentTaskId, parentEntity, filePath);
                    }

                    // Single-file sync has no baseline snapshot: preserve task.WorkflowId when workflow is omitted from frontmatter.
                    int? newWorkflowId;
                    if (!string.IsNullOrWhiteSpace(frontmatter.Workflow))
                    {
                        newWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                            scope.ServiceProvider,
                            workspaceId,
                            updatedKind,
                            frontmatter.Workflow,
                            filePath,
                            task.Id,
                            requireEpicDefault: false,
                            cancellationToken);
                    }
                    else if (updatedKind != task.Kind && task.WorkflowId.HasValue)
                    {
                        await ValidateExistingWorkflowCompatibilityForSyncAsync(
                            scope.ServiceProvider,
                            updatedKind,
                            task.WorkflowId.Value,
                            filePath,
                            task.Id,
                            cancellationToken);
                        newWorkflowId = task.WorkflowId;
                    }
                    else if (updatedKind == TaskKind.Epic && !task.WorkflowId.HasValue)
                    {
                        newWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                            scope.ServiceProvider,
                            workspaceId,
                            updatedKind,
                            workflowCode: null,
                            filePath,
                            task.Id,
                            requireEpicDefault: true,
                            cancellationToken);
                    }
                    else
                    {
                        newWorkflowId = task.WorkflowId;
                    }
                    var newBaseBranch = !string.IsNullOrWhiteSpace(frontmatter.BaseBranch) ? frontmatter.BaseBranch.Trim() : task.BaseBranch;
                    var newOrigin = ParseOrigin(frontmatter.Origin);
                    var newExternalSource = !string.IsNullOrWhiteSpace(frontmatter.ExternalSource) ? frontmatter.ExternalSource.Trim() : task.ExternalSource;
                    var newExternalRefId = !string.IsNullOrWhiteSpace(frontmatter.ExternalReferenceId) ? frontmatter.ExternalReferenceId.Trim() : task.ExternalReferenceId;
                    var newPrNumber = frontmatter.PullRequestNumber ?? task.PullRequestNumber;
                    var newPrUrl = !string.IsNullOrWhiteSpace(frontmatter.PullRequestUrl) ? frontmatter.PullRequestUrl.Trim() : task.PullRequestUrl;

                    var resolvedFields = new ResolvedFrontmatterFields(
                        newTitle,
                        newDesc,
                        newPriority,
                        newMergeMode,
                        newDifficulty,
                        updatedKind,
                        updatedParentTaskId,
                        newWorkflowId,
                        newBaseBranch,
                        newOrigin,
                        newExternalSource,
                        newExternalRefId,
                        newPrNumber,
                        newPrUrl);

                    var currentDeps = task.Dependencies.Select(d => d.DependsOnTaskId).OrderBy(x => x).ToList();
                    bool depsChanged = resolvedDeps != null && !resolvedDeps.OrderBy(x => x).SequenceEqual(currentDeps);

                    var attachmentUpdate = await ResolveExistingTaskAttachmentUpdateAsync(
                        scope.ServiceProvider,
                        taskRepo,
                        workspaceId,
                        task,
                        frontmatter.AttachmentIds,
                        baselineAttachmentIds: null,
                        newDesc,
                        cancellationToken);

                    bool anyFieldChanged = HasScalarMetadataChanges(task, in resolvedFields) ||
                                           depsChanged ||
                                           attachmentUpdate.Changed;
                    if (anyFieldChanged)
                    {
                        ApplyResolvedMetadataChanges(task, in resolvedFields, frontmatter.FeatureBranch);

                        await taskRepo.UpdateWithHistoryAsync(
                            task,
                            resolvedDeps,
                            AuditActors.User,
                            TaskSyncConstants.DiskModificationsSync,
                            cancellationToken);

                        if (attachmentUpdate.Changed)
                        {
                            var attachmentRepo = ResolveAttachmentRepository(scope.ServiceProvider, taskRepo);
                            var appliedAttachmentIds = await AttachmentCitationParser.SetExistingTaskAttachmentLinksAsync(
                                attachmentRepo,
                                workspaceId,
                                task.Id,
                                attachmentUpdate.TargetAttachmentIds,
                                _logger,
                                cancellationToken);
                            task.AttachmentLinks = appliedAttachmentIds
                                .Select(attId => new TaskAttachmentLink
                                {
                                    TaskId = task.Id,
                                    TaskAttachmentId = attId
                                })
                                .ToList();
                        }

                        if (resolvedDeps != null)
                        {
                            task.Dependencies = resolvedDeps.Select(depId => new TaskDependency
                            {
                                TaskId = task.Id,
                                DependsOnTaskId = depId
                            }).ToList();
                            await depStore.SetTaskDependenciesAsync(workspaceId, task.Id, resolvedDeps, cancellationToken);
                        }
                    }

                    // In-place normalization for existing files if fields changed (to update version and content_hash) or depends_on/parent had references
                    if ((anyFieldChanged || resolvedDeps != null || parentWasNonNumeric) && File.Exists(filePath))
                    {
                        var effectiveDeps = resolvedDeps ?? task.Dependencies?.Select(d => d.DependsOnTaskId).ToList() ?? new List<int>();
                        frontmatter.Kind = task.Kind == TaskKind.Epic ? TaskHierarchyValidator.EpicKindToken : null;
                        frontmatter.Parent = task.ParentTaskId;
                        frontmatter.DependsOn = new TaskDependencyReferenceList(effectiveDeps);
                        frontmatter.AttachmentIds = attachmentUpdate.TargetAttachmentIds.Count > 0
                            ? attachmentUpdate.TargetAttachmentIds.ToList()
                            : null;
                        var normalizedWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, task, cancellationToken);
                        frontmatter.Workflow = normalizedWorkflowCode;
                        var normalizedMarkdown = GenerateMarkdownWithFrontmatter(
                            task,
                            effectiveDeps,
                            frontmatter.AgentProfile,
                            attachmentUpdate.TargetAttachmentIds,
                            normalizedWorkflowCode).Markdown;
                        var normHash = ComputeContentHash(normalizedMarkdown);
                        _suppressedHashes[normHash] = 1;
                        await File.WriteAllTextAsync(filePath, normalizedMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
                    }

                    return;
                }
            }

            // New task
            if (!string.IsNullOrWhiteSpace(frontmatter.Status) &&
                Enum.TryParse<TaskOverallStatus>(frontmatter.Status.Trim(), ignoreCase: true, out var parsedNewStatus) &&
                IsNonSyncedStatus(parsedNewStatus))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(frontmatter.Title))
            {
                throw new TaskMarkdownSyncException(
                    $"New task in '{filePath}' must specify a non-blank title in YAML frontmatter.",
                    filePath);
            }

            List<int>? newResolvedDeps = null;
            if (frontmatter.DependsOn != null)
            {
                newResolvedDeps = await ResolveDependencyReferencesAsync(
                    taskRepo,
                    workspaceId,
                    frontmatter.DependsOn,
                    frontmatter.Title,
                    filePath,
                    currentTaskId: null,
                    cancellationToken);
            }

            var mergeMode = ParseMergeMode(frontmatter.MergeMode) ?? Domain.MergeMode.ManualReviewRequired;
            var difficulty = ParseDifficulty(frontmatter.Difficulty, filePath) ?? TaskDifficulty.Standard;
            var newKind = ParseKindForSync(frontmatter.Kind, filePath, taskId: null) ?? TaskKind.Task;
            int? newParentTaskId = await ResolveSingleParentReferenceAsync(
                taskRepo,
                workspaceId,
                frontmatter.Parent,
                frontmatter.Title,
                filePath,
                currentTaskId: null,
                cancellationToken);
            if (newParentTaskId.HasValue || newKind == TaskKind.Epic)
            {
                var parentEntity = newParentTaskId.HasValue
                    ? await taskRepo.GetByIdAsync(newParentTaskId.Value, cancellationToken)
                    : null;
                ValidateParentForSync(taskId: null, workspaceId, newKind, newParentTaskId, parentEntity, filePath);
            }
            var resolvedNewWorkflowId = await ResolveAndValidateWorkflowIdForSyncAsync(
                scope.ServiceProvider,
                workspaceId,
                newKind,
                frontmatter.Workflow,
                filePath,
                taskId: null,
                requireEpicDefault: newKind == TaskKind.Epic,
                cancellationToken);

            string defaultBaseBranch = WorkflowDefaults.DefaultBaseBranch;
            if (string.IsNullOrWhiteSpace(frontmatter.BaseBranch))
            {
                var workspaceRepo = scope.ServiceProvider.GetService<IWorkspaceRepository>();
                if (workspaceRepo != null)
                {
                    var ws = await workspaceRepo.GetByIdAsync(workspaceId, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(ws?.DefaultBaseBranch))
                    {
                        defaultBaseBranch = ws.DefaultBaseBranch;
                    }
                }
            }

            var newTaskDescription = !string.IsNullOrWhiteSpace(description) ? description : body;
            var resolvedAttachmentIds = await ResolveMarkdownAttachmentsTolerantlyAsync(
                scope.ServiceProvider,
                workspaceId,
                frontmatter.AttachmentIds,
                newTaskDescription,
                cancellationToken);

            var newTask = new ForgeTask
            {
                WorkspaceId = workspaceId,
                Title = frontmatter.Title.Trim(),
                Description = newTaskDescription,
                Priority = frontmatter.Priority > 0 ? frontmatter.Priority : TaskSyncConstants.DefaultPriority,
                MergeMode = mergeMode,
                Difficulty = difficulty,
                Kind = newKind,
                ParentTaskId = newParentTaskId,
                WorkflowId = resolvedNewWorkflowId,
                IsWaitingForHuman = frontmatter.WaitingForHuman,
                BaseBranch = string.IsNullOrWhiteSpace(frontmatter.BaseBranch) ? defaultBaseBranch : frontmatter.BaseBranch.Trim(),
                ExternalSource = string.IsNullOrWhiteSpace(frontmatter.ExternalSource) ? null : frontmatter.ExternalSource.Trim(),
                ExternalReferenceId = string.IsNullOrWhiteSpace(frontmatter.ExternalReferenceId) ? null : frontmatter.ExternalReferenceId.Trim(),
                PullRequestNumber = frontmatter.PullRequestNumber,
                PullRequestUrl = string.IsNullOrWhiteSpace(frontmatter.PullRequestUrl) ? null : frontmatter.PullRequestUrl.Trim(),
                Status = TaskOverallStatus.Suggested,
                Origin = ParseOrigin(frontmatter.Origin),
                CurrentStageId = string.Empty,
                CreatedAt = frontmatter.CreatedAt ?? TryExtractDateFromPath(filePath) ?? DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Version = 1
            };

            var created = await taskRepo.CreateWithBaselineAsync(
                newTask,
                newResolvedDeps,
                AuditActors.User,
                TaskSyncConstants.TaskCreatedFromDisk,
                cancellationToken);

            await depStore.UpdateTaskStatusAsync(created.Id, created.Status, cancellationToken);
            await depStore.SetWaitingForHumanAsync(created.Id, created.IsWaitingForHuman, cancellationToken);
            if (newResolvedDeps != null)
            {
                await depStore.SetTaskDependenciesAsync(workspaceId, created.Id, newResolvedDeps, cancellationToken);
            }

            if (resolvedAttachmentIds.Count > 0)
            {
                var attachmentRepo = ResolveAttachmentRepository(scope.ServiceProvider, taskRepo);
                await AttachmentCitationParser.SetExistingTaskAttachmentLinksAsync(
                    attachmentRepo,
                    workspaceId,
                    created.Id,
                    resolvedAttachmentIds,
                    _logger,
                    cancellationToken);
            }

            frontmatter.Id = created.Id;
            frontmatter.CreatedAt = created.CreatedAt;
            frontmatter.Status = created.Status.ToString();
            frontmatter.Kind = created.Kind == TaskKind.Epic ? TaskHierarchyValidator.EpicKindToken : null;
            frontmatter.Parent = created.ParentTaskId;
            frontmatter.Origin = FormatOrigin(created.Origin);
            frontmatter.MergeMode = FormatMergeMode(created.MergeMode);
            frontmatter.Difficulty = FormatDifficulty(created.Difficulty);
            frontmatter.WaitingForHuman = created.IsWaitingForHuman;
            frontmatter.CurrentStage = created.CurrentStageId;
            frontmatter.ExternalSource = created.ExternalSource;
            frontmatter.ExternalReferenceId = created.ExternalReferenceId;
            frontmatter.PullRequestNumber = created.PullRequestNumber;
            frontmatter.PullRequestUrl = created.PullRequestUrl;
            frontmatter.DependsOn = newResolvedDeps != null ? new TaskDependencyReferenceList(newResolvedDeps) : null;
            frontmatter.AttachmentIds = resolvedAttachmentIds.Count > 0 ? resolvedAttachmentIds.ToList() : null;

            var createdWorkflowCode = await ResolveNonDefaultWorkflowCodeAsync(scope.ServiceProvider, created, cancellationToken);
            frontmatter.Workflow = createdWorkflowCode;
            var inPlaceMarkdown = GenerateMarkdownWithFrontmatter(created, newResolvedDeps, frontmatter.AgentProfile, resolvedAttachmentIds, createdWorkflowCode).Markdown;
            var inPlaceHash = ComputeContentHash(inPlaceMarkdown);
            _suppressedHashes[inPlaceHash] = 1;

            if (File.Exists(filePath))
            {
                await File.WriteAllTextAsync(filePath, inPlaceMarkdown.Replace("\r\n", "\n"), Utf8NoBom, cancellationToken);
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    public Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive = true, CancellationToken cancellationToken = default)
        => ArchiveOrCleanupTaskFileAsync(task, workspacePath, archive, cloneDirectory: null, cancellationToken);

    public async Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive, string? cloneDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (IsNonSyncedStatus(task.Status))
        {
            return;
        }

        var tasksDir = Path.Combine(workspacePath, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
        await ArchiveOrCleanupInDirectoryAsync(tasksDir, task.Id, archive, cancellationToken);

        var cloneTasksDir = !string.IsNullOrWhiteSpace(cloneDirectory)
            ? NormalizeCloneTasksDirectory(cloneDirectory)
            : await ResolveCloneTasksDirectoryAsync(task.WorkspaceId, task.Workspace, workspacePath, cancellationToken);

        if (!string.IsNullOrWhiteSpace(cloneTasksDir))
        {
            try
            {
                var normClone = Path.GetFullPath(cloneTasksDir).TrimEnd('/', '\\');
                var normTasks = Path.GetFullPath(tasksDir).TrimEnd('/', '\\');
                if (!string.Equals(normClone, normTasks, StringComparison.OrdinalIgnoreCase))
                {
                    await ArchiveOrCleanupInDirectoryAsync(cloneTasksDir, task.Id, archive, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Best-effort cleanup in clone tasks directory '{CloneTasksDir}' failed for task #{TaskId}", cloneTasksDir, task.Id);
            }
        }
    }

    private async Task ArchiveOrCleanupInDirectoryAsync(string tasksDir, int taskId, bool archive, CancellationToken cancellationToken)
    {
        if (taskId <= 0) return;

        var archiveDir = Path.Combine(tasksDir, TaskSyncConstants.ArchiveSegment);

        var tasksIndexTask = DirectoryTaskIndex.CreateAsync(tasksDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);
        var archiveIndexTask = DirectoryTaskIndex.CreateAsync(archiveDir, ParseMarkdown, ComputeContentHash, _logger, isRemoteOrParallel: false, failFast: false, cancellationToken);

        await Task.WhenAll(tasksIndexTask, archiveIndexTask);
        var tasksIndex = await tasksIndexTask;
        var archiveIndex = await archiveIndexTask;

        if (tasksIndex != null)
        {
            var matchingEntries = tasksIndex.GetFilesByTaskId(taskId).ToList();
            foreach (var entry in matchingEntries)
            {
                try
                {
                    if (archive)
                    {
                        Directory.CreateDirectory(archiveDir);
                        var target = Path.Combine(archiveDir, entry.FileName);
                        if (File.Exists(target)) File.Delete(target);
                        if (File.Exists(entry.FilePath)) File.Move(entry.FilePath, target);
                        tasksIndex.RemoveEntry(entry.FilePath);

                        archiveIndex ??= new DirectoryTaskIndex(archiveDir);
                        archiveIndex.UpsertEntry(new DirectoryTaskEntry
                        {
                            FilePath = target,
                            FileName = entry.FileName,
                            TaskId = taskId,
                            Version = entry.Version,
                            ContentHash = entry.ContentHash,
                            Frontmatter = entry.Frontmatter,
                            PreferredSlug = entry.PreferredSlug
                        });
                        CleanupOtherFilesForTaskId(archiveIndex, oppositeIndex: null, taskId, target);
                    }
                    else
                    {
                        if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                        tasksIndex.RemoveEntry(entry.FilePath);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Ignored unreadable or locked candidate file '{FilePath}' during archive/cleanup for task #{TaskId}", entry.FilePath, taskId);
                }
            }
        }

        if (!archive && archiveIndex != null)
        {
            var archivedEntries = archiveIndex.GetFilesByTaskId(taskId).ToList();
            foreach (var entry in archivedEntries)
            {
                try
                {
                    if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                    archiveIndex.RemoveEntry(entry.FilePath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Ignored unreadable or locked archived file '{FilePath}' during cleanup for task #{TaskId}", entry.FilePath, taskId);
                }
            }
        }
    }

    public void StartWatching(int workspaceId, string workspacePath)
    {
        if (_disposed)
        {
            return;
        }

        if (_ownershipStore.IsStandby)
        {
            _logger.LogInformation("Skipping StartWatching for workspace #{WorkspaceId}: instance is in Standby mode.", workspaceId);
            return;
        }

        var tasksDir = Path.Combine(workspacePath, TaskSyncConstants.DocsSegment, TaskSyncConstants.TasksSegment);
        Directory.CreateDirectory(tasksDir);

        if (_watchers.ContainsKey(workspaceId)) return;

        var watcher = new FileSystemWatcher(tasksDir, TaskSyncConstants.MarkdownPattern)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = WatcherInternalBufferSizeBytes
        };

        watcher.Changed += (_, e) => OnFileEvent(e.FullPath, workspaceId);
        watcher.Created += (_, e) => OnFileEvent(e.FullPath, workspaceId);
        watcher.Renamed += (_, e) =>
        {
            if (e.FullPath.EndsWith(MarkdownFileExtension, StringComparison.OrdinalIgnoreCase))
            {
                OnFileEvent(e.FullPath, workspaceId);
            }
        };
        watcher.Error += (_, e) => HandleWatcherError(workspaceId, workspacePath, tasksDir, watcher, e.GetException());

        if (!_watchers.TryAdd(workspaceId, watcher))
        {
            watcher.Dispose();
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watchers.TryRemove(new KeyValuePair<int, FileSystemWatcher>(workspaceId, watcher));
            watcher.Dispose();
            throw;
        }
    }

    internal bool TryGetWatcher(int workspaceId, out FileSystemWatcher? watcher) =>
        _watchers.TryGetValue(workspaceId, out watcher);

    internal void HandleWatcherError(
        int workspaceId,
        string workspacePath,
        string tasksDir,
        FileSystemWatcher brokenWatcher,
        Exception? exception)
    {
        _logger.LogWarning(
            exception,
            "FileSystemWatcher error in '{TasksDir}' for workspace #{WorkspaceId}; attempting watcher recovery.",
            tasksDir,
            workspaceId);

        if (!_watchers.TryRemove(new KeyValuePair<int, FileSystemWatcher>(workspaceId, brokenWatcher)))
        {
            return;
        }

        try
        {
            brokenWatcher.EnableRaisingEvents = false;
            brokenWatcher.Dispose();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Error disposing failed FileSystemWatcher for workspace #{WorkspaceId}", workspaceId);
        }

        if (_disposed || _ownershipStore.IsStandby || !Directory.Exists(tasksDir))
        {
            return;
        }

        try
        {
            StartWatching(workspaceId, workspacePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to restart FileSystemWatcher for workspace #{WorkspaceId} after error.", workspaceId);
        }
    }

    public void StopWatching(int workspaceId)
    {
        if (_watchers.TryRemove(workspaceId, out var watcher))
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }

    public void StopAllWatching()
    {
        foreach (var workspaceId in _watchers.Keys.ToList())
        {
            StopWatching(workspaceId);
        }

        foreach (var kvp in _debounceTokens.ToArray())
        {
            if (_debounceTokens.TryRemove(kvp))
            {
                try
                {
                    kvp.Value.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed by RunDebouncedFileEventAsync finally block
                }
            }
        }
    }

    internal int CancelPendingDebounceForWorkspace(int workspaceId)
    {
        var cancelledCount = 0;
        foreach (var kvp in _debounceTokens.ToArray())
        {
            if (kvp.Value.WorkspaceId != workspaceId)
            {
                continue;
            }

            if (_debounceTokens.TryRemove(kvp))
            {
                cancelledCount++;
                try
                {
                    kvp.Value.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed by RunDebouncedFileEventAsync finally block
                }
            }
        }

        return cancelledCount;
    }

    internal int GetPendingDebounceCount(int workspaceId) =>
        _debounceTokens.Count(kvp => kvp.Value.WorkspaceId == workspaceId);

    private void OnFileEvent(string fullPath, int workspaceId)
    {
        if (_ownershipStore.IsStandby)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? previousCts = null;
        _debounceTokens.AddOrUpdate(
            fullPath,
            (workspaceId, cts),
            (_, existing) =>
            {
                previousCts = existing.Cts;
                return (workspaceId, cts);
            });

        if (previousCts != null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Previous CTS already completed and disposed itself
            }
        }

        _ = RunDebouncedFileEventAsync(fullPath, workspaceId, cts);
    }

    private async Task RunDebouncedFileEventAsync(string fullPath, int workspaceId, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_debounceWindow, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || _ownershipStore.IsStandby)
            {
                return;
            }

            _debounceTokens.TryRemove(new KeyValuePair<string, (int WorkspaceId, CancellationTokenSource Cts)>(fullPath, (workspaceId, cts)));
            await ProcessFileChangedAsync(fullPath, workspaceId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer file event or watcher shutdown
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ignored transient I/O conflict during watcher dispatch for '{FilePath}'", fullPath);
        }
        finally
        {
            _debounceTokens.TryRemove(new KeyValuePair<string, (int WorkspaceId, CancellationTokenSource Cts)>(fullPath, (workspaceId, cts)));
            cts.Dispose();
        }
    }

    public static string ExtractDescriptionFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        var rawLines = NormalizeLineEndings(body)!.Split('\n');
        int requirementsIndex = FindRequirementsHeadingIndex(rawLines);

        int startIndex;
        if (requirementsIndex >= 0)
        {
            startIndex = requirementsIndex + 1;
        }
        else
        {
            int firstNonBlank = 0;
            while (firstNonBlank < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[firstNonBlank]))
            {
                firstNonBlank++;
            }

            startIndex = firstNonBlank < rawLines.Length && IsLevel1Heading(rawLines[firstNonBlank])
                ? firstNonBlank + 1
                : 0;
        }

        return StripHumanClarifications(rawLines, startIndex);
    }

    private static int FindRequirementsHeadingIndex(string[] lines)
    {
        int fenceCloseIndex = -1;
        bool inClarifications = false;
        int clarificationsEndMarkerIndex = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            if (TryConsumeClarificationsLine(
                    lines,
                    i,
                    ref fenceCloseIndex,
                    ref inClarifications,
                    ref clarificationsEndMarkerIndex,
                    out bool inFence,
                    out _))
            {
                continue;
            }

            if (!inFence && IsRequirementsHeading(lines[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindMatchingEndMarkerIndex(string[] lines, int blockStartIndex, bool enteredViaStartMarker)
    {
        int fenceCloseIndex = -1;
        if (enteredViaStartMarker)
        {
            for (int j = blockStartIndex + 1; j < lines.Length; j++)
            {
                if (IsInsideClosedFence(lines, j, ref fenceCloseIndex))
                {
                    continue;
                }

                if (IsHumanClarificationsEndMarker(lines[j]))
                {
                    return j;
                }

                if (IsHumanClarificationsStartMarker(lines[j]))
                {
                    break;
                }
            }

            // Fallback when an unclosed code fence inside the marked Q&A block masked its end marker.
            for (int j = blockStartIndex + 1; j < lines.Length; j++)
            {
                if (IsHumanClarificationsEndMarker(lines[j]))
                {
                    return j;
                }

                if (IsHumanClarificationsStartMarker(lines[j]))
                {
                    return -1;
                }
            }

            return -1;
        }

        for (int j = blockStartIndex + 1; j < lines.Length; j++)
        {
            if (IsInsideClosedFence(lines, j, ref fenceCloseIndex))
            {
                continue;
            }

            if (IsHumanClarificationsEndMarker(lines[j]))
            {
                return j;
            }

            if (IsHumanClarificationsStartMarker(lines[j]) ||
                (IsLevel1Or2Heading(lines[j]) && !IsHumanClarificationsHeading(lines[j])))
            {
                return -1;
            }
        }

        return -1;
    }

    private static string StripHumanClarifications(string[] lines, int startIndex)
    {
        var descLines = new List<string>(Math.Max(0, lines.Length - startIndex));
        int fenceCloseIndex = -1;
        bool inClarifications = false;
        int clarificationsEndMarkerIndex = -1;
        bool pendingSectionSeparator = false;

        for (int i = startIndex; i < lines.Length; i++)
        {
            if (TryConsumeClarificationsLine(
                    lines,
                    i,
                    ref fenceCloseIndex,
                    ref inClarifications,
                    ref clarificationsEndMarkerIndex,
                    out _,
                    out bool exitedClarifications))
            {
                if (exitedClarifications)
                {
                    pendingSectionSeparator = true;
                }
                continue;
            }

            if (exitedClarifications)
            {
                pendingSectionSeparator = true;
            }

            AppendDescriptionLine(descLines, lines[i], ref pendingSectionSeparator);
        }

        return string.Join("\n", descLines).Trim();
    }

    private static bool TryConsumeClarificationsLine(
        string[] lines,
        int index,
        ref int fenceCloseIndex,
        ref bool inClarifications,
        ref int clarificationsEndMarkerIndex,
        out bool inFence,
        out bool exitedClarifications)
    {
        inFence = false;
        exitedClarifications = false;
        var line = lines[index];

        if (inClarifications)
        {
            if (clarificationsEndMarkerIndex >= 0)
            {
                if (index == clarificationsEndMarkerIndex)
                {
                    inClarifications = false;
                    clarificationsEndMarkerIndex = -1;
                    exitedClarifications = true;
                }
                return true;
            }

            if (IsInsideClosedFence(lines, index, ref fenceCloseIndex))
            {
                return true;
            }

            if (IsHumanClarificationsEndMarker(line))
            {
                inClarifications = false;
                exitedClarifications = true;
                return true;
            }

            if (IsLevel1Or2Heading(line) && !IsHumanClarificationsHeading(line))
            {
                inClarifications = false;
                exitedClarifications = true;
                return false;
            }

            return true;
        }

        if (IsInsideClosedFence(lines, index, ref fenceCloseIndex))
        {
            inFence = true;
            return false;
        }

        bool isStartMarker = IsHumanClarificationsStartMarker(line);
        if (isStartMarker || IsHumanClarificationsHeading(line))
        {
            inClarifications = true;
            clarificationsEndMarkerIndex = FindMatchingEndMarkerIndex(lines, index, enteredViaStartMarker: isStartMarker);
            return true;
        }

        return IsHumanClarificationsEndMarker(line);
    }

    private static bool IsInsideClosedFence(string[] lines, int index, ref int fenceCloseIndex)
    {
        if (fenceCloseIndex >= 0)
        {
            if (index == fenceCloseIndex)
            {
                fenceCloseIndex = -1;
            }
            return true;
        }

        if (TryParseFenceOpening(lines[index], out var openChar, out var openLen) &&
            TryFindClosingFenceIndex(lines, index, openChar, openLen, out var closeIdx))
        {
            fenceCloseIndex = closeIdx;
            return true;
        }

        return false;
    }

    private static void AppendDescriptionLine(List<string> descLines, string line, ref bool pendingSectionSeparator)
    {
        if (pendingSectionSeparator)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            while (descLines.Count > 0 && string.IsNullOrWhiteSpace(descLines[^1]))
            {
                descLines.RemoveAt(descLines.Count - 1);
            }

            if (descLines.Count > 0)
            {
                descLines.Add(string.Empty);
            }

            pendingSectionSeparator = false;
        }

        descLines.Add(line);
    }

    private static bool TryParseFenceOpening(string line, out char fenceChar, out int fenceLength)
    {
        fenceChar = '\0';
        fenceLength = 0;
        int idx = SkipUpToThreeLeadingSpaces(line);
        if (idx < 0 || idx >= line.Length)
        {
            return false;
        }

        char ch = line[idx];
        if (ch != '`' && ch != '~')
        {
            return false;
        }

        int count = 0;
        while (idx + count < line.Length && line[idx + count] == ch)
        {
            count++;
        }

        if (count < MinCodeFenceLength)
        {
            return false;
        }

        if (ch == '`' && line.AsSpan(idx + count).IndexOf('`') >= 0)
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = count;
        return true;
    }

    private static bool TryFindClosingFenceIndex(string[] lines, int openIndex, char fenceChar, int fenceLength, out int closeIndex)
    {
        for (int j = openIndex + 1; j < lines.Length; j++)
        {
            if (IsFenceClosing(lines[j], fenceChar, fenceLength))
            {
                closeIndex = j;
                return true;
            }
        }

        closeIndex = -1;
        return false;
    }

    private static bool IsFenceClosing(string line, char fenceChar, int minFenceLength)
    {
        int idx = SkipUpToThreeLeadingSpaces(line);
        if (idx < 0 || idx >= line.Length || line[idx] != fenceChar)
        {
            return false;
        }

        int count = 0;
        while (idx + count < line.Length && line[idx + count] == fenceChar)
        {
            count++;
        }

        if (count < minFenceLength)
        {
            return false;
        }

        return line.AsSpan(idx + count).IsWhiteSpace();
    }

    private static int SkipUpToThreeLeadingSpaces(string line)
    {
        int spaces = 0;
        while (spaces < line.Length && line[spaces] == ' ')
        {
            spaces++;
            if (spaces > MaxCommonMarkIndentSpaces)
            {
                return -1;
            }
        }
        return spaces;
    }

    private static bool IsHumanClarificationsStartMarker(string line) =>
        line.Trim().Equals(TaskSyncConstants.HumanClarificationsStartMarker, StringComparison.OrdinalIgnoreCase);

    private static bool IsHumanClarificationsEndMarker(string line) =>
        line.Trim().Equals(TaskSyncConstants.HumanClarificationsEndMarker, StringComparison.OrdinalIgnoreCase);

    private static bool IsRequirementsHeading(string line)
    {
        int idx = SkipUpToThreeLeadingSpaces(line);
        return idx >= 0 && line.AsSpan(idx).StartsWith(TaskSyncConstants.RequirementsSectionHeading, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHumanClarificationsHeading(string line)
    {
        int idx = SkipUpToThreeLeadingSpaces(line);
        return idx >= 0 && line.AsSpan(idx).StartsWith(TaskSyncConstants.HumanClarificationsHeadingPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLevel1Heading(string line)
    {
        int idx = SkipUpToThreeLeadingSpaces(line);
        if (idx < 0)
        {
            return false;
        }

        var span = line.AsSpan(idx);
        return span.StartsWith("# ", StringComparison.Ordinal) || span.StartsWith("#\t", StringComparison.Ordinal);
    }

    private static bool IsLevel1Or2Heading(string line)
    {
        int idx = SkipUpToThreeLeadingSpaces(line);
        if (idx < 0)
        {
            return false;
        }

        var span = line.AsSpan(idx);
        return span.StartsWith("# ", StringComparison.Ordinal) ||
               span.StartsWith("#\t", StringComparison.Ordinal) ||
               span.StartsWith("## ", StringComparison.Ordinal) ||
               span.StartsWith("##\t", StringComparison.Ordinal);
    }


    private static bool HasTitleConflict(ForgeTask dbTask, TaskBaselineEntry baseline, TaskFrontmatter diskFrontmatter)
    {
        var baselineTitle = baseline.Frontmatter.Title?.Trim() ?? string.Empty;
        var dbTitle = dbTask.Title?.Trim() ?? string.Empty;
        var diskTitle = !string.IsNullOrWhiteSpace(diskFrontmatter.Title) ? diskFrontmatter.Title.Trim() : null;

        bool dbTitleChanged = !string.Equals(dbTitle, baselineTitle, StringComparison.Ordinal);
        bool diskTitleChanged = diskTitle != null && !string.Equals(diskTitle, baselineTitle, StringComparison.Ordinal);

        return dbTitleChanged && diskTitleChanged && !string.Equals(dbTitle, diskTitle, StringComparison.Ordinal);
    }

    private static bool HasDescriptionConflict(ForgeTask dbTask, TaskBaselineEntry baseline, string? diskDescription)
    {
        var baselineDesc = NormalizeLineEndings(baseline.Description)?.Trim() ?? string.Empty;
        var dbDesc = NormalizeLineEndings(dbTask.Description)?.Trim() ?? string.Empty;
        var diskDesc = !string.IsNullOrWhiteSpace(diskDescription) ? NormalizeLineEndings(diskDescription)?.Trim() : null;

        bool dbDescChanged = !string.Equals(dbDesc, baselineDesc, StringComparison.Ordinal);
        bool diskDescChanged = diskDesc != null && !string.Equals(diskDesc, baselineDesc, StringComparison.Ordinal);

        return dbDescChanged && diskDescChanged && !string.Equals(dbDesc, diskDesc, StringComparison.Ordinal);
    }

    private static string? NormalizeLineEndings(string? text)
    {
        return text?.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static string FormatMergeMode(Domain.MergeMode mergeMode) => mergeMode switch
    {
        Domain.MergeMode.Automatic => "automatic",
        Domain.MergeMode.ExternalPullRequest => "external_pull_request",
        _ => "manual_review_required"
    };

    public static Domain.MergeMode? ParseMergeMode(string? mergeModeStr)
    {
        if (string.IsNullOrWhiteSpace(mergeModeStr)) return null;
        return mergeModeStr.Trim().ToLowerInvariant() switch
        {
            "automatic" => Domain.MergeMode.Automatic,
            "external_pull_request" or "externalpullrequest" => Domain.MergeMode.ExternalPullRequest,
            "manual_review_required" or "manualreviewrequired" => Domain.MergeMode.ManualReviewRequired,
            _ => Domain.MergeMode.ManualReviewRequired
        };
    }

    public static string FormatDifficulty(TaskDifficulty difficulty) => difficulty switch
    {
        TaskDifficulty.Difficult => "difficult",
        TaskDifficulty.Expert => "expert",
        _ => "standard"
    };

    public static TaskDifficulty? ParseDifficulty(string? difficultyStr, string? filePath = null, int? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(difficultyStr))
        {
            return null;
        }

        return difficultyStr.Trim().ToLowerInvariant() switch
        {
            "standard" => TaskDifficulty.Standard,
            "difficult" => TaskDifficulty.Difficult,
            "expert" => TaskDifficulty.Expert,
            _ => throw new TaskMarkdownSyncException(
                $"Invalid task difficulty '{difficultyStr}' in '{filePath ?? "task markdown"}'. Expected one of: standard, difficult, expert.",
                filePath,
                taskId)
        };
    }

    public static TaskDifficulty ParseDifficultyOrDefault(
        string? difficultyStr,
        TaskDifficulty defaultValue = TaskDifficulty.Standard)
    {
        if (string.IsNullOrWhiteSpace(difficultyStr))
        {
            return defaultValue;
        }

        var normalized = difficultyStr.Trim();
        return !int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
               Enum.TryParse<TaskDifficulty>(normalized, ignoreCase: true, out var parsed) &&
               Enum.IsDefined(parsed)
            ? parsed
            : defaultValue;
    }

    private async Task<IReadOnlyList<int>> ResolvePersistedAttachmentIdsForTaskAsync(
        ForgeTask task,
        CancellationToken cancellationToken)
    {
        if (task.Id <= 0)
        {
            return ExtractTaskNavigationAttachmentIds(task);
        }

        using var scope = _scopeFactory.CreateScope();
        var attachmentRepo = scope.ServiceProvider.GetService<ITaskAttachmentRepository>();
        return await ResolvePersistedAttachmentIdsForTaskAsync(task, attachmentRepo, cancellationToken);
    }

    private static async Task<IReadOnlyList<int>> ResolvePersistedAttachmentIdsForTaskAsync(
        ForgeTask task,
        ITaskAttachmentRepository? attachmentRepo,
        CancellationToken cancellationToken)
    {
        if (task.Id > 0 && attachmentRepo != null)
        {
            var repoAttachments = await attachmentRepo.GetByTaskIdAsync(task.Id, cancellationToken);
            if (repoAttachments.Count > 0 || task.AttachmentLinks == null || task.AttachmentLinks.Count == 0)
            {
                return repoAttachments
                    .Select(a => a.Id)
                    .Where(id => id > 0)
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();
            }
        }

        return ExtractTaskNavigationAttachmentIds(task);
    }

    private static IReadOnlyList<int> ExtractTaskNavigationAttachmentIds(ForgeTask task) =>
        task.AttachmentLinks?
            .Select(l => l.TaskAttachmentId)
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .ToList() ?? [];

    private static ITaskAttachmentRepository ResolveAttachmentRepository(
        IServiceProvider serviceProvider,
        ITaskRepository taskRepository) =>
        serviceProvider.GetService<ITaskAttachmentRepository>()
        ?? new InMemoryTaskAttachmentRepository(taskRepository);

    private async Task<IReadOnlyList<int>> ResolveMarkdownAttachmentsTolerantlyAsync(
        IServiceProvider serviceProvider,
        int workspaceId,
        IReadOnlyList<int>? explicitIds,
        string? description,
        CancellationToken cancellationToken)
    {
        var unionIds = AttachmentCitationParser.UnionAttachmentIds(explicitIds, description);
        if (unionIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var taskRepo = serviceProvider.GetRequiredService<ITaskRepository>();
        var attachmentRepo = ResolveAttachmentRepository(serviceProvider, taskRepo);
        return await AttachmentCitationParser.ResolveExistingWorkspaceIdsAsync(
            attachmentRepo,
            workspaceId,
            explicitIds,
            description,
            _logger,
            cancellationToken);
    }

    private readonly record struct ResolvedFrontmatterFields(
        string Title,
        string Description,
        int Priority,
        MergeMode MergeMode,
        TaskDifficulty Difficulty,
        TaskKind Kind,
        int? ParentTaskId,
        int? WorkflowId,
        string BaseBranch,
        TaskOrigin Origin,
        string? ExternalSource,
        string? ExternalReferenceId,
        int? PullRequestNumber,
        string? PullRequestUrl);

    private static bool HasScalarMetadataChanges(ForgeTask task, in ResolvedFrontmatterFields resolved)
    {
        return !string.Equals(resolved.Title, task.Title, StringComparison.Ordinal) ||
               !string.Equals(resolved.Description, task.Description, StringComparison.Ordinal) ||
               resolved.Priority != task.Priority ||
               resolved.MergeMode != task.MergeMode ||
               resolved.Difficulty != task.Difficulty ||
               resolved.Kind != task.Kind ||
               resolved.ParentTaskId != task.ParentTaskId ||
               resolved.WorkflowId != task.WorkflowId ||
               !string.Equals(resolved.BaseBranch, task.BaseBranch, StringComparison.Ordinal) ||
               resolved.Origin != task.Origin ||
               !string.Equals(resolved.ExternalSource, task.ExternalSource, StringComparison.Ordinal) ||
               !string.Equals(resolved.ExternalReferenceId, task.ExternalReferenceId, StringComparison.Ordinal) ||
               resolved.PullRequestNumber != task.PullRequestNumber ||
               !string.Equals(resolved.PullRequestUrl, task.PullRequestUrl, StringComparison.Ordinal);
    }

    private static void ApplyResolvedMetadataChanges(
        ForgeTask task,
        in ResolvedFrontmatterFields resolved,
        string? featureBranch)
    {
        task.Title = resolved.Title;
        task.Description = resolved.Description;
        task.Priority = resolved.Priority;
        task.MergeMode = resolved.MergeMode;
        task.Difficulty = resolved.Difficulty;
        task.Kind = resolved.Kind;
        if (task.ParentTaskId != resolved.ParentTaskId)
        {
            task.ParentTask = null;
        }
        task.ParentTaskId = resolved.ParentTaskId;
        if (task.WorkflowId != resolved.WorkflowId)
        {
            task.Workflow = null;
        }
        task.WorkflowId = resolved.WorkflowId;
        task.BaseBranch = resolved.BaseBranch;
        task.Origin = resolved.Origin;
        task.ExternalSource = resolved.ExternalSource;
        task.ExternalReferenceId = resolved.ExternalReferenceId;
        task.PullRequestNumber = resolved.PullRequestNumber;
        task.PullRequestUrl = resolved.PullRequestUrl;
        if (!string.IsNullOrWhiteSpace(featureBranch))
        {
            task.FeatureBranch = featureBranch;
        }
        task.UpdatedAt = DateTime.UtcNow;
    }

    private async Task<string?> ResolveNonDefaultWorkflowCodeAsync(
        IServiceProvider? serviceProvider,
        ForgeTask task,
        CancellationToken cancellationToken)
    {
        if (task.Workflow != null && (!task.WorkflowId.HasValue || task.Workflow.Id == task.WorkflowId.Value))
        {
            return task.Workflow.IsDefault ? null : task.Workflow.Code;
        }

        if (!task.WorkflowId.HasValue || task.WorkflowId.Value <= 0)
        {
            return null;
        }

        var workflowRepo = serviceProvider?.GetService<IWorkflowRepository>();
        if (workflowRepo != null)
        {
            var workflow = await workflowRepo.GetByIdWithStagesAsync(task.WorkflowId.Value, cancellationToken).ConfigureAwait(false);
            if (workflow == null)
            {
                throw new WorkflowNotFoundException(task.WorkflowId.Value);
            }

            return workflow.IsDefault ? null : workflow.Code;
        }

        using var scope = _scopeFactory.CreateScope();
        var scopedRepo = scope.ServiceProvider.GetService<IWorkflowRepository>()
            ?? throw new TaskMarkdownSyncException(
                $"Cannot resolve workflow #{task.WorkflowId.Value} for task #{task.Id}: IWorkflowRepository is not registered.",
                filePath: null,
                task.Id);

        var resolvedWorkflow = await scopedRepo.GetByIdWithStagesAsync(task.WorkflowId.Value, cancellationToken).ConfigureAwait(false);
        if (resolvedWorkflow == null)
        {
            throw new WorkflowNotFoundException(task.WorkflowId.Value);
        }

        return resolvedWorkflow.IsDefault ? null : resolvedWorkflow.Code;
    }

    private static bool IsNonCanonicalParentReference(object? rawParent)
    {
        if (rawParent == null)
        {
            return false;
        }

        var raw = rawParent.ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return !(int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
                 n > 0 &&
                 string.Equals(raw, n.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    private static TaskKind? ParseKindForSync(string? rawKind, string filePath, int? taskId)
    {
        try
        {
            return TaskHierarchyValidator.ParseKind(rawKind, taskId);
        }
        catch (TaskHierarchyValidationException ex)
        {
            throw new TaskMarkdownSyncException(ex.Message, ex, filePath, taskId);
        }
    }

    private static void ValidateParentForSync(
        int? taskId,
        int workspaceId,
        TaskKind kind,
        int? parentTaskId,
        ForgeTask? parentTask,
        string filePath)
    {
        try
        {
            TaskHierarchyValidator.ValidateParentAssignment(taskId, workspaceId, kind, parentTaskId, parentTask);
        }
        catch (TaskHierarchyValidationException ex)
        {
            throw new TaskMarkdownSyncException(ex.Message, ex, filePath, taskId);
        }
    }

    private async Task<int?> ResolveSingleParentReferenceAsync(
        ITaskRepository taskRepo,
        int workspaceId,
        object? rawParent,
        string taskTitle,
        string filePath,
        int? currentTaskId,
        CancellationToken cancellationToken)
    {
        if (rawParent == null)
        {
            return null;
        }

        var str = rawParent.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(str))
        {
            return null;
        }

        try
        {
            var resolved = await ResolveDependencyReferencesAsync(
                taskRepo,
                workspaceId,
                new TaskDependencyReferenceList(new[] { rawParent }),
                taskTitle,
                filePath,
                currentTaskId,
                cancellationToken);

            return resolved.Count > 0 ? resolved[0] : null;
        }
        catch (TaskMarkdownSyncException ex)
        {
            var rewritten = ex.Message
                .Replace("depends on", "references parent", StringComparison.OrdinalIgnoreCase)
                .Replace("depend on itself", "reference itself as its parent", StringComparison.OrdinalIgnoreCase);
            throw new TaskMarkdownSyncException(rewritten, ex, filePath, ex.TaskId ?? currentTaskId);
        }
    }

    private static async Task<int?> ResolveAndValidateWorkflowIdForSyncAsync(
        IServiceProvider serviceProvider,
        int workspaceId,
        TaskKind kind,
        string? workflowCode,
        string filePath,
        int? taskId,
        bool requireEpicDefault,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workflowCode))
        {
            if (!requireEpicDefault)
            {
                return null;
            }

            var workflowRepo = serviceProvider.GetService<IWorkflowRepository>()
                ?? throw new TaskMarkdownSyncException(
                    $"Cannot resolve default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}': IWorkflowRepository is not registered.",
                    filePath,
                    taskId);

            var epicWorkflow = await workflowRepo.FindByCodeAsync(
                StandardWorkflowDefinitions.EpicVerificationCode,
                workspaceId,
                cancellationToken).ConfigureAwait(false);
            if (epicWorkflow == null)
            {
                throw new TaskMarkdownSyncException(
                    $"Default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}' is not seeded for workspace #{workspaceId}.",
                    new WorkflowNotFoundException(
                        $"Default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}' is not seeded for workspace #{workspaceId}."),
                    filePath,
                    taskId);
            }

            try
            {
                TaskHierarchyValidator.ValidateWorkflowCompatibility(kind, epicWorkflow, taskId);
            }
            catch (TaskHierarchyValidationException ex)
            {
                throw new TaskMarkdownSyncException(ex.Message, ex, filePath, taskId);
            }

            return epicWorkflow.Id;
        }

        var resolvedId = await ResolveWorkflowIdFromFrontmatterAsync(serviceProvider, workspaceId, workflowCode, filePath, taskId, cancellationToken);
        if (resolvedId.HasValue)
        {
            await ValidateExistingWorkflowCompatibilityForSyncAsync(serviceProvider, kind, resolvedId.Value, filePath, taskId, cancellationToken);
        }

        return resolvedId;
    }

    private static async Task ValidateExistingWorkflowCompatibilityForSyncAsync(
        IServiceProvider serviceProvider,
        TaskKind kind,
        int workflowId,
        string filePath,
        int? taskId,
        CancellationToken cancellationToken)
    {
        var workflowRepo = serviceProvider.GetService<IWorkflowRepository>()
            ?? throw new TaskMarkdownSyncException(
                $"Cannot validate workflow #{workflowId}: IWorkflowRepository is not registered.",
                filePath,
                taskId);

        var workflow = await workflowRepo.GetByIdWithStagesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (workflow == null)
        {
            throw new TaskMarkdownSyncException($"Workflow #{workflowId} was not found.", new WorkflowNotFoundException(workflowId), filePath, taskId);
        }

        try
        {
            TaskHierarchyValidator.ValidateWorkflowCompatibility(kind, workflow, taskId);
        }
        catch (TaskHierarchyValidationException ex)
        {
            throw new TaskMarkdownSyncException(ex.Message, ex, filePath, taskId);
        }
    }

    private static async Task<int?> ResolveWorkflowIdFromFrontmatterAsync(
        IServiceProvider serviceProvider,
        int workspaceId,
        string? workflowCode,
        string filePath,
        int? taskId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workflowCode))
        {
            return null;
        }

        var workflowRepo = serviceProvider.GetService<IWorkflowRepository>()
            ?? throw new TaskMarkdownSyncException(
                $"Cannot resolve workflow '{workflowCode.Trim()}': IWorkflowRepository is not registered.",
                filePath,
                taskId);

        var workflow = await workflowRepo.FindByCodeAsync(workflowCode, workspaceId, cancellationToken).ConfigureAwait(false);
        if (workflow == null)
        {
            throw new TaskMarkdownSyncException(
                $"Unknown workflow code '{workflowCode.Trim()}' in task frontmatter for workspace #{workspaceId}.",
                filePath,
                taskId);
        }

        return workflow.Id;
    }

    private async Task<(bool Changed, IReadOnlyList<int> TargetAttachmentIds)> ResolveExistingTaskAttachmentUpdateAsync(
        IServiceProvider serviceProvider,
        ITaskRepository taskRepo,
        int workspaceId,
        ForgeTask task,
        IReadOnlyList<int>? frontmatterAttachmentIds,
        IReadOnlyList<int>? baselineAttachmentIds,
        string? effectiveDescription,
        CancellationToken cancellationToken)
    {
        var registeredRepo = serviceProvider.GetService<ITaskAttachmentRepository>();
        var currentIds = registeredRepo != null
            ? (await registeredRepo.GetByTaskIdAsync(task.Id, cancellationToken))
                .Select(a => a.Id)
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList()
            : ExtractTaskNavigationAttachmentIds(task).ToList();

        var citedIds = AttachmentCitationParser.ExtractAttachmentIds(effectiveDescription);

        IReadOnlyList<int> baseIds;
        if (frontmatterAttachmentIds != null)
        {
            baseIds = frontmatterAttachmentIds;
        }
        else if (baselineAttachmentIds is { Count: > 0 })
        {
            // Frontmatter attachment_ids were present in baseline and removed on disk.
            baseIds = Array.Empty<int>();
        }
        else
        {
            var oldCitedIds = AttachmentCitationParser.ExtractAttachmentIds(task.Description).ToHashSet();
            baseIds = currentIds.Where(id => !oldCitedIds.Contains(id)).ToList();
        }

        if (baseIds.Count == 0 && citedIds.Count == 0)
        {
            return (currentIds.Count > 0, Array.Empty<int>());
        }

        var targetIds = await ResolveMarkdownAttachmentsTolerantlyAsync(
            serviceProvider,
            workspaceId,
            baseIds,
            effectiveDescription,
            cancellationToken);

        return (!currentIds.SequenceEqual(targetIds), targetIds);
    }

    public void Dispose()
    {
        _disposed = true;
        _ownershipStore.OwnershipChanged -= OnOwnershipChanged;
        StopAllWatching();
    }
}
