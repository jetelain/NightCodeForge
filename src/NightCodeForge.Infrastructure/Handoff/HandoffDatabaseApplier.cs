using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Applies staged/imported SQLite database file swaps cleanly (handling NoDatabase, FreshEmptyDatabase,
/// NonEmptyDatabase backups, Hangfire DB reset, workspace binding remapping, and ownership activation).
/// </summary>
public sealed class HandoffDatabaseApplier : IHandoffDatabaseApplier
{
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<HandoffDatabaseApplier> _logger;

    public HandoffDatabaseApplier(
        IWorkspacePathResolver pathResolver,
        IInstanceOwnershipStore ownershipStore,
        ILogger<HandoffDatabaseApplier> logger)
    {
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<string?> ApplyDatabaseFileSwapAsync(
        string stagedSnapshotPath,
        string targetDbConnectionString,
        string? hangfireDbConnectionString,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(stagedSnapshotPath))
        {
            throw new ArgumentException("Staged snapshot path cannot be empty.", nameof(stagedSnapshotPath));
        }

        var fullStagedPath = Path.GetFullPath(stagedSnapshotPath);
        if (!File.Exists(fullStagedPath))
        {
            throw new FileNotFoundException($"Staged handoff SQLite snapshot '{fullStagedPath}' does not exist.", fullStagedPath);
        }

        var targetDbPath = ExtractSqliteDataSourcePath(targetDbConnectionString);
        var targetDir = Path.GetDirectoryName(targetDbPath);
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        SqliteConnection.ClearAllPools();

        string? backupPath = null;
        if (File.Exists(targetDbPath))
        {
            await TryCheckpointWalAsync(targetDbPath, cancellationToken).ConfigureAwait(false);
            var stamp = DateTime.UtcNow.ToString(HandoffConstants.PreHandoffBackupTimestampFormat);
            backupPath = $"{targetDbPath}{string.Format(HandoffConstants.PreHandoffBackupSuffixFormat, stamp)}";
            File.Copy(targetDbPath, backupPath, overwrite: true);
        }

        var tempSwapPath = $"{targetDbPath}.{Guid.NewGuid():N}.swap";
        try
        {
            File.Copy(fullStagedPath, tempSwapPath, overwrite: true);
            DeleteSqliteSidecars(targetDbPath);
            File.Move(tempSwapPath, targetDbPath, overwrite: true);
            DeleteSqliteSidecars(targetDbPath);
        }
        finally
        {
            if (File.Exists(tempSwapPath))
            {
                try
                {
                    File.Delete(tempSwapPath);
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Best-effort cleanup failed for temporary swap file '{TempSwapPath}'.", tempSwapPath);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(hangfireDbConnectionString))
        {
            var hangfirePath = ExtractSqliteDataSourcePath(hangfireDbConnectionString);
            DeleteSqliteFileAndSidecars(hangfirePath);
        }

        SqliteConnection.ClearAllPools();
        _logger.LogInformation("Applied handoff SQLite database swap to '{TargetDbPath}' (Backup: '{BackupPath}').", targetDbPath, backupPath ?? "none");
        return backupPath;
    }

    private async Task TryCheckpointWalAsync(string targetDbPath, CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = targetDbPath,
            Pooling = false
        };

        try
        {
            await using var connection = new SqliteConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not checkpoint WAL on '{TargetDbPath}' before pre-handoff backup; continuing with file copy.", targetDbPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    public async Task FinalizeImportedDatabaseAsync(
        string targetDbConnectionString,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding> bindings,
        bool keepPaused,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        var targetDbPath = ExtractSqliteDataSourcePath(targetDbConnectionString);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = targetDbPath,
            Pooling = false
        };

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(builder.ConnectionString, sqliteOptions =>
            {
                sqliteOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                sqliteOptions.CommandTimeout(AppDbContext.SqliteBusyTimeoutSeconds);
            })
            .Options;

        try
        {
            await using var db = new AppDbContext(options);
            await db.EnsureDatabaseCreatedAndWalAsync(cancellationToken).ConfigureAwait(false);

            var workspaces = await db.Workspaces.ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var ws in workspaces)
            {
                if (!bindings.TryGetValue(ws.Uid, out var binding))
                {
                    continue;
                }

                ws.RepositoryPath = Path.GetFullPath(binding.RepositoryPath);
                ws.UseWslForContainers = binding.UseWslForContainers;
                ws.WslDistribution = string.IsNullOrWhiteSpace(binding.WslDistribution)
                    ? null
                    : binding.WslDistribution.Trim();

                ws.Ext4MirrorPath = ws.ExecutionMode == ExecutionMode.ContainerSandbox || ws.UseWslForContainers
                    ? _pathResolver.GetAgentWorkingClonePath(ws.Id)
                    : null;
            }

            var tasksWithStaleJobIds = await db.Tasks
                .Where(t => t.LastHangfireJobId != null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var task in tasksWithStaleJobIds)
            {
                task.LastHangfireJobId = null;
            }

            var symlinkAttachments = await db.TaskAttachments
                .Where(a => a.IsSymlink)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var attachment in symlinkAttachments)
            {
                attachment.IsSymlink = false;
            }

            var pausedSetting = await db.SystemSettings
                .FirstOrDefaultAsync(s => s.Key == HandoffConstants.OperationsIsPausedSettingKey, cancellationToken)
                .ConfigureAwait(false);
            var pausedValue = keepPaused.ToString();
            if (pausedSetting != null)
            {
                pausedSetting.Value = pausedValue;
                pausedSetting.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = HandoffConstants.OperationsIsPausedSettingKey,
                    Value = pausedValue,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }

        _ownershipStore.ReclaimOwnership();
        _logger.LogInformation("Finalized imported handoff database '{TargetDbPath}' (KeepPaused={KeepPaused}).", targetDbPath, keepPaused);
    }

    private static string ExtractSqliteDataSourcePath(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException("SQLite connection string does not specify a DataSource.");
        }

        return Path.GetFullPath(builder.DataSource);
    }

    private static void DeleteSqliteSidecars(string dbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = dbPath + suffix;
            if (File.Exists(sidecar))
            {
                File.Delete(sidecar);
            }
        }
    }

    private static void DeleteSqliteFileAndSidecars(string dbPath)
    {
        DeleteSqliteSidecars(dbPath);
        if (File.Exists(dbPath))
        {
            File.Delete(dbPath);
        }
    }
}
