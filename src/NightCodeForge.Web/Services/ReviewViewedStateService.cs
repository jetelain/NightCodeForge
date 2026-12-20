using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Tracks per-file "Viewed" review state keyed by <c>(TaskId, filePath, diffFingerprint)</c>.
/// Automatically invalidates stale viewed flags when a file's diff content or stats change.
/// </summary>
public sealed class ReviewViewedStateService
{
    public const string StorageKeyPrefix = "ncf.review.viewed.";
    public const int MaxStorageJsonLength = 256 * 1024;
    public const int MaxEntriesPerTask = 500;

    private readonly Dictionary<(int TaskId, string NormalizedPath), string> _viewedFingerprints = new();
    private readonly HashSet<int> _hydratedTaskIds = new();

    public event Action? OnViewedStateChanged;

    /// <summary>
    /// Computes the localStorage persistence key for a given task's viewed-file map.
    /// </summary>
    public static string BuildStorageKey(int taskId) => $"{StorageKeyPrefix}{taskId}";

    /// <summary>
    /// Normalizes a repository-relative path for stable dictionary keying.
    /// </summary>
    public static string NormalizeFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Replace('\\', '/').Trim('/');
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hex fingerprint over a file's diff metadata and content.
    /// </summary>
    public static string ComputeFingerprint(FileDiffSummary file)
    {
        ArgumentNullException.ThrowIfNull(file);

        var oldContent = file.OldContent ?? string.Empty;
        var newContent = file.NewContent ?? string.Empty;
        var payload = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{(int)file.ChangeType}|{file.Additions}|{file.Deletions}|{oldContent.Length}:{oldContent}|{newContent.Length}:{newContent}");

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hashBytes);
    }

    /// <summary>
    /// Returns whether the task's viewed state has already been hydrated from browser storage in this scope.
    /// </summary>
    public bool IsTaskHydrated(int taskId) => _hydratedTaskIds.Contains(taskId);

    /// <summary>
    /// Marks a task as having attempted hydration from browser storage so it is not overwritten on subsequent renders.
    /// </summary>
    public void MarkTaskHydrated(int taskId) => _hydratedTaskIds.Add(taskId);

    /// <summary>
    /// Returns <c>true</c> if the file is marked viewed with a matching diff fingerprint.
    /// Automatically removes the stored flag when the file's diff fingerprint has changed.
    /// </summary>
    public bool IsViewed(int taskId, FileDiffSummary? file)
    {
        if (taskId <= 0 || file == null)
        {
            return false;
        }

        var normalizedPath = NormalizeFilePath(file.Path);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        var key = (taskId, normalizedPath);
        if (!_viewedFingerprints.TryGetValue(key, out var storedFingerprint))
        {
            return false;
        }

        var currentFingerprint = ComputeFingerprint(file);
        if (string.Equals(storedFingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            return true;
        }

        // Diff changed since this file was marked viewed: auto-invalidate stale state.
        _viewedFingerprints.Remove(key);
        OnViewedStateChanged?.Invoke();
        return false;
    }

    /// <summary>
    /// Sets or clears the viewed state for a file and returns <c>true</c> if the stored state changed.
    /// </summary>
    public bool SetViewed(int taskId, FileDiffSummary? file, bool isViewed)
    {
        if (taskId <= 0 || file == null)
        {
            return false;
        }

        var normalizedPath = NormalizeFilePath(file.Path);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        var key = (taskId, normalizedPath);
        if (isViewed)
        {
            var fingerprint = ComputeFingerprint(file);
            if (_viewedFingerprints.TryGetValue(key, out var existing) &&
                string.Equals(existing, fingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            _viewedFingerprints[key] = fingerprint;
            OnViewedStateChanged?.Invoke();
            return true;
        }

        if (_viewedFingerprints.Remove(key))
        {
            OnViewedStateChanged?.Invoke();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Toggles the viewed state for a file and returns the new viewed state.
    /// </summary>
    public bool ToggleViewed(int taskId, FileDiffSummary? file)
    {
        if (taskId <= 0 || file == null)
        {
            return false;
        }

        var nextState = !IsViewed(taskId, file);
        SetViewed(taskId, file, nextState);
        return nextState;
    }

    /// <summary>
    /// Counts how many files in <paramref name="files"/> are currently viewed with matching diff fingerprints.
    /// </summary>
    public int CountViewed(int taskId, IEnumerable<FileDiffSummary>? files)
    {
        if (taskId <= 0 || files == null)
        {
            return 0;
        }

        var count = 0;
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var normalizedPath = NormalizeFilePath(file.Path);
            if (string.IsNullOrEmpty(normalizedPath) || !seenPaths.Add(normalizedPath))
            {
                continue;
            }

            if (IsViewed(taskId, file))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Removes entries for <paramref name="taskId"/> whose file is no longer present or whose diff fingerprint changed.
    /// </summary>
    public int InvalidateStaleEntries(int taskId, IEnumerable<FileDiffSummary>? currentFiles)
    {
        if (taskId <= 0)
        {
            return 0;
        }

        var currentFingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        if (currentFiles != null)
        {
            foreach (var file in currentFiles)
            {
                var normalizedPath = NormalizeFilePath(file.Path);
                if (!string.IsNullOrEmpty(normalizedPath))
                {
                    currentFingerprints[normalizedPath] = ComputeFingerprint(file);
                }
            }
        }

        var keysToRemove = new List<(int TaskId, string NormalizedPath)>();
        foreach (var kvp in _viewedFingerprints)
        {
            if (kvp.Key.TaskId != taskId)
            {
                continue;
            }

            if (!currentFingerprints.TryGetValue(kvp.Key.NormalizedPath, out var currentFingerprint) ||
                !string.Equals(kvp.Value, currentFingerprint, StringComparison.Ordinal))
            {
                keysToRemove.Add(kvp.Key);
            }
        }

        if (keysToRemove.Count == 0)
        {
            return 0;
        }

        foreach (var key in keysToRemove)
        {
            _viewedFingerprints.Remove(key);
        }

        OnViewedStateChanged?.Invoke();
        return keysToRemove.Count;
    }

    /// <summary>
    /// Returns whether any viewed fingerprints are currently recorded for <paramref name="taskId"/>.
    /// </summary>
    public bool HasViewedEntries(int taskId)
    {
        if (taskId <= 0)
        {
            return false;
        }

        foreach (var key in _viewedFingerprints.Keys)
        {
            if (key.TaskId == taskId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Serializes viewed fingerprints for a task to a JSON dictionary for browser storage persistence.
    /// </summary>
    public string ExportTaskStateJson(int taskId)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kvp in _viewedFingerprints)
        {
            if (kvp.Key.TaskId == taskId)
            {
                map[kvp.Key.NormalizedPath] = kvp.Value;
            }
        }

        return JsonSerializer.Serialize(map);
    }

    /// <summary>
    /// Hydrates viewed fingerprints for a task from a previously exported JSON dictionary.
    /// Malformed or oversized JSON payloads are ignored safely and return <c>false</c>.
    /// </summary>
    public bool ImportTaskStateJson(int taskId, string? json)
    {
        if (taskId <= 0 || string.IsNullOrWhiteSpace(json) || json.Length > MaxStorageJsonLength)
        {
            return false;
        }

        Dictionary<string, string?>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed == null || parsed.Count == 0)
        {
            return false;
        }

        var changed = false;
        var importedCount = 0;
        foreach (var kvp in parsed)
        {
            if (importedCount >= MaxEntriesPerTask)
            {
                break;
            }

            var normalizedPath = NormalizeFilePath(kvp.Key);
            if (string.IsNullOrEmpty(normalizedPath) || string.IsNullOrWhiteSpace(kvp.Value))
            {
                continue;
            }

            importedCount++;
            var key = (taskId, normalizedPath);
            if (!_viewedFingerprints.ContainsKey(key))
            {
                _viewedFingerprints[key] = kvp.Value.Trim();
                changed = true;
            }
        }

        if (changed)
        {
            OnViewedStateChanged?.Invoke();
        }

        return changed;
    }
}
