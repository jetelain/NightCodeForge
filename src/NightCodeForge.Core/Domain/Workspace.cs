namespace NightCodeForge.Core.Domain;

/// <summary>
/// Controls how global skills are injected into the workspace.
/// </summary>
public enum GlobalSkillsInjectionMode
{
    Inherit = 0,      // Follows repository config; defaults to enabled if omitted
    ForceEnabled = 1, // Injects skills regardless of repository config
    ForceDisabled = 2 // Suppresses injection regardless of repository config
}

/// <summary>
/// Outcome status of the latest in-sandbox onboarding build and fast-test verification run.
/// </summary>
public enum WorkspaceVerificationStatus
{
    Unverified = 0,
    Passed = 1,
    PassedWithWarnings = 2,
    Failed = 3
}

/// <summary>
/// Represents a managed repository workspace.
/// </summary>
public class Workspace
{
    public int Id { get; set; }
    public Guid Uid { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string? Emoji { get; set; }
    public string? ColorCode { get; set; }
    public string RepositoryPath { get; set; } = string.Empty;
    public string DefaultBaseBranch { get; set; } = "main";
    public ExecutionMode ExecutionMode { get; set; } = ExecutionMode.ContainerSandbox;
    public string? ContainerImage { get; set; }
    public string? ContainerName { get; set; }
    public string? Ext4MirrorPath { get; set; }
    public string? WslDistribution { get; set; }
    public int? BuildTimeoutSeconds { get; set; }
    public int? TestTimeoutSeconds { get; set; }
    public int? DefaultWorkflowId { get; set; }
    public GlobalSkillsInjectionMode GlobalSkillsInjectionMode { get; set; } = GlobalSkillsInjectionMode.Inherit;
    public string? DisabledGlobalSkillsJson { get; set; }
    public GitHubIntegrationSettings GitHubSettings { get; set; } = new();
    public DateTime? LastVerifiedAtUtc { get; set; }
    public string? LastVerifiedCommitSha { get; set; }
    public WorkspaceVerificationStatus? LastVerificationStatus { get; set; }
    public string? LastVerificationSummary { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<ForgeTask> Tasks { get; set; } = new List<ForgeTask>();
    public ICollection<AgentProfile> AgentProfiles { get; set; } = new List<AgentProfile>();
    public ICollection<WorkflowDefinition> Workflows { get; set; } = new List<WorkflowDefinition>();
    public ICollection<Conversation> Conversations { get; set; } = new List<Conversation>();
    public ICollection<TaskAttachment> Attachments { get; set; } = new List<TaskAttachment>();
    public ICollection<SandboxEnvVarDefinition> SandboxEnvVarDefinitions { get; set; } = new List<SandboxEnvVarDefinition>();
    public ICollection<WorkspaceSandboxEnvVarBinding> SandboxEnvVarBindings { get; set; } = new List<WorkspaceSandboxEnvVarBinding>();
    public ICollection<SandboxReferenceMount> SandboxReferenceMounts { get; set; } = new List<SandboxReferenceMount>();
    public ICollection<WorkspaceSandboxReferenceBinding> SandboxReferenceBindings { get; set; } = new List<WorkspaceSandboxReferenceBinding>();
}
