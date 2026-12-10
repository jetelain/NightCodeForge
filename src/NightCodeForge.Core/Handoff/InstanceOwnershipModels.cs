using System.Text.Json.Serialization;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Machine-local ownership lifecycle state persisted in <c>config/handoff-state.json</c>.
/// </summary>
public enum InstanceOwnershipState
{
    Active = 0,
    Transferring = 1,
    Standby = 2
}

/// <summary>
/// Canonical camelCase JSON contract for <c>config/handoff-state.json</c>,
/// readable by external Native AOT consumers such as <c>NightCodeForge.Installer</c>.
/// </summary>
public sealed record InstanceOwnershipRecord
{
    [JsonPropertyName("state")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InstanceOwnershipState State { get; init; } = InstanceOwnershipState.Active;

    [JsonPropertyName("handedOffAtUtc")]
    public DateTimeOffset? HandedOffAtUtc { get; init; }

    [JsonPropertyName("bundleId")]
    public Guid? BundleId { get; init; }

    [JsonPropertyName("targetPeerLabel")]
    public string? TargetPeerLabel { get; init; }

    [JsonPropertyName("sourceMachineName")]
    public string? SourceMachineName { get; init; }

    public static InstanceOwnershipRecord CreateActive() => new()
    {
        State = InstanceOwnershipState.Active
    };
}

/// <summary>
/// Manages machine-local instance ownership state in <c>config/handoff-state.json</c>.
/// </summary>
public interface IInstanceOwnershipStore
{
    string FilePath { get; }

    InstanceOwnershipRecord GetCurrent();

    bool IsStandby => GetCurrent().State == InstanceOwnershipState.Standby;

    void Save(InstanceOwnershipRecord record);

    InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName);

    InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName);

    InstanceOwnershipRecord ReclaimOwnership();

    event Action<InstanceOwnershipRecord>? OwnershipChanged;
}

/// <summary>
/// Static always-Active ownership store for showcase or isolated unit tests.
/// </summary>
public sealed class StaticActiveInstanceOwnershipStore : IInstanceOwnershipStore
{
    private static readonly InstanceOwnershipRecord ActiveRecord = InstanceOwnershipRecord.CreateActive();

    public static StaticActiveInstanceOwnershipStore Instance { get; } = new();

    private StaticActiveInstanceOwnershipStore()
    {
    }

    public string FilePath => string.Empty;

    public InstanceOwnershipRecord GetCurrent() => ActiveRecord;

    public bool IsStandby => false;

    public void Save(InstanceOwnershipRecord record)
    {
    }

    public InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName) => ActiveRecord;

    public InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName) => ActiveRecord;

    public InstanceOwnershipRecord ReclaimOwnership() => ActiveRecord;

    public event Action<InstanceOwnershipRecord>? OwnershipChanged
    {
        add { }
        remove { }
    }
}
