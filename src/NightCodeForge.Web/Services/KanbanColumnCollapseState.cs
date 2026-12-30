using System.Text.Json;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Tracks per-column collapse state across the five Kanban columns, default empty-column
/// auto-collapse rules, explicit user preference persistence via localStorage JSON,
/// and automatic expansion when an empty column receives a task.
/// </summary>
public sealed class KanbanColumnCollapseState
{
    public const string StorageKey = "ncf.kanban.collapsedColumns";
    public const string SaveJsFunction = "NightCodeForge.saveLocalStorageItem";
    public const string LoadJsFunction = "NightCodeForge.loadLocalStorageItem";

    public static readonly IReadOnlyList<BacklogKanbanColumn> ManagedColumns =
    [
        BacklogKanbanColumn.Suggested,
        BacklogKanbanColumn.Open,
        BacklogKanbanColumn.InFlight,
        BacklogKanbanColumn.ReadyForReview,
        BacklogKanbanColumn.Closed
    ];

    private readonly Dictionary<BacklogKanbanColumn, bool> _explicitPreferences = [];
    private readonly Dictionary<BacklogKanbanColumn, bool> _isCollapsed = [];
    private readonly Dictionary<BacklogKanbanColumn, int> _lastCounts = [];
    private readonly HashSet<BacklogKanbanColumn> _autoCollapsed = [];

    public KanbanColumnCollapseState()
    {
        foreach (var column in ManagedColumns)
        {
            _isCollapsed[column] = false;
        }
    }

    public bool IsCollapsed(BacklogKanbanColumn column) =>
        _isCollapsed.TryGetValue(column, out var collapsed) && collapsed;

    public bool HasExplicitPreference(BacklogKanbanColumn column) =>
        _explicitPreferences.ContainsKey(column);

    public void SetCollapsed(BacklogKanbanColumn column, bool collapsed)
    {
        ValidateManagedColumn(column);
        _explicitPreferences[column] = collapsed;
        _isCollapsed[column] = collapsed;
        _autoCollapsed.Remove(column);
    }

    public bool ToggleCollapsed(BacklogKanbanColumn column)
    {
        ValidateManagedColumn(column);
        var next = !IsCollapsed(column);
        SetCollapsed(column, next);
        return next;
    }

    /// <summary>
    /// Updates column collapse state based on the latest visible task counts.
    /// Empty non-Closed columns auto-collapse when no explicit preference exists.
    /// Closed &amp; Archived is opt-in collapsible and never auto-collapsed by default when non-empty.
    /// Any auto-collapsed empty column (including Closed &amp; Archived) auto-expands when tasks arrive (0 -> &gt;0).
    /// Returns true if any column's collapse state changed.
    /// </summary>
    public bool ObserveColumnCounts(IReadOnlyDictionary<BacklogKanbanColumn, int> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);

        var changed = false;
        foreach (var column in ManagedColumns)
        {
            var count = counts.TryGetValue(column, out var c) ? Math.Max(0, c) : 0;
            var hadPrevious = _lastCounts.TryGetValue(column, out var previousCount);
            _lastCounts[column] = count;

            var currentlyCollapsed = IsCollapsed(column);

            // Auto-expand any auto-collapsed empty column immediately when a task enters (0 -> >0).
            if (_autoCollapsed.Contains(column) && count > 0)
            {
                _isCollapsed[column] = false;
                _autoCollapsed.Remove(column);
                changed = true;
                continue;
            }

            if (hadPrevious && previousCount == 0 && count > 0 && currentlyCollapsed && !_explicitPreferences.ContainsKey(column))
            {
                _isCollapsed[column] = false;
                _autoCollapsed.Remove(column);
                changed = true;
                continue;
            }

            if (_explicitPreferences.TryGetValue(column, out var explicitCollapsed))
            {
                if (currentlyCollapsed != explicitCollapsed)
                {
                    _isCollapsed[column] = explicitCollapsed;
                    changed = true;
                }

                continue;
            }

            // Default rule when no explicit preference exists:
            // Empty non-Closed columns auto-collapse; Closed & Archived stays expanded unless opted in.
            var shouldAutoCollapse = column != BacklogKanbanColumn.Closed && count == 0;
            if (shouldAutoCollapse)
            {
                if (!currentlyCollapsed)
                {
                    _isCollapsed[column] = true;
                    changed = true;
                }

                _autoCollapsed.Add(column);
            }
            else
            {
                if (currentlyCollapsed)
                {
                    _isCollapsed[column] = false;
                    changed = true;
                }

                _autoCollapsed.Remove(column);
            }
        }

        return changed;
    }

    /// <summary>
    /// Serializes only explicit user collapse preferences to JSON for localStorage persistence.
    /// Auto-collapsed default states are intentionally omitted so defaults stay dynamic.
    /// </summary>
    public string ToStorageJson()
    {
        var payload = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (column, collapsed) in _explicitPreferences)
        {
            payload[column.ToString()] = collapsed;
        }

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// Restores explicit user collapse preferences from localStorage JSON, falling back cleanly
    /// to empty-column defaults when the payload is null, empty, or malformed.
    /// Returns true if any column's collapse state changed.
    /// </summary>
    public bool LoadFromStorageJson(string? json, IReadOnlyDictionary<BacklogKanbanColumn, int> currentCounts)
    {
        ArgumentNullException.ThrowIfNull(currentCounts);

        var previousStates = _isCollapsed.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        _explicitPreferences.Clear();
        _autoCollapsed.Clear();
        _lastCounts.Clear();

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, bool>>(json);
                if (parsed != null)
                {
                    foreach (var (key, value) in parsed)
                    {
                        if (Enum.TryParse<BacklogKanbanColumn>(key, ignoreCase: true, out var column) &&
                            ManagedColumns.Contains(column))
                        {
                            _explicitPreferences[column] = value;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Gracefully fall back to default column state when persisted JSON is corrupt.
                _explicitPreferences.Clear();
            }
        }

        ObserveColumnCounts(currentCounts);

        return ManagedColumns.Any(col => previousStates.GetValueOrDefault(col) != _isCollapsed.GetValueOrDefault(col));
    }

    private static void ValidateManagedColumn(BacklogKanbanColumn column)
    {
        if (!ManagedColumns.Contains(column))
        {
            throw new ArgumentOutOfRangeException(nameof(column), column, "Column is not a managed Kanban column.");
        }
    }
}
