using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Data;

/// <summary>
/// EF Core SQLite implementation of <see cref="IAgentProfileSettingsService"/> managing global and
/// dedicated workspace-scoped <see cref="AgentProfile"/> rows.
/// </summary>
public sealed class EfCoreAgentProfileSettingsService : IAgentProfileSettingsService
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<EfCoreAgentProfileSettingsService> _logger;

    public EfCoreAgentProfileSettingsService(
        IDbContextFactory<AppDbContext> contextFactory,
        ILogger<EfCoreAgentProfileSettingsService> logger)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<AgentProfile>> GetGlobalProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.AgentProfiles
            .AsNoTracking()
            .Where(p => p.WorkspaceId == null)
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentProfile>> ReplaceGlobalProfilesAsync(
        IReadOnlyList<AgentProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ValidateProfiles(profiles, workspaceId: null);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await context.AgentProfiles
            .Where(p => p.WorkspaceId == null)
            .ToListAsync(cancellationToken);

        var normalized = profiles.Select(p => NormalizeProfile(p, workspaceId: null)).ToList();
        var incomingIds = normalized.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

        var toRemove = existing.Where(p => !incomingIds.Contains(p.Id)).ToList();
        if (toRemove.Count > 0)
        {
            context.AgentProfiles.RemoveRange(toRemove);
        }

        foreach (var profile in normalized)
        {
            var match = existing.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
            if (match is not null)
            {
                CopyScalarProperties(profile, match);
            }
            else
            {
                context.AgentProfiles.Add(profile);
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Replaced {Count} global agent profile(s).", normalized.Count);
        return normalized;
    }

    public async Task<IReadOnlyList<AgentProfile>> GetWorkspaceProfilesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await EnsureWorkspaceExistsAsync(context, workspaceId, cancellationToken);

        return await context.AgentProfiles
            .AsNoTracking()
            .Where(p => p.WorkspaceId == workspaceId)
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> HasWorkspaceOverridesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await EnsureWorkspaceExistsAsync(context, workspaceId, cancellationToken);

        return await context.AgentProfiles
            .AsNoTracking()
            .AnyAsync(p => p.WorkspaceId == workspaceId, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentProfile>> ReplaceWorkspaceProfilesAsync(
        int workspaceId,
        IReadOnlyList<AgentProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ValidateProfiles(profiles, workspaceId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await EnsureWorkspaceExistsAsync(context, workspaceId, cancellationToken);

        var existing = await context.AgentProfiles
            .Where(p => p.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        var normalized = profiles.Select(p => NormalizeProfile(p, workspaceId)).ToList();
        var incomingIds = normalized.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

        // Guard against colliding with a profile belonging to another workspace or global scope.
        var conflictingIds = await context.AgentProfiles
            .AsNoTracking()
            .Where(p => p.WorkspaceId != workspaceId && incomingIds.Contains(p.Id))
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        if (conflictingIds.Count > 0)
        {
            throw new ArgumentException(
                $"Profile ID(s) already belong to another scope: {string.Join(", ", conflictingIds)}.",
                nameof(profiles));
        }

        var toRemove = existing.Where(p => !incomingIds.Contains(p.Id)).ToList();
        if (toRemove.Count > 0)
        {
            context.AgentProfiles.RemoveRange(toRemove);
        }

        foreach (var profile in normalized)
        {
            var match = existing.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
            if (match is not null)
            {
                CopyScalarProperties(profile, match);
            }
            else
            {
                context.AgentProfiles.Add(profile);
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Replaced {Count} dedicated agent profile(s) for workspace #{WorkspaceId}.", normalized.Count, workspaceId);
        return normalized;
    }

    public async Task ResetWorkspaceProfilesToInheritAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await EnsureWorkspaceExistsAsync(context, workspaceId, cancellationToken);

        var existing = await context.AgentProfiles
            .Where(p => p.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        if (existing.Count > 0)
        {
            context.AgentProfiles.RemoveRange(existing);
            await context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Removed {Count} dedicated agent profile(s) for workspace #{WorkspaceId}; reset to inherit global profiles.", existing.Count, workspaceId);
        }
    }

    private static async Task EnsureWorkspaceExistsAsync(AppDbContext context, int workspaceId, CancellationToken cancellationToken)
    {
        var exists = await context.Workspaces
            .AsNoTracking()
            .AnyAsync(w => w.Id == workspaceId, cancellationToken);
        if (!exists)
        {
            throw new WorkspaceNotFoundException(workspaceId);
        }
    }

    private static void ValidateProfiles(IReadOnlyList<AgentProfile> profiles, int? workspaceId)
    {
        if (profiles.Count == 0)
        {
            throw new ArgumentException("At least one agent profile must be provided.", nameof(profiles));
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (profile is null)
            {
                throw new ArgumentException("Agent profile entries cannot be null.", nameof(profiles));
            }

            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                throw new ArgumentException("Each agent profile must specify a non-empty 'id'.", nameof(profiles));
            }

            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                throw new ArgumentException($"Agent profile '{profile.Id}' must specify a non-empty 'name'.", nameof(profiles));
            }

            var resolvedId = ResolveProfileId(profile.Id, workspaceId);
            if (!seenIds.Add(resolvedId))
            {
                throw new ArgumentException($"Duplicate agent profile id '{resolvedId}'.", nameof(profiles));
            }

            if (!Enum.IsDefined(profile.ThinkingEffort))
            {
                throw new ArgumentException($"Invalid thinkingEffort '{profile.ThinkingEffort}' on profile '{profile.Id}'.", nameof(profiles));
            }

            if (!Enum.IsDefined(profile.Mode))
            {
                throw new ArgumentException($"Invalid mode '{profile.Mode}' on profile '{profile.Id}'.", nameof(profiles));
            }

            if (!Enum.IsDefined(profile.SecurityTier))
            {
                throw new ArgumentException($"Invalid securityTier '{profile.SecurityTier}' on profile '{profile.Id}'.", nameof(profiles));
            }

            if (!Enum.IsDefined(profile.RoutingTarget))
            {
                throw new ArgumentException($"Invalid routingTarget '{profile.RoutingTarget}' on profile '{profile.Id}'.", nameof(profiles));
            }

            if (profile.MaxTurns.HasValue && profile.MaxTurns.Value <= 0)
            {
                throw new ArgumentException($"maxTurns must be positive on profile '{profile.Id}'.", nameof(profiles));
            }

            if (profile.ContextWindowTokens.HasValue && profile.ContextWindowTokens.Value <= 0)
            {
                throw new ArgumentException($"contextWindowTokens must be positive on profile '{profile.Id}'.", nameof(profiles));
            }

            if (profile.Temperature.HasValue && (!double.IsFinite(profile.Temperature.Value) || profile.Temperature.Value < 0 || profile.Temperature.Value > 2))
            {
                throw new ArgumentException($"temperature must be between 0 and 2 on profile '{profile.Id}'.", nameof(profiles));
            }
        }
    }

    private static string ResolveProfileId(string rawId, int? workspaceId)
    {
        var trimmed = rawId.Trim();
        if (!workspaceId.HasValue)
        {
            return trimmed;
        }

        var prefix = $"ws-{workspaceId.Value}:";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : AgentProfile.FormatWorkspaceProfileId(workspaceId.Value, trimmed);
    }

    private static AgentProfile NormalizeProfile(AgentProfile source, int? workspaceId) => new()
    {
        Id = ResolveProfileId(source.Id, workspaceId),
        WorkspaceId = workspaceId,
        Name = source.Name.Trim(),
        HarnessId = string.IsNullOrWhiteSpace(source.HarnessId) ? StandardHarnessIds.Crucible : source.HarnessId.Trim(),
        ModelName = source.ModelName?.Trim() ?? string.Empty,
        ThinkingEffort = source.ThinkingEffort,
        Temperature = source.Temperature,
        HarnessConfigurationJson = source.HarnessConfigurationJson,
        OptimizationFlags = source.OptimizationFlags?.Clone(),
        PermittedTools = source.PermittedTools?.ToList(),
        StageDirectives = source.StageDirectives != null ? new Dictionary<string, string>(source.StageDirectives) : null,
        Mode = source.Mode,
        SecurityTier = source.SecurityTier,
        SystemPrompt = source.SystemPrompt,
        MaxTurns = source.MaxTurns,
        AllowNoTests = source.AllowNoTests,
        ContextWindowTokens = source.ContextWindowTokens,
        RoutingTarget = source.RoutingTarget,
        DifficultyOverrides = source.CloneDifficultyOverrides()
    };

    private static void CopyScalarProperties(AgentProfile source, AgentProfile target)
    {
        target.WorkspaceId = source.WorkspaceId;
        target.Name = source.Name;
        target.HarnessId = source.HarnessId;
        target.ModelName = source.ModelName;
        target.ThinkingEffort = source.ThinkingEffort;
        target.Temperature = source.Temperature;
        target.HarnessConfigurationJson = source.HarnessConfigurationJson;
        target.OptimizationFlags = source.OptimizationFlags;
        target.PermittedTools = source.PermittedTools;
        target.StageDirectives = source.StageDirectives;
        target.Mode = source.Mode;
        target.SecurityTier = source.SecurityTier;
        target.SystemPrompt = source.SystemPrompt;
        target.MaxTurns = source.MaxTurns;
        target.AllowNoTests = source.AllowNoTests;
        target.ContextWindowTokens = source.ContextWindowTokens;
        target.RoutingTarget = source.RoutingTarget;
        target.DifficultyOverrides = source.DifficultyOverrides;
    }
}
