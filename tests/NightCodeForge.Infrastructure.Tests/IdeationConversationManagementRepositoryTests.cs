using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Showcase;

namespace NightCodeForge.Infrastructure.Tests;

public class IdeationConversationManagementRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public IdeationConversationManagementRepositoryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var context = new AppDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private async Task<Workspace> SeedWorkspaceAsync(string name = "IdeationMgmtWs")
    {
        await using var context = new AppDbContext(_options);
        var ws = new Workspace
        {
            Name = name,
            RepositoryPath = $"/tmp/{Guid.NewGuid():N}",
            DefaultBaseBranch = "main"
        };
        context.Workspaces.Add(ws);
        await context.SaveChangesAsync();
        return ws;
    }

    [Fact]
    public async Task GetIdeationConversationTurnCountsAsync_ReturnsProjectedCountsWithoutLoadingTurns()
    {
        var repo = new EfCoreTaskRepository(new AppDbContextFactory(_options), SecretRedactor.CreatePatternOnly());
        var ws1 = await SeedWorkspaceAsync("WS1");
        var ws2 = await SeedWorkspaceAsync("WS2");

        var emptyConv = await repo.StartIdeationConversationAsync(ws1.Id, "Empty Session");
        var activeConv = await repo.StartIdeationConversationAsync(ws1.Id, "Active Session");
        await repo.AddConversationTurnAsync(activeConv.Id, StageTurnRole.User, content: "Question 1");
        await repo.AddConversationTurnAsync(activeConv.Id, StageTurnRole.Assistant, content: "Answer 1");
        await repo.AddConversationTurnAsync(activeConv.Id, StageTurnRole.User, content: "Question 2");

        // Non-ideation conversation in same workspace and ideation conversation in another workspace must be excluded.
        var stageConv = await repo.StartConversationAsync(
            taskId: null,
            stageId: StandardStageIds.Implementation,
            stageKind: WorkflowStageKind.Agentic,
            attemptIndex: 1,
            workspaceId: ws1.Id,
            conversationType: ConversationType.StageRun,
            title: "Stage Run");
        await repo.AddConversationTurnAsync(stageConv.Id, StageTurnRole.User, content: "Stage prompt");

        var otherWsConv = await repo.StartIdeationConversationAsync(ws2.Id, "Other WS Session");
        await repo.AddConversationTurnAsync(otherWsConv.Id, StageTurnRole.User, content: "Other WS prompt");

        var counts = await repo.GetIdeationConversationTurnCountsAsync(ws1.Id);

        Assert.Equal(2, counts.Count);
        Assert.Equal(0, counts[emptyConv.Id]);
        Assert.Equal(3, counts[activeConv.Id]);
        Assert.False(counts.ContainsKey(stageConv.Id));
        Assert.False(counts.ContainsKey(otherWsConv.Id));

        // Verify GetIdeationConversationsAsync still returns conversations cleanly without eager-loading turns.
        var sessions = await repo.GetIdeationConversationsAsync(ws1.Id);
        Assert.All(sessions, s => Assert.Empty(s.Turns));
    }

    [Fact]
    public async Task GetAllIdeationConversationSummariesAsync_ReturnsGeneralAndEpicSessionsWithLatestTurnTimestamp()
    {
        var repo = new EfCoreTaskRepository(new AppDbContextFactory(_options), SecretRedactor.CreatePatternOnly());
        var ws = await SeedWorkspaceAsync("AllSummariesWs");
        var epic = await repo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Epic Summary Test",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });

        var general = await repo.StartIdeationConversationAsync(ws.Id, "General", modelName: "qwen3-coder:30b");
        var epicConv = await repo.StartIdeationConversationAsync(ws.Id, "Epic Chat", taskId: epic.Id);
        var turn = await repo.AddConversationTurnAsync(general.Id, StageTurnRole.User, content: "Hello");
        await repo.StartConversationAsync(
            taskId: epic.Id,
            stageId: StandardStageIds.Implementation,
            stageKind: WorkflowStageKind.Agentic,
            attemptIndex: 1,
            workspaceId: ws.Id,
            conversationType: ConversationType.StageRun,
            title: "Stage Run");

        var all = await repo.GetAllIdeationConversationSummariesAsync(ws.Id);
        Assert.Equal(2, all.Count);
        var generalSummary = Assert.Single(all, s => s.Conversation.Id == general.Id);
        Assert.Equal(turn.Timestamp, generalSummary.UpdatedAt);
        Assert.Equal("qwen3-coder:30b", generalSummary.Conversation.ModelName);

        var epicSummary = Assert.Single(all, s => s.Conversation.Id == epicConv.Id);
        Assert.Equal(epic.Id, epicSummary.Conversation.TaskId);
        Assert.Equal(epicConv.StartedAt, epicSummary.UpdatedAt);

        // Filtered by Epic taskId
        var filtered = await repo.GetAllIdeationConversationSummariesAsync(ws.Id, taskId: epic.Id);
        Assert.Single(filtered);
        Assert.Equal(epicConv.Id, filtered[0].Conversation.Id);

        // Existing StageRun isolation unchanged
        var stageOnly = await repo.GetConversationsAsync(epic.Id);
        Assert.Single(stageOnly);
        Assert.Equal(ConversationType.StageRun, stageOnly[0].ConversationType);
    }

    [Fact]
    public async Task RenameIdeationConversationAsync_TrimsPersistsAndValidatesBounds()
    {
        var repo = new EfCoreTaskRepository(new AppDbContextFactory(_options), SecretRedactor.CreatePatternOnly());
        var ws = await SeedWorkspaceAsync();
        var conv = await repo.StartIdeationConversationAsync(ws.Id, "Original Title");

        var renamed = await repo.RenameIdeationConversationAsync(ws.Id, conv.Id, "   Auth Refactor   ");
        Assert.Equal("Auth Refactor", renamed.Title);

        var reloaded = await repo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Auth Refactor", reloaded.Title);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            repo.RenameIdeationConversationAsync(ws.Id, conv.Id, "   "));

        var tooLong = new string('a', Conversation.MaxTitleLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            repo.RenameIdeationConversationAsync(ws.Id, conv.Id, tooLong));

        var maxAllowed = new string('b', Conversation.MaxTitleLength);
        var updatedMax = await repo.RenameIdeationConversationAsync(ws.Id, conv.Id, maxAllowed);
        Assert.Equal(maxAllowed, updatedMax.Title);
    }

    [Fact]
    public async Task RenameAndDeleteIdeationConversationAsync_ThrowConversationNotFoundExceptionForMissingOrMismatched()
    {
        var repo = new EfCoreTaskRepository(new AppDbContextFactory(_options), SecretRedactor.CreatePatternOnly());
        var ws1 = await SeedWorkspaceAsync("WS1");
        var ws2 = await SeedWorkspaceAsync("WS2");
        var ws2Conv = await repo.StartIdeationConversationAsync(ws2.Id, "WS2 Session");
        var stageConv = await repo.StartConversationAsync(
            taskId: null,
            stageId: StandardStageIds.Implementation,
            stageKind: WorkflowStageKind.Agentic,
            attemptIndex: 1,
            workspaceId: ws1.Id,
            conversationType: ConversationType.StageRun,
            title: "Stage Run");

        var renameMissing = await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.RenameIdeationConversationAsync(ws1.Id, 99999, "Ghost"));
        Assert.Equal(99999, renameMissing.ConversationId);

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.RenameIdeationConversationAsync(ws1.Id, ws2Conv.Id, "Cross WS"));

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.RenameIdeationConversationAsync(ws1.Id, stageConv.Id, "Wrong Type"));

        var deleteMissing = await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.DeleteIdeationConversationAsync(ws1.Id, 99999));
        Assert.Equal(99999, deleteMissing.ConversationId);

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.DeleteIdeationConversationAsync(ws1.Id, ws2Conv.Id));

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            repo.DeleteIdeationConversationAsync(ws1.Id, stageConv.Id));
    }

    [Fact]
    public async Task DeleteIdeationConversationAsync_CascadeDeletesTurns()
    {
        var repo = new EfCoreTaskRepository(new AppDbContextFactory(_options), SecretRedactor.CreatePatternOnly());
        var ws = await SeedWorkspaceAsync();
        var conv = await repo.StartIdeationConversationAsync(ws.Id, "To Delete");
        await repo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "Hello");
        await repo.AddConversationTurnAsync(conv.Id, StageTurnRole.Assistant, content: "World");

        await repo.DeleteIdeationConversationAsync(ws.Id, conv.Id);

        Assert.Null(await repo.GetConversationWithTurnsAsync(conv.Id));
        await using var verifyContext = new AppDbContext(_options);
        Assert.Equal(0, await verifyContext.ConversationTurns.CountAsync(t => t.ConversationId == conv.Id));
    }

    [Fact]
    public async Task ShowcaseCoordinator_RenameAndDelete_ThrowShowcaseReadOnlyOperationException()
    {
        var services = new ServiceCollection();
        var repo = new InMemoryTaskRepository();
        services.AddSingleton<ITaskRepository>(repo);
        await using var provider = services.BuildServiceProvider();

        var conv = await repo.StartIdeationConversationAsync(42, "Showcase Chat");
        await repo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "Hi");

        await using var coordinator = new ShowcaseIdeationConversationCoordinator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ShowcaseIdeationConversationCoordinator>.Instance);

        var counts = await coordinator.GetWorkspaceConversationTurnCountsAsync(42);
        Assert.Equal(1, counts[conv.Id]);

        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            coordinator.RenameConversationAsync(42, conv.Id, "Renamed"));

        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            coordinator.DeleteConversationAsync(42, conv.Id));
    }
}
