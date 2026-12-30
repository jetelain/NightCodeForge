using System.Text.Json.Serialization;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Machine-local binding mapping a portable workspace <c>Uid</c> to paths and WSL settings valid on this machine.
/// </summary>
public sealed record WorkspaceMachineBinding
{
    [JsonPropertyName("repositoryPath")]
    public string RepositoryPath { get; init; } = string.Empty;

    [JsonPropertyName("wslDistribution")]
    public string? WslDistribution { get; init; }

    [JsonPropertyName("lastBoundAtUtc")]
    public DateTimeOffset? LastBoundAtUtc { get; init; }
}

/// <summary>
/// Persisted JSON document stored at <c>config/machine-bindings.json</c>.
/// </summary>
public sealed record MachineBindingsDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = HandoffConstants.MachineBindingsSchemaVersion;

    [JsonPropertyName("defaultRepositoryRoot")]
    public string? DefaultRepositoryRoot { get; init; }

    [JsonPropertyName("routingTargetOverride")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MachineRoutingTargetOverride RoutingTargetOverride { get; init; } = MachineRoutingTargetOverride.None;

    [JsonPropertyName("workspaces")]
    public Dictionary<Guid, WorkspaceMachineBinding> Workspaces { get; init; } = new();

    [JsonPropertyName("sandboxReferencePaths")]
    public Dictionary<Guid, string> SandboxReferencePaths { get; init; } = new();
}

/// <summary>
/// Exposes the machine-local inference routing override without requiring database or file-store dependencies.
/// </summary>
public interface IMachineRoutingOverrideProvider
{
    MachineRoutingTargetOverride CurrentOverride { get; }

    event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged;
}

/// <summary>
/// Manages machine-local workspace bindings and <see cref="MachineRoutingTargetOverride"/> in <c>config/machine-bindings.json</c>.
/// </summary>
public interface IMachineBindingsStore : IMachineRoutingOverrideProvider
{
    string FilePath { get; }

    MachineBindingsDocument Load();

    void Save(MachineBindingsDocument document);

    WorkspaceMachineBinding? GetWorkspaceBinding(Guid workspaceUid);

    void UpsertWorkspaceBinding(Guid workspaceUid, WorkspaceMachineBinding binding);

    void RemoveWorkspaceBinding(Guid workspaceUid);

    string? GetSandboxReferencePath(Guid refMountUid);

    void UpsertSandboxReferencePath(Guid refMountUid, string hostPath);

    void RemoveSandboxReferencePath(Guid refMountUid);

    void SetRoutingTargetOverride(MachineRoutingTargetOverride routingTargetOverride);

    void SetDefaultRepositoryRoot(string? defaultRepositoryRoot);

    event Action<MachineBindingsDocument>? BindingsChanged;
}

/// <summary>
/// Default no-op provider returning <see cref="MachineRoutingTargetOverride.None"/> for isolated tests and benchmark CLI.
/// </summary>
public sealed class NoOpMachineRoutingOverrideProvider : IMachineRoutingOverrideProvider
{
    public static NoOpMachineRoutingOverrideProvider Instance { get; } = new();

    private NoOpMachineRoutingOverrideProvider()
    {
    }

    public MachineRoutingTargetOverride CurrentOverride => MachineRoutingTargetOverride.None;

    public event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged
    {
        add { }
        remove { }
    }
}
