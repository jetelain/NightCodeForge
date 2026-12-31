using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;

namespace NightCodeForge.Infrastructure.Tests;

public class Step1254AWorkflowPresetAndSyncTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly string _tempDir;

    public Step1254AWorkflowPresetAndSyncTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _contextFactory = new TestDbContextFactory(options);
        using var ctx = _contextFactory.CreateDbContext();
        ctx.Database.Migrate();

        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-1254a-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureDefaultWorkflowsAsync_SeedsAndReconcilesDocsAndSkillsAndStandardWorkflowsIdempotently()
    {
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            await ctx.EnsureDefaultWorkflowsAsync();
            await ctx.EnsureDefaultWorkflowsAsync();
        }

        await using (var verify = await _contextFactory.CreateDbContextAsync())
        {
            var workflows = await verify.WorkflowDefinitions
                .Include(w => w.Stages)
                .OrderBy(w => w.Code)
                .ToListAsync();

            Assert.Equal(3, workflows.Count);
            Assert.Contains(workflows, w => w.Code == StandardWorkflowDefinitions.EpicVerificationCode);
            var docs = workflows.Single(w => w.Code == StandardWorkflowDefinitions.DocsAndSkillsCode);
            Assert.False(docs.IsDefault);
            Assert.Equal(WorkflowExecutionMode.BranchAndMerge, docs.ExecutionMode);
            Assert.Equal(4, docs.Stages.Count);

            var docsImpl = docs.Stages.Single(s => s.StageId == StandardStageIds.Implementation);
            Assert.True(docsImpl.IsConflictResolutionTarget);
            Assert.True(docsImpl.RequiresNonEmptyDiff);

            // Simulate drift and confirm reconciliation restores canonical flags
            docsImpl.IsConflictResolutionTarget = false;
            docsImpl.RequiresNonEmptyDiff = false;
            docs.ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch;
            await verify.SaveChangesAsync();
        }

        await using (var reconcile = await _contextFactory.CreateDbContextAsync())
        {
            await reconcile.EnsureDefaultWorkflowsAsync();
        }

        await using (var verifyAfter = await _contextFactory.CreateDbContextAsync())
        {
            var docs = await verifyAfter.WorkflowDefinitions
                .Include(w => w.Stages)
                .SingleAsync(w => w.Code == StandardWorkflowDefinitions.DocsAndSkillsCode);
            var docsImpl = docs.Stages.Single(s => s.StageId == StandardStageIds.Implementation);
            Assert.Equal(WorkflowExecutionMode.BranchAndMerge, docs.ExecutionMode);
            Assert.True(docsImpl.IsConflictResolutionTarget);
            Assert.True(docsImpl.RequiresNonEmptyDiff);
        }
    }

    [Fact]
    public async Task TaskMarkdownSyncService_WorkflowFrontmatterRoundtrip_AndUnknownCodeFailsFast()
    {
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            await ctx.EnsureDefaultWorkflowsAsync();
        }

        var workflowRepo = new EfCoreWorkflowRepository(_contextFactory);
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DocsWS",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        });

        var docsWorkflow = await workflowRepo.FindByCodeAsync(StandardWorkflowDefinitions.DocsAndSkillsCode, ws.Id);
        Assert.NotNull(docsWorkflow);

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        services.AddSingleton<IWorkflowRepository>(workflowRepo);
        services.AddSingleton<ITaskDependencyStore>(new InMemoryTaskDependencyStore());
        services.AddSingleton<IDependencyResolutionEngine>(sp => new DependencyResolutionEngine(sp.GetRequiredService<ITaskDependencyStore>()));
        var sp = services.BuildServiceProvider();

        var syncService = new TaskMarkdownSyncService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IInstanceOwnershipStore>(),
            NullLogger<TaskMarkdownSyncService>.Instance);

        var tasksDir = Path.Combine(_tempDir, "docs", "tasks");
        Directory.CreateDirectory(tasksDir);
        var filePath = Path.Combine(tasksDir, "2026-12-31-update-guide.md");
        var markdown = """
            ---
            title: "Update architecture guide"
            priority: 2
            workflow: "docs-and-skills"
            ---

            # Update architecture guide

            ## Requirements & Details
            Refresh docs/guide.md with new workflow details.
            """;
        await File.WriteAllTextAsync(filePath, markdown);

        await syncService.ProcessFileContentAsync(filePath, markdown, ws.Id);

        var createdTasks = await taskRepo.GetByWorkspaceIdAsync(ws.Id);
        var created = Assert.Single(createdTasks);
        Assert.Equal(docsWorkflow!.Id, created.WorkflowId);

        // Exported markdown preserves non-default workflow code
        var written = await File.ReadAllTextAsync(filePath);
        Assert.Contains("workflow: docs-and-skills", written);

        // Hash changes when workflow changes
        var fmDefault = new TaskFrontmatter { Id = created.Id, Title = created.Title, Workflow = null };
        var fmDocs = new TaskFrontmatter { Id = created.Id, Title = created.Title, Workflow = "docs-and-skills" };
        Assert.NotEqual(
            TaskMarkdownSyncService.ComputeTaskContentHash(fmDefault, created.Description),
            TaskMarkdownSyncService.ComputeTaskContentHash(fmDocs, created.Description));

        // Unknown workflow code MUST fail fast
        var badPath = Path.Combine(tasksDir, "2026-12-31-bad-wf.md");
        var badMarkdown = """
            ---
            title: "Unknown workflow task"
            workflow: "does-not-exist"
            ---

            # Unknown workflow task
            """;
        await File.WriteAllTextAsync(badPath, badMarkdown);

        await Assert.ThrowsAsync<TaskMarkdownSyncException>(() =>
            syncService.ProcessFileContentAsync(badPath, badMarkdown, ws.Id));
    }

    [Fact]
    public async Task TaskMarkdownSyncService_PopulatedWorkflowNavProp_UpdatesCorrectlyAndBatchRejectsUnknownCode()
    {
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            await ctx.EnsureDefaultWorkflowsAsync();
        }

        var workflowRepo = new EfCoreWorkflowRepository(_contextFactory);
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var ws = await workspaceRepo.CreateAsync(new Workspace
        {
            Name = "DocsBatchWS",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        });

        var standardWorkflow = await workflowRepo.FindByCodeAsync(StandardWorkflowDefinitions.Standard3AgentCode, ws.Id);
        var docsWorkflow = await workflowRepo.FindByCodeAsync(StandardWorkflowDefinitions.DocsAndSkillsCode, ws.Id);
        Assert.NotNull(standardWorkflow);
        Assert.NotNull(docsWorkflow);

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        services.AddSingleton<IWorkflowRepository>(workflowRepo);
        services.AddSingleton<ITaskDependencyStore>(new InMemoryTaskDependencyStore());
        services.AddSingleton<IDependencyResolutionEngine>(sp => new DependencyResolutionEngine(sp.GetRequiredService<ITaskDependencyStore>()));
        var sp = services.BuildServiceProvider();

        var syncService = new TaskMarkdownSyncService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IInstanceOwnershipStore>(),
            NullLogger<TaskMarkdownSyncService>.Instance);

        var existing = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Existing task",
            Description = "Body",
            Status = TaskOverallStatus.Open,
            WorkflowId = standardWorkflow!.Id,
            Workflow = standardWorkflow,
            BaseBranch = "main"
        });

        var tasksDir = Path.Combine(_tempDir, "docs", "tasks");
        Directory.CreateDirectory(tasksDir);
        var filePath = Path.Combine(tasksDir, "2026-12-31-existing-task.md");
        var switchedToDocs = $$"""
            ---
            id: {{existing.Id}}
            title: "Existing task"
            priority: 3
            status: "Open"
            workflow: "docs-and-skills"
            ---

            # Existing task

            ## Requirements & Details
            Body
            """;
        await File.WriteAllTextAsync(filePath, switchedToDocs);

        await syncService.ProcessFileContentAsync(filePath, switchedToDocs, ws.Id);

        var updated = await taskRepo.GetByIdAsync(existing.Id);
        Assert.NotNull(updated);
        Assert.Equal(docsWorkflow!.Id, updated!.WorkflowId);
        Assert.Null(updated.Workflow);
        var exportedDocs = await File.ReadAllTextAsync(filePath);
        Assert.Contains("workflow: docs-and-skills", exportedDocs);

        // Stale non-default Workflow nav prop while WorkflowId points to default must omit workflow: on export
        var staleNavTask = new ForgeTask
        {
            Id = updated.Id,
            WorkspaceId = ws.Id,
            Title = updated.Title,
            Description = updated.Description,
            Status = updated.Status,
            WorkflowId = standardWorkflow.Id,
            Workflow = docsWorkflow,
            BaseBranch = updated.BaseBranch
        };
        var (defaultExport, defaultFrontmatter) = syncService.GenerateMarkdownWithFrontmatter(
            staleNavTask,
            dependencies: null,
            attachmentIds: null,
            workflowCode: null);
        Assert.Null(defaultFrontmatter.Workflow);
        Assert.DoesNotContain("workflow:", defaultExport);

        // Batch sync with unknown workflow code fails fast
        var unknownPath = Path.Combine(tasksDir, "2026-12-31-unknown-batch.md");
        await File.WriteAllTextAsync(unknownPath, """
            ---
            title: "Unknown batch task"
            workflow: "no-such-workflow"
            ---

            # Unknown batch task
            """);

        await Assert.ThrowsAsync<TaskMarkdownSyncException>(() =>
            syncService.SyncAllTasksFromDiskAsync(
                ws,
                _tempDir,
                hostRepositoryPath: _tempDir,
                baselineSnapshot: null,
                changeActor: AuditActors.User,
                changeReason: "batch test"));
    }

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(options));
    }
}
