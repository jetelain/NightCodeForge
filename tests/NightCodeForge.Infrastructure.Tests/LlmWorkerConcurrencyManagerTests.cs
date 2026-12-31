using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Showcase;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

public sealed class LlmWorkerConcurrencyManagerTests
{
    private sealed class MutableOptionsMonitor : IOptionsMonitor<LlmProviderOptions>
    {
        private readonly List<Action<LlmProviderOptions, string?>> _listeners = [];

        public MutableOptionsMonitor(LlmProviderOptions initial)
        {
            CurrentValue = initial;
        }

        public LlmProviderOptions CurrentValue { get; private set; }

        public LlmProviderOptions Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<LlmProviderOptions, string?> listener)
        {
            _listeners.Add(listener);
            return new Subscription(() => _listeners.Remove(listener));
        }

        public void Update(LlmProviderOptions updated)
        {
            CurrentValue = updated;
            foreach (var listener in _listeners.ToArray())
            {
                listener(updated, Options.DefaultName);
            }
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class Harness : IDisposable
    {
        public Mock<ILlmInferenceHangfireServerHandle> ServerHandle { get; } = new();
        public Mock<IHangfireInferenceQueueCountsProbe> QueueProbe { get; } = new();
        public Mock<IWorkerStateService> WorkerState { get; } = new();
        public Mock<IOperationsTelemetryService> Telemetry { get; } = new();
        public Mock<IInstanceOwnershipStore> Ownership { get; } = new();
        public MutableOptionsMonitor OptionsMonitor { get; }
        public Mock<ILlmConfigurationWriter> ConfigWriter { get; } = new();
        public Mock<ITaskCancellationManager> CancellationManager { get; } = new();
        public List<int> RecycledWorkerCounts { get; } = [];
        public int? PersistedWorkerCount { get; private set; }
        public int HangfireProcessing { get; set; }
        public int HangfireEnqueued { get; set; }
        public List<int> ActiveTaskIds { get; set; } = [];
        public bool IsStandby { get; set; }
        public LlmWorkerConcurrencyManager Manager { get; }

        public Harness(int initialWorkerCount = 1)
        {
            OptionsMonitor = new MutableOptionsMonitor(new LlmProviderOptions { MaxConcurrentInferenceTasks = initialWorkerCount });

            ServerHandle.SetupGet(s => s.InitialWorkerCount).Returns(initialWorkerCount);
            ServerHandle.Setup(s => s.RecycleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<int, CancellationToken>((count, _) => RecycledWorkerCounts.Add(count))
                .Returns(Task.CompletedTask);

            QueueProbe.Setup(q => q.GetInferenceQueueCounts())
                .Returns(() => new HangfireInferenceQueueCounts(HangfireProcessing, HangfireEnqueued));

            WorkerState.SetupGet(w => w.ActiveTaskIds).Returns(() => ActiveTaskIds);

            Ownership.SetupGet(o => o.IsStandby).Returns(() => IsStandby);
            Ownership.Setup(o => o.GetCurrent()).Returns(() => new InstanceOwnershipRecord
            {
                State = IsStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active,
                TargetPeerLabel = "laptop"
            });

            ConfigWriter.Setup(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()))
                .Callback<Action<LlmProviderOptions>, CancellationToken>((action, _) =>
                {
                    var opts = new LlmProviderOptions { MaxConcurrentInferenceTasks = OptionsMonitor.CurrentValue.MaxConcurrentInferenceTasks };
                    action(opts);
                    PersistedWorkerCount = opts.MaxConcurrentInferenceTasks;
                    OptionsMonitor.Update(opts);
                })
                .Returns(Task.CompletedTask);

            CancellationManager.SetupGet(c => c.IsHostShuttingDown).Returns(false);

            Manager = new LlmWorkerConcurrencyManager(
                ServerHandle.Object,
                QueueProbe.Object,
                WorkerState.Object,
                Telemetry.Object,
                Ownership.Object,
                OptionsMonitor,
                ConfigWriter.Object,
                CancellationManager.Object,
                NullLogger<LlmWorkerConcurrencyManager>.Instance)
            {
                PendingPollInterval = TimeSpan.FromMilliseconds(30)
            };
        }

        public void RaiseActiveTasksChanged()
        {
            Telemetry.Raise(t => t.OnActiveTasksChanged += null!, new object[] { Array.Empty<ActiveTaskSummary>() });
        }

        public void Dispose() => Manager.Dispose();
    }

    [Fact]
    public async Task ImmediateResize_WithZeroProcessingAndEnqueuedJobs_AppliesAndPreservesEnqueued()
    {
        using var h = new Harness(initialWorkerCount: 1);
        h.HangfireProcessing = 0;
        h.HangfireEnqueued = 7;

        var snapshots = new List<LlmWorkerConcurrencySnapshot>();
        h.Manager.ConcurrencyChanged += s => snapshots.Add(s);

        var result = await h.Manager.RequestConcurrencyChangeAsync(3, applyWhenIdle: false, AuditActors.User, CancellationToken.None);

        Assert.Equal(LlmConcurrencyChangeStatus.Applied, result.Status);
        Assert.Equal(1, result.PreviousWorkerCount);
        Assert.Equal(3, result.TargetWorkerCount);
        Assert.Equal([3], h.RecycledWorkerCounts);
        Assert.Equal(3, h.PersistedWorkerCount);
        Assert.Equal(3, result.Snapshot.ActiveWorkerCount);
        Assert.Equal(3, result.Snapshot.ConfiguredWorkerCount);
        Assert.Equal(7, result.Snapshot.EnqueuedJobCount);
        Assert.Null(result.Snapshot.PendingTargetWorkerCount);
        Assert.NotEmpty(snapshots);
    }

    [Fact]
    public async Task ImmediateResize_WhenProcessingActive_ThrowsBlockedExceptionWithoutRecycling()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 1;
        h.HangfireEnqueued = 4;

        var ex = await Assert.ThrowsAsync<LlmConcurrencyUpdateBlockedException>(
            () => h.Manager.RequestConcurrencyChangeAsync(1, applyWhenIdle: false, AuditActors.Cli, CancellationToken.None));

        Assert.Equal(1, ex.ProcessingJobCount);
        Assert.Equal(4, ex.EnqueuedJobCount);
        Assert.Empty(h.RecycledWorkerCounts);
        Assert.Null(h.PersistedWorkerCount);
    }

    [Fact]
    public async Task DeferredResize_WhenHangfireLagsTelemetry_AutoAppliesViaTimerOnceProcessingHitsZero()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 1;
        h.ActiveTaskIds = [42];

        var appliedTcs = new TaskCompletionSource<LlmWorkerConcurrencySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Manager.ConcurrencyChanged += s =>
        {
            if (s.ActiveWorkerCount == 1 && !s.PendingTargetWorkerCount.HasValue)
            {
                appliedTcs.TrySetResult(s);
            }
        };

        var queued = await h.Manager.RequestConcurrencyChangeAsync(1, applyWhenIdle: true, AuditActors.User, CancellationToken.None);
        Assert.Equal(LlmConcurrencyChangeStatus.Pending, queued.Status);
        Assert.Equal(1, queued.Snapshot.PendingTargetWorkerCount);
        Assert.Empty(h.RecycledWorkerCounts);

        // Telemetry clears first while Hangfire still reports Processing=1 -> MUST NOT apply yet
        h.ActiveTaskIds = [];
        h.RaiseActiveTasksChanged();
        await Task.Delay(80);
        Assert.Empty(h.RecycledWorkerCounts);

        // Hangfire finishes clearing Processing -> background timer catches idle window and applies!
        h.HangfireProcessing = 0;
        var applied = await appliedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, applied.ActiveWorkerCount);
        Assert.Equal(1, applied.ConfiguredWorkerCount);
        Assert.Null(applied.PendingTargetWorkerCount);
        Assert.Equal([1], h.RecycledWorkerCounts);
        Assert.Equal(1, h.PersistedWorkerCount);
    }

    [Fact]
    public async Task DeferredResize_ReplacesPendingTargetAtomically_AndCanBeCancelled()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 1;

        await h.Manager.RequestConcurrencyChangeAsync(3, applyWhenIdle: true, AuditActors.User, CancellationToken.None);
        var replaced = await h.Manager.RequestConcurrencyChangeAsync(4, applyWhenIdle: true, AuditActors.Cli, CancellationToken.None);

        Assert.Equal(LlmConcurrencyChangeStatus.Pending, replaced.Status);
        Assert.Equal(4, replaced.Snapshot.PendingTargetWorkerCount);
        Assert.Equal(AuditActors.Cli, replaced.Snapshot.PendingRequestedBy);

        var cancelled = await h.Manager.CancelPendingChangeAsync(AuditActors.User, CancellationToken.None);
        Assert.True(cancelled.Cancelled);
        Assert.Equal(4, cancelled.CancelledTargetWorkerCount);
        Assert.Null(cancelled.Snapshot.PendingTargetWorkerCount);
        Assert.Empty(h.RecycledWorkerCounts);
        Assert.Null(h.PersistedWorkerCount);

        await Assert.ThrowsAsync<NoPendingConcurrencyChangeException>(
            () => h.Manager.CancelPendingChangeAsync(AuditActors.User, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(17)]
    [InlineData(99)]
    public async Task RequestConcurrencyChangeAsync_OutOfRangeWorkerCount_ThrowsInvalidLlmWorkerCountException(int invalidCount)
    {
        using var h = new Harness(initialWorkerCount: 1);

        var ex = await Assert.ThrowsAsync<InvalidLlmWorkerCountException>(
            () => h.Manager.RequestConcurrencyChangeAsync(invalidCount, applyWhenIdle: false, AuditActors.User, CancellationToken.None));

        Assert.Equal(invalidCount, ex.WorkerCount);
        Assert.Equal(LlmProviderOptions.MinConcurrentInferenceTasks, ex.MinWorkerCount);
        Assert.Equal(LlmProviderOptions.MaxConcurrentInferenceTasksLimit, ex.MaxWorkerCount);
        Assert.Empty(h.RecycledWorkerCounts);
        Assert.Null(h.PersistedWorkerCount);
    }

    [Fact]
    public async Task RequestAndCancel_WhenStandby_ThrowInstanceStandbyException()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.IsStandby = true;

        await Assert.ThrowsAsync<InstanceStandbyException>(
            () => h.Manager.RequestConcurrencyChangeAsync(3, applyWhenIdle: false, AuditActors.User, CancellationToken.None));
        await Assert.ThrowsAsync<InstanceStandbyException>(
            () => h.Manager.CancelPendingChangeAsync(AuditActors.User, CancellationToken.None));
        Assert.Empty(h.RecycledWorkerCounts);
    }

    [Fact]
    public async Task ShowcaseLlmWorkerConcurrencyManager_IsReadOnlyAndBlocksMutations()
    {
        var monitor = new MutableOptionsMonitor(new LlmProviderOptions { MaxConcurrentInferenceTasks = 3 });
        var showcase = new ShowcaseLlmWorkerConcurrencyManager(monitor, NullLogger<ShowcaseLlmWorkerConcurrencyManager>.Instance);

        var snapshot = showcase.GetSnapshot();
        Assert.Equal(3, snapshot.ActiveWorkerCount);
        Assert.Equal(3, snapshot.ConfiguredWorkerCount);
        Assert.False(snapshot.CanApplyImmediately);

        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(
            () => showcase.RequestConcurrencyChangeAsync(2, applyWhenIdle: false, AuditActors.User, CancellationToken.None));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(
            () => showcase.CancelPendingChangeAsync(AuditActors.User, CancellationToken.None));
    }

    [Fact]
    public async Task DeferredResize_WhenConfigPersistFailsAfterRecycle_UpdatesActiveClearsPendingEmitsEventAndDoesNotRetry()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 1;

        var saveAttempts = 0;
        h.ConfigWriter.Setup(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()))
            .Callback(() => saveAttempts++)
            .ThrowsAsync(new IOException("disk full"));

        var appliedTcs = new TaskCompletionSource<LlmWorkerConcurrencySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Manager.ConcurrencyChanged += s =>
        {
            if (s.ActiveWorkerCount == 4 && !s.PendingTargetWorkerCount.HasValue)
            {
                appliedTcs.TrySetResult(s);
            }
        };

        await h.Manager.RequestConcurrencyChangeAsync(4, applyWhenIdle: true, AuditActors.User, CancellationToken.None);
        h.HangfireProcessing = 0;

        var snapshot = await appliedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, snapshot.ActiveWorkerCount);
        Assert.Null(snapshot.PendingTargetWorkerCount);
        Assert.Equal([4], h.RecycledWorkerCounts);

        // Give the timer several ticks to prove it does NOT retry endlessly after pending was cleared
        await Task.Delay(150);
        Assert.Equal(1, saveAttempts);
        Assert.Single(h.RecycledWorkerCounts);
    }

    [Fact]
    public async Task ImmediateResize_WhenConfigPersistFailsAfterRecycle_StillUpdatesActiveClearsPendingAndEmitsEvent()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 0;

        h.ConfigWriter.Setup(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk full"));

        LlmWorkerConcurrencySnapshot? observed = null;
        h.Manager.ConcurrencyChanged += s => observed = s;

        await Assert.ThrowsAsync<IOException>(
            () => h.Manager.RequestConcurrencyChangeAsync(5, applyWhenIdle: false, AuditActors.User, CancellationToken.None));

        Assert.Equal(5, h.Manager.GetSnapshot().ActiveWorkerCount);
        Assert.Null(h.Manager.GetSnapshot().PendingTargetWorkerCount);
        Assert.NotNull(observed);
        Assert.Equal(5, observed!.ActiveWorkerCount);
        Assert.Null(observed.PendingTargetWorkerCount);
    }

    [Fact]
    public async Task DeferredResize_WhenHostShutsDownWhilePending_DoesNotRecycle()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.HangfireProcessing = 1;

        await h.Manager.RequestConcurrencyChangeAsync(1, applyWhenIdle: true, AuditActors.User, CancellationToken.None);

        h.CancellationManager.SetupGet(c => c.IsHostShuttingDown).Returns(true);
        h.HangfireProcessing = 0;
        h.RaiseActiveTasksChanged();

        await Task.Delay(150);
        Assert.Empty(h.RecycledWorkerCounts);
    }

    [Fact]
    public async Task DeferredResize_WhenRecycleFailsRepeatedly_BacksOffAndAbortsAfterMaxRetries()
    {
        using var h = new Harness(initialWorkerCount: 2);
        h.Manager.PendingPollInterval = TimeSpan.FromMilliseconds(20);
        h.Manager.MaxDeferredConsecutiveFailures = 3;
        h.Manager.MaxDeferredBackoff = TimeSpan.FromMilliseconds(40);
        h.HangfireProcessing = 1;

        var recycleAttempts = 0;
        h.ServerHandle.Setup(s => s.RecycleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => recycleAttempts++)
            .ThrowsAsync(new InvalidOperationException("transient recycle error"));

        var abortedTcs = new TaskCompletionSource<LlmWorkerConcurrencySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Manager.ConcurrencyChanged += s =>
        {
            if (recycleAttempts >= 3 && !s.PendingTargetWorkerCount.HasValue)
            {
                abortedTcs.TrySetResult(s);
            }
        };

        await h.Manager.RequestConcurrencyChangeAsync(4, applyWhenIdle: true, AuditActors.User, CancellationToken.None);
        h.HangfireProcessing = 0;

        var finalSnapshot = await abortedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(finalSnapshot.PendingTargetWorkerCount);
        Assert.Equal(2, finalSnapshot.ActiveWorkerCount);

        // Wait several more ticks and confirm it stopped retrying instead of spinning forever
        await Task.Delay(150);
        Assert.Equal(3, recycleAttempts);
    }
}
