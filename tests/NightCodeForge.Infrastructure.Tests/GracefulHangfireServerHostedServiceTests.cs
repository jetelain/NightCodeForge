using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.BackgroundJobs;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

[Collection("Hangfire")]
public class GracefulHangfireServerHostedServiceTests
{
    private sealed class MutableOwnershipStore : IInstanceOwnershipStore
    {
        private InstanceOwnershipRecord _current;

        public MutableOwnershipStore(InstanceOwnershipState initialState = InstanceOwnershipState.Active)
        {
            _current = new InstanceOwnershipRecord { State = initialState };
        }

        public string FilePath => string.Empty;

        public InstanceOwnershipRecord GetCurrent() => _current;

        public void Save(InstanceOwnershipRecord record)
        {
            _current = record;
            OwnershipChanged?.Invoke(record);
        }

        public InstanceOwnershipRecord TransitionToTransferring(Guid bundleId, string? targetPeerLabel, string? sourceMachineName)
        {
            var next = new InstanceOwnershipRecord
            {
                State = InstanceOwnershipState.Transferring,
                BundleId = bundleId,
                TargetPeerLabel = targetPeerLabel,
                SourceMachineName = sourceMachineName
            };
            Save(next);
            return next;
        }

        public InstanceOwnershipRecord TransitionToStandby(Guid bundleId, DateTimeOffset handedOffAtUtc, string? targetPeerLabel, string? sourceMachineName)
        {
            var next = new InstanceOwnershipRecord
            {
                State = InstanceOwnershipState.Standby,
                BundleId = bundleId,
                HandedOffAtUtc = handedOffAtUtc,
                TargetPeerLabel = targetPeerLabel,
                SourceMachineName = sourceMachineName
            };
            Save(next);
            return next;
        }

        public InstanceOwnershipRecord ReclaimOwnership()
        {
            var next = InstanceOwnershipRecord.CreateActive();
            Save(next);
            return next;
        }

        public void SetStateWithoutEvent(InstanceOwnershipState state)
        {
            _current = new InstanceOwnershipRecord { State = state };
        }

        public event Action<InstanceOwnershipRecord>? OwnershipChanged;
    }

    private readonly Mock<IHostedService> _innerMock = new();
    private readonly Mock<ITaskCancellationManager> _cancellationManagerMock = new();
    private readonly NullLogger<GracefulHangfireServerHostedService> _logger = NullLogger<GracefulHangfireServerHostedService>.Instance;

    [Fact]
    public async Task StartAsync_WhenActive_DelegatesToInner()
    {
        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        using var cts = new CancellationTokenSource();

        await wrapper.StartAsync(cts.Token);

        _innerMock.Verify(s => s.StartAsync(cts.Token), Times.Once);
    }

    [Fact]
    public async Task StartAsync_WhenStandby_SkipsFactoryAndInnerStart()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Standby);
        int factoryCalls = 0;
        var wrapper = new GracefulHangfireServerHostedService(
            () =>
            {
                factoryCalls++;
                return _innerMock.Object;
            },
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);

        Assert.Equal(0, factoryCalls);
        _innerMock.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StopAsync_DelegatesToInner_AndNotifiesShutdown()
    {
        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        using var cts = new CancellationTokenSource();

        await wrapper.StartAsync(cts.Token);
        await wrapper.StopAsync(cts.Token);

        _cancellationManagerMock.Verify(c => c.NotifyHostShuttingDown(), Times.Once);
        _innerMock.Verify(s => s.StopAsync(cts.Token), Times.Once);
    }

    [Fact]
    public async Task StopAsync_WhenInnerThrowsOperationCanceledException_DoesNotRethrow()
    {
        _innerMock
            .Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("The operation was canceled."));

        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        using var cts = new CancellationTokenSource();

        await wrapper.StartAsync(cts.Token);
        var exception = await Record.ExceptionAsync(() => wrapper.StopAsync(cts.Token));

        Assert.Null(exception);
    }

    [Fact]
    public async Task StopAsync_WhenInnerThrowsAggregateExceptionOfOperationCanceledException_DoesNotRethrow()
    {
        _innerMock
            .Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AggregateException(
                new OperationCanceledException("The operation was canceled."),
                new OperationCanceledException("The operation was canceled.")));

        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        using var cts = new CancellationTokenSource();

        await wrapper.StartAsync(cts.Token);
        var exception = await Record.ExceptionAsync(() => wrapper.StopAsync(cts.Token));

        Assert.Null(exception);
    }

    [Fact]
    public async Task StopAsync_WhenInnerThrowsNonCancellationException_Rethrows()
    {
        _innerMock
            .Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Unexpected failure"));

        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        using var cts = new CancellationTokenSource();

        await wrapper.StartAsync(cts.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.StopAsync(cts.Token));
    }

    [Fact]
    public async Task Dispose_WhenInnerIsDisposable_DisposesInner()
    {
        var disposableInnerMock = new Mock<IHostedService>();
        var disposableInterface = disposableInnerMock.As<IDisposable>();

        var wrapper = new GracefulHangfireServerHostedService(
            () => disposableInnerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);
        await wrapper.StartAsync(CancellationToken.None);
        wrapper.Dispose();

        disposableInterface.Verify(d => d.Dispose(), Times.Once);
    }

    [Fact]
    public async Task OwnershipTransition_ActiveToStandby_StopsAndDisposesInnerWithoutHostShutdownNotification()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Active);
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);
        var innerMock = new Mock<IHostedService>();
        var disposable = innerMock.As<IDisposable>();

        using var wrapper = new GracefulHangfireServerHostedService(
            () => innerMock.Object,
            cancellationManager,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        innerMock.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Once);

        var standbyRecord = new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby };
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
        await wrapper.HandleOwnershipChangedAsync(standbyRecord);

        Assert.False(cancellationManager.IsHostShuttingDown);
        innerMock.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        disposable.Verify(d => d.Dispose(), Times.Once);
    }

    [Fact]
    public async Task OwnershipTransition_StandbyToActive_CreatesAndStartsFreshInnerServer()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Standby);
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);
        var createdInstances = new List<(Mock<IHostedService> Mock, Mock<IDisposable> Disposable)>();

        using var wrapper = new GracefulHangfireServerHostedService(
            () =>
            {
                var mock = new Mock<IHostedService>();
                var disp = mock.As<IDisposable>();
                createdInstances.Add((mock, disp));
                return mock.Object;
            },
            cancellationManager,
            ownershipStore,
            _logger);

        // Boot in Standby -> no inner created
        await wrapper.StartAsync(CancellationToken.None);
        Assert.Empty(createdInstances);

        // Transition Standby -> Active -> fresh inner created & started
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());
        Assert.Single(createdInstances);
        createdInstances[0].Mock.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(cancellationManager.IsHostShuttingDown);

        // Transition Active -> Standby -> stops & disposes first instance without host shutdown
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
        await wrapper.HandleOwnershipChangedAsync(new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby });
        createdInstances[0].Mock.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        createdInstances[0].Disposable.Verify(d => d.Dispose(), Times.Once);
        Assert.False(cancellationManager.IsHostShuttingDown);

        // Transition Standby -> Active again -> second fresh inner created & started
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());
        Assert.Equal(2, createdInstances.Count);
        createdInstances[1].Mock.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OwnershipTransition_AfterHostStopAsync_DoesNotStartNewInnerServer()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Standby);
        int factoryCalls = 0;
        using var wrapper = new GracefulHangfireServerHostedService(
            () =>
            {
                factoryCalls++;
                return _innerMock.Object;
            },
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.StopAsync(CancellationToken.None);

        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());

        Assert.Equal(0, factoryCalls);
        _cancellationManagerMock.Verify(c => c.NotifyHostShuttingDown(), Times.Once);
    }

    [Fact]
    public async Task OwnershipTransition_OutOfOrderEventDelivery_ReconcilesToCurrentStoreState()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Active);
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);
        var createdInstances = new List<(Mock<IHostedService> Mock, Mock<IDisposable> Disposable)>();

        using var wrapper = new GracefulHangfireServerHostedService(
            () =>
            {
                var mock = new Mock<IHostedService>();
                var disp = mock.As<IDisposable>();
                createdInstances.Add((mock, disp));
                return mock.Object;
            },
            cancellationManager,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        Assert.Single(createdInstances);

        // Stale Standby event arrives while store is already Active -> must keep running inner #1
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby });
        createdInstances[0].Mock.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
        createdInstances[0].Disposable.Verify(d => d.Dispose(), Times.Never);
        Assert.Single(createdInstances);

        // Stale Active event arrives while store is Standby -> must stop & dispose inner #1 and not create inner #2
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());
        createdInstances[0].Mock.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        createdInstances[0].Disposable.Verify(d => d.Dispose(), Times.Once);
        Assert.Single(createdInstances);
    }

    [Fact]
    public async Task StopAsync_CalledTwiceAndFollowedByDispose_StopsAndDisposesInnerOnlyOnce()
    {
        var innerMock = new Mock<IHostedService>();
        var disposable = innerMock.As<IDisposable>();

        var wrapper = new GracefulHangfireServerHostedService(
            () => innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.StopAsync(CancellationToken.None);
        await wrapper.StopAsync(CancellationToken.None);
        wrapper.Dispose();
        wrapper.Dispose();

        innerMock.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        disposable.Verify(d => d.Dispose(), Times.Once);
    }

    [Fact]
    public async Task HandleOwnershipChangedAsync_AfterDispose_DoesNotThrowObjectDisposedException()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Active);
        var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        wrapper.Dispose();

        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
        var ex = await Record.ExceptionAsync(() =>
            wrapper.HandleOwnershipChangedAsync(new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby }));
        Assert.Null(ex);
    }

    [Fact]
    public async Task AddNightCodeForgeHangfireServers_RealServers_SurviveStandbyActiveStandbyActiveTransitions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-hf-real-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "hangfire_real.db");
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Standby);
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<ITaskCancellationManager>(cancellationManager);
        services.AddSingleton<IInstanceOwnershipStore>(ownershipStore);
        services.AddNightCodeForgeHangfire($"Data Source={dbPath};");
        services.AddNightCodeForgeHangfireServers();

        try
        {
            await using (var sp = services.BuildServiceProvider())
            {
                var hostedServices = sp.GetServices<IHostedService>().OfType<GracefulHangfireServerHostedService>().ToList();
                Assert.Equal(2, hostedServices.Count);

                // 1. Start in Standby -> skips real Hangfire server startup
                foreach (var hs in hostedServices)
                {
                    await hs.StartAsync(CancellationToken.None);
                }
                Assert.False(cancellationManager.IsHostShuttingDown);

                // 2. Standby -> Active -> real Hangfire servers start cleanly
                ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
                foreach (var hs in hostedServices)
                {
                    await hs.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());
                }
                Assert.False(cancellationManager.IsHostShuttingDown);

                // 3. Active -> Standby -> real Hangfire servers stop & dispose without NotifyHostShuttingDown
                ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
                var standbyRecord = new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby };
                foreach (var hs in hostedServices)
                {
                    await hs.HandleOwnershipChangedAsync(standbyRecord);
                }
                Assert.False(cancellationManager.IsHostShuttingDown);

                // 4. Standby -> Active again -> fresh real Hangfire servers recreate & start cleanly
                ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
                foreach (var hs in hostedServices)
                {
                    await hs.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());
                }
                Assert.False(cancellationManager.IsHostShuttingDown);

                // 5. Host StopAsync -> stops cleanly and notifies shutdown
                foreach (var hs in hostedServices)
                {
                    await hs.StopAsync(CancellationToken.None);
                }
                Assert.True(cancellationManager.IsHostShuttingDown);
            }
        }
        finally
        {
            Hangfire.Logging.LogProvider.SetCurrentLogProvider(null);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AddNightCodeForgeHangfireServers_WrapsHangfireHostedServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<ITaskCancellationManager, TaskCancellationManager>();
        services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        services.AddNightCodeForgeHangfire("Data Source=:memory:;");
        services.AddNightCodeForgeHangfireServers();

        using var sp = services.BuildServiceProvider();
        try
        {
            var hostedServices = sp.GetServices<IHostedService>().ToList();

            Assert.Equal(2, hostedServices.Count);
            Assert.All(hostedServices, s => Assert.IsType<GracefulHangfireServerHostedService>(s));
        }
        finally
        {
            Hangfire.Logging.LogProvider.SetCurrentLogProvider(null);
        }
    }

    [Fact]
    public async Task RecycleAsync_StopsAndDisposesOldBeforeStartingNew_WithoutSignalingHostShutdown()
    {
        var events = new List<string>();
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);

        IHostedService CreateTrackedServer(string label)
        {
            var mock = new Mock<IHostedService>();
            mock.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"start:{label}"))
                .Returns(Task.CompletedTask);
            mock.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"stop:{label}"))
                .Returns(Task.CompletedTask);
            mock.As<IDisposable>().Setup(d => d.Dispose())
                .Callback(() => events.Add($"dispose:{label}"));
            return mock.Object;
        }

        using var wrapper = new GracefulHangfireServerHostedService(
            () => CreateTrackedServer("v1"),
            cancellationManager,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.RecycleAsync(() => CreateTrackedServer("v2"), CancellationToken.None);

        Assert.Equal(["start:v1", "stop:v1", "dispose:v1", "start:v2"], events);
        Assert.False(cancellationManager.IsHostShuttingDown);
    }

    [Fact]
    public async Task RecycleAsync_UpdatesFactoryForSubsequentStandbyToActiveRestart()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Active);
        var events = new List<string>();

        IHostedService CreateTrackedServer(string label)
        {
            var mock = new Mock<IHostedService>();
            mock.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"start:{label}"))
                .Returns(Task.CompletedTask);
            mock.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"stop:{label}"))
                .Returns(Task.CompletedTask);
            return mock.Object;
        }

        using var wrapper = new GracefulHangfireServerHostedService(
            () => CreateTrackedServer("initial"),
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.RecycleAsync(() => CreateTrackedServer("resized"), CancellationToken.None);

        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Standby);
        await wrapper.HandleOwnershipChangedAsync(new InstanceOwnershipRecord { State = InstanceOwnershipState.Standby });

        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());

        Assert.Equal(["start:initial", "stop:initial", "start:resized", "stop:resized", "start:resized"], events);
    }

    [Fact]
    public async Task RecycleAsync_WhenStandby_ThrowsInstanceStandbyAndDoesNotStartReplacement()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Standby);
        var factoryCalls = 0;

        using var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await Assert.ThrowsAsync<NightCodeForge.Core.Exceptions.InstanceStandbyException>(
            () => wrapper.RecycleAsync(() =>
            {
                factoryCalls++;
                return _innerMock.Object;
            }, CancellationToken.None));

        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task RecycleAsync_AfterHostStop_ThrowsInvalidOperationException()
    {
        using var wrapper = new GracefulHangfireServerHostedService(
            () => _innerMock.Object,
            _cancellationManagerMock.Object,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.StopAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => wrapper.RecycleAsync(() => _innerMock.Object, CancellationToken.None));
    }

    [Fact]
    public async Task RecycleAsync_CallerCancellationDuringStop_DoesNotPreventStartingReplacement()
    {
        var events = new List<string>();
        var callerCts = new CancellationTokenSource();
        var cancellationManager = new TaskCancellationManager(NullLogger<TaskCancellationManager>.Instance);

        var oldServer = new Mock<IHostedService>();
        oldServer.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("start:old"))
            .Returns(Task.CompletedTask);
        oldServer.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct =>
            {
                events.Add("stop:old");
                // Simulate HTTP client disconnecting mid-stop while host is still healthy
                callerCts.Cancel();
                Assert.False(ct.IsCancellationRequested);
            })
            .Returns(Task.CompletedTask);
        oldServer.As<IDisposable>().Setup(d => d.Dispose())
            .Callback(() => events.Add("dispose:old"));

        var newServer = new Mock<IHostedService>();
        newServer.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct =>
            {
                Assert.False(ct.IsCancellationRequested);
                events.Add("start:new");
            })
            .Returns(Task.CompletedTask);

        using var wrapper = new GracefulHangfireServerHostedService(
            () => oldServer.Object,
            cancellationManager,
            StaticActiveInstanceOwnershipStore.Instance,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);
        await wrapper.RecycleAsync(() => newServer.Object, callerCts.Token);

        Assert.Equal(["start:old", "stop:old", "dispose:old", "start:new"], events);
        Assert.False(cancellationManager.IsHostShuttingDown);
    }

    [Fact]
    public async Task RecycleAsync_WhenReplacementStartFails_PreservesPreviousFactoryForStandbyRecovery()
    {
        var ownershipStore = new MutableOwnershipStore(InstanceOwnershipState.Active);
        var events = new List<string>();

        IHostedService CreateWorkingServer(string label)
        {
            var mock = new Mock<IHostedService>();
            mock.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"start:{label}"))
                .Returns(Task.CompletedTask);
            mock.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
                .Callback(() => events.Add($"stop:{label}"))
                .Returns(Task.CompletedTask);
            return mock.Object;
        }

        var shouldFail = true;
        using var wrapper = new GracefulHangfireServerHostedService(
            () => CreateWorkingServer("good"),
            _cancellationManagerMock.Object,
            ownershipStore,
            _logger);

        await wrapper.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.RecycleAsync(() =>
        {
            var bad = new Mock<IHostedService>();
            bad.Setup(s => s.StartAsync(It.IsAny<CancellationToken>()))
                .Returns(() => shouldFail ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask);
            return bad.Object;
        }, CancellationToken.None));

        // Standby -> Active recovery must still use the previous working factory ("good")
        ownershipStore.SetStateWithoutEvent(InstanceOwnershipState.Active);
        await wrapper.HandleOwnershipChangedAsync(InstanceOwnershipRecord.CreateActive());

        Assert.Equal(["start:good", "stop:good", "start:good"], events);
    }

    [Fact]
    public async Task AddNightCodeForgeHangfireServers_UtilityWorkerIsNotRecycledWhenScalingInferenceConcurrency()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<ITaskCancellationManager, TaskCancellationManager>();
        services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        services.AddNightCodeForgeHangfire("Data Source=:memory:;");
        services.AddNightCodeForgeHangfireServers(inferenceWorkerCount: 1);

        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-hf-util-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var sp = services.BuildServiceProvider();
            var hostedServices = sp.GetServices<IHostedService>().OfType<GracefulHangfireServerHostedService>().ToList();
            Assert.Equal(2, hostedServices.Count);

            var handle = sp.GetRequiredService<ILlmInferenceHangfireServerHandle>();
            var holder = (LlmInferenceHangfireServerHolder)handle;

            // Replace both inner factories isn't needed — verify holder strictly captured index 0 (NCF-LLM-Inference-Worker)
            // and never index 1 (NCF-Utility-Worker) by checking recycle only runs on hostedServices[0] while hostedServices[1] stays idle/unstopped.
            var utilField = typeof(GracefulHangfireServerHostedService)
                .GetField("_innerFactory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var utilFactoryBefore = utilField.GetValue(hostedServices[1]);
            var llmFactoryBefore = utilField.GetValue(hostedServices[0]);

            await handle.RecycleAsync(3, CancellationToken.None);

            Assert.Same(utilFactoryBefore, utilField.GetValue(hostedServices[1]));
            Assert.NotSame(llmFactoryBefore, utilField.GetValue(hostedServices[0]));
        }
        finally
        {
            Hangfire.Logging.LogProvider.SetCurrentLogProvider(null);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
