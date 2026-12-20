using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Ideation;
using NightCodeForge.Agents.Memory;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Agents.Tests;

public class IdeationConversationManagementCoordinatorTests
{
    private static async Task<(IdeationConversationCoordinator Coordinator, InMemoryTaskRepository TaskRepo, ServiceProvider Provider)> CreateCoordinatorAsync()
    {
        var taskRepo = new InMemoryTaskRepository();
        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        var provider = services.BuildServiceProvider();

        var activityStreamer = new Mock<IAgentActivityStreamer>().Object;
        var transcriptService = new SessionTranscriptService(SecretRedactor.CreatePatternOnly());
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.IsPaused).Returns(true);
        var bgRunner = new Mock<IBackgroundTaskRunner>().Object;
        var memoryTracker = new Mock<IAgentMemoryTurnTracker>().Object;
        var routingOverride = new Mock<IMachineRoutingOverrideProvider>().Object;

        var coordinator = new IdeationConversationCoordinator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            activityStreamer,
            transcriptService,
            opsMock.Object,
            bgRunner,
            NullLogger<IdeationConversationCoordinator>.Instance,
            TimeProvider.System,
            memoryTracker,
            routingOverride,
            SecretRedactor.CreatePatternOnly());

        await Task.CompletedTask;
        return (coordinator, taskRepo, provider);
    }

    [Fact]
    public async Task Coordinator_RenameAndTurnCounts_PersistViaScopedRepository()
    {
        var (coordinator, taskRepo, provider) = await CreateCoordinatorAsync();
        await using var _ = provider;
        await using var __ = coordinator;

        var conv = await taskRepo.StartIdeationConversationAsync(11, "Initial");
        await taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "One");
        await taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.Assistant, content: "Two");

        var counts = await coordinator.GetWorkspaceConversationTurnCountsAsync(11);
        Assert.Equal(2, counts[conv.Id]);

        var renamed = await coordinator.RenameConversationAsync(11, conv.Id, "  Clean Rename  ");
        Assert.Equal("Clean Rename", renamed.Title);

        var loaded = await taskRepo.GetConversationWithTurnsAsync(conv.Id);
        Assert.Equal("Clean Rename", loaded?.Title);
    }

    [Fact]
    public async Task Coordinator_RenameAndDelete_MissingConversationThrowsConversationNotFoundException()
    {
        var (coordinator, _, provider) = await CreateCoordinatorAsync();
        await using var _ = provider;
        await using var __ = coordinator;

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            coordinator.RenameConversationAsync(11, 777, "Valid Title"));

        await Assert.ThrowsAsync<ConversationNotFoundException>(() =>
            coordinator.DeleteConversationAsync(11, 777));
    }

    [Fact]
    public async Task Coordinator_DeleteConversation_RemovesSessionAndTurnsAndEvictsSubscribers()
    {
        var (coordinator, taskRepo, provider) = await CreateCoordinatorAsync();
        await using var _ = provider;
        await using var __ = coordinator;

        var conv = await taskRepo.StartIdeationConversationAsync(12, "Warm Session");
        await taskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "Hi");

        // Warm session + attach subscriber before deleting.
        var handle = await coordinator.LoadConversationAsync(12, conv.Id);
        Assert.NotNull(handle);
        using var sub = coordinator.Subscribe(conv.Id, _ => { });

        await coordinator.DeleteConversationAsync(12, conv.Id);

        Assert.Null(await taskRepo.GetConversationWithTurnsAsync(conv.Id));
        Assert.Empty(taskRepo.GetAllConversationTurns());
        Assert.Null(coordinator.GetInFlightSnapshot(conv.Id));
        Assert.False(coordinator.IsConversationGenerating(conv.Id));
    }

    [Fact]
    public async Task Coordinator_RenameConversation_RejectsEmptyOrOversizedTitle()
    {
        var (coordinator, taskRepo, provider) = await CreateCoordinatorAsync();
        await using var _ = provider;
        await using var __ = coordinator;

        var conv = await taskRepo.StartIdeationConversationAsync(13, "Valid");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.RenameConversationAsync(13, conv.Id, "   "));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.RenameConversationAsync(13, conv.Id, new string('x', Conversation.MaxTitleLength + 1)));
    }
}
