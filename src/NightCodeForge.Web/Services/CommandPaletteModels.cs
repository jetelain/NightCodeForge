namespace NightCodeForge.Web.Services;

/// <summary>
/// Logical grouping for items displayed in the global Command Palette.
/// </summary>
public enum CommandPaletteCategory
{
    Navigation = 0,
    Workspace = 1,
    Tasks = 2,
    Actions = 3
}

/// <summary>
/// Action behavior executed when the user activates a Command Palette item.
/// </summary>
public enum CommandPaletteActionKind
{
    Navigate = 0,
    SwitchWorkspace = 1,
    PauseOperations = 2,
    ResumeOperations = 3,
    OpenQuickNote = 4,
    OpenWizard = 5
}

/// <summary>
/// Shared constants for command palette identifiers, limits, labels, and JS interop entry points.
/// </summary>
public static class CommandPaletteConstants
{
    public const int DefaultMaxItemsPerCategory = 5;
    public const int MaxItemsPerCategory = 8;
    public const int MaxTotalItems = 24;

    public const string NavigationCategoryTitle = "Navigation";
    public const string WorkspaceCategoryTitle = "Switch Workspace";
    public const string TasksCategoryTitle = "Tasks";
    public const string ActionsCategoryTitle = "Global Actions";

    public const string ActionPauseId = "cmd-action-pause-operations";
    public const string ActionResumeId = "cmd-action-resume-operations";
    public const string ActionQuickNoteId = "cmd-action-quick-note";
    public const string ActionNewTaskId = "cmd-action-new-task";
    public const string ActionNewWorkspaceId = "cmd-action-new-workspace";

    public const string StandbyBadgeText = "Standby";
    public const string RunningBadgeText = "Running";
    public const string StandbyResumeDisabledReason =
        "Instance is in Standby mode. Import a return bundle or reclaim ownership before resuming.";

    public const string BadgeClassReady = "cmd-badge-ready";
    public const string BadgeClassRunning = "cmd-badge-running";
    public const string BadgeClassWarning = "cmd-badge-warning";
    public const string BadgeClassError = "cmd-badge-error";
    public const string BadgeClassMuted = "cmd-badge-muted";

    public const string ModalElementId = "command-palette-modal";
    public const string SearchInputElementId = "command-palette-search-input";
    public const string ListboxElementId = "command-palette-listbox";

    public const string JsRegisterFunction = "NightCodeForge.registerCommandPalette";
    public const string JsUnregisterFunction = "NightCodeForge.unregisterCommandPalette";
    public const string JsOpenFocusFunction = "NightCodeForge.openCommandPaletteFocus";
    public const string JsCloseFocusFunction = "NightCodeForge.closeCommandPaletteFocus";
    public const string JsScrollActiveIntoViewFunction = "NightCodeForge.scrollActiveCommandItemIntoView";

    public static string GetCategoryTitle(CommandPaletteCategory category) => category switch
    {
        CommandPaletteCategory.Navigation => NavigationCategoryTitle,
        CommandPaletteCategory.Workspace => WorkspaceCategoryTitle,
        CommandPaletteCategory.Tasks => TasksCategoryTitle,
        CommandPaletteCategory.Actions => ActionsCategoryTitle,
        _ => category.ToString()
    };
}

/// <summary>
/// Immutable representation of a single selectable entry in the global Command Palette.
/// </summary>
public sealed record CommandPaletteItem(
    string Id,
    CommandPaletteCategory Category,
    string Label,
    string? Subtitle,
    string? Icon,
    string? BadgeText,
    string? BadgeCssClass,
    string? AccentColor,
    IReadOnlyList<string> Keywords,
    bool IsDisabled,
    string? DisabledReason,
    bool IsDefaultVisible,
    CommandPaletteActionKind ActionKind,
    string? TargetUrl = null,
    int? TargetWorkspaceId = null,
    int? TargetTaskId = null,
    int DefaultSortOrder = 0);

/// <summary>
/// Grouped slice of matching Command Palette entries.
/// </summary>
public sealed record CommandPaletteGroup(
    CommandPaletteCategory Category,
    string Title,
    IReadOnlyList<CommandPaletteItem> Items);

/// <summary>
/// Output of filtering and ranking Command Palette items for a query string.
/// </summary>
public sealed record CommandPaletteQueryResult(
    IReadOnlyList<CommandPaletteGroup> Groups,
    IReadOnlyList<CommandPaletteItem> FlatItems,
    int TotalMatchCount);

/// <summary>
/// Outcome of executing a Command Palette item.
/// </summary>
public sealed record CommandPaletteExecutionResult(
    bool ShouldClose,
    string? ErrorMessage = null);
