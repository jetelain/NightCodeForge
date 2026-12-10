namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Background maintenance service that purges abandoned Ideation Draft tasks older than the configured TTL.
/// </summary>
public interface IIdeationDraftPruningService
{
    /// <summary>
    /// Purges unpromoted <see cref="Domain.TaskOverallStatus.Draft"/> tasks whose creation and update timestamps
    /// are older than the TTL, provided they are not referenced by active non-Draft tasks.
    /// </summary>
    /// <returns>The number of pruned Draft tasks.</returns>
    Task<int> PruneExpiredDraftsAsync(CancellationToken cancellationToken = default);
}
