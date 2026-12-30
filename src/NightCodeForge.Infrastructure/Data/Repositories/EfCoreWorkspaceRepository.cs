using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Data.Repositories;

/// <summary>
/// EF Core SQLite implementation of IWorkspaceRepository creating short-lived AppDbContext instances on demand.
/// </summary>
public class EfCoreWorkspaceRepository : IWorkspaceRepository
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;

    public EfCoreWorkspaceRepository(IDbContextFactory<AppDbContext> contextFactory)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    public async Task<Workspace?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Workspaces
            .AsNoTracking()
            .AsSplitQuery()
            .Include(w => w.AgentProfiles)
            .Include(w => w.Tasks)
            .FirstOrDefaultAsync(w => w.Id == id, cancellationToken);
    }

    public async Task<Workspace?> GetByUidAsync(Guid uid, CancellationToken cancellationToken = default)
    {
        if (uid == Guid.Empty)
        {
            return null;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Workspaces
            .AsNoTracking()
            .AsSplitQuery()
            .Include(w => w.AgentProfiles)
            .Include(w => w.Tasks)
            .FirstOrDefaultAsync(w => w.Uid == uid, cancellationToken);
    }

    public async Task<IReadOnlyList<Workspace>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Workspaces
            .AsNoTracking()
            .Include(w => w.AgentProfiles)
            .ToListAsync(cancellationToken);
    }

    public async Task<Workspace> CreateAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.Uid == Guid.Empty)
        {
            workspace.Uid = Guid.NewGuid();
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.Workspaces.Add(workspace);
        await context.SaveChangesAsync(cancellationToken);
        return workspace;
    }

    public async Task UpdateAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await context.Workspaces.FindAsync(new object[] { workspace.Id }, cancellationToken);
        if (existing != null)
        {
            var originalUid = existing.Uid;
            var persistedUid = originalUid != Guid.Empty
                ? originalUid
                : (workspace.Uid != Guid.Empty ? workspace.Uid : Guid.NewGuid());
            var existingSettings = existing.GitHubSettings;
            var incomingSettings = workspace.GitHubSettings ?? new GitHubIntegrationSettings();
            var existingTriagedNumbers = existingSettings?.TriagedIssueNumbers;
            context.Entry(existing).CurrentValues.SetValues(workspace);
            existing.Uid = persistedUid;
            workspace.Uid = persistedUid;
            context.Entry(existing).Property(w => w.Uid).IsModified = persistedUid != originalUid;
            if (!GitHubIntegrationSettings.HasRepositoryChanged(existingSettings, incomingSettings))
            {
                incomingSettings.MergeTriagedIssueNumbers(existingTriagedNumbers);
            }
            else
            {
                incomingSettings.TriagedIssueNumbers = [];
            }
            workspace.GitHubSettings = incomingSettings;
            existing.GitHubSettings = incomingSettings;
            context.Entry(existing).Property(w => w.GitHubSettings).IsModified = true;
            await SyncAgentProfilesAsync(context, workspace, existing, cancellationToken);
        }
        else
        {
            if (workspace.Uid == Guid.Empty)
            {
                workspace.Uid = Guid.NewGuid();
            }

            context.Workspaces.Update(workspace);
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task SyncAgentProfilesAsync(
        AppDbContext context,
        Workspace workspace,
        Workspace trackedWorkspace,
        CancellationToken cancellationToken)
    {
        if (workspace.AgentProfiles == null || workspace.AgentProfiles.Count == 0)
        {
            return;
        }

        var profileIds = workspace.AgentProfiles
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (profileIds.Count > 0)
        {
            var existingProfiles = await context.AgentProfiles
                .Where(p => p.WorkspaceId == workspace.Id || profileIds.Contains(p.Id))
                .ToListAsync(cancellationToken);

            var profilesToRemove = existingProfiles
                .Where(p => p.WorkspaceId == workspace.Id && !profileIds.Contains(p.Id))
                .ToList();

            if (profilesToRemove.Count > 0)
            {
                context.AgentProfiles.RemoveRange(profilesToRemove);
            }
        }

        foreach (var profile in workspace.AgentProfiles.ToList())
        {
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                continue;
            }

            profile.WorkspaceId ??= workspace.Id;
            var existingProfile = context.AgentProfiles.Local.FirstOrDefault(p =>
                string.Equals(p.Id, profile.Id, StringComparison.Ordinal));

            if (existingProfile != null)
            {
                if (!ReferenceEquals(existingProfile, profile))
                {
                    context.Entry(existingProfile).CurrentValues.SetValues(profile);
                    existingProfile.DifficultyOverrides = profile.CloneDifficultyOverrides();
                }
                existingProfile.Workspace = trackedWorkspace;
            }
            else
            {
                profile.Workspace = trackedWorkspace;
                context.AgentProfiles.Add(profile);
            }
        }
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var workspace = await context.Workspaces.FindAsync(new object[] { id }, cancellationToken);
        if (workspace != null)
        {
            if (workspace.Uid != Guid.Empty)
            {
                var dependentRefMounts = await context.SandboxReferenceMounts
                    .Where(m => m.SourceKind == SandboxReferenceSourceKind.WorkspaceClone && m.TargetWorkspaceUid == workspace.Uid)
                    .ToListAsync(cancellationToken);

                if (dependentRefMounts.Count > 0)
                {
                    context.SandboxReferenceMounts.RemoveRange(dependentRefMounts);
                }
            }

            context.Workspaces.Remove(workspace);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<AgentProfile?> GetEffectiveAgentProfileAsync(int? workspaceId, string stageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stageId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        if (workspaceId.HasValue)
        {
            var dedicatedList = await context.AgentProfiles
                .AsNoTracking()
                .Where(p => p.WorkspaceId == workspaceId.Value)
                .ToListAsync(cancellationToken);

            var dedicated = dedicatedList.FirstOrDefault(p => p.MatchesStage(stageId, workspaceId.Value));

            if (dedicated != null)
            {
                return dedicated;
            }
        }

        var globalList = await context.AgentProfiles
            .AsNoTracking()
            .Where(p => p.WorkspaceId == null)
            .ToListAsync(cancellationToken);

        return globalList.FirstOrDefault(p => p.MatchesStage(stageId));
    }

    public async Task<AgentProfile?> GetEffectiveAgentProfileAsync(int? workspaceId, string stageId, TaskDifficulty difficulty, CancellationToken cancellationToken = default)
    {
        var baseProfile = await GetEffectiveAgentProfileAsync(workspaceId, stageId, cancellationToken);
        if (baseProfile == null || difficulty == TaskDifficulty.Standard)
        {
            return baseProfile;
        }

        return baseProfile.ResolveForDifficulty(difficulty);
    }

    public async Task<IReadOnlyList<AgentProfile>> GetGlobalAgentProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.AgentProfiles
            .AsNoTracking()
            .Where(p => p.WorkspaceId == null)
            .ToListAsync(cancellationToken);
    }
}
