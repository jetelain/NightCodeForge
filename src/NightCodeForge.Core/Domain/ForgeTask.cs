namespace NightCodeForge.Core.Domain;

/// <summary>
/// Represents a task or task processed by NightCodeForge.
/// </summary>
public class ForgeTask
{
    public int Id { get; set; }
    public int WorkspaceId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public TaskOverallStatus Status { get; set; } = TaskOverallStatus.Suggested;
    public TaskKind Kind { get; set; } = TaskKind.Task;
    public int? ParentTaskId { get; set; }
    public TaskOrigin Origin { get; set; } = TaskOrigin.Manual;
    public bool HasExecutionRun { get; set; } = false;
    public int MaxExecutedStageOrder { get; set; } = 0;
    public MergeMode MergeMode { get; set; } = MergeMode.ManualReviewRequired;
    public TaskDifficulty Difficulty { get; set; } = TaskDifficulty.Standard;
    public bool IsWaitingForHuman { get; set; } = false;
    public bool IsDeferredByPause { get; set; } = false;
    public string? InterruptedAgentProfileId { get; set; }
    public string? InterruptedStageId { get; set; }
    public string CurrentStageId { get; set; } = string.Empty;
    public int Priority { get; set; } = TaskPriority.Normal;
    public string BaseBranch { get; set; } = "main";
    public string FeatureBranch { get; set; } = string.Empty;
    public string? PipelineDataJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? LastHangfireJobId { get; set; }
    public string? SquashCommitSha { get; set; }
    public string? ExternalSource { get; set; }
    public string? ExternalReferenceId { get; set; }
    public int? PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public int? WorkflowId { get; set; }
    public int Version { get; set; } = 1;

    public Workspace? Workspace { get; set; }
    public WorkflowDefinition? Workflow { get; set; }
    public ForgeTask? ParentTask { get; set; }
    public ICollection<ForgeTask> ChildTasks { get; set; } = new List<ForgeTask>();
    public ICollection<TaskDependency> Dependencies { get; set; } = new List<TaskDependency>();
    public ICollection<TaskDependency> DependentTasks { get; set; } = new List<TaskDependency>();
    public ICollection<Question> Questions { get; set; } = new List<Question>();
    public ICollection<StageCheckpoint> Checkpoints { get; set; } = new List<StageCheckpoint>();
    public ICollection<StageExecutionRecord> ExecutionRecords { get; set; } = new List<StageExecutionRecord>();
    public ICollection<ExecutionLog> ExecutionLogs { get; set; } = new List<ExecutionLog>();
    public ICollection<Conversation> Conversations { get; set; } = new List<Conversation>();
    public ICollection<ForgeTaskHistory> History { get; set; } = new List<ForgeTaskHistory>();
    public ICollection<TaskAttachmentLink> AttachmentLinks { get; set; } = new List<TaskAttachmentLink>();

    /// <summary>
    /// Determines whether the task is in an active runnable state and not blocked by human input or global pause.
    /// </summary>
    public bool IsRunnable() =>
        Status is TaskOverallStatus.Open or TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented
        && !IsWaitingForHuman
        && !IsDeferredByPause;

    /// <summary>
    /// Resets transient execution and delivery fields when returning a task to Suggested.
    /// </summary>
    public void ResetToSuggested(bool clearFeatureBranch, DateTime updatedAt)
    {
        if (clearFeatureBranch)
        {
            FeatureBranch = string.Empty;
        }

        Status = TaskOverallStatus.Suggested;
        CurrentStageId = string.Empty;
        HasExecutionRun = false;
        MaxExecutedStageOrder = 0;
        PipelineDataJson = "{}";
        IsWaitingForHuman = false;
        InterruptedStageId = null;
        InterruptedAgentProfileId = null;
        IsDeferredByPause = false;
        LastHangfireJobId = null;
        SquashCommitSha = null;
        PullRequestNumber = null;
        PullRequestUrl = null;
        UpdatedAt = updatedAt;
    }
}

/// <summary>
/// Structured backlog proposal emitted by triage or discovery agents via propose_tasks.
/// </summary>
public record TaskProposal
{
    [System.Text.Json.Serialization.JsonConstructor]
    public TaskProposal(
        string title,
        string description,
        string? type = "feature",
        IReadOnlyList<string>? affectedFiles = null,
        IReadOnlyList<string>? acceptanceCriteria = null,
        int priority = TaskPriority.Normal,
        IReadOnlyList<string>? dependsOnTitles = null,
        IReadOnlyList<int>? dependsOnIds = null,
        int? taskId = null,
        string? difficulty = null,
        IReadOnlyList<int>? attachmentIds = null,
        string? workflow = null,
        string? kind = null,
        string? parentRef = null,
        int? parentTaskId = null)
    {
        Title = title;
        Description = description;
        Type = type;
        AffectedFiles = affectedFiles;
        AcceptanceCriteria = acceptanceCriteria;
        Priority = priority;
        DependsOnTitles = dependsOnTitles;
        DependsOnIds = dependsOnIds;
        TaskId = taskId;
        Difficulty = difficulty;
        AttachmentIds = attachmentIds;
        Workflow = workflow;
        Kind = kind;
        ParentRef = parentRef;
        ParentTaskId = parentTaskId;
    }

    public TaskProposal(string title, string description, int priority, IReadOnlyList<string>? dependsOnTitles = null)
        : this(title, description, "feature", null, null, priority, dependsOnTitles, null, null, null, null, null, null, null, null)
    {
    }

    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Type { get; init; } = "feature";
    public IReadOnlyList<string>? AffectedFiles { get; init; }
    public IReadOnlyList<string>? AcceptanceCriteria { get; init; }
    public int Priority { get; init; } = TaskPriority.Normal;
    public IReadOnlyList<string>? DependsOnTitles { get; init; }
    public IReadOnlyList<int>? DependsOnIds { get; init; }
    public int? TaskId { get; init; }
    public string? Difficulty { get; init; }
    public IReadOnlyList<int>? AttachmentIds { get; init; }
    public string? Workflow { get; init; }
    public string? Kind { get; init; }
    public string? ParentRef { get; init; }
    public int? ParentTaskId { get; init; }
}

