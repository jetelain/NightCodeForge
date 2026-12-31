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
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;

namespace NightCodeForge.Infrastructure.Tests;

public class TaskMarkdownEpicHierarchySyncTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _tempDir;
    private readonly ServiceProvider _serviceProvider;
    private readonly TaskMarkdownSyncService _syncService;
    private readonly Workspace _workspace;

    public TaskMarkdownEpicHierarchySyncTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_epic_sync_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempDir, "docs", "tasks"));

        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(opt => opt.UseSqlite(_connection));
        var redactor = new Mock<ISecretRedactor>();
        redactor.Setup(r => r.Redact(It.IsAny<string?>())).Returns<string?>(s => s ?? string.Empty);
        services.AddSingleton(redactor.Object);
        services.AddScoped<ITaskRepository, EfCoreTaskRepository>();
        services.AddScoped<IWorkspaceRepository, EfCoreWorkspaceRepository>();
        services.AddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        services.AddScoped<ITaskAttachmentRepository, EfCoreTaskAttachmentRepository>();
        services.AddScoped<ITaskDependencyStore, EfCoreTaskDependencyStore>();
        services.AddScoped<IDependencyResolutionEngine, DependencyResolutionEngine>();
        _serviceProvider = services.BuildServiceProvider();

        var dbFactory = _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using (var db = dbFactory.CreateDbContext())
        {
            db.EnsureDatabaseCreatedAndWalAsync().GetAwaiter().GetResult();

            _workspace = new Workspace
            {
                Name = "EpicSyncWs",
                RepositoryPath = _tempDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost
            };
            db.Workspaces.Add(_workspace);

            var standardWf = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
            db.WorkflowDefinitions.Add(standardWf);
            db.SaveChanges();
        }

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((p, _) => p);

        var ownershipStore = new Mock<IInstanceOwnershipStore>();
        _syncService = new TaskMarkdownSyncService(
            _serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            pathResolver.Object,
            ownershipStore.Object,
            NullLogger<TaskMarkdownSyncService>.Instance);
    }

    public void Dispose()
    {
        _syncService.Dispose();
        _serviceProvider.Dispose();
        _connection.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private void SeedEpicVerificationWorkflow()
    {
        var dbFactory = _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var db = dbFactory.CreateDbContext();
        var epicWf = new WorkflowDefinition
        {
            Code = StandardWorkflowDefinitions.EpicVerificationCode,
            Name = "Epic Verification",
            ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch,
            IsDefault = false,
            Stages = new List<StageDefinition>
            {
                new()
                {
                    StageId = "epic-verify",
                    DisplayName = "Epic Verify",
                    SequenceOrder = 1,
                    QueueTier = StageQueueTier.TaskReview,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action":"CompositeVerification","FailOnError":true,"TimeoutSeconds":60,"ExtraParameters":{"Stages":"build"}}"""
                }
            }
        };
        db.WorkflowDefinitions.Add(epicWf);
        db.SaveChanges();
    }

    private string WriteTaskFile(string fileName, string content)
    {
        var path = Path.Combine(_tempDir, "docs", "tasks", fileName);
        File.WriteAllText(path, content);
        return path;
    }

    private Task<IReadOnlyList<ForgeTask>> SyncAsync() =>
        _syncService.SyncAllTasksFromDiskAsync(
            _workspace,
            _tempDir,
            null,
            null,
            AuditActors.User,
            "test-sync");

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_BatchEpicAndChildren_ResolvesAndNormalizesNumericParentAndDeps()
    {
        SeedEpicVerificationWorkflow();

        // Notice: Epic depends on a child created in the same batch (verifies deadlock-free 2-pass creation!).
        WriteTaskFile("2026-12-31-oauth-login-epic.md", """
---
title: OAuth Login Initiative
kind: epic
depends_on:
  - oauth-callback-endpoint
---

# OAuth Login Initiative

## 📋 Requirements & Description
End-to-end OAuth login business goal.
""");

        WriteTaskFile("2026-12-31-oauth-token-store.md", """
---
title: OAuth Token Store
parent: oauth-login-epic
---

# OAuth Token Store

## 📋 Requirements & Description
Persist OAuth tokens securely.
""");

        WriteTaskFile("2026-12-31-oauth-callback-endpoint.md", """
---
title: OAuth Callback Endpoint
parent: oauth-login-epic
depends_on:
  - oauth-token-store
---

# OAuth Callback Endpoint

## 📋 Requirements & Description
Handle OAuth callbacks.
""");

        var synced = await SyncAsync();

        var epic = synced.Single(t => t.Title == "OAuth Login Initiative");
        var storeTask = synced.Single(t => t.Title == "OAuth Token Store");
        var callbackTask = synced.Single(t => t.Title == "OAuth Callback Endpoint");

        Assert.Equal(TaskKind.Epic, epic.Kind);
        Assert.Null(epic.ParentTaskId);
        Assert.Equal(TaskKind.Task, storeTask.Kind);
        Assert.Equal(epic.Id, storeTask.ParentTaskId);
        Assert.Equal(epic.Id, callbackTask.ParentTaskId);

        // Verify orthogonal parent vs depends_on in SQLite
        var dbFactory = _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var storeDeps = await db.TaskDependencies.Where(d => d.TaskId == storeTask.Id).ToListAsync();
            Assert.Empty(storeDeps);

            var callbackDeps = await db.TaskDependencies.Where(d => d.TaskId == callbackTask.Id).Select(d => d.DependsOnTaskId).ToListAsync();
            Assert.Equal(new[] { storeTask.Id }, callbackDeps);

            var epicDeps = await db.TaskDependencies.Where(d => d.TaskId == epic.Id).Select(d => d.DependsOnTaskId).ToListAsync();
            Assert.Equal(new[] { callbackTask.Id }, epicDeps);
        }

        // Verify on-disk numeric normalization & omitted kind for Task
        var storeMd = await File.ReadAllTextAsync(Path.Combine(_tempDir, "docs", "tasks", "2026-12-31-oauth-token-store.md"));
        Assert.Contains($"parent: {epic.Id}", storeMd);
        Assert.DoesNotContain("kind:", storeMd);

        var epicMd = await File.ReadAllTextAsync(Path.Combine(_tempDir, "docs", "tasks", "2026-12-31-oauth-login-initiative.md"));
        Assert.Contains("kind: epic", epicMd);
        Assert.Contains($"- {callbackTask.Id}", epicMd);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_EpicWithoutSeededWorkflow_FailsFast()
    {
        WriteTaskFile("2026-12-31-unseeded-epic.md", """
---
title: Unseeded Epic
kind: epic
---

# Unseeded Epic

## 📋 Requirements & Description
Should fail because epic-verification is not seeded yet.
""");

        var ex = await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        Assert.Contains(StandardWorkflowDefinitions.EpicVerificationCode, ex.Message);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_RejectsInvalidKindUnknownParentTaskAsParentNestedEpicAndWrongWorkflowMode()
    {
        SeedEpicVerificationWorkflow();

        // 1. Invalid kind
        var badKind = WriteTaskFile("2026-12-31-bad-kind.md", """
---
title: Bad Kind Task
kind: subtask
---
desc
""");
        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        File.Delete(badKind);

        // 2. Unknown parent
        var unknownParent = WriteTaskFile("2026-12-31-unknown-parent.md", """
---
title: Orphan Task
parent: nonexistent-epic
---
desc
""");
        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        File.Delete(unknownParent);

        // 3. Task as parent
        var regParent = WriteTaskFile("2026-12-31-regular-parent.md", """
---
title: Regular Parent
---
desc
""");
        var badChild = WriteTaskFile("2026-12-31-bad-child.md", """
---
title: Child Of Regular Task
parent: regular-parent
---
desc
""");
        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        File.Delete(regParent);
        File.Delete(badChild);

        // 4. Nested Epic
        var topEpic = WriteTaskFile("2026-12-31-top-epic.md", """
---
title: Top Epic
kind: epic
---
desc
""");
        var subEpic = WriteTaskFile("2026-12-31-sub-epic.md", """
---
title: Sub Epic
kind: epic
parent: top-epic
---
desc
""");
        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        File.Delete(topEpic);
        File.Delete(subEpic);

        // 5. Wrong workflow execution mode for Epic
        var badWfEpic = WriteTaskFile("2026-12-31-bad-wf-epic.md", """
---
title: Mismatched Epic
kind: epic
workflow: standard-3-agent
---
desc
""");
        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        File.Delete(badWfEpic);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_PreventsDemotingEpicWithExistingChildren()
    {
        SeedEpicVerificationWorkflow();

        var epicPath = WriteTaskFile("2026-12-31-auth-epic.md", """
---
title: Auth Epic
kind: epic
---
desc
""");
        WriteTaskFile("2026-12-31-auth-child.md", """
---
title: Auth Child
parent: auth-epic
---
desc
""");

        var initial = await SyncAsync();
        var epic = initial.Single(t => t.Title == "Auth Epic");

        var updatedEpicMd = await File.ReadAllTextAsync(epicPath);
        updatedEpicMd = updatedEpicMd.Replace("kind: epic", "kind: task");
        // Strip content_hash so disk change is processed
        var lines = updatedEpicMd.Split('\n').Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal));
        await File.WriteAllTextAsync(epicPath, string.Join('\n', lines));

        var ex = await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);
        Assert.Contains($"#{epic.Id}", ex.Message);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_SameBatchPromoteAndReparent_AndDemoteAndDetach_AreOrderIndependent()
    {
        SeedEpicVerificationWorkflow();

        var alphaPath = WriteTaskFile("2026-12-31-alpha-task.md", """
---
title: Alpha Task
---
desc
""");
        var betaPath = WriteTaskFile("2026-12-31-beta-task.md", """
---
title: Beta Task
---
desc
""");

        var initial = await SyncAsync();
        var alpha = initial.Single(t => t.Title == "Alpha Task");
        var beta = initial.Single(t => t.Title == "Beta Task");

        // Promote Alpha (task -> epic) AND reparent Beta onto Alpha using #-prefixed ID in the same batch
        var alphaPromotedMd = (await File.ReadAllTextAsync(alphaPath))
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal) && !l.StartsWith("workflow:", StringComparison.Ordinal))
            .ToList();
        alphaPromotedMd.Insert(1, "kind: epic");
        await File.WriteAllTextAsync(alphaPath, string.Join('\n', alphaPromotedMd));

        var betaReparentedMd = (await File.ReadAllTextAsync(betaPath))
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal))
            .ToList();
        betaReparentedMd.Insert(1, $"parent: \"#{alpha.Id}\"");
        await File.WriteAllTextAsync(betaPath, string.Join('\n', betaReparentedMd));

        var afterPromote = await SyncAsync();
        Assert.Equal(TaskKind.Epic, afterPromote.Single(t => t.Id == alpha.Id).Kind);
        Assert.Equal(alpha.Id, afterPromote.Single(t => t.Id == beta.Id).ParentTaskId);

        // Verify #-prefixed parent normalized to plain numeric ID on disk
        var betaDisk = await File.ReadAllTextAsync(betaPath);
        Assert.Contains($"parent: {alpha.Id}", betaDisk);
        Assert.DoesNotContain($"#{alpha.Id}", betaDisk);

        // Export baseline snapshot, then in the same batch demote Alpha (epic -> task + workflow: standard-3-agent) AND detach Beta (remove parent:)
        var export = await _syncService.SyncAllTasksToDiskAsync(_workspace, _tempDir, null);

        var alphaDemotedMd = (await File.ReadAllTextAsync(alphaPath))
            .Replace("kind: epic", "kind: task")
            .Replace("workflow: epic-verification", "workflow: standard-3-agent")
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal));
        await File.WriteAllTextAsync(alphaPath, string.Join('\n', alphaDemotedMd));

        var betaDetachedMd = (await File.ReadAllTextAsync(betaPath))
            .Split('\n')
            .Where(l => !l.StartsWith("parent:", StringComparison.Ordinal) && !l.StartsWith("content_hash:", StringComparison.Ordinal));
        await File.WriteAllTextAsync(betaPath, string.Join('\n', betaDetachedMd));

        var afterDemote = await _syncService.SyncAllTasksFromDiskAsync(
            _workspace,
            _tempDir,
            null,
            export.Baseline,
            AuditActors.User,
            "demote-and-detach");

        Assert.Equal(TaskKind.Task, afterDemote.Single(t => t.Id == alpha.Id).Kind);
        Assert.Null(afterDemote.Single(t => t.Id == beta.Id).ParentTaskId);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_MixedNewAndExistingBatch_RejectsDemoteWithNewChildZeroWrites_AndAllowsPromoteWithNewChild()
    {
        SeedEpicVerificationWorkflow();

        var existingPath = WriteTaskFile("2026-12-31-existing-parent.md", """
---
title: Existing Parent
kind: epic
---
desc
""");

        var initial = await SyncAsync();
        var existingParent = initial.Single();

        // Case 1: Demote existing Epic AND add a new child referencing parent: <id> -> MUST fail with ZERO partial writes!
        var demotedMd = (await File.ReadAllTextAsync(existingPath))
            .Replace("kind: epic", "kind: task")
            .Replace("workflow: epic-verification", "workflow: standard-3-agent")
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal));
        await File.WriteAllTextAsync(existingPath, string.Join('\n', demotedMd));

        var badNewChildPath = WriteTaskFile("2026-12-31-new-child-bad.md", $"""
---
title: New Child Under Demoted
parent: {existingParent.Id}
---
desc
""");

        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);

        var dbFactory = _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            Assert.Equal(1, await db.Tasks.CountAsync());
            Assert.Equal(TaskKind.Epic, (await db.Tasks.SingleAsync()).Kind);
        }

        // Case 2: Demote existing parent alone first, then promote it back AND add new child in the same batch -> MUST succeed!
        File.Delete(badNewChildPath);
        await SyncAsync();

        var promotedLines = (await File.ReadAllTextAsync(existingPath))
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal) &&
                        !l.StartsWith("kind:", StringComparison.Ordinal) &&
                        !l.StartsWith("workflow:", StringComparison.Ordinal))
            .ToList();
        promotedLines.Insert(1, "kind: epic");
        promotedLines.Insert(2, "workflow: epic-verification");
        await File.WriteAllTextAsync(existingPath, string.Join('\n', promotedLines));

        WriteTaskFile("2026-12-31-new-child-ok.md", $"""
---
title: New Child Under Promoted
parent: {existingParent.Id}
---
desc
""");

        var afterPromote = await SyncAsync();
        Assert.Equal(TaskKind.Epic, afterPromote.Single(t => t.Id == existingParent.Id).Kind);
        Assert.Equal(existingParent.Id, afterPromote.Single(t => t.Title == "New Child Under Promoted").ParentTaskId);
    }

    [Fact]
    public async Task SyncAllTasksFromDiskAsync_MixedBatchWithExistingIncompatibleWorkflow_PerformsZeroPartialWrites()
    {
        SeedEpicVerificationWorkflow();

        var existingPath = WriteTaskFile("2026-12-31-existing-task-with-default-workflow.md", """
---
title: Existing Task With Default Workflow
---
desc
""");
        var initial = await SyncAsync();
        var existingTask = initial.Single();
        Assert.Equal(TaskKind.Task, existingTask.Kind);

        // Assign standard-3-agent explicitly in DB so promoting to Epic without changing workflow fails compatibility.
        var dbFactory = _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var stdWf = await db.WorkflowDefinitions.SingleAsync(w => w.Code == StandardWorkflowDefinitions.Standard3AgentCode);
            var tracked = await db.Tasks.SingleAsync(t => t.Id == existingTask.Id);
            tracked.WorkflowId = stdWf.Id;
            await db.SaveChangesAsync();
        }

        // Promote existing task to Epic WITHOUT changing workflow: standard-3-agent, AND add a brand new task in the same batch.
        var promotedLines = (await File.ReadAllTextAsync(existingPath))
            .Split('\n')
            .Where(l => !l.StartsWith("content_hash:", StringComparison.Ordinal) && !l.StartsWith("kind:", StringComparison.Ordinal))
            .ToList();
        promotedLines.Insert(1, "kind: epic");
        await File.WriteAllTextAsync(existingPath, string.Join('\n', promotedLines));

        var newTaskPath = WriteTaskFile("2026-12-31-sibling-new-task.md", """
---
title: Sibling New Task
---
desc
""");

        await Assert.ThrowsAsync<TaskMarkdownSyncException>(SyncAsync);

        // Zero partial writes in SQLite AND new task markdown file was NOT renamed/rewritten with an allocated id!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            Assert.Equal(1, await db.Tasks.CountAsync());
            Assert.Equal(TaskKind.Task, (await db.Tasks.SingleAsync()).Kind);
        }

        Assert.True(File.Exists(newTaskPath));
        Assert.DoesNotContain("\nid:", await File.ReadAllTextAsync(newTaskPath));
    }
}
