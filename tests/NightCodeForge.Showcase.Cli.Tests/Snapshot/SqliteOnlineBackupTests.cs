using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Tests.Snapshot;

public class SqliteOnlineBackupTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteOnlineBackupTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BackupReadOnly_AgainstWalDatabaseWithActiveConnection_LeavesSourceUntouchedAndCopiesWalFrames()
    {
        var sourceDbPath = Path.Combine(_tempDir, "live.db");
        var destDbPath = Path.Combine(_tempDir, "bundle", "nightcodeforge.db");

        var sourceOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        await using (var initDb = new AppDbContext(sourceOptions))
        {
            await initDb.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace { Name = "Live WAL Workspace", RepositoryPath = "/repo/live" };
            initDb.Workspaces.Add(ws);
            await initDb.SaveChangesAsync();
            initDb.Tasks.Add(new ForgeTask { WorkspaceId = ws.Id, Title = "Initial Task" });
            await initDb.SaveChangesAsync();
        }

        // Open an active read-write WAL connection and insert a row that stays in the WAL (-wal) without full checkpoint
        await using var activeWriter = new SqliteConnection($"Data Source={sourceDbPath};Pooling=False;");
        await activeWriter.OpenAsync();
        await using (var cmd = activeWriter.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO Tasks (WorkspaceId, Title, Description, Status, MergeMode, BaseBranch, FeatureBranch, CreatedAt, UpdatedAt, Priority, Origin, HasExecutionRun, MaxExecutedStageOrder, Difficulty, IsWaitingForHuman, IsDeferredByPause, CurrentStageId, Version) " +
                              "SELECT Id, 'WAL Uncheckpointed Task', 'In WAL', 2, 1, 'main', 'feature/wal', '2026-11-30T10:00:00Z', '2026-11-30T10:00:00Z', 2, 0, 0, 0, 1, 0, 0, '', 1 FROM Workspaces LIMIT 1;";
            await cmd.ExecuteNonQueryAsync();
        }

        var walPath = $"{sourceDbPath}-wal";
        var shmPath = $"{sourceDbPath}-shm";
        Assert.True(File.Exists(walPath));
        Assert.True(new FileInfo(walPath).Length > 0);

        var walLengthBefore = new FileInfo(walPath).Length;
        var dbHashBefore = ComputeSha256Shared(sourceDbPath);
        var walHashBefore = ComputeSha256Shared(walPath);
        var dbMtimeBefore = File.GetLastWriteTimeUtc(sourceDbPath);
        var walMtimeBefore = File.GetLastWriteTimeUtc(walPath);

        SqliteOnlineBackupService.BackupReadOnly(sourceDbPath, destDbPath);

        // Source .db and -wal must remain byte-for-byte identical (SQLite only updates its volatile -shm read-mark slot)
        Assert.Equal(dbHashBefore, ComputeSha256Shared(sourceDbPath));
        Assert.Equal(walHashBefore, ComputeSha256Shared(walPath));
        Assert.Equal(walLengthBefore, new FileInfo(walPath).Length);
        Assert.Equal(dbMtimeBefore, File.GetLastWriteTimeUtc(sourceDbPath));
        Assert.Equal(walMtimeBefore, File.GetLastWriteTimeUtc(walPath));
        Assert.True(File.Exists(shmPath));

        // Active writer must still be able to commit subsequent WAL writes uninterrupted
        await using (var postBackupCmd = activeWriter.CreateCommand())
        {
            postBackupCmd.CommandText = "INSERT INTO Tasks (WorkspaceId, Title, Description, Status, MergeMode, BaseBranch, FeatureBranch, CreatedAt, UpdatedAt, Priority, Origin, HasExecutionRun, MaxExecutedStageOrder, Difficulty, IsWaitingForHuman, IsDeferredByPause, CurrentStageId, Version) " +
                                        "SELECT Id, 'Post Backup Live Write', 'Still writable', 2, 1, 'main', 'feature/post', '2026-11-30T10:05:00Z', '2026-11-30T10:05:00Z', 2, 0, 0, 0, 1, 0, 0, '', 1 FROM Workspaces LIMIT 1;";
            await postBackupCmd.ExecuteNonQueryAsync();
        }

        // Destination backup must contain both committed and uncheckpointed WAL rows
        var destOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={destDbPath};Pooling=False;")
            .Options;
        await using var verifyDb = new AppDbContext(destOptions);
        var titles = await verifyDb.Tasks.Select(t => t.Title).ToListAsync();
        Assert.Contains("Initial Task", titles);
        Assert.Contains("WAL Uncheckpointed Task", titles);
    }

    private static string ComputeSha256Shared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }
}
