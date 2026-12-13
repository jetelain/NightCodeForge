using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Showcase implementation of <see cref="IOperationsControlService"/> that always reports active,
/// non-paused operations with zero deferred tasks so pause banners never appear in showcase captures.
/// </summary>
public sealed class ShowcaseOperationsControlService : IOperationsControlService
{
    private readonly ILogger<ShowcaseOperationsControlService> _logger;

    public ShowcaseOperationsControlService(ILogger<ShowcaseOperationsControlService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsPaused => false;
    public OperationsReclaimStatus ReclaimStatus => OperationsReclaimStatus.Idle;
    public string? LastReclaimError => null;

#pragma warning disable CS0067 // Event required by IOperationsControlService; showcase state is immutable.
    public event Action<bool>? OnOperationsStateChanged;
#pragma warning restore CS0067

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<bool> PauseOperationsAsync(
        string reason = "User initiated pause (Gamer / Dedicated Workload Mode)",
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed PauseOperationsAsync in showcase mode (Reason: {Reason}).", reason);
        return Task.FromResult(false);
    }

    public Task<bool> ResumeOperationsAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed ResumeOperationsAsync in showcase mode.");
        return Task.FromResult(false);
    }

    public Task<int> GetDeferredTaskCountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
}
