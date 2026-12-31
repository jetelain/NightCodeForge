using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Hosted service wrapper around Hangfire's BackgroundJobServerHostedService.
/// Suppresses Hangfire processing server instantiation in Handoff Standby mode,
/// handles runtime Active/Standby ownership transitions without signalling irreversible host shutdown,
/// and catches OperationCanceledException during host shutdown.
/// </summary>
public sealed class GracefulHangfireServerHostedService : IHostedService, IDisposable
{
    private Func<IHostedService> _innerFactory;
    private readonly ITaskCancellationManager _cancellationManager;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<GracefulHangfireServerHostedService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IHostedService? _activeInner;
    private CancellationTokenSource? _lifecycleCts;
    private bool _started;
    private int _subscribed;
    private int _stopping;
    private int _disposed;

    public GracefulHangfireServerHostedService(
        Func<IHostedService> innerFactory,
        ITaskCancellationManager cancellationManager,
        IInstanceOwnershipStore ownershipStore,
        ILogger<GracefulHangfireServerHostedService> logger)
    {
        _innerFactory = innerFactory ?? throw new ArgumentNullException(nameof(innerFactory));
        _cancellationManager = cancellationManager ?? throw new ArgumentNullException(nameof(cancellationManager));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Stops and disposes the active inner Hangfire server strictly before instantiating and starting a replacement
    /// server from <paramref name="newInnerFactory"/>. Does not signal host shutdown.
    /// Once stopping the existing server begins, the stop/start sequence is bound to the host lifecycle token
    /// rather than the caller's transient <paramref name="cancellationToken"/> so a client disconnect cannot leave
    /// zero active workers.
    /// </summary>
    public async Task RecycleAsync(Func<IHostedService> newInnerFactory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newInnerFactory);
        cancellationToken.ThrowIfCancellationRequested();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _stopping) != 0)
            {
                throw new InvalidOperationException("Cannot recycle Hangfire processing server while the host is stopping.");
            }

            if (_ownershipStore.IsStandby)
            {
                var current = _ownershipStore.GetCurrent();
                throw new Core.Exceptions.InstanceStandbyException(current.TargetPeerLabel, current.HandedOffAtUtc);
            }

            var lifecycleToken = Volatile.Read(ref _lifecycleCts)?.Token ?? CancellationToken.None;
            var existing = Interlocked.Exchange(ref _activeInner, null);
            if (existing != null)
            {
                _logger.LogInformation("Recycling Hangfire processing server: stopping and disposing previous instance before starting replacement.");
                try
                {
                    await StopInnerSafelyAsync(existing, lifecycleToken).ConfigureAwait(false);
                }
                finally
                {
                    if (existing is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            }

            // Re-check ownership after awaiting stop in case the host entered Standby or began shutting down concurrently.
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopping) != 0)
            {
                throw new InvalidOperationException("Hangfire server recycle aborted because the host began shutting down.");
            }

            if (_ownershipStore.IsStandby)
            {
                var current = _ownershipStore.GetCurrent();
                throw new Core.Exceptions.InstanceStandbyException(current.TargetPeerLabel, current.HandedOffAtUtc);
            }

            if (_started)
            {
                await StartFreshInnerServerAsync(newInnerFactory, lifecycleToken).ConfigureAwait(false);
            }

            // Preserve the previous factory if starting the replacement fails so Standby <-> Active recovery stays valid.
            _innerFactory = newInnerFactory;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException ex)
                {
                    _logger.LogDebug(ex, "Hangfire server gate was disposed before release.");
                }
            }
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopping) != 0)
            {
                return;
            }

            _started = true;
            _lifecycleCts ??= new CancellationTokenSource();

            if (Interlocked.Exchange(ref _subscribed, 1) == 0)
            {
                _ownershipStore.OwnershipChanged += OnOwnershipChanged;
            }

            if (_ownershipStore.IsStandby)
            {
                _logger.LogInformation("Instance ownership is Standby; skipping Hangfire processing server startup.");
                return;
            }

            if (Volatile.Read(ref _activeInner) == null)
            {
                await StartFreshInnerServerAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cancellationManager.NotifyHostShuttingDown();
        Volatile.Write(ref _stopping, 1);

        if (Interlocked.Exchange(ref _subscribed, 0) == 1)
        {
            _ownershipStore.OwnershipChanged -= OnOwnershipChanged;
        }

        var cts = Volatile.Read(ref _lifecycleCts);
        if (cts != null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Hangfire server lifecycle token was already disposed before host stop.");
            }
        }

        var acquired = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            var inner = Interlocked.Exchange(ref _activeInner, null);
            if (inner != null)
            {
                try
                {
                    await StopInnerSafelyAsync(inner, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (inner is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!acquired || cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Hangfire server stop was canceled or timed out during host shutdown.");
        }
        finally
        {
            if (acquired && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException ex)
                {
                    _logger.LogDebug(ex, "Hangfire server gate was disposed before release.");
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _stopping, 1);
        if (Interlocked.Exchange(ref _subscribed, 0) == 1)
        {
            _ownershipStore.OwnershipChanged -= OnOwnershipChanged;
        }

        var cts = Interlocked.Exchange(ref _lifecycleCts, null);
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Hangfire server lifecycle token was already disposed during Dispose.");
            }

            cts.Dispose();
        }

        var inner = Interlocked.Exchange(ref _activeInner, null);
        if (inner is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _gate.Dispose();
    }

    private void OnOwnershipChanged(InstanceOwnershipRecord record)
    {
        _ = HandleOwnershipChangedAsync(record);
    }

    internal async Task HandleOwnershipChangedAsync(InstanceOwnershipRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var acquired = false;
        InstanceOwnershipState currentState = record.State;
        try
        {
            var lifecycleToken = Volatile.Read(ref _lifecycleCts)?.Token ?? CancellationToken.None;
            await _gate.WaitAsync(lifecycleToken).ConfigureAwait(false);
            acquired = true;

            if (Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _disposed) != 0 || !_started)
            {
                return;
            }

            // Reconcile against the store's authoritative state rather than the event payload so
            // out-of-order async callbacks during rapid Standby <-> Active transitions converge cleanly.
            currentState = _ownershipStore.GetCurrent().State;

            if (currentState == InstanceOwnershipState.Standby)
            {
                var inner = Interlocked.Exchange(ref _activeInner, null);
                if (inner != null)
                {
                    _logger.LogInformation("Instance entered Standby; stopping and disposing active Hangfire processing server without signaling host shutdown.");
                    try
                    {
                        await StopInnerSafelyAsync(inner, lifecycleToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (inner is IDisposable disposable)
                        {
                            disposable.Dispose();
                        }
                    }
                }

                return;
            }

            if (currentState == InstanceOwnershipState.Active && Volatile.Read(ref _activeInner) == null)
            {
                _logger.LogInformation("Instance returned to Active ownership; creating and starting Hangfire processing server.");
                await StartFreshInnerServerAsync(lifecycleToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Hangfire server ownership transition cancelled (host stopping).");
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Hangfire server ownership transition skipped after disposal.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Hangfire server transition failed on ownership change to {State}.", currentState);
        }
        finally
        {
            if (acquired && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException ex)
                {
                    _logger.LogDebug(ex, "Hangfire server gate was disposed before release.");
                }
            }
        }
    }

    private Task StartFreshInnerServerAsync(CancellationToken cancellationToken) =>
        StartFreshInnerServerAsync(_innerFactory, cancellationToken);

    private async Task StartFreshInnerServerAsync(Func<IHostedService> factory, CancellationToken cancellationToken)
    {
        var inner = factory()
            ?? throw new InvalidOperationException("Hangfire server factory returned null.");
        try
        {
            await inner.StartAsync(cancellationToken).ConfigureAwait(false);
            var previous = Interlocked.CompareExchange(ref _activeInner, inner, null);
            if (previous != null || Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                if (Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _disposed) != 0)
                {
                    Interlocked.CompareExchange(ref _activeInner, null, inner);
                }

                await StopInnerSafelyAsync(inner, CancellationToken.None).ConfigureAwait(false);
                if (inner is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
        catch
        {
            if (inner is IDisposable disposable)
            {
                disposable.Dispose();
            }

            throw;
        }
    }

    private async Task StopInnerSafelyAsync(IHostedService inner, CancellationToken cancellationToken)
    {
        try
        {
            await inner.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Hangfire server stop was canceled or timed out.");
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
        {
            _logger.LogInformation("Hangfire server stop was canceled or timed out.");
        }
    }
}
