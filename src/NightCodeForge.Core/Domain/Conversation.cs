namespace NightCodeForge.Core.Domain;

/// <summary>
/// Represents a conversation session (autonomous stage run, ideation discovery chat, or ad-hoc consultation),
/// tracking messages, thinking traces, and tool executions.
/// </summary>
public class Conversation
{
    /// <summary>
    /// Maximum persisted length of <see cref="Title"/>, matching the EF Core column schema.
    /// </summary>
    public const int MaxTitleLength = 256;

    /// <summary>
    /// Validates and trims a conversation title against schema constraints.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the title is empty/whitespace or exceeds <see cref="MaxTitleLength"/> characters.</exception>
    public static string ValidateAndNormalizeTitle(string? rawTitle)
    {
        var trimmed = rawTitle?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("Session title cannot be empty.", nameof(rawTitle));
        }

        if (trimmed.Length > MaxTitleLength)
        {
            throw new ArgumentException(
                $"Session title must be {MaxTitleLength} characters or fewer.",
                nameof(rawTitle));
        }

        return trimmed;
    }

    public int Id { get; set; }

    /// <summary>
    /// Nullable link to ForgeTask. Present for StageRun conversations; null for general Workspace ideation sessions.
    /// </summary>
    public int? TaskId { get; set; }

    /// <summary>
    /// Link to Workspace. Required for Ideation sessions; inferred from Task for stage runs.
    /// </summary>
    public int? WorkspaceId { get; set; }

    /// <summary>
    /// Classification of conversation purpose (StageRun, Ideation, AdHoc).
    /// </summary>
    public ConversationType ConversationType { get; set; } = ConversationType.StageRun;

    /// <summary>
    /// Friendly session title for Ideation/AdHoc chats (e.g. "Architecture Review - Auth Subsystem").
    /// </summary>
    public string? Title { get; set; }

    public string StageId { get; set; } = string.Empty;
    public WorkflowStageKind StageKind { get; set; } = WorkflowStageKind.Agentic;
    public int AttemptIndex { get; set; } = 1;
    public string? AgentProfileId { get; set; }
    public string? HarnessId { get; set; }
    public string? ModelName { get; set; }
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public StageExecutionStatus Status { get; set; } = StageExecutionStatus.Running;
    public string? Summary { get; set; }
    public string? TranscriptFileName { get; set; }

    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? CachedInputTokens { get; set; }
    public double? Cost { get; set; }
    public double? ActualCloudCost { get; set; }
    public double? ElectricityCost { get; set; }
    public double? CloudSavings { get; set; }
    public string? Currency { get; set; }

    public ForgeTask? ForgeTask { get; set; }
    public Workspace? Workspace { get; set; }
    public ICollection<ConversationTurn> Turns { get; set; } = new List<ConversationTurn>();
}
