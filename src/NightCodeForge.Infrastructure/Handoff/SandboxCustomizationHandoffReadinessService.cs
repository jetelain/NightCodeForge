using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Evaluates target-machine sandbox customization readiness against either the live SQLite database
/// or a staged <c>.ncf-handoff</c> SQLite snapshot:
/// reports missing keyring secrets and <c>HostDirectory</c> reference mounts that are unbound or absent on disk.
/// </summary>
public sealed class SandboxCustomizationHandoffReadinessService : ISandboxCustomizationHandoffReadinessService
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ISandboxSecretStore _secretStore;
    private readonly IMachineBindingsStore _machineBindingsStore;
    private readonly ILogger<SandboxCustomizationHandoffReadinessService> _logger;
    private readonly Func<string, bool> _directoryExists;

    [ActivatorUtilitiesConstructor]
    public SandboxCustomizationHandoffReadinessService(
        IDbContextFactory<AppDbContext> contextFactory,
        ISandboxSecretStore secretStore,
        IMachineBindingsStore machineBindingsStore,
        ILogger<SandboxCustomizationHandoffReadinessService> logger)
        : this(contextFactory, secretStore, machineBindingsStore, logger, Directory.Exists)
    {
    }

    internal SandboxCustomizationHandoffReadinessService(
        IDbContextFactory<AppDbContext> contextFactory,
        ISandboxSecretStore secretStore,
        IMachineBindingsStore machineBindingsStore,
        ILogger<SandboxCustomizationHandoffReadinessService> logger,
        Func<string, bool> directoryExists)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _machineBindingsStore = machineBindingsStore ?? throw new ArgumentNullException(nameof(machineBindingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _directoryExists = directoryExists ?? throw new ArgumentNullException(nameof(directoryExists));
    }

    public async Task<SandboxCustomizationHandoffReadinessReport> EvaluateCurrentDatabaseAsync(
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await EvaluateContextAsync(context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SandboxCustomizationHandoffReadinessReport> EvaluateSnapshotAsync(
        string sqliteSnapshotPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqliteSnapshotPath);
        if (!File.Exists(sqliteSnapshotPath))
        {
            throw new FileNotFoundException($"SQLite snapshot file was not found at '{sqliteSnapshotPath}'.", sqliteSnapshotPath);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = sqliteSnapshotPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;

        await using var snapshotContext = new AppDbContext(options);
        return await EvaluateContextAsync(snapshotContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SandboxCustomizationHandoffReadinessReport> EvaluateContextAsync(
        AppDbContext context,
        CancellationToken cancellationToken)
    {
        var workspacesById = await context.Workspaces
            .AsNoTracking()
            .ToDictionaryAsync(w => w.Id, cancellationToken)
            .ConfigureAwait(false);

        var secretDefs = await context.SandboxEnvVarDefinitions
            .AsNoTracking()
            .Where(e => e.IsSecret)
            .OrderBy(e => e.WorkspaceId)
            .ThenBy(e => e.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var missingSecrets = new List<MissingSandboxSecretReadinessItem>();
        foreach (var def in secretDefs)
        {
            if (def.WorkspaceId.HasValue)
            {
                if (!workspacesById.TryGetValue(def.WorkspaceId.Value, out var workspace))
                {
                    continue;
                }

                if (!_secretStore.HasWorkspaceSecret(workspace.Uid, def.Name))
                {
                    missingSecrets.Add(new MissingSandboxSecretReadinessItem(
                        def.Uid,
                        def.Name,
                        SandboxSecretScope.Workspace,
                        workspace.Uid,
                        workspace.Name,
                        def.Description));
                }
            }
            else if (!_secretStore.HasGlobalSecret(def.Name))
            {
                missingSecrets.Add(new MissingSandboxSecretReadinessItem(
                    def.Uid,
                    def.Name,
                    SandboxSecretScope.Global,
                    WorkspaceUid: null,
                    WorkspaceName: null,
                    def.Description));
            }
        }

        var hostRefMounts = await context.SandboxReferenceMounts
            .AsNoTracking()
            .Where(m => m.SourceKind == SandboxReferenceSourceKind.HostDirectory)
            .OrderBy(m => m.WorkspaceId)
            .ThenBy(m => m.Alias)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var unboundMounts = new List<UnboundHostReferenceMountReadinessItem>();
        foreach (var mount in hostRefMounts)
        {
            Workspace? owner = null;
            if (mount.WorkspaceId.HasValue && !workspacesById.TryGetValue(mount.WorkspaceId.Value, out owner))
            {
                continue;
            }

            var overridePath = _machineBindingsStore.GetSandboxReferencePath(mount.Uid);
            var effectivePath = !string.IsNullOrWhiteSpace(overridePath) ? overridePath : mount.HostDirectoryPath;

            if (string.IsNullOrWhiteSpace(effectivePath))
            {
                unboundMounts.Add(new UnboundHostReferenceMountReadinessItem(
                    mount.Uid,
                    mount.Alias,
                    owner == null ? SandboxSecretScope.Global : SandboxSecretScope.Workspace,
                    owner?.Uid,
                    owner?.Name,
                    mount.HostDirectoryPath,
                    overridePath,
                    "No host directory path is configured or bound for this machine."));
                continue;
            }

            if (!_directoryExists(effectivePath))
            {
                unboundMounts.Add(new UnboundHostReferenceMountReadinessItem(
                    mount.Uid,
                    mount.Alias,
                    owner == null ? SandboxSecretScope.Global : SandboxSecretScope.Workspace,
                    owner?.Uid,
                    owner?.Name,
                    mount.HostDirectoryPath,
                    overridePath,
                    $"Host directory '{effectivePath}' does not exist on this machine."));
            }
        }

        if (missingSecrets.Count > 0 || unboundMounts.Count > 0)
        {
            _logger.LogInformation(
                "Sandbox customization handoff readiness found {MissingSecretCount} missing secret(s) and {UnboundMountCount} unbound/missing HostDirectory reference mount(s).",
                missingSecrets.Count,
                unboundMounts.Count);
        }

        return new SandboxCustomizationHandoffReadinessReport(missingSecrets, unboundMounts);
    }
}
