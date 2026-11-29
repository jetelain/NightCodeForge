using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace NightCodeForge.Agents.Crucible.ChatClients;

/// <summary>
/// Chat client middleware that triggers persistence of conversation history after every service call
/// to guarantee zero data loss across unexpected crashes or mid-turn interruptions.
/// </summary>
public class PerServiceCallChatHistoryPersistingChatClient : DelegatingChatClient
{
    private readonly Func<IReadOnlyList<ChatMessage>, Task> _onPersistAsync;
    private readonly ILogger _logger;

    public PerServiceCallChatHistoryPersistingChatClient(
        IChatClient innerClient,
        Func<IReadOnlyList<ChatMessage>, Task> onPersistAsync,
        ILogger logger) : base(innerClient)
    {
        _onPersistAsync = onPersistAsync ?? throw new ArgumentNullException(nameof(onPersistAsync));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messages = chatMessages.ToList();
        await PersistIfCompactedAsync(messages);
        var response = await base.GetResponseAsync(messages, options, cancellationToken);

        // Add meaningful response messages (without UsageContent) to the tracked history and persist
        var updated = new List<ChatMessage>(messages);
        foreach (var message in response.Messages)
        {
            var sanitized = SanitizeAssistantMessageForHistory(message);
            if (sanitized != null)
            {
                updated.Add(sanitized);
            }
        }

        try
        {
            await _onPersistAsync(updated);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to persist chat history after service response; continuing inference.");
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messages = chatMessages.ToList();
        await PersistIfCompactedAsync(messages);
        var assistantContents = new List<AIContent>();
        var textBuilder = new System.Text.StringBuilder();

        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (update.Contents != null)
            {
                foreach (var content in update.Contents)
                {
                    if (content is not null and not UsageContent)
                    {
                        assistantContents.Add(content);
                    }
                }
            }
            if (!string.IsNullOrEmpty(update.Text))
            {
                textBuilder.Append(update.Text);
            }

            yield return update;
        }

        var updated = new List<ChatMessage>(messages);
        if (textBuilder.Length > 0 && !assistantContents.OfType<TextContent>().Any())
        {
            assistantContents.Insert(0, new TextContent(textBuilder.ToString()));
        }

        if (HasMeaningfulAssistantContent(assistantContents))
        {
            updated.Add(new ChatMessage(ChatRole.Assistant, assistantContents));
        }

        try
        {
            await _onPersistAsync(updated);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to persist chat history after streaming response; continuing inference.");
        }
    }

    /// <summary>
    /// Returns true when the content list contains at least one meaningful assistant item
    /// (tool call, non-whitespace text, non-whitespace reasoning, or non-metadata content such as DataContent/UriContent),
    /// excluding <see cref="UsageContent"/>.
    /// </summary>
    internal static bool HasMeaningfulAssistantContent(IEnumerable<AIContent>? contents)
    {
        if (contents == null)
        {
            return false;
        }

        foreach (var content in contents)
        {
            switch (content)
            {
                case null:
                case UsageContent:
                    continue;
                case FunctionCallContent:
                    return true;
                case TextContent tc:
                    if (!string.IsNullOrWhiteSpace(tc.Text))
                    {
                        return true;
                    }
                    break;
                case TextReasoningContent rc:
                    if (!string.IsNullOrWhiteSpace(rc.Text))
                    {
                        return true;
                    }
                    break;
                default:
                    return true;
            }
        }

        return false;
    }

    private static ChatMessage? SanitizeAssistantMessageForHistory(ChatMessage? message)
    {
        if (message == null)
        {
            return null;
        }

        if (message.Role != ChatRole.Assistant)
        {
            return message;
        }

        var filtered = message.Contents.Where(c => c is not null and not UsageContent).ToList();
        if (!HasMeaningfulAssistantContent(filtered))
        {
            return null;
        }

        if (filtered.Count == message.Contents.Count)
        {
            return message;
        }

        return new ChatMessage(message.Role, filtered)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties
        };
    }

    private async Task PersistIfCompactedAsync(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Any(Compaction.PiStyleCrucibleCompactionStrategy.IsCompactionCheckpointMessage))
        {
            await _onPersistAsync(messages);
        }
    }
}
