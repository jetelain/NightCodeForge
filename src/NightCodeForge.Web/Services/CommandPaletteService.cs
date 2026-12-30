using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Default scoped implementation of <see cref="ICommandPaletteService"/> assembling all 18 sidebar routes,
/// known workspaces, active workspace tasks (excluding Triage/Draft), and global operations actions.
/// </summary>
public sealed class CommandPaletteService : ICommandPaletteService
{
    private sealed record NavigationPageDefinition(
        string Id,
        string Label,
        string SubPath,
        string Icon,
        string Subtitle,
        string[] Keywords,
        bool IsDefaultVisible,
        int SortOrder);

    private static readonly IReadOnlyList<NavigationPageDefinition> NavigationPages =
    [
        new("cmd-nav-overview", "Overview", string.Empty, "🏠", "Dashboard & workspace summary",
            ["home", "dashboard", "start", "main", "overview"], true, 0),
        new("cmd-nav-ideation", "Ideation Chat", "ideation", "💡", "Brainstorm & formulate tasks",
            ["chat", "brainstorm", "idea", "discovery", "ai", "plan"], true, 1),
        new("cmd-nav-backlog", "Backlog & DAG", "backlog", "📋", "Prioritized backlog & dependency graph",
            ["dag", "graph", "dependencies", "board", "queue", "plan", "backlog"], true, 2),
        new("cmd-nav-tasks", "All Tasks", "tasks", "📜", "Search & manage all workspace tasks",
            ["list", "issues", "work", "tickets", "tasks"], true, 3),
        new("cmd-nav-review", "Review Room", "review", "🔍", "Inspect diffs & approve merges",
            ["diff", "approve", "merge", "pr", "code review", "patch", "review"], true, 4),
        new("cmd-nav-inspector", "Task Inspector", "inspector", "🔎", "Live stage execution & traces",
            ["logs", "trace", "stage", "execution", "run", "inspector"], false, 5),
        new("cmd-nav-monitoring", "Live Telemetry", "monitoring", "⚡", "GPU utilization, workers & live metrics",
            ["gpu", "vram", "metrics", "stats", "telemetry", "monitoring", "workers", "ollama", "hardware"], false, 6),
        new("cmd-nav-inbox", "Question Inbox", "inbox", "📬", "Pending human clarification questions",
            ["questions", "clarification", "ask", "human", "waiting", "inbox"], false, 7),
        new("cmd-nav-triage", "Untrusted Intake", "triage", "🛡️", "Sandboxed external issue & PR triage",
            ["intake", "security", "external", "pr", "triage", "sandbox"], false, 8),
        new("cmd-nav-files", "Repository Files", FilesUiConstants.RouteSegment, "📂", "Browse repository source files",
            ["browse", "code", "source", "tree", "viewer", "explorer", "repo", "files"], false, 9),
        new("cmd-nav-memory", "Agent Memory", MemoryUiConstants.WorkspaceMemoryUrlSuffix, "🧠", "Persistent agent rules & notes",
            ["knowledge", "context", "notes", "rules", "memory"], false, 10),
        new("cmd-nav-transcripts", "Transcripts & AI", "transcripts", "📜", "Historical LLM session transcripts",
            ["history", "llm", "prompts", "tokens", "conversations", "sessions", "transcripts"], false, 11),
        new("cmd-nav-git-sync", "Git & Host Sync", "git-sync", "🌿", "Mirrors, worktrees & host synchronization",
            ["git", "mirror", "worktree", "branch", "sync", "ext4", "wsl"], false, 12),
        new("cmd-nav-dev-queue", "Dev-Queue & Locks", "dev-queue", "⏱️", "Background jobs & workspace locks",
            ["hangfire", "jobs", "locks", "queue", "background", "workers"], false, 13),
        new("cmd-nav-handoff", "Handoff Mode", "handoff", "🔄", "Transfer ownership between machines",
            ["transfer", "standby", "bundle", "export", "import", "ownership", "handoff"], false, 14),
        new("cmd-nav-settings", "Settings", "settings", "⚙️", "Models, API keys, security & workspace config",
            ["config", "configuration", "api key", "models", "llm", "tailscale", "security", "preferences", "settings"], false, 15),
        new("cmd-nav-diagnostics-shell", "Container Shell", "diagnostics/shell", "🐚", "Diagnostic shell inside sandbox container",
            ["terminal", "bash", "docker", "podman", "shell", "diagnostics", "debug", "console"], false, 16),
        new("cmd-nav-guide", "User Guide", UserGuideConstants.RouteSegment, "📖", "Offline user guide & documentation",
            ["guide", "docs", "documentation", "help", "manual", "offline"], false, 17)
    ];

    private readonly WorkspaceStateService _workspaceState;
    private readonly WorkerStateService _workerState;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IOperationsControlService _operationsControl;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<CommandPaletteService> _logger;

    public CommandPaletteService(
        WorkspaceStateService workspaceState,
        WorkerStateService workerState,
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IOperationsControlService operationsControl,
        IInstanceOwnershipStore ownershipStore,
        ILogger<CommandPaletteService> logger)
    {
        _workspaceState = workspaceState ?? throw new ArgumentNullException(nameof(workspaceState));
        _workerState = workerState ?? throw new ArgumentNullException(nameof(workerState));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _operationsControl = operationsControl ?? throw new ArgumentNullException(nameof(operationsControl));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<CommandPaletteItem>> BuildItemsAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<CommandPaletteItem>();
        var activeWorkspaceId = _workspaceState.ActiveWorkspaceId;

        // 1. Navigation (all 18 sidebar pages)
        foreach (var page in NavigationPages)
        {
            items.Add(new CommandPaletteItem(
                Id: page.Id,
                Category: CommandPaletteCategory.Navigation,
                Label: page.Label,
                Subtitle: page.Subtitle,
                Icon: page.Icon,
                BadgeText: null,
                BadgeCssClass: null,
                AccentColor: null,
                Keywords: page.Keywords,
                IsDisabled: false,
                DisabledReason: null,
                IsDefaultVisible: page.IsDefaultVisible,
                ActionKind: CommandPaletteActionKind.Navigate,
                TargetUrl: _workspaceState.GetPath(page.SubPath),
                DefaultSortOrder: page.SortOrder));
        }

        // 2. Switch Workspace
        var workspaces = _workspaceState.KnownWorkspaces.Count > 0
            ? _workspaceState.KnownWorkspaces
            : await _workspaceRepository.GetAllAsync(cancellationToken);

        if (_workspaceState.KnownWorkspaces.Count == 0 && workspaces.Count > 0)
        {
            _workspaceState.SetKnownWorkspaces(workspaces);
        }

        for (var i = 0; i < workspaces.Count; i++)
        {
            var ws = workspaces[i];
            var isCurrent = activeWorkspaceId == ws.Id;
            var emoji = WorkspacePresentationHelper.ResolveEmoji(ws.Emoji);
            var accent = WorkspacePresentationHelper.ResolveColor(ws.ColorCode, WorkspacePresentationHelper.DefaultColor);

            items.Add(new CommandPaletteItem(
                Id: $"cmd-ws-{ws.Id}",
                Category: CommandPaletteCategory.Workspace,
                Label: ws.Name,
                Subtitle: isCurrent ? "Active workspace" : ws.RepositoryPath,
                Icon: emoji,
                BadgeText: isCurrent ? "Active" : null,
                BadgeCssClass: isCurrent ? CommandPaletteConstants.BadgeClassReady : null,
                AccentColor: accent,
                Keywords: ["workspace", "switch", "repo", "project", ws.Name],
                IsDisabled: false,
                DisabledReason: null,
                IsDefaultVisible: true,
                ActionKind: CommandPaletteActionKind.SwitchWorkspace,
                TargetWorkspaceId: ws.Id,
                DefaultSortOrder: isCurrent ? 0 : i + 1));
        }

        // 3. Tasks (active workspace only; exclude Triage and Draft)
        if (activeWorkspaceId.HasValue)
        {
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(activeWorkspaceId.Value, cancellationToken);
            var activeTaskIds = _workerState.ActiveTaskIds.ToHashSet();

            var eligibleTasks = tasks
                .Where(CommandPaletteQueryHelper.IsTaskEligibleForPalette)
                .OrderByDescending(t => CommandPaletteQueryHelper.IsTaskActivelyRunning(t, activeTaskIds))
                .ThenByDescending(t => t.Status == TaskOverallStatus.Ready)
                .ThenByDescending(t => t.Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented)
                .ThenByDescending(t => t.UpdatedAt)
                .ThenByDescending(t => t.Id)
                .ToList();

            for (var i = 0; i < eligibleTasks.Count; i++)
            {
                var task = eligibleTasks[i];
                var isRunning = CommandPaletteQueryHelper.IsTaskActivelyRunning(task, activeTaskIds);
                var (badgeText, badgeCssClass) = CommandPaletteQueryHelper.ResolveTaskBadge(task, isRunning);
                var targetUrl = CommandPaletteQueryHelper.ResolveTaskRoute(task, activeTaskIds, activeWorkspaceId);
                var isDefaultVisible = isRunning ||
                                       task.Status is TaskOverallStatus.Ready
                                           or TaskOverallStatus.Open
                                           or TaskOverallStatus.Reviewed
                                           or TaskOverallStatus.Implemented;

                items.Add(new CommandPaletteItem(
                    Id: $"cmd-task-{task.Id}",
                    Category: CommandPaletteCategory.Tasks,
                    Label: $"#{task.Id} {task.Title}",
                    Subtitle: BuildTaskSubtitle(task, isRunning),
                    Icon: task.Status == TaskOverallStatus.Ready ? "🔍" : (isRunning ? "⚡" : "📌"),
                    BadgeText: badgeText,
                    BadgeCssClass: badgeCssClass,
                    AccentColor: null,
                    Keywords: [$"#{task.Id}", task.Id.ToString(), task.Status.ToString(), "task"],
                    IsDisabled: false,
                    DisabledReason: null,
                    IsDefaultVisible: isDefaultVisible,
                    ActionKind: CommandPaletteActionKind.Navigate,
                    TargetUrl: targetUrl,
                    TargetTaskId: task.Id,
                    DefaultSortOrder: i));
            }
        }

        // 4. Global Actions
        if (!_operationsControl.IsPaused)
        {
            items.Add(new CommandPaletteItem(
                Id: CommandPaletteConstants.ActionPauseId,
                Category: CommandPaletteCategory.Actions,
                Label: "Pause Operations",
                Subtitle: "Suspend background execution & free GPU VRAM",
                Icon: "⏸️",
                BadgeText: null,
                BadgeCssClass: null,
                AccentColor: null,
                Keywords: ["pause", "stop", "suspend", "gpu", "vram", "gamer", "idle", "operations", "unload"],
                IsDisabled: false,
                DisabledReason: null,
                IsDefaultVisible: true,
                ActionKind: CommandPaletteActionKind.PauseOperations,
                DefaultSortOrder: 0));
        }
        else
        {
            var isStandby = _ownershipStore.IsStandby;
            items.Add(new CommandPaletteItem(
                Id: CommandPaletteConstants.ActionResumeId,
                Category: CommandPaletteCategory.Actions,
                Label: "Resume Operations",
                Subtitle: isStandby
                    ? CommandPaletteConstants.StandbyResumeDisabledReason
                    : "Resume background execution & re-enqueue deferred tasks",
                Icon: isStandby ? "🔒" : "▶️",
                BadgeText: isStandby ? CommandPaletteConstants.StandbyBadgeText : null,
                BadgeCssClass: isStandby ? CommandPaletteConstants.BadgeClassWarning : null,
                AccentColor: null,
                Keywords: ["resume", "start", "unpause", "continue", "gpu", "vram", "operations", "standby"],
                IsDisabled: isStandby,
                DisabledReason: isStandby ? CommandPaletteConstants.StandbyResumeDisabledReason : null,
                IsDefaultVisible: true,
                ActionKind: CommandPaletteActionKind.ResumeOperations,
                DefaultSortOrder: 0));
        }

        items.Add(new CommandPaletteItem(
            Id: CommandPaletteConstants.ActionQuickNoteId,
            Category: CommandPaletteCategory.Actions,
            Label: "Quick Note",
            Subtitle: "Capture an idea directly into the Ideation Backlog",
            Icon: "📝",
            BadgeText: null,
            BadgeCssClass: null,
            AccentColor: null,
            Keywords: ["quick", "note", "idea", "capture", "ideation", "backlog", "jot"],
            IsDisabled: false,
            DisabledReason: null,
            IsDefaultVisible: true,
            ActionKind: CommandPaletteActionKind.OpenQuickNote,
            DefaultSortOrder: 1));

        items.Add(new CommandPaletteItem(
            Id: CommandPaletteConstants.ActionNewTaskId,
            Category: CommandPaletteCategory.Actions,
            Label: "New Task",
            Subtitle: "Create a new task in the active workspace",
            Icon: "➕",
            BadgeText: null,
            BadgeCssClass: null,
            AccentColor: null,
            Keywords: ["new", "create", "add", "task", "ticket", "issue"],
            IsDisabled: false,
            DisabledReason: null,
            IsDefaultVisible: true,
            ActionKind: CommandPaletteActionKind.Navigate,
            TargetUrl: _workspaceState.GetPath("tasks/new"),
            DefaultSortOrder: 2));

        items.Add(new CommandPaletteItem(
            Id: CommandPaletteConstants.ActionNewWorkspaceId,
            Category: CommandPaletteCategory.Actions,
            Label: "Setup New Workspace",
            Subtitle: "Open the workspace creation & onboarding wizard",
            Icon: "✨",
            BadgeText: null,
            BadgeCssClass: null,
            AccentColor: null,
            Keywords: ["setup", "new", "workspace", "wizard", "onboard", "clone", "repo", "repository"],
            IsDisabled: false,
            DisabledReason: null,
            IsDefaultVisible: true,
            ActionKind: CommandPaletteActionKind.OpenWizard,
            DefaultSortOrder: 3));

        return items;
    }

    public async Task<CommandPaletteExecutionResult> ExecuteAsync(
        CommandPaletteItem item,
        string currentUri,
        Action<string> navigate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(navigate);

        if (item.IsDisabled)
        {
            return new CommandPaletteExecutionResult(
                ShouldClose: false,
                ErrorMessage: item.DisabledReason ?? "This command is currently unavailable.");
        }

        try
        {
            switch (item.ActionKind)
            {
                case CommandPaletteActionKind.Navigate:
                    if (string.IsNullOrWhiteSpace(item.TargetUrl))
                    {
                        return new CommandPaletteExecutionResult(false, $"Command '{item.Label}' does not specify a target route.");
                    }
                    navigate(item.TargetUrl);
                    return new CommandPaletteExecutionResult(ShouldClose: true);

                case CommandPaletteActionKind.SwitchWorkspace:
                    return await ExecuteSwitchWorkspaceAsync(item, currentUri, navigate, cancellationToken);

                case CommandPaletteActionKind.PauseOperations:
                    await _operationsControl.PauseOperationsAsync(cancellationToken: cancellationToken);
                    return new CommandPaletteExecutionResult(ShouldClose: true);

                case CommandPaletteActionKind.ResumeOperations:
                    if (_ownershipStore.IsStandby)
                    {
                        return new CommandPaletteExecutionResult(
                            ShouldClose: false,
                            ErrorMessage: CommandPaletteConstants.StandbyResumeDisabledReason);
                    }
                    await _operationsControl.ResumeOperationsAsync(cancellationToken);
                    return new CommandPaletteExecutionResult(ShouldClose: true);

                case CommandPaletteActionKind.OpenQuickNote:
                    _workspaceState.RequestOpenQuickNote();
                    return new CommandPaletteExecutionResult(ShouldClose: true);

                case CommandPaletteActionKind.OpenWizard:
                    _workspaceState.RequestOpenWizard();
                    return new CommandPaletteExecutionResult(ShouldClose: true);

                default:
                    return new CommandPaletteExecutionResult(
                        ShouldClose: false,
                        ErrorMessage: $"Unsupported command action '{item.ActionKind}'.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed executing Command Palette item {ItemId} ({Label}).", item.Id, item.Label);
            return new CommandPaletteExecutionResult(ShouldClose: false, ErrorMessage: ex.Message);
        }
    }

    private async Task<CommandPaletteExecutionResult> ExecuteSwitchWorkspaceAsync(
        CommandPaletteItem item,
        string currentUri,
        Action<string> navigate,
        CancellationToken cancellationToken)
    {
        if (!item.TargetWorkspaceId.HasValue || item.TargetWorkspaceId.Value <= 0)
        {
            return new CommandPaletteExecutionResult(false, "Invalid target workspace.");
        }

        var targetId = item.TargetWorkspaceId.Value;
        var workspace = _workspaceState.KnownWorkspaces.FirstOrDefault(w => w.Id == targetId)
                        ?? await _workspaceRepository.GetByIdAsync(targetId, cancellationToken);

        if (workspace == null)
        {
            return new CommandPaletteExecutionResult(false, $"Workspace #{targetId} was not found.");
        }

        var targetUrl = WorkspaceUrlHelper.GetTargetUrlForWorkspaceSwitch(currentUri, workspace.Id);
        _workspaceState.SetActiveWorkspace(workspace);
        navigate(targetUrl);
        return new CommandPaletteExecutionResult(ShouldClose: true);
    }

    private static string BuildTaskSubtitle(ForgeTask task, bool isRunning)
    {
        if (task.Status == TaskOverallStatus.Ready)
        {
            return $"Open in Review Room (review/{task.Id})";
        }

        if (isRunning)
        {
            return string.IsNullOrWhiteSpace(task.CurrentStageId)
                ? $"Open in Task Inspector (inspector/{task.Id})"
                : $"Stage: {task.CurrentStageId} — Task Inspector";
        }

        return $"Open task details (tasks/{task.Id})";
    }
}
