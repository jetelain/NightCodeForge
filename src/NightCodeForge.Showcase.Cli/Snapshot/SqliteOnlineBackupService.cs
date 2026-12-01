using Microsoft.Data.Sqlite;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Non-destructively copies a live SQLite database (including active WAL frames) using SQLite's
/// online backup API while opening the source strictly read-only.
/// </summary>
public static class SqliteOnlineBackupService
{
    private const string DeleteJournalMode = "delete";

    public static void BackupReadOnly(string sourceDbPath, string destinationDbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDbPath);

        var fullSource = Path.GetFullPath(sourceDbPath);
        var fullDest = Path.GetFullPath(destinationDbPath);

        if (!File.Exists(fullSource))
        {
            throw new ShowcaseCliException($"Source SQLite database was not found: '{fullSource}'.");
        }

        if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
        {
            throw new ShowcaseCliException($"Destination showcase database path must differ from source database '{fullSource}'.");
        }

        var destDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        DeleteExistingSqliteFiles(fullDest);

        var sourceConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullSource,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var destConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullDest,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        using (var sourceConn = new SqliteConnection(sourceConnStr))
        using (var destConn = new SqliteConnection(destConnStr))
        {
            sourceConn.Open();
            destConn.Open();
            sourceConn.BackupDatabase(destConn);
        }

        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Checkpoints WAL frames into the bundle database and switches journal mode to DELETE so the
    /// bundle SQLite file is a single self-contained file without WAL/SHM sidecars.
    /// </summary>
    public static async Task CheckpointAndCompactBundleAsync(string bundleDbPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDbPath);

        var fullPath = Path.GetFullPath(bundleDbPath);
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        await using (var conn = new SqliteConnection(connStr))
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using (var checkpointCmd = conn.CreateCommand())
            {
                checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await using var reader = await checkpointCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var busy = reader.GetInt32(0);
                    if (busy != 0)
                    {
                        throw new ShowcaseCliException(
                            $"SQLite WAL checkpoint for '{fullPath}' reported busy={busy}; an open connection is still holding a lock.");
                    }
                }
            }

            await using (var modeCmd = conn.CreateCommand())
            {
                modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
                var resultMode = (await modeCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
                if (!string.Equals(resultMode, DeleteJournalMode, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ShowcaseCliException(
                        $"Failed to switch SQLite journal_mode to DELETE for '{fullPath}' (actual: '{resultMode ?? "<null>"}').");
                }
            }

            // Reclaim free pages after pruning large live databases so the bundle stays compact.
            await using (var vacuumCmd = conn.CreateCommand())
            {
                vacuumCmd.CommandText = "VACUUM;";
                await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        SqliteConnection.ClearAllPools();
    }

    private static void DeleteExistingSqliteFiles(string dbPath)
    {
        foreach (var candidate in new[] { dbPath, $"{dbPath}-wal", $"{dbPath}-shm", $"{dbPath}-journal" })
        {
            if (File.Exists(candidate))
            {
                File.Delete(candidate);
            }
        }
    }
}
