namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when a requested conversation session cannot be found in the repository or database.
/// </summary>
public class ConversationNotFoundException : InvalidOperationException
{
    public int ConversationId { get; }

    public ConversationNotFoundException(int conversationId)
        : base($"Conversation with ID #{conversationId} was not found.")
    {
        ConversationId = conversationId;
    }

    public ConversationNotFoundException(int conversationId, string message)
        : base(message)
    {
        ConversationId = conversationId;
    }

    public ConversationNotFoundException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
