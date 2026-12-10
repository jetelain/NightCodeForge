using System.Collections.Concurrent;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Thread-safe allowlist mapping generated handoff bundle IDs to local archive paths
/// for authenticated browser download via <c>/api/handoff/bundles/{bundleId}</c>.
/// </summary>
public sealed class HandoffDownloadRegistry
{
    private readonly ConcurrentDictionary<Guid, (string FilePath, string FileName)> _entries = new();

    public void Register(Guid bundleId, string filePath, string fileName)
    {
        if (bundleId == Guid.Empty)
        {
            throw new ArgumentException("Bundle ID cannot be empty.", nameof(bundleId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        _entries[bundleId] = (Path.GetFullPath(filePath), Path.GetFileName(fileName));
    }

    public bool TryGet(Guid bundleId, out string filePath, out string fileName)
    {
        if (_entries.TryGetValue(bundleId, out var entry) && File.Exists(entry.FilePath))
        {
            filePath = entry.FilePath;
            fileName = entry.FileName;
            return true;
        }

        filePath = string.Empty;
        fileName = string.Empty;
        return false;
    }
}
