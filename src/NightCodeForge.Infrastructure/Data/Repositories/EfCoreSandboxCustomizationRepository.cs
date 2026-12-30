using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Data.Repositories;

/// <summary>
/// EF Core SQLite implementation of <see cref="ISandboxCustomizationRepository"/> creating short-lived
/// <see cref="AppDbContext"/> instances on demand and enforcing all domain validation invariants before persistence.
/// </summary>
public sealed class EfCoreSandboxCustomizationRepository : ISandboxCustomizationRepository
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;

    public EfCoreSandboxCustomizationRepository(IDbContextFactory<AppDbContext> contextFactory)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    public async Task<IReadOnlyList<SandboxEnvVarDefinition>> GetGlobalEnvVarsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .Where(e => e.WorkspaceId == null)
            .OrderBy(e => e.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SandboxEnvVarDefinition>> GetWorkspaceEnvVarsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId)
            .OrderBy(e => e.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxEnvVarDefinition?> GetEnvVarByUidAsync(Guid uid, CancellationToken cancellationToken = default)
    {
        if (uid == Guid.Empty)
        {
            return null;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Uid == uid, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxEnvVarDefinition?> GetEnvVarByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxEnvVarDefinition> AddEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        SandboxCustomizationValidator.ValidateEnvVarDefinition(definition);

        if (definition.Uid == Guid.Empty)
        {
            definition.Uid = Guid.NewGuid();
        }

        var now = DateTime.UtcNow;
        definition.CreatedAt = now;
        definition.UpdatedAt = now;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        if (definition.WorkspaceId.HasValue)
        {
            var exists = await context.Workspaces
                .AsNoTracking()
                .AnyAsync(w => w.Id == definition.WorkspaceId.Value, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                throw new SandboxCustomizationNotFoundException($"Workspace #{definition.WorkspaceId.Value} was not found.");
            }
        }

        var duplicateExists = await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .AnyAsync(
                e => e.WorkspaceId == definition.WorkspaceId && e.NormalizedName == definition.NormalizedName,
                cancellationToken)
            .ConfigureAwait(false);
        if (duplicateExists)
        {
            var scopeLabel = definition.WorkspaceId.HasValue ? $"workspace #{definition.WorkspaceId.Value}" : "global catalog";
            throw new SandboxCustomizationValidationException(
                $"Duplicate environment variable name (case-insensitive) '{definition.Name}' already exists in {scopeLabel}.");
        }

        context.SandboxEnvVarDefinitions.Add(definition);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return definition;
    }

    public async Task<SandboxEnvVarDefinition> UpdateEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        SandboxCustomizationValidator.ValidateEnvVarDefinition(definition);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var existing = await context.SandboxEnvVarDefinitions
            .FirstOrDefaultAsync(e => e.Id == definition.Id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Sandbox environment variable #{definition.Id} was not found.");

        var duplicateExists = await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .AnyAsync(
                e => e.Id != existing.Id &&
                     e.WorkspaceId == existing.WorkspaceId &&
                     e.NormalizedName == definition.NormalizedName,
                cancellationToken)
            .ConfigureAwait(false);
        if (duplicateExists)
        {
            var scopeLabel = existing.WorkspaceId.HasValue ? $"workspace #{existing.WorkspaceId.Value}" : "global catalog";
            throw new SandboxCustomizationValidationException(
                $"Duplicate environment variable name (case-insensitive) '{definition.Name}' already exists in {scopeLabel}.");
        }

        existing.Name = definition.Name;
        existing.NormalizedName = definition.NormalizedName;
        existing.PlainValue = definition.PlainValue;
        existing.IsSecret = definition.IsSecret;
        existing.ExposurePolicy = definition.ExposurePolicy;
        existing.AllowInReadOnlyIdeation = definition.AllowInReadOnlyIdeation;
        existing.Description = definition.Description;
        existing.UpdatedAt = DateTime.UtcNow;

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return existing;
    }

    /// <summary>
    /// Deletes a sandbox environment variable definition by ID.
    /// Callers managing secret definitions must separately delete the corresponding entry from <see cref="Core.Interfaces.ISandboxSecretStore"/>.
    /// </summary>
    public async Task DeleteEnvVarAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await context.SandboxEnvVarDefinitions
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (existing == null)
        {
            return;
        }

        context.SandboxEnvVarDefinitions.Remove(existing);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkspaceSandboxEnvVarBinding>> GetWorkspaceEnvVarBindingsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.WorkspaceSandboxEnvVarBindings
            .AsNoTracking()
            .Include(b => b.EnvVarDefinition)
            .Where(b => b.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<WorkspaceSandboxEnvVarBinding> UpsertWorkspaceEnvVarBindingAsync(
        int workspaceId,
        int envVarDefinitionId,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var workspaceExists = await context.Workspaces
            .AsNoTracking()
            .AnyAsync(w => w.Id == workspaceId, cancellationToken)
            .ConfigureAwait(false);
        if (!workspaceExists)
        {
            throw new SandboxCustomizationNotFoundException($"Workspace #{workspaceId} was not found.");
        }

        var def = await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == envVarDefinitionId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Sandbox environment variable #{envVarDefinitionId} was not found.");

        if (def.WorkspaceId.HasValue)
        {
            throw new SandboxCustomizationValidationException(
                $"Environment variable '{def.Name}' is workspace-scoped and cannot be bound via a global binding.");
        }

        var existing = await context.WorkspaceSandboxEnvVarBindings
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspaceId && b.EnvVarDefinitionId == envVarDefinitionId, cancellationToken)
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;
        if (existing != null)
        {
            existing.IsEnabled = isEnabled;
            existing.UpdatedAt = now;
        }
        else
        {
            existing = new WorkspaceSandboxEnvVarBinding
            {
                WorkspaceId = workspaceId,
                EnvVarDefinitionId = envVarDefinitionId,
                IsEnabled = isEnabled,
                CreatedAt = now,
                UpdatedAt = now
            };
            context.WorkspaceSandboxEnvVarBindings.Add(existing);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return existing;
    }

    public async Task DeleteWorkspaceEnvVarBindingAsync(int workspaceId, int envVarDefinitionId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await context.WorkspaceSandboxEnvVarBindings
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspaceId && b.EnvVarDefinitionId == envVarDefinitionId, cancellationToken)
            .ConfigureAwait(false);
        if (existing == null)
        {
            return;
        }

        context.WorkspaceSandboxEnvVarBindings.Remove(existing);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SandboxReferenceMount>> GetGlobalReferenceMountsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxReferenceMounts
            .AsNoTracking()
            .Where(m => m.WorkspaceId == null)
            .OrderBy(m => m.Alias)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SandboxReferenceMount>> GetWorkspaceReferenceMountsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxReferenceMounts
            .AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId)
            .OrderBy(m => m.Alias)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxReferenceMount?> GetReferenceMountByUidAsync(Guid uid, CancellationToken cancellationToken = default)
    {
        if (uid == Guid.Empty)
        {
            return null;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxReferenceMounts
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Uid == uid, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxReferenceMount?> GetReferenceMountByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.SandboxReferenceMounts
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == id, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SandboxReferenceMount> AddReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mount);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        Guid? ownerWorkspaceUid = null;
        if (mount.WorkspaceId.HasValue)
        {
            var owner = await context.Workspaces
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == mount.WorkspaceId.Value, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace #{mount.WorkspaceId.Value} was not found.");
            ownerWorkspaceUid = owner.Uid;
        }

        SandboxCustomizationValidator.ValidateReferenceMount(mount, ownerWorkspaceUid);

        if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
        {
            var targetExists = await context.Workspaces
                .AsNoTracking()
                .AnyAsync(w => w.Uid == mount.TargetWorkspaceUid!.Value, cancellationToken)
                .ConfigureAwait(false);
            if (!targetExists)
            {
                throw new SandboxCustomizationNotFoundException(
                    $"Target workspace with Uid '{mount.TargetWorkspaceUid}' was not found.");
            }
        }

        var duplicateExists = await context.SandboxReferenceMounts
            .AsNoTracking()
            .AnyAsync(
                m => m.WorkspaceId == mount.WorkspaceId && m.NormalizedAlias == mount.NormalizedAlias,
                cancellationToken)
            .ConfigureAwait(false);
        if (duplicateExists)
        {
            var scopeLabel = mount.WorkspaceId.HasValue ? $"workspace #{mount.WorkspaceId.Value}" : "global catalog";
            throw new SandboxCustomizationValidationException(
                $"Duplicate reference mount alias (case-insensitive) '{mount.Alias}' already exists in {scopeLabel}.");
        }

        if (mount.Uid == Guid.Empty)
        {
            mount.Uid = Guid.NewGuid();
        }

        var now = DateTime.UtcNow;
        mount.CreatedAt = now;
        mount.UpdatedAt = now;

        context.SandboxReferenceMounts.Add(mount);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return mount;
    }

    public async Task<SandboxReferenceMount> UpdateReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mount);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var existing = await context.SandboxReferenceMounts
            .FirstOrDefaultAsync(m => m.Id == mount.Id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Sandbox reference mount #{mount.Id} was not found.");

        Guid? ownerWorkspaceUid = null;
        if (existing.WorkspaceId.HasValue)
        {
            var owner = await context.Workspaces
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == existing.WorkspaceId.Value, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new SandboxCustomizationNotFoundException($"Workspace #{existing.WorkspaceId.Value} was not found.");
            ownerWorkspaceUid = owner.Uid;
        }

        SandboxCustomizationValidator.ValidateReferenceMount(mount, ownerWorkspaceUid);

        if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone)
        {
            var targetExists = await context.Workspaces
                .AsNoTracking()
                .AnyAsync(w => w.Uid == mount.TargetWorkspaceUid!.Value, cancellationToken)
                .ConfigureAwait(false);
            if (!targetExists)
            {
                throw new SandboxCustomizationNotFoundException(
                    $"Target workspace with Uid '{mount.TargetWorkspaceUid}' was not found.");
            }
        }

        var duplicateExists = await context.SandboxReferenceMounts
            .AsNoTracking()
            .AnyAsync(
                m => m.Id != existing.Id &&
                     m.WorkspaceId == existing.WorkspaceId &&
                     m.NormalizedAlias == mount.NormalizedAlias,
                cancellationToken)
            .ConfigureAwait(false);
        if (duplicateExists)
        {
            var scopeLabel = existing.WorkspaceId.HasValue ? $"workspace #{existing.WorkspaceId.Value}" : "global catalog";
            throw new SandboxCustomizationValidationException(
                $"Duplicate reference mount alias (case-insensitive) '{mount.Alias}' already exists in {scopeLabel}.");
        }

        if (!existing.WorkspaceId.HasValue)
        {
            var boundEntries = await context.WorkspaceSandboxReferenceBindings
                .AsNoTracking()
                .Include(b => b.Workspace)
                .Where(b => b.ReferenceMountId == existing.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var binding in boundEntries)
            {
                if (binding.Workspace == null)
                {
                    continue;
                }

                if (mount.SourceKind == SandboxReferenceSourceKind.WorkspaceClone &&
                    mount.TargetWorkspaceUid.HasValue &&
                    mount.TargetWorkspaceUid.Value == binding.Workspace.Uid)
                {
                    throw new SandboxCustomizationValidationException(
                        $"Updating global WorkspaceClone reference mount '{mount.Alias}' would create a self-reference for bound workspace #{binding.WorkspaceId}.");
                }

                if (binding.AliasOverride == null)
                {
                    var localAliases = await context.SandboxReferenceMounts
                        .AsNoTracking()
                        .Where(m => m.WorkspaceId == binding.WorkspaceId)
                        .Select(m => m.Alias)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var siblingAliases = await context.WorkspaceSandboxReferenceBindings
                        .AsNoTracking()
                        .Include(b => b.ReferenceMount)
                        .Where(b => b.WorkspaceId == binding.WorkspaceId && b.ReferenceMountId != existing.Id)
                        .Select(b => b.AliasOverride ?? b.ReferenceMount!.Alias)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var allEffectiveAliases = localAliases
                        .Concat(siblingAliases)
                        .Append(mount.Alias);

                    SandboxCustomizationValidator.ValidateNoCaseInsensitiveAliasCollisions(
                        allEffectiveAliases,
                        $"workspace #{binding.WorkspaceId} effective reference mounts");
                }
            }
        }

        existing.Alias = mount.Alias;
        existing.NormalizedAlias = mount.NormalizedAlias;
        existing.SourceKind = mount.SourceKind;
        existing.TargetWorkspaceUid = mount.TargetWorkspaceUid;
        existing.HostDirectoryPath = mount.HostDirectoryPath;
        existing.Description = mount.Description;
        existing.UpdatedAt = DateTime.UtcNow;

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return existing;
    }

    /// <summary>
    /// Deletes a sandbox reference mount definition by ID.
    /// Callers deleting a <see cref="SandboxReferenceSourceKind.HostDirectory"/> mount must separately prune
    /// its <c>Uid</c> from <see cref="Core.Handoff.IMachineBindingsStore"/> via <c>RemoveSandboxReferencePath</c>.
    /// </summary>
    public async Task DeleteReferenceMountAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await context.SandboxReferenceMounts
            .FirstOrDefaultAsync(m => m.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (existing == null)
        {
            return;
        }

        context.SandboxReferenceMounts.Remove(existing);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkspaceSandboxReferenceBinding>> GetWorkspaceReferenceBindingsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.WorkspaceSandboxReferenceBindings
            .AsNoTracking()
            .Include(b => b.ReferenceMount)
            .Where(b => b.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<WorkspaceSandboxReferenceBinding> UpsertWorkspaceReferenceBindingAsync(
        int workspaceId,
        int referenceMountId,
        string? aliasOverride,
        string? descriptionOverride,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var workspace = await context.Workspaces
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Workspace #{workspaceId} was not found.");

        var mount = await context.SandboxReferenceMounts
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == referenceMountId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SandboxCustomizationNotFoundException($"Sandbox reference mount #{referenceMountId} was not found.");

        var existing = await context.WorkspaceSandboxReferenceBindings
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspaceId && b.ReferenceMountId == referenceMountId, cancellationToken)
            .ConfigureAwait(false);

        var candidate = existing ?? new WorkspaceSandboxReferenceBinding
        {
            WorkspaceId = workspaceId,
            ReferenceMountId = referenceMountId,
            CreatedAt = DateTime.UtcNow
        };
        candidate.AliasOverride = aliasOverride;
        candidate.DescriptionOverride = descriptionOverride;

        SandboxCustomizationValidator.ValidateReferenceBinding(candidate, mount, workspace.Uid);

        var effectiveAlias = candidate.AliasOverride ?? mount.Alias;
        var otherBindings = await context.WorkspaceSandboxReferenceBindings
            .AsNoTracking()
            .Include(b => b.ReferenceMount)
            .Where(b => b.WorkspaceId == workspaceId && b.ReferenceMountId != referenceMountId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var localAliases = await context.SandboxReferenceMounts
            .AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId)
            .Select(m => m.Alias)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var allEffectiveAliases = localAliases
            .Concat(otherBindings.Select(b => b.AliasOverride ?? b.ReferenceMount!.Alias))
            .Append(effectiveAlias);

        SandboxCustomizationValidator.ValidateNoCaseInsensitiveAliasCollisions(
            allEffectiveAliases,
            $"workspace #{workspaceId} effective reference mounts");

        candidate.UpdatedAt = DateTime.UtcNow;
        if (existing == null)
        {
            context.WorkspaceSandboxReferenceBindings.Add(candidate);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return candidate;
    }

    public async Task DeleteWorkspaceReferenceBindingAsync(int workspaceId, int referenceMountId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await context.WorkspaceSandboxReferenceBindings
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspaceId && b.ReferenceMountId == referenceMountId, cancellationToken)
            .ConfigureAwait(false);
        if (existing == null)
        {
            return;
        }

        context.WorkspaceSandboxReferenceBindings.Remove(existing);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> DeleteReferenceMountsTargetingWorkspaceAsync(Guid targetWorkspaceUid, CancellationToken cancellationToken = default)
    {
        if (targetWorkspaceUid == Guid.Empty)
        {
            return 0;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var dependents = await context.SandboxReferenceMounts
            .Where(m => m.SourceKind == SandboxReferenceSourceKind.WorkspaceClone && m.TargetWorkspaceUid == targetWorkspaceUid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (dependents.Count == 0)
        {
            return 0;
        }

        context.SandboxReferenceMounts.RemoveRange(dependents);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return dependents.Count;
    }
}
