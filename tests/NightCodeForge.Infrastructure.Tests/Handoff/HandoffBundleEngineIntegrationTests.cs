using System.IO.Compression;
using NightCodeForge.Core.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Tests.Git;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class HandoffBundleEngineIntegrationTests : IDisposable
{
    private sealed class TestPathResolver : IWorkspacePathResolver
    {
        private readonly string _wksRoot;

        public TestPathResolver(string wksRoot) => _wksRoot = wksRoot;

        public string GetAgentWorkspaceRootPath(int workspaceId) => Path.Combine(_wksRoot, workspaceId.ToString());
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

    private sealed class AlwaysReadyPreflight : IHandoffPreflightService
    {
        public Task<HandoffPreflightReport> VerifyExportReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HandoffPreflightReport(true, true, [], [], false, [], []));
    }

    private sealed class NoOpWslVerifier : IHandoffWslPreflightVerifier
    {
        public Task VerifyWslDistributionAsync(string? distributionName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class MachineHarness : IDisposable
    {
        public string RootDir { get; }
        public string ContentRoot { get; }
        public string WksRoot { get; }
        public string DbPath { get; }
        public string HangfireDbPath { get; }
        public string ConnectionString { get; }
        public string HangfireConnectionString { get; }
        public FileMachineBindingsStore BindingsStore { get; }
        public FileInstanceOwnershipStore OwnershipStore { get; }
        public AppDbContextFactory DbFactory { get; }
        public TestPathResolver PathResolver { get; }
        public GitCliRunner GitCliRunner { get; }
        public HandoffBundleEngine Engine { get; }

        public MachineHarness(
            string name,
            ILocalRepositoryDiscoveryService? discoveryService = null,
            IHandoffWslPreflightVerifier? wslVerifier = null)
        {
            RootDir = Path.Combine(Path.GetTempPath(), $"ncf_handoff_{name}_{Guid.NewGuid():N}");
            ContentRoot = Path.Combine(RootDir, "app");
            WksRoot = Path.Combine(RootDir, "wks");
            Directory.CreateDirectory(ContentRoot);
            Directory.CreateDirectory(WksRoot);

            DbPath = Path.Combine(ContentRoot, "nightcodeforge.db");
            HangfireDbPath = Path.Combine(ContentRoot, "nightcodeforge_hangfire.db");
            ConnectionString = new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ConnectionString;
            HangfireConnectionString = new SqliteConnectionStringBuilder { DataSource = HangfireDbPath, Pooling = false }.ConnectionString;

            var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(ConnectionString)
                .Options;
            DbFactory = new AppDbContextFactory(dbOptions);

            BindingsStore = new FileMachineBindingsStore(ContentRoot);
            OwnershipStore = new FileInstanceOwnershipStore(ContentRoot);
            PathResolver = new TestPathResolver(WksRoot);

            var wslMeta = new Mock<IWslMetadataService>();
            wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
            wslMeta.Setup(w => w.GetDefaultUserName()).Returns("dev");

            var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
            GitCliRunner = new GitCliRunner(processRunner, PathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);

            var snapshotService = new SqliteSnapshotService(NullLogger<SqliteSnapshotService>.Instance);
            var classifier = new TargetDatabaseClassifier(OwnershipStore, NullLogger<TargetDatabaseClassifier>.Instance);
            var applier = new HandoffDatabaseApplier(PathResolver, OwnershipStore, NullLogger<HandoffDatabaseApplier>.Instance);
            var bindingResolver = new HandoffBindingResolver(
                BindingsStore,
                discoveryService ?? Mock.Of<ILocalRepositoryDiscoveryService>(),
                wslMeta.Object,
                GitCliRunner,
                NullLogger<HandoffBindingResolver>.Instance);
            var gitEngine = new HandoffGitWorkspaceEngine(GitCliRunner, PathResolver, wslMeta.Object, NullLogger<HandoffGitWorkspaceEngine>.Instance);

            var storageDeps = new HandoffBundleStorageDependencies(
                DbFactory,
                new EfCoreTaskAttachmentRepository(DbFactory),
                snapshotService,
                classifier,
                applier,
                OwnershipStore,
                BindingsStore);

            Engine = new HandoffBundleEngine(
                new AlwaysReadyPreflight(),
                wslVerifier ?? new NoOpWslVerifier(),
                bindingResolver,
                gitEngine,
                storageDeps,
                SecretRedactor.CreatePatternOnly(),
                TimeProvider.System,
                NullLogger<HandoffBundleEngine>.Instance);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            TestGitRepository.DeleteDirectorySafe(RootDir);
        }
    }

    private readonly List<IDisposable> _disposables = [];

    private T Track<T>(T item) where T : IDisposable
    {
        _disposables.Add(item);
        return item;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var d in _disposables)
        {
            d.Dispose();
        }
    }

    [Fact]
    public async Task ExportAndImport_FullRoundTrip_TransfersWalDb_GitRepos_Patches_Docs_Clone_Attachments_Memory_AndRemapsTarget()
    {
        var desktop = Track(new MachineHarness("desktop"));
        var laptop = Track(new MachineHarness("laptop"));

        // Seed Desktop database with custom workflow, local-routing profile, workspace, task, attachment
        await using (var db = await desktop.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            await db.EnsureDefaultWorkflowsAsync();
            await db.EnsureDefaultGlobalAgentProfilesAsync("qwen3:32b");

            var customWorkflow = new WorkflowDefinition
            {
                Name = "Custom Handoff Flow",
                Code = "custom-handoff",
                IsDefault = false
            };
            db.WorkflowDefinitions.Add(customWorkflow);

            var implProfile = await db.AgentProfiles.FirstAsync(p => p.Id == StandardStageIds.Implementation);
            implProfile.RoutingTarget = OllamaRoutingTarget.Local;
            db.SystemSettings.Add(new SystemSetting
            {
                Key = HandoffConstants.OperationsIsPausedSettingKey,
                Value = "True",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Real Desktop host repo with commit, branch, tag, staged patch, unstaged patch, untracked file, gitignored docs/
        var sourceRepo = Track(new TestGitRepository("main"));
        sourceRepo.CreateFile(".gitignore", "docs/tasks/\ndocs/transcripts/\n.nightcodeforge/\n");
        sourceRepo.CreateFile("src/Program.cs", "Console.WriteLine(\"v1\");\n");
        sourceRepo.CommitAll("Initial commit");
        sourceRepo.RunGit("tag v1.0.0");
        sourceRepo.RunGit("checkout -b feature/base-work");
        sourceRepo.CreateFile("src/Feature.cs", "class Feature {}\n");
        sourceRepo.CommitAll("Feature commit");
        sourceRepo.RunGit("checkout main");

        // Staged modification
        sourceRepo.CreateFile("src/Staged.cs", "class Staged {}\n");
        sourceRepo.RunGit("add src/Staged.cs");
        // Unstaged modification
        sourceRepo.CreateFile("src/Program.cs", "Console.WriteLine(\"v2-dirty\");\n");
        // Untracked non-ignored file
        sourceRepo.CreateFile("notes-untracked.txt", "keep me in dirty/untracked\n");
        // Gitignored docs/tasks + docs/transcripts + .nightcodeforge/
        sourceRepo.CreateFile("docs/tasks/1-sample.md", "# Task 1\n");
        sourceRepo.CreateFile("docs/transcripts/session-1.md", "# Transcript 1\n");
        sourceRepo.CreateFile(".nightcodeforge/context.json", "{\"ok\":true}");

        var wsRepo = new EfCoreWorkspaceRepository(desktop.DbFactory);
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Name = "Alpha App",
            RepositoryPath = sourceRepo.RepositoryPath,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            UseWslForContainers = true,
            WslDistribution = "Ubuntu"
        });

        await using (var db = await desktop.DbFactory.CreateDbContextAsync())
        {
            var task = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Task with stale Hangfire job",
                BaseBranch = "main",
                FeatureBranch = $"feature/task-1",
                LastHangfireJobId = "stale-hf-999"
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
        }

        // Create Desktop ext4 clone with feature/task-1 WIP commit
        var desktopCloneDir = desktop.PathResolver.GetAgentWorkingClonePath(ws.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(desktopCloneDir)!);
        sourceRepo.RunGit($"clone \"{sourceRepo.RepositoryPath}\" \"{desktopCloneDir}\"", Path.GetDirectoryName(desktopCloneDir)!);
        sourceRepo.RunGit("config user.name \"NightCodeForge Test\"", desktopCloneDir);
        sourceRepo.RunGit("config user.email \"test@nightcodeforge.local\"", desktopCloneDir);
        sourceRepo.RunGit("checkout -b feature/task-1", desktopCloneDir);
        sourceRepo.CreateFile("src/CloneWip.cs", "class CloneWip {}\n", desktopCloneDir);
        sourceRepo.CommitAll("WIP in clone", desktopCloneDir);
        sourceRepo.RunGit("checkout main", desktopCloneDir);

        // Create attachment (real file + symlink if OS permits) and Tier 2 memory
        var desktopAttachmentsDir = desktop.PathResolver.GetAttachmentsPath(ws.Id);
        Directory.CreateDirectory(desktopAttachmentsDir);
        var attachmentBytes = Encoding.UTF8.GetBytes("Architecture spec bytes");
        var attachmentRel = "001-spec.txt";
        var attachmentFull = Path.Combine(desktopAttachmentsDir, attachmentRel);
        var symlinkTargetFile = Path.Combine(desktop.RootDir, "external-spec.txt");
        await File.WriteAllBytesAsync(symlinkTargetFile, attachmentBytes);
        var createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(attachmentFull, symlinkTargetFile);
            createdSymlink = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            await File.WriteAllBytesAsync(attachmentFull, attachmentBytes);
        }

        var attachmentSha = Convert.ToHexStringLower(SHA256.HashData(attachmentBytes));
        await using (var db = await desktop.DbFactory.CreateDbContextAsync())
        {
            db.TaskAttachments.Add(new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "spec.txt",
                Slug = "spec",
                RelativePath = attachmentRel,
                ContentKind = TaskAttachmentContentKind.PlainText,
                MediaType = "text/plain",
                SourceKind = TaskAttachmentSourceKind.HostPath,
                SourceRef = symlinkTargetFile,
                IsSymlink = createdSymlink,
                Sha256 = attachmentSha,
                SizeBytes = attachmentBytes.LongLength
            });
            await db.SaveChangesAsync();
        }

        var desktopMemoryDir = desktop.PathResolver.GetWorkspaceMemoryPath(ws.Id);
        Directory.CreateDirectory(desktopMemoryDir);
        await File.WriteAllTextAsync(Path.Combine(desktopMemoryDir, "MEMORY.md"), "# Tier 2 Memory\n- Remember X\n");

        // Keep an active WAL writer open during export to verify VACUUM INTO consistency under active WAL writes
        var bundlePath = Path.Combine(desktop.RootDir, "desktop-to-laptop.ncf-handoff");
        HandoffExportResult exportResult;
        await using (var activeWalConn = new SqliteConnection(desktop.ConnectionString))
        {
            await activeWalConn.OpenAsync();
            await using (var cmd = activeWalConn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO SystemSettings (Key, Value, UpdatedAt) VALUES ('Test.WalWrite', 'active', '2026-12-10T00:00:00Z');";
                await cmd.ExecuteNonQueryAsync();
            }

            exportResult = await desktop.Engine.ExportBundleAsync(new HandoffExportRequest(
                OutputBundlePath: bundlePath,
                TargetPeerLabel: "laptop-peer"));
        }

        Assert.True(exportResult.EnteredStandby);
        Assert.True(desktop.OwnershipStore.IsStandby);
        Assert.True(exportResult.Manifest.HasLocalRoutingProfiles);
        Assert.True(exportResult.Manifest.SourcePaused);
        Assert.Single(exportResult.Manifest.Workspaces);
        var wsManifest = exportResult.Manifest.Workspaces[0];
        Assert.True(wsManifest.HasHostGitBundle);
        Assert.True(wsManifest.HasCloneGitBundle);
        Assert.True(wsManifest.HasDirtyPatch);
        Assert.Equal(1, wsManifest.UntrackedFileCount);
        Assert.Equal(3, wsManifest.DocsArtifactCount);
        Assert.Equal(1, wsManifest.MemoryFileCount);
        Assert.NotEmpty(wsManifest.HostRootCommits);

        // Prepare Laptop as FreshEmptyDatabase (auto-seeded defaults + stale Hangfire DB)
        await using (var laptopInit = await laptop.DbFactory.CreateDbContextAsync())
        {
            await laptopInit.EnsureDatabaseCreatedAndWalAsync();
            await laptopInit.EnsureDefaultGlobalAgentProfilesAsync("qwen3:32b");
            await laptopInit.EnsureDefaultWorkflowsAsync();
        }
        SqliteConnection.ClearAllPools();
        await File.WriteAllTextAsync(laptop.HangfireDbPath, "stale-hangfire");

        var laptopReposRoot = Path.Combine(laptop.RootDir, "repos");
        Directory.CreateDirectory(laptopReposRoot);
        var expectedLaptopRepoPath = Path.Combine(laptopReposRoot, wsManifest.SourceRepoFolderName);

        var plan = await laptop.Engine.PlanImportAsync(
            bundlePath,
            laptop.ConnectionString,
            defaultRepositoryRootOverride: laptopReposRoot);

        Assert.True(plan.IsSchemaCompatible);
        Assert.Equal(TargetDatabaseState.FreshEmptyDatabase, plan.DatabaseClassification.State);
        Assert.False(plan.DatabaseClassification.RequiresOverwriteConfirmation);
        var wsPlan = Assert.Single(plan.WorkspacePlans);
        Assert.Equal(HandoffWorkspaceBindingResolutionKind.CreateAndCloneFromBundle, wsPlan.ResolutionKind);
        Assert.Equal(expectedLaptopRepoPath, wsPlan.ResolvedBinding!.RepositoryPath);

        var importResult = await laptop.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                BundlePath: bundlePath,
                DefaultRepositoryRootOverride: laptopReposRoot,
                KeepPausedAfterImport: true),
            laptop.ConnectionString,
            laptop.HangfireConnectionString);

        Assert.True(importResult.DatabaseSwapped);
        Assert.NotNull(importResult.BackupDatabasePath);
        Assert.True(File.Exists(importResult.BackupDatabasePath));
        Assert.False(File.Exists(laptop.HangfireDbPath));
        Assert.False(laptop.OwnershipStore.IsStandby);

        // Verify Laptop DB contents: custom workflow, workspace remapped, stale LastHangfireJobId cleared, IsSymlink=false, WAL key present
        await using (var verifyDb = await laptop.DbFactory.CreateDbContextAsync())
        {
            Assert.True(await verifyDb.WorkflowDefinitions.AnyAsync(w => w.Code == "custom-handoff"));
            Assert.True(await verifyDb.SystemSettings.AnyAsync(s => s.Key == "Test.WalWrite"));

            var importedWs = await verifyDb.Workspaces.SingleAsync();
            Assert.Equal(ws.Uid, importedWs.Uid);
            Assert.Equal(Path.GetFullPath(expectedLaptopRepoPath), importedWs.RepositoryPath);
            Assert.Equal(laptop.PathResolver.GetAgentWorkingClonePath(importedWs.Id), importedWs.Ext4MirrorPath);

            var importedTask = await verifyDb.Tasks.SingleAsync();
            Assert.Null(importedTask.LastHangfireJobId);

            var importedAttachment = await verifyDb.TaskAttachments.SingleAsync();
            Assert.False(importedAttachment.IsSymlink);
        }

        // Verify Laptop host repo state: NO synthetic commits (HEAD == HostHeadCommit), dirty patches, untracked, docs/, config
        var headRev = await laptop.GitCliRunner.ExecuteAsync(expectedLaptopRepoPath, ["rev-parse", "HEAD"]);
        Assert.Equal(wsManifest.HostHeadCommit, headRev.StandardOutput.Trim());
        Assert.True(File.Exists(Path.Combine(expectedLaptopRepoPath, "src", "Staged.cs")));
        Assert.Contains("v2-dirty", await File.ReadAllTextAsync(Path.Combine(expectedLaptopRepoPath, "src", "Program.cs")));
        Assert.True(File.Exists(Path.Combine(expectedLaptopRepoPath, "notes-untracked.txt")));
        Assert.True(File.Exists(Path.Combine(expectedLaptopRepoPath, "docs", "tasks", "1-sample.md")));
        Assert.True(File.Exists(Path.Combine(expectedLaptopRepoPath, "docs", "transcripts", "session-1.md")));
        Assert.True(File.Exists(Path.Combine(expectedLaptopRepoPath, ".nightcodeforge", "context.json")));

        var denyCurrent = await laptop.GitCliRunner.ExecuteAsync(expectedLaptopRepoPath, ["config", "--get", "receive.denyCurrentBranch"]);
        Assert.Equal("updateInstead", denyCurrent.StandardOutput.Trim());
        var autocrlf = await laptop.GitCliRunner.ExecuteAsync(expectedLaptopRepoPath, ["config", "--get", "core.autocrlf"]);
        Assert.Equal("false", autocrlf.StandardOutput.Trim());

        // Verify Laptop clone repo: feature/task-1 branch exists & host-origin + origin re-pointed to Laptop host repo
        var laptopCloneDir = laptop.PathResolver.GetAgentWorkingClonePath(ws.Id);
        var hostOriginUrl = await laptop.GitCliRunner.ExecuteAsync(laptopCloneDir, ["remote", "get-url", "host-origin"]);
        var originUrl = await laptop.GitCliRunner.ExecuteAsync(laptopCloneDir, ["remote", "get-url", "origin"]);
        Assert.Equal(Path.GetFullPath(expectedLaptopRepoPath), Path.GetFullPath(hostOriginUrl.StandardOutput.Trim()));
        Assert.Equal(Path.GetFullPath(expectedLaptopRepoPath), Path.GetFullPath(originUrl.StandardOutput.Trim()));

        var branchCheck = await laptop.GitCliRunner.ExecuteAsync(laptopCloneDir, ["branch", "--list", "feature/task-1"]);
        Assert.Contains("feature/task-1", branchCheck.StandardOutput);

        // Verify attachment (materialized regular file, not a symlink) and Tier 2 memory
        var restoredAttachmentPath = Path.Combine(laptop.PathResolver.GetAttachmentsPath(ws.Id), attachmentRel);
        Assert.True(File.Exists(restoredAttachmentPath));
        Assert.Null(new FileInfo(restoredAttachmentPath).LinkTarget);
        Assert.Equal(attachmentBytes, await File.ReadAllBytesAsync(restoredAttachmentPath));

        var restoredMemoryPath = Path.Combine(laptop.PathResolver.GetWorkspaceMemoryPath(ws.Id), "MEMORY.md");
        Assert.True(File.Exists(restoredMemoryPath));
        Assert.Contains("Remember X", await File.ReadAllTextAsync(restoredMemoryPath));
    }

    [Fact]
    public async Task Import_NoDatabaseBootstrap_CreatesDirectoryAndWritesDatabaseWithoutBackupError()
    {
        var source = Track(new MachineHarness("src-nodb"));
        var target = Track(new MachineHarness("dst-nodb"));
        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "a\n");
        repo.CommitAll("init");

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "NoDbWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var bundlePath = Path.Combine(source.RootDir, "nodb.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));
        Assert.False(source.OwnershipStore.IsStandby); // Backup-only leaves source Active

        var nonExistentDirDb = Path.Combine(target.RootDir, "brand-new-dir", "nightcodeforge.db");
        var targetConnStr = new SqliteConnectionStringBuilder { DataSource = nonExistentDirDb, Pooling = false }.ConnectionString;
        var reposRoot = Path.Combine(target.RootDir, "repos");

        var result = await target.Engine.ImportBundleAsync(
            new HandoffImportRequest(bundlePath, DefaultRepositoryRootOverride: reposRoot),
            targetConnStr);

        Assert.Equal(TargetDatabaseState.NoDatabase, result.DatabaseClassification.State);
        Assert.Null(result.BackupDatabasePath);
        Assert.True(File.Exists(nonExistentDirDb));
        Assert.Single(result.AppliedBindings);
        Assert.True(result.AppliedBindings.ContainsKey(ws.Uid));
    }

    [Fact]
    public async Task BindingResolver_AutoMatchesViaHostRootCommits_AndRejectsUnrelatedRepository()
    {
        var source = Track(new MachineHarness("src-match"));
        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("README.md", "same root");
        repo.CommitAll("root");

        // Target has a repo with a DIFFERENT folder name ("custom-folder-name") sharing the same root commit,
        // and an unrelated repo with the SAME folder name as source!
        var matchingRepoRoot = Path.Combine(source.RootDir, "discovery", "custom-folder-name");
        Directory.CreateDirectory(Path.GetDirectoryName(matchingRepoRoot)!);
        repo.RunGit($"clone \"{repo.RepositoryPath}\" \"{matchingRepoRoot}\"", Path.GetDirectoryName(matchingRepoRoot)!);

        var unrelatedRepo = Track(new TestGitRepository("main"));
        unrelatedRepo.CreateFile("OTHER.md", "unrelated history");
        unrelatedRepo.CommitAll("unrelated root");

        var discoveryMock = new Mock<ILocalRepositoryDiscoveryService>();
        discoveryMock.Setup(d => d.GetDiscoveredRepositoriesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new DiscoveredRepository("same-name-wrong-history", unrelatedRepo.RepositoryPath, "main", DateTimeOffset.UtcNow, false, null),
                new DiscoveredRepository("custom-folder-name", matchingRepoRoot, "main", DateTimeOffset.UtcNow, false, null)
            ]);

        var target = Track(new MachineHarness("dst-match", discoveryService: discoveryMock.Object));

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "MatchTest",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var bundlePath = Path.Combine(source.RootDir, "match.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        // 1. Auto-bind matches custom-folder-name strictly by HostRootCommits
        var plan = await target.Engine.PlanImportAsync(bundlePath, target.ConnectionString, autoBindUsingDiscovery: true);
        var wsPlan = Assert.Single(plan.WorkspacePlans);
        Assert.Equal(HandoffWorkspaceBindingResolutionKind.AutoMatchedLocalRepository, wsPlan.ResolutionKind);
        Assert.Equal(Path.GetFullPath(matchingRepoRoot), wsPlan.ResolvedBinding!.RepositoryPath);

        // 2. Manual selection of unrelated repository fails fast with HandoffRepositoryMismatchException
        var manualBadBindings = new Dictionary<Guid, WorkspaceMachineBinding>
        {
            [ws.Uid] = new WorkspaceMachineBinding { RepositoryPath = unrelatedRepo.RepositoryPath }
        };
        await Assert.ThrowsAsync<HandoffRepositoryMismatchException>(() =>
            target.Engine.ImportBundleAsync(
                new HandoffImportRequest(bundlePath, WorkspaceBindingsOverride: manualBadBindings),
                target.ConnectionString));
    }

    [Fact]
    public async Task Import_IntoDivergentExistingTarget_CreatesPreHandoffSafetyBackupRefs()
    {
        var desktop = Track(new MachineHarness("div-src"));
        var laptop = Track(new MachineHarness("div-dst"));

        var desktopRepo = Track(new TestGitRepository("main"));
        desktopRepo.CreateFile("f.txt", "v1");
        desktopRepo.CommitAll("root");

        // Clone to laptop before diverging
        var laptopRepoDir = Path.Combine(laptop.RootDir, "existing-repo");
        desktopRepo.RunGit($"clone \"{desktopRepo.RepositoryPath}\" \"{laptopRepoDir}\"", laptop.RootDir);
        desktopRepo.RunGit("config user.name \"Test\"", laptopRepoDir);
        desktopRepo.RunGit("config user.email \"test@local\"", laptopRepoDir);

        // Diverge laptop main
        desktopRepo.CreateFile("laptop-only.txt", "div", laptopRepoDir);
        desktopRepo.CommitAll("laptop divergent commit", laptopRepoDir);

        // Advance desktop main
        desktopRepo.CreateFile("desktop-only.txt", "fwd");
        desktopRepo.CommitAll("desktop commit");

        await using (var db = await desktop.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(desktop.DbFactory).CreateAsync(new Workspace
        {
            Name = "Divergent",
            RepositoryPath = desktopRepo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var bundlePath = Path.Combine(desktop.RootDir, "div.ncf-handoff");
        await desktop.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        var bindings = new Dictionary<Guid, WorkspaceMachineBinding>
        {
            [ws.Uid] = new WorkspaceMachineBinding { RepositoryPath = laptopRepoDir }
        };

        await laptop.Engine.ImportBundleAsync(
            new HandoffImportRequest(bundlePath, WorkspaceBindingsOverride: bindings),
            laptop.ConnectionString);

        var backupRefs = await laptop.GitCliRunner.ExecuteAsync(laptopRepoDir, ["for-each-ref", HandoffConstants.PreHandoffRefPrefix]);
        Assert.Contains("refs/ncf-pre-handoff/", backupRefs.StandardOutput);
    }

    [Fact]
    public async Task Export_DirtyPolicies_CommittedOnlySkipsDirty_AndAbortOnDirtyFailsFast()
    {
        var harness = Track(new MachineHarness("dirty-policies"));
        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("file.txt", "clean");
        repo.CommitAll("init");
        repo.CreateFile("file.txt", "dirty edit");

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        await new EfCoreWorkspaceRepository(harness.DbFactory).CreateAsync(new Workspace
        {
            Name = "DirtyWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        await Assert.ThrowsAsync<HandoffDirtyTargetRepositoryException>(() =>
            harness.Engine.ExportBundleAsync(new HandoffExportRequest(
                Path.Combine(harness.RootDir, "abort.ncf-handoff"),
                DefaultDirtyTreePolicy: HandoffDirtyTreePolicy.AbortOnDirty,
                IsBackupOnly: true)));

        var committedOnlyPath = Path.Combine(harness.RootDir, "committed-only.ncf-handoff");
        var res = await harness.Engine.ExportBundleAsync(new HandoffExportRequest(
            committedOnlyPath,
            DefaultDirtyTreePolicy: HandoffDirtyTreePolicy.CommittedOnly,
            IsBackupOnly: true));

        var wsManifest = Assert.Single(res.Manifest.Workspaces);
        Assert.False(wsManifest.DirtyTreeIncluded);
        Assert.False(wsManifest.HasDirtyPatch);
    }

    [Fact]
    public async Task Export_WithDeltaFilter_SkipsKnownAttachmentsAndKnownCommits()
    {
        var harness = Track(new MachineHarness("delta"));
        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "v1");
        repo.CommitAll("c1");
        var tipRes = await harness.GitCliRunner.ExecuteAsync(repo.RepositoryPath, ["rev-parse", "HEAD"]);
        var knownSha = tipRes.StandardOutput.Trim();

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(harness.DbFactory).CreateAsync(new Workspace
        {
            Name = "DeltaWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var attBytes = Encoding.UTF8.GetBytes("already-synced-attachment");
        var attSha = Convert.ToHexStringLower(SHA256.HashData(attBytes));
        var attDir = harness.PathResolver.GetAttachmentsPath(ws.Id);
        Directory.CreateDirectory(attDir);
        await File.WriteAllBytesAsync(Path.Combine(attDir, "001-att.txt"), attBytes);

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.TaskAttachments.Add(new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "att.txt",
                Slug = "att",
                RelativePath = "001-att.txt",
                ContentKind = TaskAttachmentContentKind.PlainText,
                MediaType = "text/plain",
                SourceKind = TaskAttachmentSourceKind.FileDrop,
                SourceRef = "att.txt",
                Sha256 = attSha,
                SizeBytes = attBytes.LongLength
            });
            await db.SaveChangesAsync();
        }

        var delta = new HandoffDeltaFilter(
            KnownHostCommitsByWorkspace: new Dictionary<Guid, IReadOnlySet<string>>
            {
                [ws.Uid] = new HashSet<string> { knownSha }
            },
            KnownAttachmentSha256ByWorkspace: new Dictionary<Guid, IReadOnlySet<string>>
            {
                [ws.Uid] = new HashSet<string> { attSha }
            });

        var bundlePath = Path.Combine(harness.RootDir, "delta.ncf-handoff");
        var result = await harness.Engine.ExportBundleAsync(new HandoffExportRequest(
            bundlePath,
            IsBackupOnly: true,
            DeltaFilter: delta));

        var wsManifest = Assert.Single(result.Manifest.Workspaces);
        Assert.False(wsManifest.HasHostGitBundle); // 0 new commits
        Assert.DoesNotContain(result.Manifest.Entries, e => e.Path.EndsWith("001-att.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Single(wsManifest.AttachmentDigests);
    }

    [Fact]
    public async Task Import_FailsFastOnWslPreflightFailure_AndOnUnknownSchemaMigrationId()
    {
        var source = Track(new MachineHarness("fail-src"));
        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "a");
        repo.CommitAll("init");

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "WslTest",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var bundlePath = Path.Combine(source.RootDir, "wsl.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        // 1. WSL2 pre-flight failure via mocked IProcessRunner
        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-Missing");
        var procMock = new Mock<IProcessRunner>();
        procMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "Distribution not found"));

        var verifier = new HandoffWslPreflightVerifier(
            wslMeta.Object,
            procMock.Object,
            NullLogger<HandoffWslPreflightVerifier>.Instance,
            isWindows: true);
        var wslTarget = Track(new MachineHarness("wsl-fail-dst", wslVerifier: verifier));

        var wslBindings = new Dictionary<Guid, WorkspaceMachineBinding>
        {
            [ws.Uid] = new WorkspaceMachineBinding
            {
                RepositoryPath = Path.Combine(wslTarget.RootDir, "repo"),
                UseWslForContainers = true,
                WslDistribution = "Ubuntu-Missing"
            }
        };

        var wslEx = await Assert.ThrowsAsync<HandoffWslUnavailableException>(() =>
            wslTarget.Engine.ImportBundleAsync(
                new HandoffImportRequest(bundlePath, WorkspaceBindingsOverride: wslBindings),
                wslTarget.ConnectionString));
        Assert.Equal("Ubuntu-Missing", wslEx.DistributionName);

        // 2. Schema forward-compatibility rejection when LatestEfMigrationId is from a newer NCF version
        var futureBundle = Path.Combine(source.RootDir, "future.ncf-handoff");
        RewriteManifestMigration(bundlePath, futureBundle, "20990101000000_FutureMigration");

        var normalTarget = Track(new MachineHarness("schema-dst"));
        var schemaEx = await Assert.ThrowsAsync<HandoffSchemaIncompatibleException>(() =>
            normalTarget.Engine.ImportBundleAsync(
                new HandoffImportRequest(futureBundle),
                normalTarget.ConnectionString));
        Assert.Equal("20990101000000_FutureMigration", schemaEx.BundleMigrationId);

        // 3. Active NonEmptyDatabase rejection and AllowOverwriteActiveNonEmpty override
        await using (var activeDb = await normalTarget.DbFactory.CreateDbContextAsync())
        {
            await activeDb.EnsureDatabaseCreatedAndWalAsync();
            activeDb.Workspaces.Add(new Workspace { Uid = Guid.NewGuid(), Name = "Existing", RepositoryPath = normalTarget.RootDir, DefaultBaseBranch = "main" });
            await activeDb.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        await Assert.ThrowsAsync<HandoffOverwriteConfirmationRequiredException>(() =>
            normalTarget.Engine.ImportBundleAsync(
                new HandoffImportRequest(bundlePath, DefaultRepositoryRootOverride: Path.Combine(normalTarget.RootDir, "repos")),
                normalTarget.ConnectionString));

        var overwriteRes = await normalTarget.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                bundlePath,
                DefaultRepositoryRootOverride: Path.Combine(normalTarget.RootDir, "repos"),
                AllowOverwriteActiveNonEmpty: true),
            normalTarget.ConnectionString);
        Assert.True(overwriteRes.DatabaseSwapped);
    }

    private static void RewriteManifestMigration(string sourceZip, string destZip, string newMigrationId)
    {
        using var inStream = File.OpenRead(sourceZip);
        using var inZip = new ZipArchive(inStream, ZipArchiveMode.Read);
        using var outStream = File.Create(destZip);
        using var outZip = new ZipArchive(outStream, ZipArchiveMode.Create);

        foreach (var entry in inZip.Entries)
        {
            var destEntry = outZip.CreateEntry(entry.FullName);
            using var src = entry.Open();
            using var dst = destEntry.Open();
            if (entry.FullName == HandoffConstants.ManifestEntryName)
            {
                var manifest = JsonSerializer.Deserialize<HandoffManifest>(src)! with
                {
                    LatestEfMigrationId = newMigrationId
                };
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                dst.Write(bytes);
            }
            else
            {
                src.CopyTo(dst);
            }
        }
    }

    [Fact]
    public async Task ExportAndImport_DetachedHeadCommit_RoundTripsSuccessfully()
    {
        var source = Track(new MachineHarness("detached-src"));
        var target = Track(new MachineHarness("detached-dst"));

        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "v1\n");
        repo.CommitAll("c1");
        repo.RunGit("checkout --detach HEAD");
        repo.CreateFile("detached.txt", "detached-only\n");
        repo.CommitAll("detached-commit");
        var detachedSha = (await source.GitCliRunner.ExecuteAsync(repo.RepositoryPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "DetachedWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var bundlePath = Path.Combine(source.RootDir, "detached.ncf-handoff");
        var exportResult = await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));
        var wsManifest = Assert.Single(exportResult.Manifest.Workspaces);
        Assert.Null(wsManifest.HostHeadRef);
        Assert.Equal(detachedSha, wsManifest.HostHeadCommit);

        var targetRepoPath = Path.Combine(target.RootDir, "restored-detached");
        var importResult = await target.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                bundlePath,
                WorkspaceBindingsOverride: new Dictionary<Guid, WorkspaceMachineBinding>
                {
                    [ws.Uid] = new WorkspaceMachineBinding { RepositoryPath = targetRepoPath }
                }),
            target.ConnectionString);

        Assert.True(importResult.DatabaseSwapped);
        var restoredHead = (await target.GitCliRunner.ExecuteAsync(targetRepoPath, ["rev-parse", "HEAD"])).StandardOutput.Trim();
        Assert.Equal(detachedSha, restoredHead);
        Assert.True(File.Exists(Path.Combine(targetRepoPath, "detached.txt")));
    }

    [Fact]
    public async Task Import_DeltaSkippedAttachment_PreservesExistingAndPrunesStale_AndPrunesMemoryWhenZero()
    {
        var source = Track(new MachineHarness("delta-att-src"));
        var target = Track(new MachineHarness("delta-att-dst"));

        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "v1\n");
        repo.CommitAll("init");

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "DeltaAttWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var keepBytes = Encoding.UTF8.GetBytes("keep-me-on-target");
        var keepSha = Convert.ToHexStringLower(SHA256.HashData(keepBytes));
        var srcAttDir = source.PathResolver.GetAttachmentsPath(ws.Id);
        Directory.CreateDirectory(srcAttDir);
        await File.WriteAllBytesAsync(Path.Combine(srcAttDir, "001-keep.txt"), keepBytes);

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            db.TaskAttachments.Add(new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "keep.txt",
                Slug = "keep",
                RelativePath = "001-keep.txt",
                ContentKind = TaskAttachmentContentKind.PlainText,
                MediaType = "text/plain",
                SourceKind = TaskAttachmentSourceKind.FileDrop,
                SourceRef = "keep.txt",
                Sha256 = keepSha,
                SizeBytes = keepBytes.LongLength
            });
            await db.SaveChangesAsync();
        }

        // Pre-populate target with the kept attachment, a stale attachment, and a stale memory file
        var dstAttDir = target.PathResolver.GetAttachmentsPath(ws.Id);
        Directory.CreateDirectory(dstAttDir);
        await File.WriteAllBytesAsync(Path.Combine(dstAttDir, "001-keep.txt"), keepBytes);
        await File.WriteAllBytesAsync(Path.Combine(dstAttDir, "999-stale.txt"), "stale"u8.ToArray());

        var dstMemDir = target.PathResolver.GetWorkspaceMemoryPath(ws.Id);
        Directory.CreateDirectory(dstMemDir);
        await File.WriteAllTextAsync(Path.Combine(dstMemDir, "OLD.md"), "stale memory");

        var bundlePath = Path.Combine(source.RootDir, "delta-restore.ncf-handoff");
        var delta = new HandoffDeltaFilter(
            KnownAttachmentSha256ByWorkspace: new Dictionary<Guid, IReadOnlySet<string>>
            {
                [ws.Uid] = new HashSet<string> { keepSha }
            });
        var exportRes = await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true, DeltaFilter: delta));
        Assert.DoesNotContain(exportRes.Manifest.Entries, e => e.Path.EndsWith("001-keep.txt", StringComparison.OrdinalIgnoreCase));

        var targetRepoPath = Path.Combine(target.RootDir, "repo-delta");
        await target.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                bundlePath,
                WorkspaceBindingsOverride: new Dictionary<Guid, WorkspaceMachineBinding>
                {
                    [ws.Uid] = new WorkspaceMachineBinding { RepositoryPath = targetRepoPath }
                }),
            target.ConnectionString);

        Assert.True(File.Exists(Path.Combine(dstAttDir, "001-keep.txt")));
        Assert.Equal(keepBytes, await File.ReadAllBytesAsync(Path.Combine(dstAttDir, "001-keep.txt")));
        Assert.False(File.Exists(Path.Combine(dstAttDir, "999-stale.txt")));
        Assert.False(Directory.Exists(dstMemDir));
    }

    [Fact]
    public async Task ExportAndImport_AllowsRepoConfigJsonAndDatAttachment()
    {
        var source = Track(new MachineHarness("allowed-src"));
        var target = Track(new MachineHarness("allowed-dst"));

        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("README.md", "hello\n");
        repo.CommitAll("init");
        repo.CreateFile("src/config.json", "{\"app\":true}");

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "AllowedFilesWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        var datBytes = new byte[] { 1, 2, 3, 4 };
        var datSha = Convert.ToHexStringLower(SHA256.HashData(datBytes));
        var attDir = source.PathResolver.GetAttachmentsPath(ws.Id);
        Directory.CreateDirectory(attDir);
        await File.WriteAllBytesAsync(Path.Combine(attDir, "001-fixture.dat"), datBytes);

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            db.TaskAttachments.Add(new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "fixture.dat",
                Slug = "fixture",
                RelativePath = "001-fixture.dat",
                ContentKind = TaskAttachmentContentKind.PlainText,
                MediaType = "application/octet-stream",
                SourceKind = TaskAttachmentSourceKind.FileDrop,
                SourceRef = "fixture.dat",
                Sha256 = datSha,
                SizeBytes = datBytes.LongLength
            });
            await db.SaveChangesAsync();
        }

        var bundlePath = Path.Combine(source.RootDir, "allowed.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        var targetRepoPath = Path.Combine(target.RootDir, "restored-allowed");
        await target.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                bundlePath,
                WorkspaceBindingsOverride: new Dictionary<Guid, WorkspaceMachineBinding>
                {
                    [ws.Uid] = new WorkspaceMachineBinding { RepositoryPath = targetRepoPath }
                }),
            target.ConnectionString);

        Assert.True(File.Exists(Path.Combine(targetRepoPath, "src", "config.json")));
        Assert.Equal(datBytes, await File.ReadAllBytesAsync(Path.Combine(target.PathResolver.GetAttachmentsPath(ws.Id), "001-fixture.dat")));
    }

    [Fact]
    public async Task Import_NonWslBinding_DoesNotInvokeWslPreflightVerifier()
    {
        var source = Track(new MachineHarness("nowsl-src"));
        var wslVerifierMock = new Mock<IHandoffWslPreflightVerifier>(MockBehavior.Strict);
        if (!OperatingSystem.IsWindows())
        {
            wslVerifierMock
                .Setup(v => v.VerifyWslDistributionAsync(null, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        }
        var target = Track(new MachineHarness("nowsl-dst", wslVerifier: wslVerifierMock.Object));

        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("a.txt", "a\n");
        repo.CommitAll("init");

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var ws = await new EfCoreWorkspaceRepository(source.DbFactory).CreateAsync(new Workspace
        {
            Name = "NoWslWs",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main",
            UseWslForContainers = false
        });

        var bundlePath = Path.Combine(source.RootDir, "nowsl.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        var result = await target.Engine.ImportBundleAsync(
            new HandoffImportRequest(
                bundlePath,
                WorkspaceBindingsOverride: new Dictionary<Guid, WorkspaceMachineBinding>
                {
                    [ws.Uid] = new WorkspaceMachineBinding
                    {
                        RepositoryPath = Path.Combine(target.RootDir, "non-wsl-repo"),
                        UseWslForContainers = false,
                        WslDistribution = null
                    }
                }),
            target.ConnectionString);

        Assert.True(result.DatabaseSwapped);
        if (OperatingSystem.IsWindows())
        {
            wslVerifierMock.VerifyNoOtherCalls();
        }
        else
        {
            wslVerifierMock.Verify(
                v => v.VerifyWslDistributionAsync(null, It.IsAny<CancellationToken>()),
                Times.Once);
            wslVerifierMock.VerifyNoOtherCalls();
        }
    }

    [Fact]
    public async Task BindingResolver_DisambiguatesFolderCollisions_AndImportRejectsDuplicateManualPaths()
    {
        var source = Track(new MachineHarness("dup-src"));
        var target = Track(new MachineHarness("dup-dst"));

        var repo1Parent = Path.Combine(source.RootDir, "p1", "app");
        var repo2Parent = Path.Combine(source.RootDir, "p2", "app");
        Directory.CreateDirectory(repo1Parent);
        Directory.CreateDirectory(repo2Parent);

        var repo = Track(new TestGitRepository("main"));
        repo.CreateFile("f.txt", "1");
        repo.CommitAll("init");
        repo.RunGit($"clone \"{repo.RepositoryPath}\" \"{repo1Parent}\"", Path.GetDirectoryName(repo1Parent)!);
        repo.RunGit($"clone \"{repo.RepositoryPath}\" \"{repo2Parent}\"", Path.GetDirectoryName(repo2Parent)!);

        await using (var db = await source.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }
        var wsRepo = new EfCoreWorkspaceRepository(source.DbFactory);
        var ws1 = await wsRepo.CreateAsync(new Workspace { Name = "AppOne", RepositoryPath = repo1Parent, DefaultBaseBranch = "main" });
        var ws2 = await wsRepo.CreateAsync(new Workspace { Name = "AppTwo", RepositoryPath = repo2Parent, DefaultBaseBranch = "main" });

        var bundlePath = Path.Combine(source.RootDir, "two-same-folder.ncf-handoff");
        await source.Engine.ExportBundleAsync(new HandoffExportRequest(bundlePath, IsBackupOnly: true));

        var reposRoot = Path.Combine(target.RootDir, "repos");
        var plan = await target.Engine.PlanImportAsync(bundlePath, target.ConnectionString, defaultRepositoryRootOverride: reposRoot);
        Assert.Equal(2, plan.WorkspacePlans.Count);
        var paths = plan.WorkspacePlans.Select(p => p.ResolvedBinding!.RepositoryPath).ToList();
        Assert.Equal(2, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var sharedPath = Path.Combine(target.RootDir, "shared-target");
        await Assert.ThrowsAsync<HandoffBindingException>(() =>
            target.Engine.ImportBundleAsync(
                new HandoffImportRequest(
                    bundlePath,
                    WorkspaceBindingsOverride: new Dictionary<Guid, WorkspaceMachineBinding>
                    {
                        [ws1.Uid] = new WorkspaceMachineBinding { RepositoryPath = sharedPath },
                        [ws2.Uid] = new WorkspaceMachineBinding { RepositoryPath = sharedPath }
                    }),
                target.ConnectionString));
    }

    [Fact]
    public async Task DatabaseApplier_CheckpointsWalIntoBackupBeforeReplacingDatabase()
    {
        var harness = Track(new MachineHarness("wal-bak"));
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = "BeforeWal",
                Value = "initial",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        // Write via a connection with WAL enabled and an open reader/uncheckpointed frame
        await using (var walWriter = new SqliteConnection($"Data Source={harness.DbPath};Pooling=False"))
        {
            await walWriter.OpenAsync();
            await using var cmd = walWriter.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; INSERT INTO SystemSettings (Key, Value, UpdatedAt) VALUES ('Uncheckpointed.Key', 'wal-only-value', '2026-12-10T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var stagedPath = Path.Combine(harness.RootDir, "staged.db");
        var snapshotSvc = new SqliteSnapshotService(NullLogger<SqliteSnapshotService>.Instance);
        await snapshotSvc.CreateSnapshotAsync(harness.ConnectionString, stagedPath);

        var applier = new HandoffDatabaseApplier(harness.PathResolver, harness.OwnershipStore, NullLogger<HandoffDatabaseApplier>.Instance);
        var backupPath = await applier.ApplyDatabaseFileSwapAsync(stagedPath, harness.ConnectionString, hangfireDbConnectionString: null);

        Assert.NotNull(backupPath);
        Assert.True(File.Exists(backupPath));

        await using var verifyBak = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly;Pooling=False");
        await verifyBak.OpenAsync();
        await using var verifyCmd = verifyBak.CreateCommand();
        verifyCmd.CommandText = "SELECT Value FROM SystemSettings WHERE Key = 'Uncheckpointed.Key';";
        var val = await verifyCmd.ExecuteScalarAsync() as string;
        Assert.Equal("wal-only-value", val);
        SqliteConnection.ClearAllPools();
    }
}
