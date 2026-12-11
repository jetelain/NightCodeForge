using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Handoff;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public sealed class HandoffStartupCoordinatorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_startup_swap_{Guid.NewGuid():N}");

    public HandoffStartupCoordinatorTests()
    {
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

    private sealed class StubPathResolver(string wksRoot) : IWorkspacePathResolver
    {
        public string GetAgentWorkspaceRootPath(int workspaceId) => Path.Combine(wksRoot, workspaceId.ToString());
        public string GetAgentWorkingClonePath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "clone");
        public string GetAgentWorktreePath(int workspaceId, int taskId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), $"task-{taskId}");
        public string GetAttachmentsPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "attachments");
        public string GetWorkspaceMemoryPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "memory");
        public string GetHostRemoteUrl(string repositoryPath) => repositoryPath;
        public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath) => relativeOrContainerPath;
        public string GetWslDistributionName() => "Ubuntu";
        public string GetWslUserName() => "dev";
        public string ToHostPath(string path) => path;
        public string ToHostPath(string path, string? wslDistribution) => path;
    }

    private static async Task<string> CreateSnapshotDatabaseAsync(string path, Guid wsUid, string oldRepoPath, bool withTaskAndStaleJobId)
    {
        var connStr = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        await using (var db = new AppDbContext(options))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace
            {
                Uid = wsUid,
                Name = "Imported Project",
                RepositoryPath = oldRepoPath,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.ContainerSandbox,
                UseWslForContainers = true,
                WslDistribution = "OldDistro"
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            if (withTaskAndStaleJobId)
            {
                db.Tasks.Add(new ForgeTask
                {
                    WorkspaceId = ws.Id,
                    Title = "Carried Task",
                    Description = "Resume on Laptop",
                    LastHangfireJobId = "stale-job-999"
                });
            }

            db.SystemSettings.Add(new SystemSetting
            {
                Key = HandoffConstants.OperationsIsPausedSettingKey,
                Value = "False",
                UpdatedAt = DateTimeOffset.UtcNow
            });

            await db.SaveChangesAsync();
        }

        SqliteConnection.ClearAllPools();
        return connStr;
    }

    [Fact]
    public async Task ApplyAndFinalizePendingSwap_ReplacesExistingDbWithBackup_ClearsHangfire_RemapsBindings_AndActivatesOwnership()
    {
        var contentRoot = Path.Combine(_tempDir, "laptop-app");
        var stagingDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot), "run-1");
        Directory.CreateDirectory(stagingDir);

        var wsUid = Guid.NewGuid();
        var stagedSnapshotPath = Path.Combine(stagingDir, "nightcodeforge.db");
        await CreateSnapshotDatabaseAsync(stagedSnapshotPath, wsUid, @"D:\Desktop\OldRepo", withTaskAndStaleJobId: true);

        // Existing target DB + Hangfire DB + sidecars + Standby ownership
        var targetDbPath = Path.Combine(contentRoot, "nightcodeforge.db");
        var targetConn = await CreateSnapshotDatabaseAsync(targetDbPath, Guid.NewGuid(), @"C:\Laptop\Old", withTaskAndStaleJobId: false);
        var hangfireDbPath = Path.Combine(contentRoot, "nightcodeforge_hangfire.db");
        var hangfireConn = new SqliteConnectionStringBuilder { DataSource = hangfireDbPath, Pooling = false }.ConnectionString;
        await File.WriteAllTextAsync(hangfireDbPath, "old-hangfire");
        await File.WriteAllTextAsync(hangfireDbPath + "-wal", "wal");
        await File.WriteAllTextAsync(hangfireDbPath + "-shm", "shm");

        var ownershipStore = new FileInstanceOwnershipStore(contentRoot);
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "desktop", "laptop");

        var newLocalRepoPath = Path.Combine(_tempDir, "laptop-repos", "ImportedProject");
        Directory.CreateDirectory(newLocalRepoPath);
        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        bindingsStore.UpsertWorkspaceBinding(wsUid, new WorkspaceMachineBinding
        {
            RepositoryPath = newLocalRepoPath,
            UseWslForContainers = true,
            WslDistribution = "Ubuntu-24.04"
        });

        var bundleId = Guid.NewGuid();
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, new HandoffPendingApplyMarker
        {
            BundleId = bundleId,
            StagedDatabasePath = stagedSnapshotPath,
            KeepPaused = true,
            SourceMachineName = "DESKTOP-RIG",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1,
            HasLocalRoutingProfiles = true
        });

        // Phase 1: Pre-build file swap
        var appliedMarker = await HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
            contentRoot,
            targetConn,
            hangfireConn,
            isShowcaseEnabled: false,
            NullLogger.Instance);

        Assert.NotNull(appliedMarker);
        Assert.False(File.Exists(hangfireDbPath));
        Assert.False(File.Exists(hangfireDbPath + "-wal"));
        Assert.False(File.Exists(hangfireDbPath + "-shm"));
        Assert.NotEmpty(Directory.GetFiles(contentRoot, "nightcodeforge.db.pre-handoff-*.bak"));

        // Phase 2: Post-build DB finalization
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(targetConn).Options;
        var pathResolver = new StubPathResolver(Path.Combine(_tempDir, "wks"));
        await using (var db = new AppDbContext(dbOptions))
        {
            await HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                contentRoot,
                appliedMarker!,
                db,
                bindingsStore,
                pathResolver,
                ownershipStore,
                NullLogger.Instance);

            var ws = await db.Workspaces.SingleAsync();
            Assert.Equal(Path.GetFullPath(newLocalRepoPath), ws.RepositoryPath);
            Assert.Equal("Ubuntu-24.04", ws.WslDistribution);
            Assert.Equal(pathResolver.GetAgentWorkingClonePath(ws.Id), ws.Ext4MirrorPath);

            var task = await db.Tasks.SingleAsync();
            Assert.Null(task.LastHangfireJobId);

            var pausedSetting = await db.SystemSettings.SingleAsync(s => s.Key == HandoffConstants.OperationsIsPausedSettingKey);
            Assert.Equal("True", pausedSetting.Value);
        }

        Assert.Equal(InstanceOwnershipState.Active, ownershipStore.GetCurrent().State);
        Assert.Null(HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));
        Assert.False(File.Exists(stagedSnapshotPath));

        var banner = HandoffStartupCoordinator.TryReadPostImportBanner(contentRoot);
        Assert.NotNull(banner);
        Assert.Equal(bundleId, banner!.BundleId);
        Assert.True(banner.HasLocalRoutingProfiles);
        Assert.True(banner.KeptPaused);
    }

    [Fact]
    public async Task ApplyPendingFileSwap_BootstrapsNoDatabase_AndBypassesShowcaseMode()
    {
        var contentRoot = Path.Combine(_tempDir, "fresh-app");
        var stagingDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot), "run-fresh");
        Directory.CreateDirectory(stagingDir);

        var wsUid = Guid.NewGuid();
        var stagedSnapshotPath = Path.Combine(stagingDir, "nightcodeforge.db");
        await CreateSnapshotDatabaseAsync(stagedSnapshotPath, wsUid, @"D:\Desktop\Repo", withTaskAndStaleJobId: false);

        var targetDbPath = Path.Combine(contentRoot, "data", "nightcodeforge.db");
        var targetConn = new SqliteConnectionStringBuilder { DataSource = targetDbPath, Pooling = false }.ConnectionString;

        HandoffStartupCoordinator.WritePendingMarker(contentRoot, new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = stagedSnapshotPath,
            KeepPaused = true,
            SourceMachineName = "DESKTOP",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        });

        // Showcase Mode must completely ignore pending swap markers
        var showcaseResult = await HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
            contentRoot,
            targetConn,
            hangfireDbConnectionString: null,
            isShowcaseEnabled: true,
            NullLogger.Instance);
        Assert.Null(showcaseResult);
        Assert.False(File.Exists(targetDbPath));
        Assert.NotNull(HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));

        // Live non-showcase mode bootstraps NoDatabase directory & swaps cleanly
        var liveMarker = await HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
            contentRoot,
            targetConn,
            hangfireDbConnectionString: null,
            isShowcaseEnabled: false,
            NullLogger.Instance);
        Assert.NotNull(liveMarker);
        Assert.True(File.Exists(targetDbPath));
    }

    [Theory]
    [InlineData("RELATIVE_ESCAPE")]
    [InlineData("ABSOLUTE_EXTERNAL")]
    public async Task ApplyAndFinalizePendingSwap_RejectsStagedDatabasePathOutsideStagingRoot(string pathKind)
    {
        var contentRoot = Path.Combine(_tempDir, "sec-app");
        var stagingDir = HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot);
        Directory.CreateDirectory(stagingDir);

        var relativeEscape = Path.Combine("..", "outside", "escape.db");
        var externalDb = pathKind == "ABSOLUTE_EXTERNAL"
            ? Path.Combine(_tempDir, "abs-outside", "escape.db")
            : Path.GetFullPath(Path.Combine(stagingDir, relativeEscape));
        Directory.CreateDirectory(Path.GetDirectoryName(externalDb)!);
        var wsUid = Guid.NewGuid();
        await CreateSnapshotDatabaseAsync(externalDb, wsUid, @"D:\Desktop\Repo", withTaskAndStaleJobId: false);
        var sentinelFile = Path.Combine(Path.GetDirectoryName(externalDb)!, "keep-me.txt");
        await File.WriteAllTextAsync(sentinelFile, "important");

        var targetDbPath = Path.Combine(contentRoot, "nightcodeforge.db");
        var targetConn = new SqliteConnectionStringBuilder { DataSource = targetDbPath, Pooling = false }.ConnectionString;

        var marker = new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = pathKind == "ABSOLUTE_EXTERNAL"
                ? externalDb
                : Path.Combine(stagingDir, relativeEscape),
            KeepPaused = true,
            SourceMachineName = "DESKTOP",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        };
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, marker);

        await Assert.ThrowsAsync<HandoffSecurityException>(() =>
            HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
                contentRoot,
                targetConn,
                hangfireDbConnectionString: null,
                isShowcaseEnabled: false,
                NullLogger.Instance));

        Assert.False(File.Exists(targetDbPath));
        Assert.True(File.Exists(sentinelFile));

        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        bindingsStore.UpsertWorkspaceBinding(wsUid, new WorkspaceMachineBinding { RepositoryPath = _tempDir });
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = externalDb, Pooling = false }.ConnectionString).Options;
        await using var db = new AppDbContext(dbOptions);
        await Assert.ThrowsAsync<HandoffSecurityException>(() =>
            HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                contentRoot,
                marker,
                db,
                bindingsStore,
                new StubPathResolver(Path.Combine(_tempDir, "wks")),
                new FileInstanceOwnershipStore(contentRoot),
                NullLogger.Instance));

        Assert.True(File.Exists(sentinelFile));
    }

    [Fact]
    public async Task FinalizePendingImport_WhenOwnershipActivationThrows_PreservesMarkerAndStagedSnapshot()
    {
        var contentRoot = Path.Combine(_tempDir, "retry-app");
        var stagingDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot), "run-retry");
        Directory.CreateDirectory(stagingDir);

        var wsUid = Guid.NewGuid();
        var stagedSnapshotPath = Path.Combine(stagingDir, "nightcodeforge.db");
        var targetConn = await CreateSnapshotDatabaseAsync(stagedSnapshotPath, wsUid, @"D:\Desktop\Repo", withTaskAndStaleJobId: false);

        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        bindingsStore.UpsertWorkspaceBinding(wsUid, new WorkspaceMachineBinding { RepositoryPath = _tempDir });

        var marker = new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = stagedSnapshotPath,
            KeepPaused = true,
            SourceMachineName = "DESKTOP",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        };
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, marker);

        var failingOwnership = new Mock<IInstanceOwnershipStore>();
        failingOwnership.Setup(o => o.ReclaimOwnership()).Throws(new IOException("Simulated disk lock"));

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(targetConn).Options;
        await using var db = new AppDbContext(dbOptions);
        await Assert.ThrowsAsync<IOException>(() =>
            HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                contentRoot,
                marker,
                db,
                bindingsStore,
                new StubPathResolver(Path.Combine(_tempDir, "wks")),
                failingOwnership.Object,
                NullLogger.Instance));

        Assert.NotNull(HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));
        Assert.True(File.Exists(stagedSnapshotPath));
    }

    [Fact]
    public async Task FinalizePendingImport_WhenWorkspaceBindingMissing_ThrowsHandoffBindingException_AndLeavesOwnershipUntouched()
    {
        var contentRoot = Path.Combine(_tempDir, "missing-binding-app");
        var stagingDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot), "run-missing");
        Directory.CreateDirectory(stagingDir);

        var wsUid = Guid.NewGuid();
        var stagedSnapshotPath = Path.Combine(stagingDir, "nightcodeforge.db");
        var targetConn = await CreateSnapshotDatabaseAsync(stagedSnapshotPath, wsUid, @"D:\Desktop\Repo", withTaskAndStaleJobId: false);

        var ownershipStore = new FileInstanceOwnershipStore(contentRoot);
        ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "desktop", "laptop");

        var marker = new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = stagedSnapshotPath,
            KeepPaused = true,
            SourceMachineName = "DESKTOP",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        };
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, marker);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(targetConn).Options;
        await using var db = new AppDbContext(dbOptions);
        var ex = await Assert.ThrowsAsync<HandoffBindingException>(() =>
            HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                contentRoot,
                marker,
                db,
                new FileMachineBindingsStore(contentRoot),
                new StubPathResolver(Path.Combine(_tempDir, "wks")),
                ownershipStore,
                NullLogger.Instance));

        Assert.Contains(wsUid.ToString(), ex.Message);
        Assert.Equal(InstanceOwnershipState.Standby, ownershipStore.GetCurrent().State);
        Assert.NotNull(HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));
    }

    [Fact]
    public async Task FinalizePendingImport_KeepPausedFalse_ClearsSymlinkAttachments_AndCleansTargetSidecars()
    {
        var contentRoot = Path.Combine(_tempDir, "resume-app");
        var stagingDir = Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot), "run-resume");
        Directory.CreateDirectory(stagingDir);

        var wsUid = Guid.NewGuid();
        var stagedSnapshotPath = Path.Combine(stagingDir, "nightcodeforge.db");
        var stagedConn = await CreateSnapshotDatabaseAsync(stagedSnapshotPath, wsUid, @"D:\Desktop\Repo", withTaskAndStaleJobId: false);
        var stagedOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(stagedConn).Options;
        await using (var dbSeed = new AppDbContext(stagedOptions))
        {
            var ws = await dbSeed.Workspaces.SingleAsync();
            var task = new ForgeTask { WorkspaceId = ws.Id, Title = "T1", Description = "D1" };
            dbSeed.Tasks.Add(task);
            await dbSeed.SaveChangesAsync();
            dbSeed.TaskAttachments.Add(new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "Doc",
                Slug = "doc",
                RelativePath = "doc.txt",
                MediaType = "text/plain",
                Sha256 = "abc",
                SizeBytes = 3,
                IsSymlink = true
            });
            await dbSeed.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        var targetDbPath = Path.Combine(contentRoot, "nightcodeforge.db");
        await File.WriteAllTextAsync(targetDbPath, "old-db");
        await File.WriteAllTextAsync(targetDbPath + "-wal", "wal");
        await File.WriteAllTextAsync(targetDbPath + "-shm", "shm");
        await File.WriteAllTextAsync(targetDbPath + "-journal", "journal");
        var targetConn = new SqliteConnectionStringBuilder { DataSource = targetDbPath, Pooling = false }.ConnectionString;

        var marker = new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = stagedSnapshotPath,
            KeepPaused = false,
            SourceMachineName = "DESKTOP",
            BundleCreatedAtUtc = DateTimeOffset.UtcNow,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        };
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, marker);
        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        bindingsStore.UpsertWorkspaceBinding(wsUid, new WorkspaceMachineBinding { RepositoryPath = _tempDir });

        await HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(contentRoot, targetConn, null, false, NullLogger.Instance);
        Assert.False(File.Exists(targetDbPath + "-wal"));
        Assert.False(File.Exists(targetDbPath + "-shm"));
        Assert.False(File.Exists(targetDbPath + "-journal"));

        var targetOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(targetConn).Options;
        await using (var db = new AppDbContext(targetOptions))
        {
            await HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                contentRoot,
                marker,
                db,
                bindingsStore,
                new StubPathResolver(Path.Combine(_tempDir, "wks")),
                new FileInstanceOwnershipStore(contentRoot),
                NullLogger.Instance);

            var paused = await db.SystemSettings.SingleAsync(s => s.Key == HandoffConstants.OperationsIsPausedSettingKey);
            Assert.Equal("False", paused.Value);
            var attachment = await db.TaskAttachments.SingleAsync();
            Assert.False(attachment.IsSymlink);
        }
    }

    [Fact]
    public async Task CoordinatorHelpers_HandleCorruptMarker_MissingStagedDb_ClearPending_CorruptBanner_AndDismiss()
    {
        var contentRoot = Path.Combine(_tempDir, "helpers-app");
        var stagingDir = HandoffStartupCoordinator.GetStagingDirectoryPath(contentRoot);
        Directory.CreateDirectory(stagingDir);

        // Corrupt pending marker
        var markerPath = HandoffStartupCoordinator.GetPendingMarkerPath(contentRoot);
        await File.WriteAllTextAsync(markerPath, "{bad json");
        Assert.Throws<HandoffConfigurationException>(() => HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));

        // Missing staged DB
        var missingDb = Path.Combine(stagingDir, "run-missing", "nightcodeforge.db");
        HandoffStartupCoordinator.WritePendingMarker(contentRoot, new HandoffPendingApplyMarker
        {
            BundleId = Guid.NewGuid(),
            StagedDatabasePath = missingDb,
            KeepPaused = true
        });
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
                contentRoot,
                $"Data Source={Path.Combine(contentRoot, "nightcodeforge.db")};",
                null,
                false,
                NullLogger.Instance));

        // ClearPendingApplyIfPresent cleans marker and staged directory
        Directory.CreateDirectory(Path.GetDirectoryName(missingDb)!);
        await File.WriteAllTextAsync(missingDb, "staged-bytes");
        HandoffStartupCoordinator.ClearPendingApplyIfPresent(contentRoot, NullLogger.Instance);
        Assert.Null(HandoffStartupCoordinator.TryReadPendingMarker(contentRoot));
        Assert.False(File.Exists(missingDb));

        // Corrupt banner fails open & Dismiss removes valid banner
        var bannerPath = HandoffStartupCoordinator.GetPostImportBannerPath(contentRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(bannerPath)!);
        await File.WriteAllTextAsync(bannerPath, "{corrupt");
        var logger = new Mock<ILogger>();
        Assert.Null(HandoffStartupCoordinator.TryReadPostImportBanner(contentRoot, logger.Object));

        HandoffStartupCoordinator.WritePostImportBanner(contentRoot, new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        });
        Assert.NotNull(HandoffStartupCoordinator.TryReadPostImportBanner(contentRoot, logger.Object));
        HandoffStartupCoordinator.DismissPostImportBanner(contentRoot, logger.Object);
        Assert.Null(HandoffStartupCoordinator.TryReadPostImportBanner(contentRoot, logger.Object));
    }
}
