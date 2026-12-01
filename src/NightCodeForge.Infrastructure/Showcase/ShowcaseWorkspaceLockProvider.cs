using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Decorator over <see cref="IWorkspaceLockProvider"/> that surfaces overlay-defined concurrency locks
/// in <see cref="GetActiveLocks"/> while blocking destructive emergency lock releases in showcase mode.
/// </summary>
public sealed class ShowcaseWorkspaceLockProvider : IWorkspaceLockProvider
{
    private readonly WorkspaceLockProvider _inner;
    private readonly IShowcaseOverlayProvider _overlayProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ShowcaseWorkspaceLockProvider> _logger;

    public ShowcaseWorkspaceLockProvider(
        WorkspaceLockProvider inner,
        IShowcaseOverlayProvider overlayProvider,
        TimeProvider timeProvider,
        ILogger<ShowcaseWorkspaceLockProvider> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _overlayProvider = overlayProvider ?? throw new ArgumentNullException(nameof(overlayProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IDisposable> AcquireLockAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        _inner.AcquireLockAsync(workspaceId, cancellationToken);

    public bool TryAcquireLock(int workspaceId, out IDisposable? lockReleaser) =>
        _inner.TryAcquireLock(workspaceId, out lockReleaser);

    public Task<(bool Acquired, IDisposable? LockReleaser)> TryAcquireLockAsync(int workspaceId, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _inner.TryAcquireLockAsync(workspaceId, timeout, cancellationToken);

    public Task<IDisposable> AcquireTaskLockAsync(int workspaceId, int taskId, CancellationToken cancellationToken = default) =>
        _inner.AcquireTaskLockAsync(workspaceId, taskId, cancellationToken);

    public bool TryAcquireTaskLock(int workspaceId, int taskId, out IDisposable? lockReleaser) =>
        _inner.TryAcquireTaskLock(workspaceId, taskId, out lockReleaser);

    public Task<(bool Acquired, IDisposable? LockReleaser)> TryAcquireTaskLockAsync(int workspaceId, int taskId, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _inner.TryAcquireTaskLockAsync(workspaceId, taskId, timeout, cancellationToken);

    public bool IsTaskLocked(int workspaceId, int taskId) =>
        _inner.IsTaskLocked(workspaceId, taskId) ||
        GetOverlayLocks().Any(l => l.WorkspaceId == workspaceId && l.TaskId == taskId);

    public IReadOnlyList<ActiveLockSnapshot> GetActiveLocks()
    {
        var liveLocks = _inner.GetActiveLocks();
        var overlayLocks = GetOverlayLocks();
        if (overlayLocks.Count == 0)
        {
            return liveLocks;
        }

        if (liveLocks.Count == 0)
        {
            return overlayLocks;
        }

        var merged = new List<ActiveLockSnapshot>(liveLocks.Count + overlayLocks.Count);
        merged.AddRange(liveLocks);
        foreach (var overlayLock in overlayLocks)
        {
            var duplicate = liveLocks.Any(l =>
                l.WorkspaceId == overlayLock.WorkspaceId &&
                l.TaskId == overlayLock.TaskId &&
                string.Equals(l.LockType, overlayLock.LockType, StringComparison.OrdinalIgnoreCase));
            if (!duplicate)
            {
                merged.Add(overlayLock);
            }
        }
        return merged;
    }

    public bool EmergencyRelease(int workspaceId, int? taskId = null)
    {
        _logger.LogWarning("Suppressed EmergencyRelease lock for Workspace #{WorkspaceId} (TaskId: {TaskId}) in showcase mode.", workspaceId, taskId);
        return false;
    }

    public void EmergencyReleaseAll()
    {
        _logger.LogWarning("Suppressed EmergencyReleaseAll locks in showcase mode.");
    }

    private IReadOnlyList<ActiveLockSnapshot> GetOverlayLocks()
    {
        var overlayLocks = _overlayProvider.CurrentOverlay?.DevQueue?.ActiveLocks;
        if (overlayLocks == null || overlayLocks.Count == 0)
        {
            return Array.Empty<ActiveLockSnapshot>();
        }

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var results = new List<ActiveLockSnapshot>(overlayLocks.Count);
        foreach (var entry in overlayLocks)
        {
            var defaultAcquired = utcNow.AddMinutes(-1);
            var acquiredAt = ShowcaseTimestampParser.ResolveUtc(
                entry.AcquiredAt,
                entry.AcquiredAtOffsetSeconds,
                utcNow,
                defaultAcquired);
            var duration = entry.DurationHeldSeconds.HasValue
                ? TimeSpan.FromSeconds(Math.Max(0.0, entry.DurationHeldSeconds.Value))
                : (utcNow > acquiredAt ? utcNow - acquiredAt : TimeSpan.Zero);
            var lockType = string.IsNullOrWhiteSpace(entry.LockType)
                ? (entry.TaskId.HasValue ? WorkspaceLockTypes.TaskExclusive : WorkspaceLockTypes.WorkspaceExclusive)
                : entry.LockType;

            results.Add(new ActiveLockSnapshot(
                WorkspaceId: entry.WorkspaceId,
                TaskId: entry.TaskId,
                LockType: lockType,
                AcquiredAt: acquiredAt,
                DurationHeld: duration));
        }

        return results;
    }
}
