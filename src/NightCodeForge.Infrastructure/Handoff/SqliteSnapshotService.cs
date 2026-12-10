using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Performs atomic WAL-consolidated SQLite snapshots via <c>VACUUM INTO</c> and
/// non-pooled inspection so Windows file handles never remain locked.
/// </summary>
public sealed class SqliteSnapshotService : ISqliteSnapshotService
{
    private readonly ILogger<SqliteSnapshotService> _logger;

    public SqliteSnapshotService(ILogger<SqliteSnapshotService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task CreateSnapshotAsync(
        string sourceConnectionString,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionString))
        {
            throw new ArgumentException("Source SQLite connection string cannot be empty.", nameof(sourceConnectionString));
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("Destination snapshot path cannot be empty.", nameof(destinationPath));
        }

        var fullDestination = Path.GetFullPath(destinationPath);
        var destinationDir = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrWhiteSpace(destinationDir))
        {
            Directory.CreateDirectory(destinationDir);
        }

        if (File.Exists(fullDestination))
        {
            File.Delete(fullDestination);
        }

        var builder = new SqliteConnectionStringBuilder(sourceConnectionString)
        {
            Pooling = false
        };

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException("SQLite connection string does not specify a DataSource.");
        }

        var escapedPath = fullDestination.Replace("'", "''", StringComparison.Ordinal);

        try
        {
            await using var connection = new SqliteConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var busyCmd = connection.CreateCommand();
            busyCmd.CommandText = $"PRAGMA busy_timeout = {AppDbContext.SqliteBusyTimeoutSeconds * 1000};";
            await busyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var vacuumCmd = connection.CreateCommand();
            vacuumCmd.CommandText = $"VACUUM INTO '{escapedPath}';";
            await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }

        _logger.LogInformation("Created WAL-consolidated SQLite snapshot at '{SnapshotPath}'.", fullDestination);
    }

    public async Task<SqliteSnapshotInspection> InspectSnapshotAsync(
        string snapshotPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath))
        {
            throw new ArgumentException("Snapshot path cannot be empty.", nameof(snapshotPath));
        }

        var fullPath = Path.GetFullPath(snapshotPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"SQLite snapshot '{fullPath}' does not exist.", fullPath);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        try
        {
            await using var connection = new SqliteConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var latestMigrationId = await ReadLatestMigrationIdAsync(connection, cancellationToken).ConfigureAwait(false);
            var hasLocalRoutingProfiles = await DetectLocalRoutingProfilesAsync(connection, cancellationToken).ConfigureAwait(false);
            var isPaused = await ReadOperationsIsPausedAsync(connection, cancellationToken).ConfigureAwait(false);
            var workspaceCount = await ReadScalarIntAsync(connection, "SELECT COUNT(*) FROM Workspaces;", cancellationToken).ConfigureAwait(false);
            var taskCount = await ReadScalarIntAsync(connection, "SELECT COUNT(*) FROM Tasks;", cancellationToken).ConfigureAwait(false);

            return new SqliteSnapshotInspection(
                LatestEfMigrationId: latestMigrationId,
                HasLocalRoutingProfiles: hasLocalRoutingProfiles,
                IsOperationsPaused: isPaused,
                WorkspaceCount: workspaceCount,
                TaskCount: taskCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    public IReadOnlySet<string> GetKnownEfMigrationIds()
    {
        var ids = typeof(AppDbContext).Assembly
            .GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>())
            .Where(attr => attr != null && !string.IsNullOrWhiteSpace(attr.Id))
            .Select(attr => attr!.Id)
            .ToHashSet(StringComparer.Ordinal);

        return ids;
    }

    private static async Task<string> ReadLatestMigrationIdAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory';";
        var hasHistory = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!hasHistory)
        {
            return string.Empty;
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string ?? string.Empty;
    }

    private static async Task<bool> DetectLocalRoutingProfilesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'AgentProfiles';";
        var hasTable = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!hasTable)
        {
            return false;
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT RoutingTarget, DifficultyOverrides FROM AgentProfiles;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0) && reader.GetInt32(0) == (int)OllamaRoutingTarget.Local)
            {
                return true;
            }

            if (!reader.IsDBNull(1))
            {
                var json = reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var overrides = JsonSerializer.Deserialize<Dictionary<TaskDifficulty, DifficultyStageOverride>>(json);
                    if (overrides != null && overrides.Values.Any(ov => ov != null && ov.RoutingTarget == OllamaRoutingTarget.Local))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static async Task<bool> ReadOperationsIsPausedAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SystemSettings';";
        var hasTable = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        if (!hasTable)
        {
            return false;
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Value FROM SystemSettings WHERE Key = @key LIMIT 1;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@key";
        p.Value = HandoffConstants.OperationsIsPausedSettingKey;
        cmd.Parameters.Add(p);

        var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return bool.TryParse(raw, out var parsed) && parsed;
    }

    private static async Task<int> ReadScalarIntAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result == null || result is DBNull ? 0 : Convert.ToInt32(result);
    }
}
