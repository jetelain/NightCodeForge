namespace NightCodeForge.Core.Domain;

/// <summary>
/// Controls default workspace inheritance for global sandbox environment variable definitions.
/// </summary>
public enum SandboxEnvExposurePolicy
{
    /// <summary>
    /// Least privilege (default for secrets): workspaces only receive the variable when explicitly bound.
    /// </summary>
    OptIn = 0,

    /// <summary>
    /// Automatically inherited by all workspaces unless explicitly opted out or overridden by a workspace-local variable.
    /// </summary>
    AllWorkspaces = 1
}

/// <summary>
/// Identifies the backing source type for a strictly read-only <c>/workspace/refs/&lt;alias&gt;</c> mount.
/// </summary>
public enum SandboxReferenceSourceKind
{
    /// <summary>
    /// Resolves strictly to a sibling workspace's canonical working clone directory (<c>clone/</c>).
    /// </summary>
    WorkspaceClone = 0,

    /// <summary>
    /// Resolves to a host directory path, optionally overridden per machine in <c>config/machine-bindings.json</c>.
    /// </summary>
    HostDirectory = 1
}

/// <summary>
/// Metadata definition for a Global (<see cref="WorkspaceId"/> == null) or Workspace-scoped sandbox environment variable or secret.
/// When <see cref="IsSecret"/> is <see langword="true"/>, <see cref="PlainValue"/> MUST remain <see langword="null"/>;
/// secret values live exclusively in <see cref="Interfaces.ISandboxSecretStore"/> (OS keyring).
/// </summary>
public class SandboxEnvVarDefinition
{
    public int Id { get; set; }
    public Guid Uid { get; set; } = Guid.NewGuid();
    public int? WorkspaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string? PlainValue { get; set; }
    public bool IsSecret { get; set; }
    public SandboxEnvExposurePolicy ExposurePolicy { get; set; } = SandboxEnvExposurePolicy.OptIn;
    public bool AllowInReadOnlyIdeation { get; set; } = true;
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Workspace? Workspace { get; set; }
    public ICollection<WorkspaceSandboxEnvVarBinding> WorkspaceBindings { get; set; } = new List<WorkspaceSandboxEnvVarBinding>();
}

/// <summary>
/// Binds a workspace to a global <see cref="SandboxEnvVarDefinition"/>, enabling explicit opt-in
/// for <see cref="SandboxEnvExposurePolicy.OptIn"/> definitions or explicit opt-out for
/// <see cref="SandboxEnvExposurePolicy.AllWorkspaces"/> definitions.
/// </summary>
public class WorkspaceSandboxEnvVarBinding
{
    public int Id { get; set; }
    public int WorkspaceId { get; set; }
    public int EnvVarDefinitionId { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Workspace? Workspace { get; set; }
    public SandboxEnvVarDefinition? EnvVarDefinition { get; set; }
}

/// <summary>
/// Defines a strictly read-only Global (<see cref="WorkspaceId"/> == null) or Workspace-scoped
/// reference mount exposed at <c>/workspace/refs/&lt;alias&gt;:ro</c>.
/// </summary>
public class SandboxReferenceMount
{
    public int Id { get; set; }
    public Guid Uid { get; set; } = Guid.NewGuid();
    public int? WorkspaceId { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string NormalizedAlias { get; set; } = string.Empty;
    public SandboxReferenceSourceKind SourceKind { get; set; }
    public Guid? TargetWorkspaceUid { get; set; }
    public string? HostDirectoryPath { get; set; }
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Workspace? Workspace { get; set; }
    public ICollection<WorkspaceSandboxReferenceBinding> WorkspaceBindings { get; set; } = new List<WorkspaceSandboxReferenceBinding>();
}

/// <summary>
/// Attaches a global <see cref="SandboxReferenceMount"/> to a workspace with optional per-workspace
/// alias and description overrides.
/// </summary>
public class WorkspaceSandboxReferenceBinding
{
    public int Id { get; set; }
    public int WorkspaceId { get; set; }
    public int ReferenceMountId { get; set; }
    public string? AliasOverride { get; set; }
    public string? NormalizedAliasOverride { get; set; }
    public string? DescriptionOverride { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Workspace? Workspace { get; set; }
    public SandboxReferenceMount? ReferenceMount { get; set; }
}
