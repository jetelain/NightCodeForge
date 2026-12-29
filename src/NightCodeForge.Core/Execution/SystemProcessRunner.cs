using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Execution;

/// <summary>
/// System process runner executing native host executables with stream capture, ArgumentList support,
/// real-time streaming, null character sanitization, and timeouts.
/// </summary>
public class SystemProcessRunner : IProcessRunner
{
    public const string ProcessLaunchFailureMarkerPrefix = "[NCF_PROCESS_START_ERROR:";
    private const int TimeoutStreamDrainSeconds = 2;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly ILogger _logger;

    public SystemProcessRunner()
        : this(NullLogger<SystemProcessRunner>.Instance)
    {
    }

    public SystemProcessRunner(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }


    public ProcessExecutionResult Run(ProcessStartSpec spec)
    {
        var psi = CreateStartInfo(spec);

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            if (!string.IsNullOrEmpty(spec.StandardInput))
            {
                process.StandardInput.Write(spec.StandardInput);
                process.StandardInput.Flush();
            }
            process.StandardInput.Close();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var timeoutMs = Math.Max(1, spec.TimeoutSeconds) * 1000;
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to kill timed out process '{FileName}'", spec.FileName);
                }

                TryWaitForStreams(stdoutTask, stderrTask, TimeSpan.FromSeconds(TimeoutStreamDrainSeconds));
                var partialStdout = stdoutTask.IsCompletedSuccessfully ? Sanitize(stdoutTask.Result) : string.Empty;
                var partialStderr = stderrTask.IsCompletedSuccessfully ? Sanitize(stderrTask.Result) : string.Empty;
                var timeoutMessage = $"Process timed out after {spec.TimeoutSeconds}s.";
                var combinedStderr = string.IsNullOrWhiteSpace(partialStderr)
                    ? timeoutMessage
                    : $"{timeoutMessage}\n{partialStderr.Trim()}";

                return new ProcessExecutionResult(WorkflowDefaults.ProcessTimeoutExitCode, partialStdout, combinedStderr);
            }

            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));

            var stdout = Sanitize(stdoutTask.Result);
            var stderr = Sanitize(stderrTask.Result);

            return new ProcessExecutionResult(process.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to execute process '{FileName}'", spec.FileName);
            return new ProcessExecutionResult(-1, string.Empty, FormatExecutionFailureMessage(ex));
        }
    }


    public async Task<ProcessExecutionResult> RunAsync(
        ProcessStartSpec spec,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psi = CreateStartInfo(spec);

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            if (!string.IsNullOrEmpty(spec.StandardInput))
            {
                await process.StandardInput.WriteAsync(spec.StandardInput).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            process.StandardInput.Close();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, spec.TimeoutSeconds)));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var stdoutBuffer = new StringBuilder();
            var stderrBuffer = new StringBuilder();
            var stdoutLock = new object();
            var stderrLock = new object();

            var stdoutTask = ReadStreamIntoBufferAsync(process.StandardOutput, stdoutBuffer, stdoutLock, spec.OnStandardOutput, linkedCts.Token);
            var stderrTask = ReadStreamIntoBufferAsync(process.StandardError, stderrBuffer, stderrLock, spec.OnStandardError, linkedCts.Token);

            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process, spec.FileName, "timed-out process");
                await DrainTasksSafelyAsync(TimeSpan.FromSeconds(TimeoutStreamDrainSeconds), stdoutTask, stderrTask).ConfigureAwait(false);

                var partialStdout = Sanitize(SnapshotBuffer(stdoutBuffer, stdoutLock));
                var partialStderr = Sanitize(SnapshotBuffer(stderrBuffer, stderrLock));
                var timeoutMessage = $"Process timed out after {spec.TimeoutSeconds}s.";
                var combinedStderr = string.IsNullOrWhiteSpace(partialStderr)
                    ? timeoutMessage
                    : $"{timeoutMessage}\n{partialStderr.Trim()}";

                return new ProcessExecutionResult(
                    WorkflowDefaults.ProcessTimeoutExitCode,
                    partialStdout,
                    combinedStderr);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process, spec.FileName, "cancelled process");
                await DrainTasksSafelyAsync(TimeSpan.FromSeconds(TimeoutStreamDrainSeconds), stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }

            await DrainTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            var stdout = Sanitize(SnapshotBuffer(stdoutBuffer, stdoutLock));
            var stderr = Sanitize(SnapshotBuffer(stderrBuffer, stderrLock));

            return new ProcessExecutionResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to execute async process '{FileName}'", spec.FileName);
            return new ProcessExecutionResult(-1, string.Empty, FormatExecutionFailureMessage(ex));
        }
    }

    public async Task<ProcessRawExecutionResult> RunRawAsync(
        ProcessStartSpec spec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var psi = CreateStartInfo(spec);

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            if (!string.IsNullOrEmpty(spec.StandardInput))
            {
                await process.StandardInput.WriteAsync(spec.StandardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            process.StandardInput.Close();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, spec.TimeoutSeconds)));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            using var stdoutMs = new MemoryStream();
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutMs, linkedCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process, spec.FileName, "timed-out raw process");
                await DrainTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);

                return new ProcessRawExecutionResult(
                    WorkflowDefaults.ProcessTimeoutExitCode,
                    [],
                    $"Process timed out after {spec.TimeoutSeconds}s.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process, spec.FileName, "cancelled raw process");
                await DrainTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }

            await DrainTasksSafelyAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            var stderr = Sanitize(stderrTask.IsCompletedSuccessfully ? await stderrTask : string.Empty);

            return new ProcessRawExecutionResult(process.ExitCode, stdoutMs.ToArray(), stderr);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to execute raw async process '{FileName}'", spec.FileName);
            return new ProcessRawExecutionResult(-1, [], FormatExecutionFailureMessage(ex));
        }
    }

    internal static string FormatExecutionFailureMessage(Exception ex) => ex switch
    {
        Win32Exception win32Ex => $"{ProcessLaunchFailureMarkerPrefix}Win32:{win32Ex.NativeErrorCode}] {win32Ex.Message}",
        FileNotFoundException fnfEx => $"{ProcessLaunchFailureMarkerPrefix}FileNotFound] {fnfEx.Message}",
        _ => ex.Message
    };

    private void TryWaitForStreams(Task stdoutTask, Task stderrTask, TimeSpan timeout)
    {
        try
        {
            Task.WaitAll([stdoutTask, stderrTask], timeout);
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(
            inner => inner is OperationCanceledException or IOException or ObjectDisposedException))
        {
            // Expected when a killed process closes its pipes mid-read.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unexpected error while draining timed out process streams.");
        }
    }

    private void TryKillProcessTree(Process process, string fileName, string reason)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to kill {Reason} '{FileName}'", reason, fileName);
        }
    }

    private static async Task DrainTasksSafelyAsync(TimeSpan timeout, params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A killed process may have left a grandchild holding a pipe handle open; do not hang caller.
        }
        catch (OperationCanceledException)
        {
            // Expected when process times out or is cancelled; stream copies are aborted cleanly.
        }
        catch (IOException)
        {
            // Expected when a killed process closes its pipes mid-read.
        }
        catch (ObjectDisposedException)
        {
            // Expected if process stream handles are disposed during teardown.
        }
    }

    private static async Task DrainTasksSafelyAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when process times out or is cancelled; stream copies are aborted cleanly.
        }
        catch (IOException)
        {
            // Expected when a killed process closes its pipes mid-read.
        }
        catch (ObjectDisposedException)
        {
            // Expected if process stream handles are disposed during teardown.
        }
    }


    public async IAsyncEnumerable<ProcessStreamChunk> RunStreamingAsync(
        ProcessStartSpec spec,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IProcessStreamSession? session = null;
        ProcessStreamChunk? errorChunk = null;
        try
        {
            session = StartSession(spec);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start streaming process '{FileName}'", spec.FileName);
            errorChunk = new ProcessStreamChunk(ProcessStreamKind.StandardError, FormatExecutionFailureMessage(ex), -1);
        }

        if (session == null || errorChunk != null)
        {
            if (errorChunk != null)
            {
                yield return errorChunk;
                yield return new ProcessStreamChunk(ProcessStreamKind.Exit, string.Empty, -1);
            }
            yield break;
        }

        await using (session.ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(spec.StandardInput))
            {
                try
                {
                    await session.StandardInput.WriteAsync(spec.StandardInput).ConfigureAwait(false);
                    await session.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                    session.StandardInput.Close();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to write StandardInput to process '{FileName}'", spec.FileName);
                }
            }

            await foreach (var chunk in session.ReadAllAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    public IProcessStreamSession StartSession(ProcessStartSpec spec)
    {
        var psi = CreateStartInfo(spec);
        var process = new Process { StartInfo = psi };
        process.Start();
        return new SystemProcessStreamSession(process, spec.TimeoutSeconds, _logger);
    }

    private static ProcessStartInfo CreateStartInfo(ProcessStartSpec spec)
    {
        var workDir = !string.IsNullOrWhiteSpace(spec.WorkingDirectory) && Directory.Exists(spec.WorkingDirectory)
            ? spec.WorkingDirectory
            : AppContext.BaseDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (spec.ArgumentList != null)
        {
            foreach (var arg in spec.ArgumentList)
            {
                psi.ArgumentList.Add(arg);
            }
        }
        else if (!string.IsNullOrEmpty(spec.Arguments))
        {
            psi.Arguments = spec.Arguments;
        }

        if (spec.EnvironmentVariables != null)
        {
            foreach (var (k, v) in spec.EnvironmentVariables)
            {
                psi.Environment[k] = v;
            }
        }

        return psi;
    }

    private static string SnapshotBuffer(StringBuilder buffer, object bufferLock)
    {
        lock (bufferLock)
        {
            return buffer.ToString();
        }
    }

    private static async Task ReadStreamIntoBufferAsync(
        StreamReader reader,
        StringBuilder buffer,
        object bufferLock,
        Action<string>? callback,
        CancellationToken cancellationToken)
    {
        try
        {
            if (callback != null)
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null) break;

                    lock (bufferLock)
                    {
                        buffer.AppendLine(line);
                    }

                    callback(line);
                }

                return;
            }

            var chunk = new char[4096];
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;

                lock (bufferLock)
                {
                    buffer.Append(chunk, 0, read);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when process execution times out or is cancelled by the caller.
        }
    }

    private static string Sanitize(string? output)
    {
        if (string.IsNullOrEmpty(output)) return string.Empty;
        if (output.Contains('\0'))
        {
            return new string(output.Where(c => c != '\0').ToArray());
        }
        return output;
    }

    private sealed class SystemProcessStreamSession : IProcessStreamSession
    {
        private readonly Process _process;
        private readonly int _timeoutSeconds;
        private readonly ILogger _logger;
        private readonly Channel<ProcessStreamChunk> _channel;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _exitStateLock = new();
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private Task? _exitMonitorTask;
        private int _startedPumps;
        private int _disposeStarted;
        private bool _isDisposed;
        private int? _cachedExitCode;
        private bool _cachedHasExited;

        public int? ExitCode
        {
            get
            {
                lock (_exitStateLock)
                {
                    if (!_isDisposed)
                    {
                        CaptureExitStateSafely();
                    }
                    return _cachedHasExited ? _cachedExitCode : null;
                }
            }
        }

        public bool HasExited
        {
            get
            {
                lock (_exitStateLock)
                {
                    if (!_isDisposed)
                    {
                        CaptureExitStateSafely();
                    }
                    return _cachedHasExited;
                }
            }
        }
        public StreamWriter StandardInput => _process.StandardInput;
        public StreamReader StandardOutput => _process.StandardOutput;
        public StreamReader StandardError => _process.StandardError;

        public SystemProcessStreamSession(Process process, int timeoutSeconds, ILogger logger)
        {
            _process = process;
            _timeoutSeconds = Math.Max(1, timeoutSeconds);
            _logger = logger;
            _channel = Channel.CreateUnbounded<ProcessStreamChunk>(new UnboundedChannelOptions
            {
                SingleWriter = false,
                SingleReader = false
            });
        }

        public void StartPumps()
        {
            if (Interlocked.Exchange(ref _startedPumps, 1) == 1) return;

            var token = _cts.Token;
            _stdoutTask = PumpStreamAsync(_process.StandardOutput, ProcessStreamKind.StandardOutput, token);
            _stderrTask = PumpStreamAsync(_process.StandardError, ProcessStreamKind.StandardError, token);
            _exitMonitorTask = MonitorExitAsync(token);
        }

        private async Task PumpStreamAsync(StreamReader reader, ProcessStreamKind kind, CancellationToken token)
        {
            var buffer = new char[2048];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    if (read == 0) break;

                    var text = Sanitize(new string(buffer, 0, read));
                    if (!string.IsNullOrEmpty(text))
                    {
                        await _channel.Writer.WriteAsync(new ProcessStreamChunk(kind, text), token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when stream reading completes or process terminates.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exception while pumping process stream {Kind}", kind);
            }
        }

        private async Task MonitorExitAsync(CancellationToken token)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(_timeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);

            try
            {
                await _process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                int? exitCode;
                lock (_exitStateLock)
                {
                    if (!_isDisposed)
                    {
                        CaptureExitStateSafely();
                    }
                    exitCode = _cachedExitCode;
                }
                if (_stdoutTask != null && _stderrTask != null)
                {
                    await Task.WhenAll(_stdoutTask, _stderrTask).ConfigureAwait(false);
                }
                await _channel.Writer.WriteAsync(new ProcessStreamChunk(ProcessStreamKind.Exit, string.Empty, exitCode ?? -1), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Kill();
                await _channel.Writer.WriteAsync(new ProcessStreamChunk(ProcessStreamKind.StandardError, $"Process timed out after {_timeoutSeconds}s.", WorkflowDefaults.ProcessTimeoutExitCode), token).ConfigureAwait(false);
                await _channel.Writer.WriteAsync(new ProcessStreamChunk(ProcessStreamKind.Exit, string.Empty, WorkflowDefaults.ProcessTimeoutExitCode), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exception while monitoring process exit");
            }
            finally
            {
                _channel.Writer.TryComplete();
            }
        }

        public async IAsyncEnumerable<ProcessStreamChunk> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StartPumps();

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            while (true)
            {
                bool hasMore;
                try
                {
                    hasMore = await _channel.Reader.WaitToReadAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                if (!hasMore) break;

                while (_channel.Reader.TryRead(out var chunk))
                {
                    yield return chunk;
                }
            }
        }

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(_timeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token, _cts.Token);

            try
            {
                await _process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                lock (_exitStateLock)
                {
                    if (!_isDisposed)
                    {
                        CaptureExitStateSafely();
                    }
                    return _cachedExitCode ?? -1;
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Kill();
                return WorkflowDefaults.ProcessTimeoutExitCode;
            }
        }

        private void CaptureExitStateSafely()
        {
            try
            {
                if (_process.HasExited)
                {
                    _cachedHasExited = true;
                    _cachedExitCode = _process.ExitCode;
                }
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Process exit state unavailable during stream session capture (process already disposed).");
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogDebug(ex, "Process exit state unavailable during stream session capture (no process associated).");
            }
        }

        public void Kill()
        {
            lock (_exitStateLock)
            {
                if (_isDisposed) return;

                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                    CaptureExitStateSafely();
                }
                catch (ObjectDisposedException ex)
                {
                    _logger.LogDebug(ex, "Process kill skipped during session disposal (process already disposed).");
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogDebug(ex, "Process kill skipped during session disposal (no process associated or already terminated).");
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Best-effort process kill failed during session disposal.");
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) == 1) return;

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // CTS may already be disposed during concurrent or multi-pass teardown.
            }
            Kill();

            lock (_exitStateLock)
            {
                if (_isDisposed) return;
                CaptureExitStateSafely();
                _isDisposed = true;
                _cts.Dispose();
                _process.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
