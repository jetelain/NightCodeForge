namespace NightCodeForge.Core.Resilience;

/// <summary>
/// Mutable state tracked across asynchronous HTTP handler boundaries for an active streaming LLM call.
/// </summary>
public sealed class StreamingCallState
{
    private readonly Lock _sync = new();
    private TaskCompletionSource<bool> _headersReceivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _attemptNumber;
    private bool _responseHeadersReceived;
    private bool _isInRetryBackoff;
    private long _currentAttemptStartTimestamp;
    private bool _hasHandlerAttemptTimeout;

    public StreamingCallState(long initialStartTimestamp)
    {
        _currentAttemptStartTimestamp = initialStartTimestamp;
    }

    /// <summary>
    /// Gets the 1-based attempt number started by <see cref="TransientHttpErrorRetryHandler"/> (0 if no handler ran).
    /// </summary>
    public int AttemptNumber
    {
        get
        {
            lock (_sync)
            {
                return _attemptNumber;
            }
        }
    }

    /// <summary>
    /// Gets whether the current HTTP attempt has received its HTTP response headers.
    /// </summary>
    public bool ResponseHeadersReceived
    {
        get
        {
            lock (_sync)
            {
                return _responseHeadersReceived;
            }
        }
    }

    /// <summary>
    /// Gets whether <see cref="TransientHttpErrorRetryHandler"/> is currently waiting in retry backoff between attempts.
    /// </summary>
    public bool IsInRetryBackoff
    {
        get
        {
            lock (_sync)
            {
                return _isInRetryBackoff;
            }
        }
    }

    /// <summary>
    /// Gets the <see cref="TimeProvider"/> timestamp when the current attempt started.
    /// </summary>
    public long CurrentAttemptStartTimestamp
    {
        get
        {
            lock (_sync)
            {
                return _currentAttemptStartTimestamp;
            }
        }
    }

    /// <summary>
    /// Gets whether <see cref="TransientHttpErrorRetryHandler"/> is enforcing its own per-attempt pre-header timeout.
    /// </summary>
    public bool HasHandlerAttemptTimeout
    {
        get
        {
            lock (_sync)
            {
                return _hasHandlerAttemptTimeout;
            }
        }
    }

    public void RecordHandlerEntered(bool hasHandlerAttemptTimeout)
    {
        lock (_sync)
        {
            _hasHandlerAttemptTimeout = hasHandlerAttemptTimeout;
        }
    }

    public void RecordAttemptStarted(long timestamp, bool hasHandlerAttemptTimeout)
    {
        lock (_sync)
        {
            _attemptNumber++;
            _currentAttemptStartTimestamp = timestamp;
            _responseHeadersReceived = false;
            _isInRetryBackoff = false;
            _hasHandlerAttemptTimeout = hasHandlerAttemptTimeout;
            if (_headersReceivedTcs.Task.IsCompleted)
            {
                _headersReceivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    public void RecordHeadersReceived()
    {
        TaskCompletionSource<bool> tcs;
        lock (_sync)
        {
            _responseHeadersReceived = true;
            _isInRetryBackoff = false;
            tcs = _headersReceivedTcs;
        }

        tcs.TrySetResult(true);
    }

    public void RecordRetryBackoffStarted()
    {
        lock (_sync)
        {
            _isInRetryBackoff = true;
            _responseHeadersReceived = false;
        }
    }

    /// <summary>
    /// Waits asynchronously until <see cref="RecordHeadersReceived"/> is signaled or <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    public Task WaitForHeadersAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_sync)
        {
            if (_responseHeadersReceived)
            {
                return Task.CompletedTask;
            }

            waitTask = _headersReceivedTcs.Task;
        }

        return waitTask.WaitAsync(cancellationToken);
    }
}

/// <summary>
/// Ambient execution context scope tracking HTTP attempt and response-header lifecycle state
/// (<see cref="StreamingCallState"/>) across asynchronous HTTP handler boundaries during streaming LLM invocations.
/// </summary>
public static class StreamingCancellationScope
{
    private static readonly AsyncLocal<StreamingCallState?> s_currentState = new();

    /// <summary>
    /// Gets the current ambient streaming call state, or <c>null</c> if no scope is active.
    /// </summary>
    public static StreamingCallState? CurrentState => s_currentState.Value;

    /// <summary>
    /// Enters a new ambient streaming call state scope and outputs the created <see cref="StreamingCallState"/>.
    /// Restores the previous scope when the returned disposable is disposed.
    /// </summary>
    public static IDisposable Enter(out StreamingCallState state) =>
        Enter(initialStartTimestamp: 0, out state);

    /// <summary>
    /// Enters a new ambient streaming call state scope with an initial start timestamp and outputs the created <see cref="StreamingCallState"/>.
    /// Restores the previous scope when the returned disposable is disposed.
    /// </summary>
    public static IDisposable Enter(long initialStartTimestamp, out StreamingCallState state)
    {
        var previous = s_currentState.Value;
        state = new StreamingCallState(initialStartTimestamp);
        s_currentState.Value = state;
        return new ScopeDisposable(previous);
    }

    private sealed class ScopeDisposable(StreamingCallState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                s_currentState.Value = previous;
                _disposed = true;
            }
        }
    }
}
