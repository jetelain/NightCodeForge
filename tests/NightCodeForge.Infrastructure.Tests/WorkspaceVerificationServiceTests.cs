using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Services;
using NightCodeForge.Infrastructure.Showcase;

namespace NightCodeForge.Infrastructure.Tests;

public sealed class WorkspaceVerificationServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Workspace _workspace;
    private readonly Mock<IWorkspaceRepository> _workspaceRepo = new();
    private readonly Mock<IWorkspaceLockProvider> _lockProvider = new();
    private readonly Mock<IInstanceOwnershipStore> _ownershipStore = new();
    private readonly Mock<IGitMirrorSyncService> _mirrorSync = new();
    private readonly Mock<IGitWorkspaceManager> _gitManager = new();
    private readonly Mock<IExecutionEnvironmentProvider> _envProvider = new();
    private readonly Mock<IContainerEnvironmentFactory> _containerFactory = new();
    private readonly Mock<IEnvironmentDiagnosticShellService> _diagnosticShell = new();
    private readonly Mock<IExecutionEnvironment> _verifyEnv = new();
    private readonly ISecretRedactor _secretRedactor = SecretRedactor.CreatePatternOnly();

    private SandboxScopeDescriptor? _capturedScope;
    private bool _cleanupCalledWithNone;
    private bool _worktreeRemovedWithNone;
    private int _lockAcquireCount;

    public WorkspaceVerificationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-verify-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "clone"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "verify"));
        Directory.CreateDirectory(Path.Combine(_tempDir, ".nightcodeforge"));

        _workspace = new Workspace
        {
            Id = 42,
            Name = "SmokeDemo",
            RepositoryPath = _tempDir,
            Ext4MirrorPath = Path.Combine(_tempDir, "clone"),
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerName = null
        };

        _ownershipStore.Setup(o => o.IsStandby).Returns(false);
        _ownershipStore.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord { State = InstanceOwnershipState.Active });

        _workspaceRepo.Setup(r => r.GetByIdAsync(_workspace.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_workspace);
        _workspaceRepo.Setup(r => r.UpdateAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _lockProvider.Setup(l => l.AcquireLockAsync(_workspace.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref _lockAcquireCount);
                return Task.FromResult<IDisposable>(new DummyLease());
            });

        _gitManager.Setup(g => g.CheckoutWorkspaceVerificationWorktreeAsync(_workspace, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Path.Combine(_tempDir, "verify"));
        _gitManager.Setup(g => g.GetWorkspaceVerificationWorktreeHeadShaAsync(_workspace, It.IsAny<CancellationToken>()))
            .ReturnsAsync("0123456789abcdef0123456789abcdef01234567");
        _gitManager.Setup(g => g.GetBaseBranchHeadShaAsync(_workspace, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync("ffffffffffffffffffffffffffffffffffffffff");
        _gitManager.Setup(g => g.RemoveWorkspaceVerificationWorktreeAsync(_workspace, It.IsAny<CancellationToken>()))
            .Callback<Workspace, CancellationToken>((_, ct) => _worktreeRemovedWithNone = ct == CancellationToken.None)
            .Returns(Task.CompletedTask);

        var baseMountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: Path.Combine(_tempDir, "clone"),
            wslWorkingDirectory: "/home/user/.nightcodeforge/wks/42/clone",
            isReadOnly: false,
            taskId: null,
            hostCloneDirectory: Path.Combine(_tempDir, "clone"),
            wslCloneDirectory: "/home/user/.nightcodeforge/wks/42/clone",
            hostTmpDirectory: Path.Combine(_tempDir, "tmp"),
            wslTmpDirectory: "/home/user/.nightcodeforge/wks/42/tmp",
            additionalEntries:
            [
                new VirtualMountEntry("skills", SandboxMountTable.GlobalSkillsVirtualPath, Path.Combine(_tempDir, "skills"), "/home/user/.nightcodeforge/skills", isReadOnly: true)
            ],
            hostAttachmentsDirectory: Path.Combine(_tempDir, "attachments"),
            wslAttachmentsDirectory: "/home/user/.nightcodeforge/wks/42/attachments");

        var baseScope = SandboxScopeDescriptor.ForWorkspace(
            _workspace,
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: baseMountTable,
            defaultWorkingDirectory: "/workspace/clone",
            hostWorkspacePath: _tempDir,
            canonicalClonePath: Path.Combine(_tempDir, "clone"));

        _containerFactory.Setup(f => f.BuildWorkspaceScope(_workspace, SandboxSecurityTier.Standard, null))
            .Returns(baseScope with { ContainerName = "ncf-sandbox-42" });

        _envProvider.Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((scope, _) => _capturedScope = scope)
            .ReturnsAsync(_verifyEnv.Object);

        _envProvider.Setup(p => p.CleanupScopeEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((_, ct) => _cleanupCalledWithNone = ct == CancellationToken.None)
            .Returns(Task.CompletedTask);

        _diagnosticShell.Setup(d => d.RunEnvironmentDoctorForScopeAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EnvironmentDoctorCheckItem("Runtime", "Container", DoctorCheckStatus.Passed, "OK", null)]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private WorkspaceVerificationService CreateSut() =>
        new(
            _workspaceRepo.Object,
            _lockProvider.Object,
            _ownershipStore.Object,
            _mirrorSync.Object,
            _gitManager.Object,
            _envProvider.Object,
            _containerFactory.Object,
            _diagnosticShell.Object,
            _secretRedactor,
            NullLogger<WorkspaceVerificationService>.Instance);

    private void WriteConfig(string json)
    {
        File.WriteAllText(Path.Combine(_tempDir, "verify", ".nightcodeforge", "config.json"), json);
    }

    private void EnsureVerifyConfigDir() =>
        Directory.CreateDirectory(Path.Combine(_tempDir, "verify", ".nightcodeforge"));

    [Fact]
    public async Task VerifyWorkspaceAsync_AllPhasesPass_UsesDedicatedVerifyIdentityAndPersistsMetadata()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test","allowNoTests":false}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(
                It.Is<string>(c => c.StartsWith("dotnet build")),
                "/workspace/verify",
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false));

        _verifyEnv.Setup(e => e.ExecuteAsync(
                It.Is<string>(c => c.StartsWith("dotnet test") && c.Contains(WorkflowDefaults.FastTestCategoryFilter)),
                "/workspace/verify",
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Total tests: 12. Passed: 12. Failed: 0.", string.Empty, TimeSpan.Zero, false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.Passed, result.Status);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", result.VerifiedCommitSha);
        Assert.Equal("ncf-sandbox-42-verify", result.ContainerName);
        Assert.NotNull(_capturedScope);
        Assert.Equal("ncf-sandbox-42-verify", _capturedScope!.ContainerName);
        Assert.Equal(SandboxScopeDescriptor.BuildVerifyCacheKey(42), _capturedScope.ScopeCacheKey);
        Assert.Null(_capturedScope.TaskId);
        Assert.False(_capturedScope.IsTriageScope());
        Assert.Equal(SandboxMountTable.WorkspaceVerifyVirtualPath, _capturedScope.DefaultWorkingDirectory);
        Assert.Equal(4, result.Phases.Count);
        Assert.All(result.Phases, p => Assert.Equal(WorkspaceVerificationPhaseStatus.Passed, p.Status));
        Assert.NotNull(result.TestSummary);
        Assert.Equal(12, result.TestSummary!.Total);
        Assert.Equal(12, result.TestSummary.Passed);
        Assert.True(result.TestSummary.UsedFastCategoryFilter);
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
        Assert.Equal(1, _lockAcquireCount);
        Assert.Equal(WorkspaceVerificationStatus.Passed, _workspace.LastVerificationStatus);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", _workspace.LastVerifiedCommitSha);
        Assert.NotNull(_workspace.LastVerifiedAtUtc);
        _workspaceRepo.Verify(r => r.UpdateAsync(_workspace, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_ZeroTestsWithAllowNoTestsTrue_ReturnsPassedWithWarnings()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test","allowNoTests":true}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false));
        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet test")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "No test matches the given testcase filter.", string.Empty, TimeSpan.Zero, false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.PassedWithWarnings, result.Status);
        Assert.Equal(WorkspaceVerificationPhaseStatus.Warning, result.Phases[3].Status);
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_ZeroTestsWithAllowNoTestsFalse_ReturnsFailedWithHint()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test","allowNoTests":false}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false));
        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet test")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Total tests: 0.", string.Empty, TimeSpan.Zero, false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.Failed, result.Status);
        Assert.Contains(result.RemediationHints, h => h.Contains("allowNoTests", StringComparison.OrdinalIgnoreCase));
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_BuildFailure_RedactsSecretsAndEmitsRemediationHints()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test"}""");

        var fakeToken = "ghp_" + new string('A', 36);
        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(
                1,
                string.Empty,
                $"error NETSDK1100: To build a project targeting Windows on this operating system. token={fakeToken}",
                TimeSpan.Zero,
                false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.Failed, result.Status);
        Assert.Contains(result.RemediationHints, h => h.Contains("ncf init --solution", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fakeToken, result.Summary);
        Assert.DoesNotContain(fakeToken, result.Phases[2].StderrTail ?? string.Empty);
        Assert.DoesNotContain(fakeToken, _workspace.LastVerificationSummary ?? string.Empty);
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_SkipTestsTrue_SkipsTestPhaseAndPasses()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test"}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest(SkipTests: true));

        Assert.Equal(WorkspaceVerificationStatus.Passed, result.Status);
        Assert.Equal(WorkspaceVerificationPhaseStatus.Skipped, result.Phases[3].Status);
        _verifyEnv.Verify(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet test")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_WhenCancelledDuringBuild_StillCleansUpScopeAndWorktreeWithNoneToken()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test"}""");
        using var cts = new CancellationTokenSource();

        _verifyEnv.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string? _, int? _, IReadOnlyDictionary<string, string>? _, CancellationToken ct) =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return new CommandResult(0, string.Empty, string.Empty, TimeSpan.Zero, false);
            });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest(), cts.Token));

        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_WhenStandby_ThrowsInstanceStandbyException()
    {
        _ownershipStore.Setup(o => o.IsStandby).Returns(true);
        await Assert.ThrowsAsync<InstanceStandbyException>(() =>
            CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(3601)]
    public async Task VerifyWorkspaceAsync_InvalidTimeout_ThrowsArgumentOutOfRangeException(int timeoutSeconds)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest(TimeoutSeconds: timeoutSeconds)));
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_SerializesConcurrentRunsViaWorkspaceLock()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test"}""");

        var semaphore = new SemaphoreSlim(1, 1);
        var activeCount = 0;
        var maxConcurrent = 0;

        _lockProvider.Setup(l => l.AcquireLockAsync(_workspace.Id, It.IsAny<CancellationToken>()))
            .Returns(async (int _, CancellationToken ct) =>
            {
                await semaphore.WaitAsync(ct);
                var now = Interlocked.Increment(ref activeCount);
                if (now > maxConcurrent) maxConcurrent = now;
                return (IDisposable)new CallbackLease(() =>
                {
                    Interlocked.Decrement(ref activeCount);
                    semaphore.Release();
                });
            });

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Delay(30);
                return new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false);
            });

        var sut = CreateSut();
        await Task.WhenAll(
            sut.VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest(SkipTests: true)),
            sut.VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest(SkipTests: true)));

        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void ApplyFastTestOptions_VsTestInjectsFilterBeforeSeparator_MtpSkipsFilter()
    {
        var (vsCmd, vsApplied) = WorkspaceVerificationService.ApplyFastTestOptions("dotnet test My.sln -- RunConfiguration.MaxCpuCount=1");
        Assert.True(vsApplied);
        var filterIdx = vsCmd.IndexOf(WorkflowDefaults.FastTestCategoryFilter, StringComparison.Ordinal);
        var sepIdx = vsCmd.IndexOf(" -- ", StringComparison.Ordinal);
        Assert.True(filterIdx > 0 && filterIdx < sepIdx);

        var (mtpCmd, mtpApplied) = WorkspaceVerificationService.ApplyFastTestOptions("dotnet test --solution My.slnx --no-build");
        Assert.False(mtpApplied);
        Assert.DoesNotContain("--filter", mtpCmd);
    }

    [Fact]
    public void VerifyScopeIdentity_IsNotTriageAndNotTaskContainer()
    {
        var name = SandboxScopeDescriptor.BuildVerifyContainerBaseName("ncf-sandbox-7");
        Assert.Equal("ncf-sandbox-7-verify", name);
        Assert.DoesNotContain("-task-", name);

        var key = SandboxScopeDescriptor.BuildVerifyCacheKey(7);
        Assert.Equal("ws:7:verify:tier:Standard", key);

        var mountTable = SandboxMountTable.ForWorkspaceVerification(
            hostVerifyDirectory: "/wks/7/verify",
            hostCloneDirectory: "/wks/7/clone");
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            workspaceId: 7,
            containerName: name,
            scopeCacheKey: key,
            defaultWorkingDirectory: SandboxMountTable.WorkspaceVerifyVirtualPath);

        Assert.False(scope.IsTriageScope());
        Assert.Equal("ncf-sandbox-7-verify", ContainerMountAndDriftBuilder.ResolveContainerName(scope));
    }

    [Fact]
    public async Task WorkspaceGitRecoveryService_ExcludesVerifyWorktree()
    {
        var gitRunner = new Mock<IGitCliRunner>();
        gitRunner.Setup(g => g.ExecuteAsync(
                It.IsAny<string>(),
                It.Is<IEnumerable<string>>(args => args.SequenceEqual(new[] { "worktree", "list", "--porcelain" })),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "worktree /wks/42/clone\nworktree /wks/42/verify\nworktree /wks/42/task-9\n", string.Empty, TimeSpan.Zero));

        gitRunner.Setup(g => g.ExecuteAsync(
                It.IsAny<string>(),
                It.Is<IEnumerable<string>>(args => args.SequenceEqual(new[] { "worktree", "list", "--porcelain" })),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "worktree /wks/42/clone\nworktree /wks/42/verify\nworktree /wks/42/task-9\n", string.Empty, TimeSpan.Zero));

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(t => t.GetByWorkspaceIdAsync(_workspace.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var recovery = new WorkspaceGitRecoveryService(
            gitRunner.Object,
            _gitManager.Object,
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IProcessRunner>(),
            taskRepo.Object,
            NullLogger<WorkspaceGitRecoveryService>.Instance);

        var worktrees = await recovery.GetWorktreesToRescueAsync(_workspace);

        Assert.Contains("/wks/42/task-9", worktrees);
        Assert.DoesNotContain("/wks/42/verify", worktrees);
        Assert.DoesNotContain("/wks/42/clone", worktrees);
    }

    [Fact]
    public async Task EfCoreMigration_AppliesAndRoundTripsVerificationFields()
    {
        var dbPath = Path.Combine(_tempDir, "verify-migration.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        await using (var ctx = new AppDbContext(options))
        {
            await ctx.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace
            {
                Name = "MigTest",
                RepositoryPath = _tempDir,
                DefaultBaseBranch = "main",
                LastVerifiedAtUtc = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc),
                LastVerifiedCommitSha = "abcdef0123456789abcdef0123456789abcdef01",
                LastVerificationStatus = WorkspaceVerificationStatus.PassedWithWarnings,
                LastVerificationSummary = "0 tests executed (allowed)."
            };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();
        }

        await using (var verifyCtx = new AppDbContext(options))
        {
            var reloaded = await verifyCtx.Workspaces.AsNoTracking().SingleAsync();
            Assert.Equal(WorkspaceVerificationStatus.PassedWithWarnings, reloaded.LastVerificationStatus);
            Assert.Equal("abcdef0123456789abcdef0123456789abcdef01", reloaded.LastVerifiedCommitSha);
            Assert.Equal("0 tests executed (allowed).", reloaded.LastVerificationSummary);
            Assert.NotNull(reloaded.LastVerifiedAtUtc);
            var applied = await verifyCtx.Database.GetAppliedMigrationsAsync();
            Assert.Contains(AppDbContext.AddWorkspaceVerificationFieldsMigrationId, applied);
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void ShowcaseDi_RegistersShowcaseWorkspaceVerificationService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeShowcaseInfrastructure(Mock.Of<IShowcaseOverlayProvider>());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var resolved = scope.ServiceProvider.GetRequiredService<IWorkspaceVerificationService>();
        Assert.IsType<ShowcaseWorkspaceVerificationService>(resolved);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_BuildThrowsUnexpectedException_ReturnsFailedAndCleansUp()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test"}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated build exec failure"));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.Failed, result.Status);
        Assert.Equal(WorkspaceVerificationPhaseKind.Build, result.Phases[2].Phase);
        Assert.Equal(WorkspaceVerificationPhaseStatus.Failed, result.Phases[2].Status);
        Assert.Contains("Simulated build exec failure", result.Phases[2].Summary);
        Assert.Equal(WorkspaceVerificationStatus.Failed, _workspace.LastVerificationStatus);
        Assert.True(_cleanupCalledWithNone);
        Assert.True(_worktreeRemovedWithNone);
    }

    [Fact]
    public async Task VerifyWorkspaceAsync_MtpSucceededSummary_ParsesPassedCount()
    {
        EnsureVerifyConfigDir();
        WriteConfig("""{"buildCommand":"dotnet build","testCommand":"dotnet test --solution Demo.slnx"}""");

        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet build")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded.", string.Empty, TimeSpan.Zero, false));
        _verifyEnv.Setup(e => e.ExecuteAsync(It.Is<string>(c => c.StartsWith("dotnet test")), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Test summary: total: 9, failed: 0, succeeded: 9, skipped: 0", string.Empty, TimeSpan.Zero, false));

        var result = await CreateSut().VerifyWorkspaceAsync(_workspace.Id, new WorkspaceVerificationRequest());

        Assert.Equal(WorkspaceVerificationStatus.Passed, result.Status);
        Assert.NotNull(result.TestSummary);
        Assert.Equal(9, result.TestSummary!.Total);
        Assert.Equal(9, result.TestSummary.Passed);
        Assert.Equal(0, result.TestSummary.Failed);
    }

    [Fact]
    public async Task GitWorkspaceManager_GetBaseBranchHeadShaAsync_ReturnsNullWhenRepoAndMirrorMissing()
    {
        var manager = new NightCodeForge.Infrastructure.Git.GitWorkspaceManager(
            Mock.Of<IGitCliRunner>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IWslMetadataService>(),
            Mock.Of<IGitMirrorSyncService>(),
            Mock.Of<IWorkspaceLockProvider>(),
            Mock.Of<IProcessRunner>(),
            NullLogger<NightCodeForge.Infrastructure.Git.GitWorkspaceManager>.Instance);

        var missingWorkspace = new Workspace
        {
            Id = 999,
            Name = "Missing",
            RepositoryPath = string.Empty,
            Ext4MirrorPath = null,
            DefaultBaseBranch = "main"
        };

        var sha = await manager.GetBaseBranchHeadShaAsync(missingWorkspace, "main");
        Assert.Null(sha);
    }

    private sealed class DummyLease : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class CallbackLease(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
