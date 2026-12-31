using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Read-only <see cref="IIdeationConversationCoordinator"/> for showcase mode.
/// Loads persisted ideation history without triggering background warmup, git clones,
/// model preloading, DB writes, or LLM inference.
/// </summary>
public sealed class ShowcaseIdeationConversationCoordinator : IIdeationConversationCoordinator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ShowcaseIdeationConversationCoordinator> _logger;

    public ShowcaseIdeationConversationCoordinator(
        IServiceScopeFactory scopeFactory,
        ILogger<ShowcaseIdeationConversationCoordinator> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool HasActiveTurn => false;

#pragma warning disable CS0067 // Event required by IIdeationConversationCoordinator; showcase ideation is read-only.
    public event Action<bool>? OnTurnActivityChanged;
#pragma warning restore CS0067

    public async Task<IReadOnlyList<Conversation>> GetWorkspaceConversationsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        return await taskRepo.GetIdeationConversationsAsync(workspaceId, cancellationToken, taskId).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<int, int>> GetWorkspaceConversationTurnCountsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        return await taskRepo.GetIdeationConversationTurnCountsAsync(workspaceId, cancellationToken, taskId).ConfigureAwait(false);
    }

    public Task<Conversation> RenameConversationAsync(
        int workspaceId,
        int conversationId,
        string newTitle,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked RenameConversationAsync for Workspace #{WorkspaceId} Conversation #{ConversationId} in showcase mode.", workspaceId, conversationId);
        throw new ShowcaseReadOnlyOperationException("Renaming ideation conversations is disabled in showcase mode.");
    }

    public Task DeleteConversationAsync(
        int workspaceId,
        int conversationId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked DeleteConversationAsync for Workspace #{WorkspaceId} Conversation #{ConversationId} in showcase mode.", workspaceId, conversationId);
        throw new ShowcaseReadOnlyOperationException("Deleting ideation conversations is disabled in showcase mode.");
    }

    public async Task<IdeationSessionHandle> GetOrCreateActiveConversationAsync(
        int workspaceId,
        IdeationSessionOptions? options = null,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();

        var activeConv = await taskRepo.GetActiveIdeationConversationAsync(workspaceId, cancellationToken, taskId).ConfigureAwait(false);
        if (activeConv != null)
        {
            var fullActive = await taskRepo.GetConversationWithTurnsAsync(activeConv.Id, cancellationToken).ConfigureAwait(false)
                ?? activeConv;
            return new IdeationSessionHandle(fullActive, InFlightTurn: null, SessionOptions: options);
        }

        var existing = await taskRepo.GetIdeationConversationsAsync(workspaceId, cancellationToken, taskId).ConfigureAwait(false);
        var latest = existing.OrderByDescending(c => c.StartedAt).FirstOrDefault();
        if (latest != null)
        {
            var fullLatest = await taskRepo.GetConversationWithTurnsAsync(latest.Id, cancellationToken).ConfigureAwait(false)
                ?? latest;
            return new IdeationSessionHandle(fullLatest, InFlightTurn: null, SessionOptions: options);
        }

        return CreateEphemeralHandle(workspaceId, options);
    }

    public async Task<IdeationSessionHandle?> LoadConversationAsync(
        int workspaceId,
        int conversationId,
        IdeationSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (conversationId < 0)
        {
            return null;
        }

        if (conversationId == 0)
        {
            return CreateEphemeralHandle(workspaceId, options);
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var conversation = await taskRepo.GetConversationWithTurnsAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null ||
            conversation.WorkspaceId != workspaceId ||
            conversation.ConversationType != ConversationType.Ideation)
        {
            return null;
        }

        return new IdeationSessionHandle(conversation, InFlightTurn: null, SessionOptions: options);
    }

    private static IdeationSessionHandle CreateEphemeralHandle(int workspaceId, IdeationSessionOptions? options)
    {
        var ephemeral = new Conversation
        {
            Id = 0,
            WorkspaceId = workspaceId,
            ConversationType = ConversationType.Ideation,
            StageId = StandardStageIds.Ideation,
            StageKind = WorkflowStageKind.Agentic,
            Title = "Discovery Chat",
            Status = StageExecutionStatus.Running,
            StartedAt = DateTime.UtcNow,
            Turns = new List<ConversationTurn>()
        };
        return new IdeationSessionHandle(ephemeral, InFlightTurn: null, SessionOptions: options);
    }

    public Task<IdeationSessionHandle> StartConversationAsync(
        int workspaceId,
        string? title = null,
        int? archivePreviousConversationId = null,
        string? archiveSummary = null,
        IdeationSessionOptions? options = null,
        CancellationToken cancellationToken = default,
        int? taskId = null)
    {
        _logger.LogWarning("Blocked StartConversationAsync for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
        throw new ShowcaseReadOnlyOperationException("Starting new ideation conversations is disabled in showcase mode.");
    }

    public Task WarmupSessionAsync(
        int workspaceId,
        int conversationId,
        IdeationSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed ideation warmup for Workspace #{WorkspaceId} Conversation #{ConversationId} in showcase mode.", workspaceId, conversationId);
        return Task.CompletedTask;
    }

    public Task UpdateSessionOptionsAsync(
        int workspaceId,
        int conversationId,
        IdeationSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed ideation option update for Conversation #{ConversationId} in showcase mode.", conversationId);
        return Task.CompletedTask;
    }

    public IdeationStreamSubscription Subscribe(
        int conversationId,
        Action<IdeationStreamUpdate> onUpdate) =>
        new(initialSnapshot: null, unsubscribe: static () => { });

    public IdeationInFlightTurnSnapshot? GetInFlightSnapshot(int conversationId) => null;

    public bool IsConversationGenerating(int conversationId) => false;

    public Task<IdeationResult> SendMessageAsync(
        IdeationSendRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked ideation SendMessageAsync for Conversation #{ConversationId} in showcase mode.", request?.ConversationId);
        throw new ShowcaseReadOnlyOperationException("Sending ideation messages is disabled in showcase mode.");
    }

    public Task<bool> StartTurnAsync(
        IdeationSendRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked ideation StartTurnAsync for Conversation #{ConversationId} in showcase mode.", request?.ConversationId);
        throw new ShowcaseReadOnlyOperationException("Starting ideation turns is disabled in showcase mode.");
    }

    public Task<bool> SubmitQuestionAnswersAsync(
        int conversationId,
        Guid questionGroupId,
        IReadOnlyDictionary<int, string> answersByIndex,
        string? formattedAnswer = null,
        string? metadataJson = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed SubmitQuestionAnswersAsync for Conversation #{ConversationId} in showcase mode.", conversationId);
        return Task.FromResult(false);
    }

    public Task CancelActiveTurnAsync(
        int conversationId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed CancelActiveTurnAsync for Conversation #{ConversationId} in showcase mode.", conversationId);
        return Task.CompletedTask;
    }

    public Task<bool> ReleaseConversationSessionAsync(
        int workspaceId,
        int conversationId,
        bool cancelIfActive = false,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed ReleaseConversationSessionAsync for Conversation #{ConversationId} in showcase mode.", conversationId);
        return Task.FromResult(false);
    }

    public void MarkWorkspaceContextDirty(int workspaceId)
    {
        _logger.LogDebug("Suppressed MarkWorkspaceContextDirty for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
