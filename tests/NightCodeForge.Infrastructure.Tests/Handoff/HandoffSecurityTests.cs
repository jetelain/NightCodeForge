using System.Diagnostics;
using NightCodeForge.Core.Security;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Tests.Git;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class HandoffSecurityTests : IDisposable
{
    private sealed class TestPathResolver(string wksRoot) : IWorkspacePathResolver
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

    private readonly string _tempDir;

    public HandoffSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_sec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            TestGitRepository.DeleteDirectorySafe(_tempDir);
        }
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData(@"workspaces\file.txt")]
    [InlineData("workspaces/\0evil.txt")]
    [InlineData("~/secret")]
    public async Task InspectBundleAsync_RejectsZipSlipAndMalformedEntryPaths(string maliciousEntryPath)
    {
        var zipPath = Path.Combine(_tempDir, $"zipslip_{Guid.NewGuid():N}.ncf-handoff");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifest = new HandoffManifest
            {
                BundleId = Guid.NewGuid(),
                LatestEfMigrationId = AppDbContext.AddWorkspaceUidMigrationId
            };
            var m = zip.CreateEntry(HandoffConstants.ManifestEntryName);
            using (var ms = m.Open())
            {
                ms.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)));
            }

            var bad = zip.CreateEntry(maliciousEntryPath);
            using var bs = bad.Open();
            bs.Write("pwn"u8);
        }

        var engine = CreateEngine(_tempDir);
        await Assert.ThrowsAsync<HandoffSecurityException>(() => engine.InspectBundleAsync(zipPath));
    }

    [Fact]
    public async Task InspectBundleAsync_RejectsDuplicateCaseCollidingEntries()
    {
        var zipPath = Path.Combine(_tempDir, "dup.ncf-handoff");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifest = new HandoffManifest { BundleId = Guid.NewGuid(), LatestEfMigrationId = AppDbContext.AddWorkspaceUidMigrationId };
            using (var ms = zip.CreateEntry(HandoffConstants.ManifestEntryName).Open())
            {
                ms.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)));
            }

            using (var e1 = zip.CreateEntry("db/nightcodeforge.db").Open()) e1.Write("a"u8);
            using (var e2 = zip.CreateEntry("DB/nightcodeforge.db").Open()) e2.Write("b"u8);
        }

        var engine = CreateEngine(_tempDir);
        await Assert.ThrowsAsync<HandoffSecurityException>(() => engine.InspectBundleAsync(zipPath));
    }

    [Fact]
    public async Task InspectBundleAsync_RejectsTamperedSha256AndByteSizeMismatch()
    {
        var zipPath = Path.Combine(_tempDir, "tampered.ncf-handoff");
        var payload = "original-db-bytes"u8.ToArray();
        var originalSha = HandoffSecurityGuards.ComputeSha256Hex(payload);

        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifest = new HandoffManifest
            {
                BundleId = Guid.NewGuid(),
                LatestEfMigrationId = AppDbContext.AddWorkspaceUidMigrationId,
                Entries = [new HandoffManifestEntry(HandoffConstants.DatabaseEntryPath, payload.Length, originalSha)]
            };
            using (var ms = zip.CreateEntry(HandoffConstants.ManifestEntryName).Open())
            {
                ms.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)));
            }

            using var dbEntry = zip.CreateEntry(HandoffConstants.DatabaseEntryPath).Open();
            // Same length, tampered content -> SHA-256 mismatch
            dbEntry.Write("tampered-db-bytes"u8);
        }

        var engine = CreateEngine(_tempDir);
        await Assert.ThrowsAsync<HandoffIntegrityException>(() => engine.InspectBundleAsync(zipPath, verifyChecksums: true));
    }

    [Theory]
    [InlineData("https://user:ghp_secretToken123456@github.com/org/repo.git", "https://github.com/org/repo.git")]
    [InlineData("https://x-access-token:tok123@github.com/org/repo.git", "https://github.com/org/repo.git")]
    [InlineData("https://github.com/org/repo.git", "https://github.com/org/repo.git")]
    [InlineData("git@github.com:org/repo.git", "git@github.com:org/repo.git")]
    public void SanitizeRemoteUrl_StripsEmbeddedHttpCredentials_AndPreservesCleanUrls(string rawUrl, string expected)
    {
        var sanitized = HandoffSecurityGuards.SanitizeRemoteUrl(rawUrl, "origin");
        Assert.Equal(expected, sanitized);
    }

    [Theory]
    [InlineData("https://github.com/org/repo.git?token=ghp_1234567890abcdef")]
    [InlineData("https://github.com/org/repo.git?access_token=mysecret")]
    [InlineData("https://github.com/org/repo.git?password=xyz")]
    [InlineData("ssh://git:password@github.com/org/repo.git")]
    [InlineData("git:secretpass@github.com:org/repo.git")]
    public void SanitizeRemoteUrl_RejectsEmbeddedTokenOrSshPassword(string rawUrl)
    {
        Assert.Throws<HandoffSecurityException>(() => HandoffSecurityGuards.SanitizeRemoteUrl(rawUrl, "origin"));
    }

    [Theory]
    [InlineData("config/config.json")]
    [InlineData("config/default-key.dat")]
    [InlineData("config/user-keys.dat")]
    [InlineData("config/api-keys.json")]
    [InlineData("config/dataprotection-keys/key-1.xml")]
    [InlineData("config/owner-passphrase.json")]
    [InlineData("config/any.dat")]
    [InlineData("workspaces/abc/dot-nightcodeforge/default-key.dat")]
    [InlineData("workspaces/abc/dot-nightcodeforge/config.json")]
    [InlineData("workspaces/abc/dot-nightcodeforge/sub/foo.dat")]
    [InlineData("workspaces/abc/dirty/untracked/.env.local")]
    [InlineData("workspaces/abc/dirty/untracked/private.pem")]
    public void ZeroSecretAudit_RejectsAllSecretAndConfigPaths(string forbiddenPath)
    {
        Assert.Throws<HandoffSecurityException>(() => HandoffSecurityGuards.AssertZeroSecrets([forbiddenPath]));
    }

    [Theory]
    [InlineData("workspaces/abc/attachments/001-fixture.dat")]
    [InlineData("workspaces/abc/dirty/untracked/src/config.json")]
    public void ZeroSecretAudit_AllowsLegitimateWorkspaceConfigAndAttachmentDatFiles(string allowedPath)
    {
        Assert.False(HandoffSecurityGuards.IsForbiddenSecretPath(allowedPath));
        HandoffSecurityGuards.AssertZeroSecrets([allowedPath]);
    }

    [Fact]
    public async Task InspectBundleAsync_RejectsNonBackupBundleWhenSourcePausedIsFalse()
    {
        var zipPath = Path.Combine(_tempDir, "unpaused.ncf-handoff");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifest = new HandoffManifest
            {
                BundleId = Guid.NewGuid(),
                LatestEfMigrationId = AppDbContext.AddWorkspaceUidMigrationId,
                IsBackupOnly = false,
                SourcePaused = false
            };
            using var ms = zip.CreateEntry(HandoffConstants.ManifestEntryName).Open();
            ms.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)));
        }

        var engine = CreateEngine(_tempDir);
        await Assert.ThrowsAsync<HandoffIntegrityException>(() => engine.InspectBundleAsync(zipPath));
    }

    [Fact]
    public async Task Export_ZeroSecretAudit_ExcludesConfigAndKeyFilesFromDotNightCodeForgeAndUntracked_AndRejectsReparsePointsInMemory()
    {
        var appDir = Path.Combine(_tempDir, "app");
        var wksDir = Path.Combine(_tempDir, "wks");
        Directory.CreateDirectory(Path.Combine(appDir, "config"));
        File.WriteAllText(Path.Combine(appDir, "config", "config.json"), "{\"secret\":true}");
        File.WriteAllText(Path.Combine(appDir, "config", "default-key.dat"), "secret-key");
        File.WriteAllText(Path.Combine(appDir, "config", "user-keys.dat"), "secret-user-keys");
        File.WriteAllText(Path.Combine(appDir, "config", "api-keys.json"), "{\"apiKey\":\"123\"}");

        using var repo = new TestGitRepository("main");
        repo.CreateFile(".gitignore", ".nightcodeforge/\ndocs/tasks/\n");
        repo.CreateFile("README.md", "clean");
        repo.CommitAll("init");

        // Secret files inside .nightcodeforge/ and untracked .env
        repo.CreateFile(".nightcodeforge/default-key.dat", "should-not-pack");
        repo.CreateFile(".nightcodeforge/api-keys.json", "should-not-pack");
        repo.CreateFile(".nightcodeforge/safe-state.json", "{\"safe\":true}");
        repo.CreateFile(".env", "TOP_SECRET=1");

        var dbPath = Path.Combine(appDir, "nightcodeforge.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var dbFactory = new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(dbFactory).CreateAsync(new Workspace
        {
            Name = "SecWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var engine = CreateEngine(appDir, wksDir, dbFactory);
        var bundlePath = Path.Combine(_tempDir, "zero-secret.ncf-handoff");
        var exportResult = await engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        Assert.DoesNotContain(exportResult.Manifest.Entries, e => HandoffSecurityGuards.IsForbiddenSecretPath(e.Path));
        Assert.Contains(exportResult.Manifest.Entries, e => e.Path.EndsWith("safe-state.json", StringComparison.Ordinal));

        // Reparse point (junction on Windows or symlink on Unix) in Tier 2 memory must fail fast
        var memoryDir = Path.Combine(wksDir, ws.Id.ToString(), "memory");
        var outsideDir = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "MEMORY.md"), "leak");

        if (CreateDirectoryReparsePoint(memoryDir, outsideDir))
        {
            await Assert.ThrowsAsync<HandoffSecurityException>(() =>
                engine.ExportBundleAsync(new HandoffExportRequest(Path.Combine(_tempDir, "reparse-mem.ncf-handoff"), IsBackupOnly: true)));
            Directory.Delete(memoryDir, recursive: false);
        }

        // Reparse point in docs/tasks must also fail fast
        var docsTasksJunction = Path.Combine(repo.RepositoryPath, "docs", "tasks", "linked");
        if (CreateDirectoryReparsePoint(docsTasksJunction, outsideDir))
        {
            await Assert.ThrowsAsync<HandoffSecurityException>(() =>
                engine.ExportBundleAsync(new HandoffExportRequest(Path.Combine(_tempDir, "reparse-docs.ncf-handoff"), IsBackupOnly: true)));
        }
    }

    private static HandoffBundleEngine CreateEngine(string contentRoot, string? wksRoot = null, AppDbContextFactory? dbFactory = null)
    {
        var effectiveWks = wksRoot ?? Path.Combine(contentRoot, "wks");
        var pathResolver = new TestPathResolver(effectiveWks);
        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        var ownershipStore = new FileInstanceOwnershipStore(contentRoot);
        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMeta.Setup(w => w.GetDefaultUserName()).Returns("dev");
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var gitRunner = new GitCliRunner(processRunner, pathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);

        var connStr = new SqliteConnectionStringBuilder { DataSource = Path.Combine(contentRoot, "nightcodeforge.db"), Pooling = false }.ConnectionString;
        var effectiveFactory = dbFactory ?? new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options);

        var preflightMock = new Mock<IHandoffPreflightService>();
        preflightMock.Setup(p => p.VerifyExportReadinessAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffPreflightReport(true, true, [], [], false, [], []));

        var wslVerifier = new Mock<IHandoffWslPreflightVerifier>();
        wslVerifier.Setup(v => v.VerifyWslDistributionAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new HandoffBundleEngine(
            preflightMock.Object,
            wslVerifier.Object,
            new HandoffBindingResolver(bindingsStore, Mock.Of<ILocalRepositoryDiscoveryService>(), wslMeta.Object, gitRunner, NullLogger<HandoffBindingResolver>.Instance),
            new HandoffGitWorkspaceEngine(gitRunner, pathResolver, wslMeta.Object, NullLogger<HandoffGitWorkspaceEngine>.Instance),
            new HandoffBundleStorageDependencies(
                effectiveFactory,
                new EfCoreTaskAttachmentRepository(effectiveFactory),
                new SqliteSnapshotService(NullLogger<SqliteSnapshotService>.Instance),
                new TargetDatabaseClassifier(ownershipStore, NullLogger<TargetDatabaseClassifier>.Instance),
                new HandoffDatabaseApplier(pathResolver, ownershipStore, NullLogger<HandoffDatabaseApplier>.Instance),
                ownershipStore,
                bindingsStore),
            SecretRedactor.CreatePatternOnly(),
            TimeProvider.System,
            NullLogger<HandoffBundleEngine>.Instance);
    }

    private static bool CreateDirectoryReparsePoint(string linkPath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // NTFS directory junction works without elevation on Windows
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(10000);
            return proc?.ExitCode == 0;
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
        return true;
    }
}
