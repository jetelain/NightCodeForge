using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Handoff;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Tests;

public sealed class HandoffCommandTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_cli_handoff_{Guid.NewGuid():N}");

    public HandoffCommandTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubLivenessChecker(bool isLive) : IProcessLivenessChecker
    {
        public bool IsProcessRunning(int processId, DateTimeOffset expectedStartTimeUtc) => isLive;
    }

    private sealed class NoOpWslVerifier : IHandoffWslPreflightVerifier
    {
        public Task VerifyWslDistributionAsync(string? distributionName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubWslMetadataService : IWslMetadataService
    {
        public WslProbeResult ProbeEnvironment() => new(true, "Ubuntu", ["Ubuntu"], null);
        public string GetDefaultDistributionName() => "Ubuntu";
        public string GetDefaultUserName(string? distribution = null) => "dev";
        public void ClearCache() { }
    }

    private sealed class StubWorkspacePathResolver(string wksRoot) : IWorkspacePathResolver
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

    private sealed class StubLocalRepositoryDiscoveryService(IReadOnlyList<DiscoveredRepository>? repositories = null)
        : ILocalRepositoryDiscoveryService
    {
        private readonly IReadOnlyList<DiscoveredRepository> _repositories = repositories ?? [];

        public Task<IReadOnlyList<DiscoveredRepository>> GetDiscoveredRepositoriesAsync(
            bool forceRefresh = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_repositories);

        public Task<IReadOnlyList<string>> GetStandardRootsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public string ResolveDefaultNewRepositoryPath(string repositoryName) => repositoryName;
    }

    private HandoffCommand CreateCommand(
        bool isWebLive,
        Action<IServiceCollection>? extraOverrides = null,
        Func<string>? confirmReader = null,
        Func<string, string?>? getEnv = null,
        IReadOnlyList<DiscoveredRepository>? discoveredRepositories = null)
    {
        var wksRoot = Path.Combine(_tempDir, "wks");
        return new HandoffCommand(
            new StubLivenessChecker(isWebLive),
            getEnv ?? (_ => null),
            _tempDir,
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IHandoffWslPreflightVerifier, NoOpWslVerifier>());
                services.Replace(ServiceDescriptor.Singleton<IWslMetadataService, StubWslMetadataService>());
                services.Replace(ServiceDescriptor.Singleton<IWorkspacePathResolver>(new StubWorkspacePathResolver(wksRoot)));
                services.Replace(ServiceDescriptor.Singleton<ILocalRepositoryDiscoveryService>(
                    new StubLocalRepositoryDiscoveryService(discoveredRepositories)));
                extraOverrides?.Invoke(services);
            },
            confirmReader);
    }

    private static void RunGit(string workingDir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = System.Diagnostics.Process.Start(psi)!;
        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {err}");
        }
    }

    private static string InitSampleGitRepo(string repoDir)
    {
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        RunGit(repoDir, "config", "user.email", "cli-test@example.com");
        RunGit(repoDir, "config", "user.name", "CLI Test");
        File.WriteAllText(Path.Combine(repoDir, "README.md"), "# Sample\n");
        RunGit(repoDir, "add", ".");
        RunGit(repoDir, "commit", "-m", "Initial commit");
        return repoDir;
    }

    private async Task<string> CreateInstallRootAsync(string name, bool paused = true, bool seedWorkspace = true)
    {
        var installRoot = Path.Combine(_tempDir, name);
        var configDir = Path.Combine(installRoot, "config");
        var logsDir = Path.Combine(installRoot, "logs");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(logsDir);
        await File.WriteAllTextAsync(Path.Combine(configDir, "config.json"), "{}");

        var dbPath = Path.Combine(installRoot, "nightcodeforge.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;

        await using (var db = new AppDbContext(options))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = HandoffConstants.OperationsIsPausedSettingKey,
                Value = paused.ToString(),
                UpdatedAt = DateTimeOffset.UtcNow
            });

            if (seedWorkspace)
            {
                var repoDir = InitSampleGitRepo(Path.Combine(_tempDir, $"{name}-repo"));
                var uid = Guid.NewGuid();
                db.Workspaces.Add(new Workspace
                {
                    Uid = uid,
                    Name = "CLI Workspace",
                    RepositoryPath = repoDir,
                    DefaultBaseBranch = "main",
                    ExecutionMode = ExecutionMode.BareHost
                });

                new FileMachineBindingsStore(installRoot).UpsertWorkspaceBinding(
                    uid,
                    new WorkspaceMachineBinding
                    {
                        RepositoryPath = repoDir
                    });
            }

            await db.SaveChangesAsync();
        }

        SqliteConnection.ClearAllPools();
        return installRoot;
    }

    private static void WriteLiveLifecycleMarker(string installRoot, int pid = 42424)
    {
        var store = new InstanceLifecycleStateStore(
            Path.Combine(installRoot, "logs", InstanceLifecycleStateStore.StateFileName),
            new StubLivenessChecker(true));
        store.TryWriteState(new InstanceLifecycleState
        {
            ProcessId = pid,
            SessionId = "live-session",
            Version = "1.0.0",
            EnvironmentName = "Production",
            ContentRootPath = installRoot,
            ProcessStartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            RecordedStartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            Status = InstanceLifecycleStatus.Running
        }, out _);
    }

    [Fact]
    public void ParseHandoffOptions_ParsesAllSubcommandsAndRejectsInvalidCombinations()
    {
        var exportOpts = Program.ParseHandoffOptions(
            ["export", "--install-dir", @"C:\NCF", "--output", "out.ncf-handoff", "--send-to", "laptop", "--dirty-policy", "skip", "--backup-only"],
            out var err1);
        Assert.Null(err1);
        Assert.NotNull(exportOpts);
        Assert.Equal(HandoffSubcommand.Export, exportOpts!.Subcommand);
        Assert.Equal(@"C:\NCF", exportOpts.InstallDir);
        Assert.Equal("out.ncf-handoff", exportOpts.OutputPath);
        Assert.Equal("laptop", exportOpts.SendToPeer);
        Assert.Equal(HandoffDirtyTreePolicy.CommittedOnly, exportOpts.DirtyPolicy);
        Assert.True(exportOpts.BackupOnly);

        var importOpts = Program.ParseHandoffOptions(
            ["import", "bundle.ncf-handoff", "--auto-bind", "--default-repo-root", @"D:\Repos", "--force-overwrite-active", "--resume", "--stage"],
            out var err2);
        Assert.Null(err2);
        Assert.NotNull(importOpts);
        Assert.Equal(HandoffSubcommand.Import, importOpts!.Subcommand);
        Assert.Equal("bundle.ncf-handoff", importOpts.BundlePath);
        Assert.True(importOpts.AutoBind);
        Assert.Equal(@"D:\Repos", importOpts.DefaultRepoRoot);
        Assert.True(importOpts.ForceOverwriteActive);
        Assert.True(importOpts.Resume);
        Assert.True(importOpts.Stage);

        Assert.Null(Program.ParseHandoffOptions(["import", "file.ncf-handoff", "--from-taildrop"], out _));
        Assert.Null(Program.ParseHandoffOptions(["import"], out _));
        Assert.Null(Program.ParseHandoffOptions(["unknown"], out _));
    }

    [Fact]
    public async Task InstanceResolver_ResolvesNightCodeForgeHome_AndFailsFastWhenUnresolvable()
    {
        var installRoot = await CreateInstallRootAsync("env-home");
        var resolved = HandoffCliInstanceResolver.Resolve(
            explicitInstallDir: null,
            key => key == HandoffCliInstanceResolver.NightCodeForgeHomeEnvVar ? installRoot : null,
            currentDirectory: _tempDir);

        Assert.Equal(Path.GetFullPath(installRoot), resolved.InstallRoot);
        Assert.Contains("nightcodeforge.db", resolved.DefaultConnectionString);

        var missingHomeRoot = Path.Combine(_tempDir, "nonexistent-default-root");
        Assert.Throws<InvalidOperationException>(() =>
            HandoffCliInstanceResolver.Resolve(
                explicitInstallDir: null,
                key => key is "LOCALAPPDATA" or "HOME" ? missingHomeRoot : null,
                currentDirectory: _tempDir,
                registryInstallLocationLookup: () => null));
    }

    [Fact]
    public async Task MutatingCommands_FailFastWhenWebInstanceIsLive_WhileStatusBindingsAndStageSucceed()
    {
        var desktopRoot = await CreateInstallRootAsync("live-desktop");
        WriteLiveLifecycleMarker(desktopRoot);

        var stdout = new List<string>();
        var stderr = new List<string>();
        var liveCmd = CreateCommand(isWebLive: true);

        // Read-only status & bindings succeed even while live, and status reports Export Ready: False with LiveWebInstance blocker
        var statusCode = await liveCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Status, InstallDir = desktopRoot },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, statusCode);
        Assert.Contains(stdout, l => l.Contains("Running (PID 42424", StringComparison.Ordinal));
        Assert.Contains(stdout, l => l.Contains("Export Ready:      False", StringComparison.Ordinal));
        Assert.Contains(stdout, l => l.Contains("[LiveWebInstance]", StringComparison.Ordinal));

        var bindingsCode = await liveCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Bindings, InstallDir = desktopRoot },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, bindingsCode);

        // Mutating export, reclaim, and non-stage import must fail fast
        stderr.Clear();
        var exportCode = await liveCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot },
            stdout.Add,
            stderr.Add);
        Assert.Equal(1, exportCode);
        Assert.Contains(stderr, l => l.Contains("live NightCodeForge Web instance", StringComparison.OrdinalIgnoreCase));

        stderr.Clear();
        var reclaimCode = await liveCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Reclaim, InstallDir = desktopRoot, Force = true },
            stdout.Add,
            stderr.Add);
        Assert.Equal(1, reclaimCode);
        Assert.Contains(stderr, l => l.Contains("live NightCodeForge Web instance", StringComparison.OrdinalIgnoreCase));

        // Non-stage import fails fast while live
        stderr.Clear();
        var dummyBundle = Path.Combine(_tempDir, "dummy.ncf-handoff");
        await File.WriteAllTextAsync(dummyBundle, "not-read-before-guard");
        var importCode = await liveCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = desktopRoot, BundlePath = dummyBundle, Stage = false },
            stdout.Add,
            stderr.Add);
        Assert.Equal(1, importCode);
        Assert.Contains(stderr, l => l.Contains("live NightCodeForge Web instance", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExportImportFreshMachineBootstrap_Stage_AndReclaim_WorkEndToEnd()
    {
        var desktopRoot = await CreateInstallRootAsync("desktop-cli", paused: true, seedWorkspace: true);
        var bundleOut = Path.Combine(_tempDir, "handoff.ncf-handoff");
        var stdout = new List<string>();
        var stderr = new List<string>();

        var offlineCmd = CreateCommand(isWebLive: false, confirmReader: () => "reclaim");

        // 1. Export from Desktop -> enters Standby
        var exportCode = await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot, OutputPath = bundleOut },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, exportCode);
        Assert.True(File.Exists(bundleOut));
        Assert.Equal(InstanceOwnershipState.Standby, new FileInstanceOwnershipStore(desktopRoot).GetCurrent().State);

        // 2. Fresh Laptop bootstrap with --auto-bind --default-repo-root (NoDatabase)
        var laptopRoot = Path.Combine(_tempDir, "laptop-cli");
        Directory.CreateDirectory(Path.Combine(laptopRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(laptopRoot, "config", "config.json"), "{}");
        var defaultReposRoot = Path.Combine(_tempDir, "laptop-repos");

        stdout.Clear();
        stderr.Clear();
        var importCode = await offlineCmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = laptopRoot,
                BundlePath = bundleOut,
                AutoBind = true,
                DefaultRepoRoot = defaultReposRoot
            },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, importCode);
        Assert.True(File.Exists(Path.Combine(laptopRoot, "nightcodeforge.db")));
        Assert.NotNull(HandoffStartupCoordinator.TryReadPostImportBanner(laptopRoot));

        // 3. Staged import on live Laptop -> creates pending marker without touching live DB
        WriteLiveLifecycleMarker(laptopRoot);
        var liveCmd = CreateCommand(isWebLive: true);
        var stageCode = await liveCmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = laptopRoot,
                BundlePath = bundleOut,
                AutoBind = true,
                DefaultRepoRoot = defaultReposRoot,
                ForceOverwriteActive = true,
                Stage = true
            },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, stageCode);
        Assert.NotNull(HandoffStartupCoordinator.TryReadPendingMarker(laptopRoot));

        // 4. Reclaim on Desktop -> clears Standby back to Active
        var reclaimCode = await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Reclaim, InstallDir = desktopRoot, Force = true },
            stdout.Add,
            stderr.Add);
        Assert.Equal(0, reclaimCode);
        Assert.Equal(InstanceOwnershipState.Active, new FileInstanceOwnershipStore(desktopRoot).GetCurrent().State);
    }

    [Fact]
    public async Task DirectImport_ClearsStalePendingMarker_AndReleasesSqliteHandlesWithoutManualClearAllPools()
    {
        var desktopRoot = await CreateInstallRootAsync("desktop-clean", paused: true, seedWorkspace: true);
        var bundleA = Path.Combine(_tempDir, "bundleA.ncf-handoff");
        var bundleB = Path.Combine(_tempDir, "bundleB.ncf-handoff");
        var offlineCmd = CreateCommand(isWebLive: false);

        Assert.Equal(0, await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot, OutputPath = bundleA, BackupOnly = true },
            _ => { },
            _ => { }));
        Assert.Equal(0, await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot, OutputPath = bundleB, BackupOnly = true },
            _ => { },
            _ => { }));

        // Verify DB file is immediately deletable after status/bindings/export without calling ClearAllPools() in test code
        var probeRoot = await CreateInstallRootAsync("handle-probe", paused: true, seedWorkspace: true);
        Assert.Equal(0, await offlineCmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Status, InstallDir = probeRoot }, _ => { }, _ => { }));
        Assert.Equal(0, await offlineCmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Bindings, InstallDir = probeRoot }, _ => { }, _ => { }));
        Assert.Equal(0, await offlineCmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = probeRoot, OutputPath = Path.Combine(_tempDir, "probe.ncf-handoff") }, _ => { }, _ => { }));
        File.Delete(Path.Combine(probeRoot, "nightcodeforge.db"));
        Assert.False(File.Exists(Path.Combine(probeRoot, "nightcodeforge.db")));

        // Stage bundleA first on laptop, then direct-import bundleB -> stale marker & staged snapshot must be removed
        var laptopRoot = Path.Combine(_tempDir, "laptop-stale-marker");
        Directory.CreateDirectory(Path.Combine(laptopRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(laptopRoot, "config", "config.json"), "{}");
        var defaultReposRoot = Path.Combine(_tempDir, "laptop-stale-repos");

        var liveCmd = CreateCommand(isWebLive: true);
        Assert.Equal(0, await liveCmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = laptopRoot,
                BundlePath = bundleA,
                AutoBind = true,
                DefaultRepoRoot = defaultReposRoot,
                Stage = true
            },
            _ => { },
            _ => { }));
        var stagedMarker = HandoffStartupCoordinator.TryReadPendingMarker(laptopRoot);
        Assert.NotNull(stagedMarker);
        Assert.True(File.Exists(stagedMarker!.StagedDatabasePath));

        Assert.Equal(0, await offlineCmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = laptopRoot,
                BundlePath = bundleB,
                AutoBind = true,
                DefaultRepoRoot = defaultReposRoot,
                Stage = false
            },
            _ => { },
            _ => { }));

        Assert.Null(HandoffStartupCoordinator.TryReadPendingMarker(laptopRoot));
        Assert.False(File.Exists(stagedMarker.StagedDatabasePath));
    }

    [Fact]
    public async Task AutoBind_MatchesExistingDiscoveredRepositoryByHostRootCommits()
    {
        var desktopRoot = await CreateInstallRootAsync("desktop-automatch", paused: true, seedWorkspace: true);
        var bundlePath = Path.Combine(_tempDir, "automatch.ncf-handoff");
        var offlineCmd = CreateCommand(isWebLive: false);

        Assert.Equal(0, await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot, OutputPath = bundlePath, BackupOnly = true },
            _ => { },
            _ => { }));

        // Clone the desktop repo to a different folder on "laptop" so it shares root commit SHA
        var desktopRepo = Path.Combine(_tempDir, "desktop-automatch-repo");
        var laptopExistingRepo = Path.Combine(_tempDir, "laptop-renamed-checkout");
        RunGit(_tempDir, "clone", desktopRepo, laptopExistingRepo);

        var laptopRoot = Path.Combine(_tempDir, "laptop-automatch");
        Directory.CreateDirectory(Path.Combine(laptopRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(laptopRoot, "config", "config.json"), "{}");

        var autoBindCmd = CreateCommand(
            isWebLive: false,
            discoveredRepositories:
            [
                new DiscoveredRepository(
                    Name: "laptop-renamed-checkout",
                    FullPath: laptopExistingRepo,
                    CurrentBranch: "main",
                    LastModified: DateTimeOffset.UtcNow,
                    HasRemoteOrigin: false,
                    RemoteOriginUrl: null)
            ]);

        var code = await autoBindCmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = laptopRoot,
                BundlePath = bundlePath,
                AutoBind = true
            },
            _ => { },
            _ => { });

        Assert.Equal(0, code);
        var bindings = new FileMachineBindingsStore(laptopRoot).Load();
        var binding = Assert.Single(bindings.Workspaces).Value;
        Assert.Equal(Path.GetFullPath(laptopExistingRepo), binding.RepositoryPath);
    }

    [Fact]
    public async Task ImportFromTaildrop_IsolatesRuns_AndFailsFastWhenNewestIsCorruptOrQueueEmpty()
    {
        var desktopRoot = await CreateInstallRootAsync("desktop-td", paused: true, seedWorkspace: true);
        var bundlePath = Path.Combine(_tempDir, "td-source.ncf-handoff");
        var offlineCmd = CreateCommand(isWebLive: false);
        Assert.Equal(0, await offlineCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = desktopRoot, OutputPath = bundlePath, BackupOnly = true },
            _ => { },
            _ => { }));

        var laptopRoot = Path.Combine(_tempDir, "laptop-td");
        Directory.CreateDirectory(Path.Combine(laptopRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(laptopRoot, "config", "config.json"), "{}");

        var callNumber = 0;
        var taildropMock = new Mock<ITaildropTransferService>();
        taildropMock.Setup(t => t.ReceiveBundlesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string dir, CancellationToken _) =>
            {
                callNumber++;
                Directory.CreateDirectory(dir);
                if (callNumber == 1)
                {
                    var target = Path.Combine(dir, "incoming1.ncf-handoff");
                    File.Copy(bundlePath, target, overwrite: true);
                    return
                    [
                        new TaildropReceivedBundle(
                            target,
                            "incoming1.ncf-handoff",
                            new FileInfo(target).Length,
                            DateTimeOffset.UtcNow,
                            new HandoffManifest { BundleId = Guid.NewGuid(), SourceMachineName = "DESKTOP" },
                            null)
                    ];
                }

                if (callNumber == 2)
                {
                    // Second run receives nothing new (must NOT re-import run 1's bundle)
                    return [];
                }

                // Third run: newest bundle is corrupt while older bundle in same batch is valid -> fail fast
                var badFile = Path.Combine(dir, "newest-corrupt.ncf-handoff");
                File.WriteAllText(badFile, "corrupt");
                var oldValid = Path.Combine(dir, "older-valid.ncf-handoff");
                File.Copy(bundlePath, oldValid, overwrite: true);
                return
                [
                    new TaildropReceivedBundle(badFile, "newest-corrupt.ncf-handoff", 7, DateTimeOffset.UtcNow, null, "Corrupt ZIP header"),
                    new TaildropReceivedBundle(oldValid, "older-valid.ncf-handoff", new FileInfo(oldValid).Length, DateTimeOffset.UtcNow.AddMinutes(-5), new HandoffManifest { BundleId = Guid.NewGuid(), SourceMachineName = "DESKTOP" }, null)
                ];
            });

        var cmd = CreateCommand(
            isWebLive: false,
            extraOverrides: s => s.Replace(ServiceDescriptor.Singleton(taildropMock.Object)));

        var defaultRoot = Path.Combine(_tempDir, "td-repos");
        var code1 = await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = laptopRoot, FromTaildrop = true, AutoBind = true, DefaultRepoRoot = defaultRoot },
            _ => { },
            _ => { });
        Assert.Equal(0, code1);

        var stderr2 = new List<string>();
        var code2 = await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = laptopRoot, FromTaildrop = true, AutoBind = true, DefaultRepoRoot = defaultRoot, ForceOverwriteActive = true },
            _ => { },
            stderr2.Add);
        Assert.Equal(1, code2);
        Assert.Contains(stderr2, l => l.Contains("No '.ncf-handoff' bundles", StringComparison.Ordinal));

        var stderr3 = new List<string>();
        var code3 = await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = laptopRoot, FromTaildrop = true, AutoBind = true, DefaultRepoRoot = defaultRoot, ForceOverwriteActive = true },
            _ => { },
            stderr3.Add);
        Assert.Equal(1, code3);
        Assert.Contains(stderr3, l => l.Contains("newest-corrupt.ncf-handoff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Guardrails_HandleNoDatabase_ZeroByteDb_CorruptZip_RelativeRoot_AndSchemaMismatch()
    {
        // 1. NoDatabase export fails fast without creating a stray 0-byte nightcodeforge.db
        var emptyRoot = Path.Combine(_tempDir, "empty-no-db");
        Directory.CreateDirectory(Path.Combine(emptyRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(emptyRoot, "config", "config.json"), "{}");
        var cmd = CreateCommand(isWebLive: false);

        var noDbErr = new List<string>();
        var noDbCode = await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = emptyRoot },
            _ => { },
            noDbErr.Add);
        Assert.Equal(1, noDbCode);
        Assert.False(File.Exists(Path.Combine(emptyRoot, "nightcodeforge.db")));

        // 2. 0-byte DB does not crash status or bindings
        await File.WriteAllBytesAsync(Path.Combine(emptyRoot, "nightcodeforge.db"), []);
        var zeroOut = new List<string>();
        Assert.Equal(0, await cmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Status, InstallDir = emptyRoot }, zeroOut.Add, _ => { }));
        Assert.Contains(zeroOut, l => l.Contains("uninitialized", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, await cmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Bindings, InstallDir = emptyRoot }, _ => { }, _ => { }));

        // 3. Corrupt non-ZIP bundle returns exit code 1 cleanly
        var corruptBundle = Path.Combine(_tempDir, "corrupt.ncf-handoff");
        await File.WriteAllTextAsync(corruptBundle, "not-a-zip");
        var zipErr = new List<string>();
        Assert.Equal(1, await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = emptyRoot, BundlePath = corruptBundle },
            _ => { },
            zipErr.Add));
        Assert.Contains(zipErr, l => l.Contains("[ncf] Error:", StringComparison.Ordinal));

        // 4. Schema mismatch surfaces real local migration ID (not 'none')
        var sourceRoot = await CreateInstallRootAsync("schema-src", paused: true, seedWorkspace: true);
        var validBundle = Path.Combine(_tempDir, "schema-src.ncf-handoff");
        Assert.Equal(0, await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = sourceRoot, OutputPath = validBundle, BackupOnly = true },
            _ => { },
            _ => { }));

        var futureBundle = Path.Combine(_tempDir, "future-schema.ncf-handoff");
        File.Copy(validBundle, futureBundle, overwrite: true);
        using (var zip = ZipFile.Open(futureBundle, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry(HandoffConstants.ManifestEntryName)!;
            string manifestText;
            using (var reader = new StreamReader(entry.Open()))
            {
                manifestText = await reader.ReadToEndAsync();
            }
            var doc = JsonNode.Parse(manifestText)!.AsObject();
            var originalMigration = doc["latestEfMigrationId"]!.GetValue<string>();
            doc["latestEfMigrationId"] = "20990101000000_FutureMigration";
            entry.Delete();
            var newEntry = zip.CreateEntry(HandoffConstants.ManifestEntryName);
            await using var writer = new StreamWriter(newEntry.Open());
            await writer.WriteAsync(doc.ToJsonString());
            Assert.False(string.IsNullOrWhiteSpace(originalMigration));
        }

        var schemaErr = new List<string>();
        var schemaCode = await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = emptyRoot, BundlePath = futureBundle },
            _ => { },
            schemaErr.Add);
        Assert.Equal(1, schemaCode);
        Assert.Contains(schemaErr, l => l.Contains("20990101000000_FutureMigration", StringComparison.Ordinal));
        Assert.DoesNotContain(schemaErr, l => l.Contains("'none'", StringComparison.Ordinal));
        Assert.Contains(schemaErr, l => l.Contains("Upgrade All Components", StringComparison.Ordinal));

        // 5. Relative --default-repo-root is normalized to rooted path, Active overwrite guard, and --resume
        var targetRoot = await CreateInstallRootAsync("active-target", paused: true, seedWorkspace: true);
        var activeErr = new List<string>();
        Assert.Equal(1, await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Import, InstallDir = targetRoot, BundlePath = validBundle, AutoBind = true, DefaultRepoRoot = "rel-repos" },
            _ => { },
            activeErr.Add));
        Assert.Contains(activeErr, l => l.Contains("--force-overwrite-active", StringComparison.Ordinal));

        var resumeErr = new List<string>();
        var resumeCode = await cmd.ExecuteAsync(
            new HandoffOptions
            {
                Subcommand = HandoffSubcommand.Import,
                InstallDir = targetRoot,
                BundlePath = validBundle,
                AutoBind = true,
                DefaultRepoRoot = "rel-repos",
                ForceOverwriteActive = true,
                Resume = true
            },
            _ => { },
            resumeErr.Add);
        Assert.True(resumeCode == 0, $"Expected exit code 0 but got {resumeCode}: {string.Join(" | ", resumeErr)}");

        var savedBindings = new FileMachineBindingsStore(targetRoot).Load();
        Assert.NotNull(savedBindings.DefaultRepositoryRoot);
        Assert.True(Path.IsPathRooted(savedBindings.DefaultRepositoryRoot));
        Assert.Equal(Path.Combine(_tempDir, "rel-repos"), savedBindings.DefaultRepositoryRoot);
    }

    [Fact]
    public async Task ExportOptions_BindingsValidation_ReclaimConfirmation_AndInstanceResolver()
    {
        // 1. Unpaused export fails; --backup-only stays Active; --send-to rolls back Standby on failure
        var unpausedRoot = await CreateInstallRootAsync("unpaused-cli", paused: false, seedWorkspace: true);
        var cmd = CreateCommand(isWebLive: false);
        Assert.Equal(1, await cmd.ExecuteAsync(new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = unpausedRoot }, _ => { }, _ => { }));

        var pausedRoot = await CreateInstallRootAsync("backup-cli", paused: true, seedWorkspace: true);
        var backupOut = Path.Combine(_tempDir, "backup.ncf-handoff");
        Assert.Equal(0, await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = pausedRoot, OutputPath = backupOut, BackupOnly = true },
            _ => { },
            _ => { }));
        Assert.Equal(InstanceOwnershipState.Active, new FileInstanceOwnershipStore(pausedRoot).GetCurrent().State);

        var taildropMock = new Mock<ITaildropTransferService>();
        taildropMock.Setup(t => t.ValidatePeerTarget("laptop")).Returns("laptop");
        taildropMock.Setup(t => t.SendBundleAsync(It.IsAny<string>(), "laptop", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HandoffException("Taildrop offline"));
        var failingTdCmd = CreateCommand(isWebLive: false, extraOverrides: s => s.Replace(ServiceDescriptor.Singleton(taildropMock.Object)));
        Assert.Equal(1, await failingTdCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Export, InstallDir = pausedRoot, SendToPeer = "laptop" },
            _ => { },
            _ => { }));
        Assert.Equal(InstanceOwnershipState.Active, new FileInstanceOwnershipStore(pausedRoot).GetCurrent().State);

        // 2. Interactive reclaim confirmation: wrong input aborts, "reclaim" succeeds
        var standbyRoot = await CreateInstallRootAsync("reclaim-cli", paused: true, seedWorkspace: false);
        new FileInstanceOwnershipStore(standbyRoot).TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "peer", "src");
        var abortReclaimCmd = CreateCommand(isWebLive: false, confirmReader: () => "nope");
        Assert.Equal(1, await abortReclaimCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Reclaim, InstallDir = standbyRoot },
            _ => { },
            _ => { }));
        Assert.Equal(InstanceOwnershipState.Standby, new FileInstanceOwnershipStore(standbyRoot).GetCurrent().State);

        var okReclaimCmd = CreateCommand(isWebLive: false, confirmReader: () => "reclaim");
        Assert.Equal(0, await okReclaimCmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Reclaim, InstallDir = standbyRoot },
            _ => { },
            _ => { }));
        Assert.Equal(InstanceOwnershipState.Active, new FileInstanceOwnershipStore(standbyRoot).GetCurrent().State);

        // 3. Bindings validation: RELATIVE_PATH, MISSING_DIR, NOT_GIT_REPO
        var bindingsRoot = await CreateInstallRootAsync("bindings-check", paused: true, seedWorkspace: false);
        var notGitDir = Path.Combine(_tempDir, "plain-folder");
        Directory.CreateDirectory(notGitDir);
        var bindingsStore = new FileMachineBindingsStore(bindingsRoot);
        bindingsStore.UpsertWorkspaceBinding(Guid.NewGuid(), new WorkspaceMachineBinding { RepositoryPath = "relative/path" });
        bindingsStore.UpsertWorkspaceBinding(Guid.NewGuid(), new WorkspaceMachineBinding { RepositoryPath = Path.Combine(_tempDir, "does-not-exist") });
        bindingsStore.UpsertWorkspaceBinding(Guid.NewGuid(), new WorkspaceMachineBinding { RepositoryPath = notGitDir });

        var bindingsOut = new List<string>();
        Assert.Equal(1, await cmd.ExecuteAsync(
            new HandoffOptions { Subcommand = HandoffSubcommand.Bindings, InstallDir = bindingsRoot },
            bindingsOut.Add,
            _ => { }));
        Assert.Contains(bindingsOut, l => l.Contains("[RELATIVE_PATH]", StringComparison.Ordinal));
        Assert.Contains(bindingsOut, l => l.Contains("[MISSING_DIR]", StringComparison.Ordinal));
        Assert.Contains(bindingsOut, l => l.Contains("[NOT_GIT_REPO]", StringComparison.Ordinal));

        // 4. InstanceResolver: config precedence, DataSource= alias, whitespace connection fallback, custom LogsDirectory, Dispose()
        var resolvedRoot = Path.Combine(_tempDir, "resolver-precedence");
        Directory.CreateDirectory(Path.Combine(resolvedRoot, "config"));
        await File.WriteAllTextAsync(Path.Combine(resolvedRoot, "appsettings.json"), """{"ConnectionStrings":{"DefaultConnection":"DataSource=base.db;"},"Logging":{"LogsDirectory":"base-logs"}}""");
        await File.WriteAllTextAsync(Path.Combine(resolvedRoot, "appsettings.Production.json"), """{"ConnectionStrings":{"DefaultConnection":"DataSource=prod/app.db;","HangfireConnection":"  "},"Logging":{"LogsDirectory":"prod-logs"}}""");
        await File.WriteAllTextAsync(Path.Combine(resolvedRoot, "config", "config.json"), """{"Logging":{"LogsDirectory":"user-logs"}}""");

        using (var resolved = HandoffCliInstanceResolver.Resolve(resolvedRoot, _ => null, _tempDir))
        {
            Assert.Contains(Path.Combine(resolvedRoot, "prod", "app.db"), resolved.DefaultConnectionString);
            Assert.Contains("nightcodeforge_hangfire.db", resolved.HangfireConnectionString);
            Assert.Equal(Path.Combine(resolvedRoot, "user-logs"), resolved.LogsDirectory);
        }

        // 5. Parser edge cases
        Assert.Null(Program.ParseHandoffOptions(["import", "", "b.ncf-handoff"], out _));
        Assert.Null(Program.ParseHandoffOptions(["export", "--dirty-policy=invalid"], out _));
        Assert.Null(Program.ParseHandoffOptions(["status", "--output", "x"], out _));
        Assert.NotNull(Program.ParseHandoffOptions(["status", "--install-dir=C:\\NCF"], out _));
        Assert.NotNull(Program.ParseHandoffOptions(["bindings"], out _));
        Assert.NotNull(Program.ParseHandoffOptions(["reclaim", "--force"], out _));
    }
}
