using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;

namespace NightCodeForge.Infrastructure.Tests;

public sealed class Step1254CEpicVerificationInfrastructureTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContextFactory _contextFactory;

    public Step1254CEpicVerificationInfrastructureTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _contextFactory = new AppDbContextFactory(_options);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    [Fact]
    public async Task EnsureDefaultWorkflowsAsync_SeedsAndReconcilesEpicVerificationPresetIdempotently()
    {
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            await ctx.Database.EnsureCreatedAsync();
            await ctx.EnsureDefaultWorkflowsAsync();
            await ctx.EnsureDefaultWorkflowsAsync();
        }

        await using (var verify = await _contextFactory.CreateDbContextAsync())
        {
            var workflows = await verify.WorkflowDefinitions.Include(w => w.Stages).ToListAsync();
            Assert.Equal(3, workflows.Count);
            Assert.Equal(12, await verify.StageDefinitions.CountAsync());

            var epicWf = workflows.Single(w => w.Code == StandardWorkflowDefinitions.EpicVerificationCode);
            Assert.False(epicWf.IsDefault);
            Assert.Null(epicWf.WorkspaceId);
            Assert.Equal(WorkflowExecutionMode.VerifyOnBaseBranch, epicWf.ExecutionMode);

            var stages = epicWf.Stages.OrderBy(s => s.SequenceOrder).ToList();
            Assert.Equal(2, stages.Count);
            Assert.Equal(StandardStageIds.EpicIntegratedBaseline, stages[0].StageId);
            Assert.Equal(WorkflowStageKind.Deterministic, stages[0].Kind);
            Assert.Equal(StageQueueTier.Implementation, stages[0].QueueTier);
            Assert.Contains("\"FailOnError\": false", stages[0].ConfigurationJson);
            Assert.Contains("\"Stages\": \"build,test\"", stages[0].ConfigurationJson);

            Assert.Equal(StandardStageIds.EpicGoalAudit, stages[1].StageId);
            Assert.Equal(WorkflowStageKind.Agentic, stages[1].Kind);
            Assert.Equal(StageQueueTier.CodeReview, stages[1].QueueTier);
            Assert.False(stages[1].RequiresNonEmptyDiff);
            Assert.False(stages[1].IsConflictResolutionTarget);
            Assert.Contains("\"RequiredMode\": 0", stages[1].ConfigurationJson);
        }
    }

    [Fact]
    public async Task EfCoreTaskRepository_EpicLinkedIdeation_IsIsolatedFromStageRunQueries_AndValidatesEpicKind()
    {
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            await ctx.Database.EnsureCreatedAsync();
            var ws = new Workspace { Name = "WS", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();
        }

        var repo = new EfCoreTaskRepository(_contextFactory, SecretRedactor.CreatePatternOnly());
        var epic = await repo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Epic", Kind = TaskKind.Epic, Status = TaskOverallStatus.Open });
        var task = await repo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Task", Kind = TaskKind.Task, Status = TaskOverallStatus.Open });

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            repo.StartIdeationConversationAsync(1, title: "Bad", taskId: task.Id));
        await Assert.ThrowsAsync<TaskNotFoundException>(() =>
            repo.StartIdeationConversationAsync(99, title: "Wrong WS", taskId: epic.Id));

        var ideation = await repo.StartIdeationConversationAsync(1, title: "Epic Maturation", taskId: epic.Id);
        var stageRun = await repo.StartConversationAsync(epic.Id, StandardStageIds.EpicGoalAudit, WorkflowStageKind.Agentic, 1, workspaceId: 1);

        var loadedEpic = await repo.GetByIdAsync(epic.Id);
        Assert.NotNull(loadedEpic);
        Assert.Single(loadedEpic!.Conversations);
        Assert.Equal(stageRun.Id, loadedEpic.Conversations.Single().Id);

        var taskConvs = await repo.GetConversationsAsync(epic.Id);
        Assert.Single(taskConvs);
        Assert.Equal(stageRun.Id, taskConvs[0].Id);

        var waiting = await repo.GetWaitingConversationAsync(epic.Id, StandardStageIds.Ideation);
        Assert.Null(waiting);

        var resumable = await repo.GetResumableConversationAsync(epic.Id, StandardStageIds.Ideation);
        Assert.Null(resumable);

        var ideationsForEpic = await repo.GetIdeationConversationsAsync(1, taskId: epic.Id);
        Assert.Single(ideationsForEpic);
        Assert.Equal(ideation.Id, ideationsForEpic[0].Id);

        var activeForEpic = await repo.GetActiveIdeationConversationAsync(1, taskId: epic.Id);
        Assert.NotNull(activeForEpic);
        Assert.Equal(ideation.Id, activeForEpic!.Id);

        await repo.AddConversationTurnAsync(ideation.Id, StageTurnRole.User, "Hello");
        var counts = await repo.GetIdeationConversationTurnCountsAsync(1, taskId: epic.Id);
        Assert.Equal(1, counts[ideation.Id]);

        // Global Ideation queries (taskId: null) MUST NOT leak Epic-linked sessions.
        var globalList = await repo.GetIdeationConversationsAsync(1, taskId: null);
        Assert.DoesNotContain(globalList, c => c.Id == ideation.Id);
        Assert.Null(await repo.GetActiveIdeationConversationAsync(1, taskId: null));
        var globalCounts = await repo.GetIdeationConversationTurnCountsAsync(1, taskId: null);
        Assert.False(globalCounts.ContainsKey(ideation.Id));
    }
}
