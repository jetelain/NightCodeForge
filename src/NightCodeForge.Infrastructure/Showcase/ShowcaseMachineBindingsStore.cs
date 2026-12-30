using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Isolated <see cref="IMachineBindingsStore"/> for Frozen Showcase Host Mode.
/// Never reads or mutates live <c>config/machine-bindings.json</c>.
/// </summary>
public sealed class ShowcaseMachineBindingsStore : IMachineBindingsStore
{
    public string FilePath => string.Empty;

    public MachineRoutingTargetOverride CurrentOverride => MachineRoutingTargetOverride.None;

    public event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged
    {
        add { }
        remove { }
    }

    public event Action<MachineBindingsDocument>? BindingsChanged
    {
        add { }
        remove { }
    }

    public MachineBindingsDocument Load() => new();

    public void Save(MachineBindingsDocument document)
    {
    }

    public WorkspaceMachineBinding? GetWorkspaceBinding(Guid workspaceUid) => null;

    public void UpsertWorkspaceBinding(Guid workspaceUid, WorkspaceMachineBinding binding)
    {
    }

    public void RemoveWorkspaceBinding(Guid workspaceUid)
    {
    }

    public string? GetSandboxReferencePath(Guid refMountUid) => null;

    public void UpsertSandboxReferencePath(Guid refMountUid, string hostPath)
    {
    }

    public void RemoveSandboxReferencePath(Guid refMountUid)
    {
    }

    public void SetRoutingTargetOverride(MachineRoutingTargetOverride routingTargetOverride)
    {
    }

    public void SetDefaultRepositoryRoot(string? defaultRepositoryRoot)
    {
    }
}
