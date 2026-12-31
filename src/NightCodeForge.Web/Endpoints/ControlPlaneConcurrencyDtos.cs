using System.Text.Json.Serialization;
using NightCodeForge.Core.Concurrency;

namespace NightCodeForge.Web.Endpoints;

public sealed record ControlPlaneConcurrencySnapshotResponse(
    [property: JsonPropertyName("activeWorkerCount")] int ActiveWorkerCount,
    [property: JsonPropertyName("configuredWorkerCount")] int ConfiguredWorkerCount,
    [property: JsonPropertyName("pendingTargetWorkerCount")] int? PendingTargetWorkerCount,
    [property: JsonPropertyName("processingJobCount")] int ProcessingJobCount,
    [property: JsonPropertyName("enqueuedJobCount")] int EnqueuedJobCount,
    [property: JsonPropertyName("canApplyImmediately")] bool CanApplyImmediately,
    [property: JsonPropertyName("isStandby")] bool IsStandby,
    [property: JsonPropertyName("minWorkerCount")] int MinWorkerCount,
    [property: JsonPropertyName("maxWorkerCount")] int MaxWorkerCount,
    [property: JsonPropertyName("pendingRequestedBy")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PendingRequestedBy = null,
    [property: JsonPropertyName("pendingRequestedAtUtc")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? PendingRequestedAtUtc = null)
{
    public static ControlPlaneConcurrencySnapshotResponse FromSnapshot(LlmWorkerConcurrencySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new ControlPlaneConcurrencySnapshotResponse(
            ActiveWorkerCount: snapshot.ActiveWorkerCount,
            ConfiguredWorkerCount: snapshot.ConfiguredWorkerCount,
            PendingTargetWorkerCount: snapshot.PendingTargetWorkerCount,
            ProcessingJobCount: snapshot.ProcessingJobCount,
            EnqueuedJobCount: snapshot.EnqueuedJobCount,
            CanApplyImmediately: snapshot.CanApplyImmediately,
            IsStandby: snapshot.IsStandby,
            MinWorkerCount: snapshot.MinWorkerCount,
            MaxWorkerCount: snapshot.MaxWorkerCount,
            PendingRequestedBy: snapshot.PendingRequestedBy,
            PendingRequestedAtUtc: snapshot.PendingRequestedAtUtc);
    }
}

public sealed record ControlPlaneSetConcurrencyRequest(
    [property: JsonPropertyName("workerCount")] int WorkerCount,
    [property: JsonPropertyName("applyWhenIdle")] bool ApplyWhenIdle = false);

public sealed record ControlPlaneSetConcurrencyResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("previousWorkerCount")] int PreviousWorkerCount,
    [property: JsonPropertyName("targetWorkerCount")] int TargetWorkerCount,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("snapshot")] ControlPlaneConcurrencySnapshotResponse Snapshot);

public sealed record ControlPlaneCancelConcurrencyResponse(
    [property: JsonPropertyName("cancelled")] bool Cancelled,
    [property: JsonPropertyName("cancelledTargetWorkerCount")] int? CancelledTargetWorkerCount,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("snapshot")] ControlPlaneConcurrencySnapshotResponse Snapshot);
