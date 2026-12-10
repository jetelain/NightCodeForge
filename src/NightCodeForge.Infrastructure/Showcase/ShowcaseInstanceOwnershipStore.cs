using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Isolated <see cref="IInstanceOwnershipStore"/> for Frozen Showcase Host Mode.
/// Always reports <see cref="InstanceOwnershipState.Active"/> and never touches live <c>config/handoff-state.json</c>.
/// </summary>
public sealed class ShowcaseInstanceOwnershipStore : IInstanceOwnershipStore
{
    private static readonly InstanceOwnershipRecord ActiveRecord = InstanceOwnershipRecord.CreateActive();

    public string FilePath => string.Empty;

    public InstanceOwnershipRecord GetCurrent() => ActiveRecord;

    public bool IsStandby => false;

    public void Save(InstanceOwnershipRecord record)
    {
    }

    public InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName) =>
        ActiveRecord;

    public InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName) =>
        ActiveRecord;

    public InstanceOwnershipRecord ReclaimOwnership() => ActiveRecord;

    public event Action<InstanceOwnershipRecord>? OwnershipChanged
    {
        add { }
        remove { }
    }
}
