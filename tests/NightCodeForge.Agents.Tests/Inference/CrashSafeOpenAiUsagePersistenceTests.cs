using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Ideation;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public sealed class CrashSafeOpenAiUsagePersistenceTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-crash-usage-{Guid.NewGuid():N}");
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _dbContextFactory = null!;
    private IOpenAiCallCostCalculator _calculator = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "crash_usage.db");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeCoreAndInfrastructure($"Data Source={dbPath};");
        _provider = services.BuildServiceProvider();
        _dbContextFactory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        await db.EnsureDatabaseCreatedAndWalAsync();

        var allowlistCache = new Mock<IOpenAiModelAllowlistCache>();
        var modelInfo = new AvailableModelInfo(
            ModelId: "openai/gpt-4o",
            DisplayName: "GPT-4o",
            ContextWindowTokens: 128_000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 2.00m,
            CompletionCostPerMillion: 10.00m,
            CachedInputCostPerMillion: 0.50m);
        allowlistCache.Setup(c => c.TryGetModel("openai/gpt-4o", out modelInfo)).Returns(true);

        var optionsMonitor = new Mock<IOptionsMonitor<LlmProviderOptions>>();
        optionsMonitor.SetupGet(m => m.CurrentValue).Returns(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible });
        _calculator = new OpenAiCallCostCalculator(optionsMonitor.Object, allowlistCache.Object);
    }

    public async Task DisposeAsync()
    {
        if (_provider != null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CrucibleCoordinator_MidStageCrashAndResume_PreservesPreCrashSpendWithoutZeroingOrDoubleCounting()
    {
        var (workspace, task) = await SeedWorkspaceAndTaskAsync("Crash Resume Task");
        var sessionId = LlmSessionIds.ForStage(task.Id, StandardStageIds.Implementation);

        // Run 1: executes 2 OpenAI calls ($0.0040 + $0.0060 = $0.0100) then crashes before SaveTranscriptAsync
        var store1 = CreateSqliteStore();
        var gateway1 = CreateOpenAiGateway(store1);
        var repo1 = CreateTaskRepository();
        var coordinator1 = CreateCrucibleCoordinator(repo1, gateway1);
        var ctx1 = CreateCrucibleContext(workspace, task);
        await coordinator1.BeginAsync(ctx1, StandardHarnessIds.Crucible, CancellationToken.None);

        var telemetryClient1 = CreateTelemetryClient(sessionId, store1, providerCostUsd: 0.0040m);
        await telemetryClient1.GetResponseAsync([new ChatMessage(ChatRole.User, "call 1")]);

        var telemetryClient1b = CreateTelemetryClient(sessionId, store1, providerCostUsd: 0.0060m);
        await telemetryClient1b.GetResponseAsync([new ChatMessage(ChatRole.User, "call 2")]);

        // Verify nothing flushed yet
        var store2 = CreateSqliteStore();
        Assert.Null(await store2.GetFlushedSessionUsageAsync(sessionId));

        // Run 2 (fresh store/gateway/coordinator after host crash): resumes, runs 1 call ($0.0025), and completes
        var gateway2 = CreateOpenAiGateway(store2);
        var repo2 = CreateTaskRepository();
        var coordinator2 = CreateCrucibleCoordinator(repo2, gateway2);
        var ctx2 = CreateCrucibleContext(workspace, task);
        var state2 = await coordinator2.BeginAsync(ctx2, StandardHarnessIds.Crucible, CancellationToken.None);

        Assert.Null(state2.BaselineUsage); // flushed watermark was 0

        var telemetryClient2 = CreateTelemetryClient(sessionId, store2, providerCostUsd: 0.0025m);
        await telemetryClient2.GetResponseAsync([new ChatMessage(ChatRole.User, "call 3")]);

        await coordinator2.SaveTranscriptAsync(
            state2,
            new CrucibleTranscriptRequest(
                Context: ctx2,
                WorkspacePath: _tempDir,
                ChatHistory: [],
                ElapsedMs: 1_500,
                PromptTokens: 1_000,
                CompletionTokens: 100,
                Status: AgentRunStatus.Completed,
                Summary: "Recovered and completed",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null),
            CancellationToken.None);

        Assert.NotNull(state2.LastUsageDelta);
        Assert.Equal(0.0125, state2.LastUsageDelta!.Cost!.Value, precision: 6);
        Assert.Equal(0.0125, state2.LastUsageDelta.ActualCloudCost!.Value, precision: 6);

        var persistedConv = await repo2.GetConversationWithTurnsAsync(state2.Conversation.Id);
        Assert.NotNull(persistedConv);
        Assert.Equal(0.0125, persistedConv!.Cost!.Value, precision: 6);
        Assert.Equal(0.0125, persistedConv.ActualCloudCost!.Value, precision: 6);

        var flushed = await store2.GetFlushedSessionUsageAsync(sessionId);
        Assert.NotNull(flushed);
        Assert.Equal(0.0125, flushed!.Cost!.Value, precision: 6);
    }

    [Fact]
    public async Task CrucibleCoordinator_HitlPauseAndResume_PreservesEachSegmentWithoutDoubleCounting()
    {
        var (workspace, task) = await SeedWorkspaceAndTaskAsync("HITL Resume Task");
        var sessionId = LlmSessionIds.ForStage(task.Id, StandardStageIds.Implementation);
        int convId;

        // Run 1: $0.0050 -> WaitingForHuman (flushes $0.0050)
        var store1 = CreateSqliteStore();
        var gateway1 = CreateOpenAiGateway(store1);
        var repo1 = CreateTaskRepository();
        var coordinator1 = CreateCrucibleCoordinator(repo1, gateway1);
        var ctx1 = CreateCrucibleContext(workspace, task);
        var state1 = await coordinator1.BeginAsync(ctx1, StandardHarnessIds.Crucible, CancellationToken.None);
        convId = state1.Conversation.Id;

        var client1 = CreateTelemetryClient(sessionId, store1, providerCostUsd: 0.0050m);
        await client1.GetResponseAsync([new ChatMessage(ChatRole.User, "hitl part 1")]);

        await coordinator1.SaveTranscriptAsync(
            state1,
            new CrucibleTranscriptRequest(
                Context: ctx1,
                WorkspacePath: _tempDir,
                ChatHistory: [],
                ElapsedMs: 800,
                PromptTokens: 1_000,
                CompletionTokens: 100,
                Status: AgentRunStatus.WaitingForHuman,
                Summary: "Need clarification",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null),
            CancellationToken.None);

        Assert.Equal(0.0050, state1.LastUsageDelta!.Cost!.Value, precision: 6);

        // Run 2 (fresh store after restart): resumes WaitingForHuman -> $0.0030 -> Completed
        var store2 = CreateSqliteStore();
        var gateway2 = CreateOpenAiGateway(store2);
        var repo2 = CreateTaskRepository();
        var coordinator2 = CreateCrucibleCoordinator(repo2, gateway2);
        var ctx2 = CreateCrucibleContext(workspace, task, pendingHumanAnswer: "Use PostgreSQL");
        var state2 = await coordinator2.BeginAsync(ctx2, StandardHarnessIds.Crucible, CancellationToken.None);

        Assert.Equal(convId, state2.Conversation.Id);
        Assert.NotNull(state2.BaselineUsage);
        Assert.Equal(0.0050, state2.BaselineUsage!.Cost!.Value, precision: 6);

        var client2 = CreateTelemetryClient(sessionId, store2, providerCostUsd: 0.0030m);
        await client2.GetResponseAsync([new ChatMessage(ChatRole.User, "hitl part 2")]);

        await coordinator2.SaveTranscriptAsync(
            state2,
            new CrucibleTranscriptRequest(
                Context: ctx2,
                WorkspacePath: _tempDir,
                ChatHistory: [],
                ElapsedMs: 600,
                PromptTokens: 1_000,
                CompletionTokens: 100,
                Status: AgentRunStatus.Completed,
                Summary: "Completed after clarification",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null),
            CancellationToken.None);

        // Delta for turn 2 is ONLY $0.0030 (no double-counting of $0.0050)
        Assert.Equal(0.0030, state2.LastUsageDelta!.Cost!.Value, precision: 6);

        // Conversation cumulative cost is exact $0.0080
        var persistedConv = await repo2.GetConversationWithTurnsAsync(convId);
        Assert.NotNull(persistedConv);
        Assert.Equal(0.0080, persistedConv!.Cost!.Value, precision: 6);
        Assert.Equal(0.0080, persistedConv.ActualCloudCost!.Value, precision: 6);
    }

    [Fact]
    public async Task CrucibleCoordinator_WhenUpdateConversationUsageThrows_DoesNotAdvanceFlushedWatermark()
    {
        var (workspace, task) = await SeedWorkspaceAndTaskAsync("Failed Usage Flush Task");
        var sessionId = LlmSessionIds.ForStage(task.Id, StandardStageIds.Implementation);
        var store = CreateSqliteStore();
        var gateway = CreateOpenAiGateway(store);

        var failingRepo = new Mock<ITaskRepository>();
        failingRepo.Setup(r => r.GetResumableConversationAsync(task.Id, StandardStageIds.Implementation, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Conversation?)null);
        failingRepo.Setup(r => r.GetConversationsAsync(task.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        failingRepo.Setup(r => r.StartConversationAsync(
                task.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1,
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), workspace.Id, ConversationType.StageRun, task.Title, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Conversation { Id = 999, TaskId = task.Id, StageId = StandardStageIds.Implementation });
        failingRepo.Setup(r => r.UpdateConversationUsageAsync(999, It.IsAny<SessionUsageDelta>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated DB write failure"));

        var coordinator = CreateCrucibleCoordinator(failingRepo.Object, gateway);
        var ctx = CreateCrucibleContext(workspace, task);
        var state = await coordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, CancellationToken.None);

        var client = CreateTelemetryClient(sessionId, store, providerCostUsd: 0.0045m);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "call")]);

        await coordinator.SaveTranscriptAsync(
            state,
            new CrucibleTranscriptRequest(
                Context: ctx,
                WorkspacePath: _tempDir,
                ChatHistory: [],
                ElapsedMs: 500,
                PromptTokens: 1_000,
                CompletionTokens: 100,
                Status: AgentRunStatus.Completed,
                Summary: "Done",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null),
            CancellationToken.None);

        // Because UpdateConversationUsageAsync failed, flushed watermark must remain null
        Assert.Null(await store.GetFlushedSessionUsageAsync(sessionId));
        Assert.NotNull(await store.GetSessionUsageAsync(sessionId));
    }

    [Fact]
    public async Task IdeationCoordinator_CrashAndMultiTurnResume_PreservesPreCrashSpendWithoutDoubleCounting()
    {
        var (workspace, _) = await SeedWorkspaceAndTaskAsync("Ideation Crash Task");
        int convId;
        var repo = CreateTaskRepository();
        var conv = await repo.StartIdeationConversationAsync(workspace.Id, "Ideation Crash Test");
        convId = conv.Id;

        var sessionId = LlmSessionIds.ForIdeation(workspace.Id, convId);

        // Pre-crash call ($0.0040) that never completed its turn
        var store1 = CreateSqliteStore();
        var preCrashClient = CreateTelemetryClient(sessionId, store1, providerCostUsd: 0.0040m);
        await preCrashClient.GetResponseAsync([new ChatMessage(ChatRole.User, "crashed ideation call")]);

        // Restart with fresh store and run Turn 1 ($0.0020) through IdeationConversationCoordinator
        var store2 = CreateSqliteStore();
        var turn1Result = await RunIdeationTurnAsync(workspace, convId, store2, providerCostUsd: 0.0020m, "Turn 1 prompt");
        Assert.NotNull(turn1Result.UsageDelta);
        Assert.Equal(0.0060, turn1Result.UsageDelta!.Cost!.Value, precision: 6);

        // Turn 2 ($0.0015) with fresh store captures flushed $0.0060 baseline -> delta is exact $0.0015, total $0.0075
        var store3 = CreateSqliteStore();
        var turn2Result = await RunIdeationTurnAsync(workspace, convId, store3, providerCostUsd: 0.0015m, "Turn 2 prompt");
        Assert.NotNull(turn2Result.UsageDelta);
        Assert.Equal(0.0015, turn2Result.UsageDelta!.Cost!.Value, precision: 6);

        var verifyRepo = CreateTaskRepository();
        var loaded = await verifyRepo.GetConversationWithTurnsAsync(convId);
        Assert.NotNull(loaded);
        Assert.Equal(0.0075, loaded!.Cost!.Value, precision: 6);
        Assert.Equal(0.0075, loaded.ActualCloudCost!.Value, precision: 6);
    }

    [Fact]
    public async Task IdeationCoordinator_TurnRejectedWhilePaused_DoesNotDoubleCountPriorFlushedSpend()
    {
        var (workspace, _) = await SeedWorkspaceAndTaskAsync("Ideation Paused Rejection Task");
        var repo = CreateTaskRepository();
        var conv = await repo.StartIdeationConversationAsync(workspace.Id, "Ideation Paused Rejection Test");

        var store1 = CreateSqliteStore();
        var turn1Result = await RunIdeationTurnAsync(workspace, conv.Id, store1, providerCostUsd: 0.0040m, "Turn 1 prompt");
        Assert.NotNull(turn1Result.UsageDelta);
        Assert.Equal(0.0040, turn1Result.UsageDelta!.Cost!.Value, precision: 6);

        var pausedControl = new Mock<IOperationsControlService>();
        pausedControl.SetupGet(o => o.IsPaused).Returns(true);

        var store2 = CreateSqliteStore();
        await Assert.ThrowsAsync<OperationsPausedException>(() =>
            RunIdeationTurnAsync(workspace, conv.Id, store2, providerCostUsd: 0.0020m, "Turn 2 while paused", pausedControl.Object));

        var verifyRepo = CreateTaskRepository();
        var loaded = await verifyRepo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(loaded);
        Assert.Equal(0.0040, loaded!.Cost!.Value, precision: 6);
        Assert.Equal(0.0040, loaded.ActualCloudCost!.Value, precision: 6);
    }

    [Fact]
    public async Task AddNightCodeForgeAgents_WithoutDbContextFactory_UsesInMemoryOpenAiSessionUsageStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeAgents(LlmProviderType.OpenAiCompatible);

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOpenAiSessionUsageStore>();
        Assert.IsType<OpenAiSessionUsageStore>(store);

        await store.RecordCallAsync("db-free-agent-sess", new OpenAiSessionCallUsage(250, 50, 25, 40.0, 0.0012m));
        var usage = await store.GetSessionUsageAsync("db-free-agent-sess");
        Assert.NotNull(usage);
        Assert.Equal(0.0012, usage!.Cost!.Value, precision: 6);
    }

    private async Task<IdeationResult> RunIdeationTurnAsync(
        Workspace workspace,
        int conversationId,
        SqliteOpenAiSessionUsageStore store,
        decimal providerCostUsd,
        string prompt,
        IOperationsControlService? operationsControl = null)
    {
        var taskRepo = CreateTaskRepository();
        var workspaceRepo = new EfCoreWorkspaceRepository(_dbContextFactory);
        var gateway = CreateOpenAiGateway(store);

        var innerStreamClient = new Mock<IChatClient>();
        var usageJson = System.Text.Json.JsonDocument.Parse(
            $$"""{"cost":{{providerCostUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""").RootElement.Clone();
        innerStreamClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new ChatResponseUpdate(ChatRole.Assistant, "Ideation reply")
                {
                    Contents =
                    [
                        new TextContent("Ideation reply"),
                        new UsageContent(new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100 })
                    ],
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = usageJson }
                }
            }.ToAsyncEnumerable());

        var chatFactoryMock = new Mock<ILlmChatClientFactory>();
        chatFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<AgentProfile?>(), It.IsAny<string?>()))
            .Returns((AgentProfile? profile, string? sid) => new TelemetryChatClient(
                innerStreamClient.Object,
                Mock.Of<IOperationsTelemetryService>(),
                NullLogger<TelemetryChatClient>.Instance,
                TimeProvider.System,
                new TelemetryChatClientSettings(
                    DefaultModel: profile?.ModelName ?? "openai/gpt-4o",
                    DefaultTarget: "OpenAI Compatible",
                    Endpoint: "https://openrouter.ai/api/v1",
                    SessionId: sid,
                    FirstTokenTimeout: TimeSpan.FromMinutes(10),
                    StreamIdleTimeout: TimeSpan.FromMinutes(5),
                    ProviderType: LlmProviderType.OpenAiCompatible,
                    OpenAiCallCostCalculator: _calculator,
                    OpenAiSessionUsageStore: store)));

        using var builder = new TestIdeationCoordinatorBuilder
        {
            WorkspaceRepository = workspaceRepo,
            TaskRepository = taskRepo,
            GatewayService = gateway,
            ChatClientFactory = chatFactoryMock.Object,
            PathResolver = TestPathResolver.Create()
        };
        if (operationsControl != null)
        {
            builder.OperationsControlService = operationsControl;
        }

        var coordinator = builder.Build();
        return await coordinator.SendMessageAsync(new IdeationSendRequest(workspace.Id, conversationId, prompt));
    }

    private EfCoreTaskRepository CreateTaskRepository() =>
        new(_dbContextFactory, SecretRedactor.CreatePatternOnly());

    private SqliteOpenAiSessionUsageStore CreateSqliteStore() =>
        new(_dbContextFactory, TimeProvider.System, NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

    private OpenAiCompatibleGatewayService CreateOpenAiGateway(IOpenAiSessionUsageStore store) =>
        new(
            new HttpClient(),
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible }),
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            store,
            Mock.Of<IApiKeySecretStore>(),
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

    private CrucibleConversationCoordinator CreateCrucibleCoordinator(ITaskRepository repo, ILlmGatewayService gateway) =>
        new(
            repo,
            new SessionTranscriptService(SecretRedactor.CreatePatternOnly()),
            gateway,
            NullLogger<CrucibleConversationCoordinator>.Instance);

    private TelemetryChatClient CreateTelemetryClient(string sessionId, IOpenAiSessionUsageStore store, decimal providerCostUsd)
    {
        var usageJson = System.Text.Json.JsonDocument.Parse(
            $$"""{"cost":{{providerCostUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""").RootElement.Clone();

        var inner = new Mock<IChatClient>();
        inner.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = usageJson },
                Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100 }
            });

        return new TelemetryChatClient(
            inner.Object,
            Mock.Of<IOperationsTelemetryService>(),
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                DefaultModel: "openai/gpt-4o",
                DefaultTarget: "OpenAI Compatible",
                Endpoint: "https://openrouter.ai/api/v1",
                SessionId: sessionId,
                FirstTokenTimeout: TimeSpan.FromMinutes(10),
                StreamIdleTimeout: TimeSpan.FromMinutes(5),
                ProviderType: LlmProviderType.OpenAiCompatible,
                OpenAiCallCostCalculator: _calculator,
                OpenAiSessionUsageStore: store));
    }

    private AgentSessionContext CreateCrucibleContext(Workspace workspace, ForgeTask task, string? pendingHumanAnswer = null) =>
        new()
        {
            ForgeTask = task,
            Workspace = workspace,
            Profile = new AgentProfile
            {
                Id = "impl-profile",
                Name = "Implementer",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "openai/gpt-4o",
                Mode = AgentMode.Full
            },
            StageId = StandardStageIds.Implementation,
            RequiredMode = AgentMode.Full,
            WorkspacePath = _tempDir,
            PendingHumanAnswer = pendingHumanAnswer
        };

    private async Task<(Workspace Workspace, ForgeTask Task)> SeedWorkspaceAndTaskAsync(string taskTitle)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var workspace = new Workspace
        {
            Name = "CrashTestWS",
            RepositoryPath = _tempDir,
            DefaultBaseBranch = "main"
        };
        workspace.AgentProfiles.Add(AgentProfile.CreateDefaultIdeationProfile(0));
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync();

        var workflow = await db.EnsureDefaultWorkflowsAsync();

        var task = new ForgeTask
        {
            WorkspaceId = workspace.Id,
            WorkflowId = workflow.Id,
            Title = taskTitle,
            Description = "Testing durable usage checkpoints",
            BaseBranch = "main",
            Status = TaskOverallStatus.Open
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        return (workspace, task);
    }
}
