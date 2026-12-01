using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Hosting;

/// <summary>
/// Manages an isolated <c>NightCodeForge.Web --showcase --showcase-dir &lt;bundle&gt;</c>
/// child process bound to an ephemeral loopback port, ensuring deterministic readiness and clean teardown.
/// </summary>
public sealed class ShowcaseWebHostProcess : IAsyncDisposable
{
    private const string DotnetExecutable = "dotnet";
    private const string ShowcaseFlag = "--showcase";
    private const string ShowcaseDirFlag = "--showcase-dir";
    private const string UrlsFlag = "--urls";
    private const string ContentRootFlag = "--contentRoot";
    private const string AspNetCoreEnvironmentVar = "ASPNETCORE_ENVIRONMENT";
    private const int MaxEphemeralPortAttempts = 3;
    private const int ReadinessPollIntervalMs = 250;
    private const int ProbeTimeoutSeconds = 2;
    private const int StreamFlushWaitMs = 500;
    private const int ProcessExitWaitSeconds = 10;
    private const int MaxCapturedLogChars = 65_536;

    private readonly Process _process;
    private readonly StringBuilder _logBuffer = new();
    private readonly object _logLock = new();
    private readonly TaskCompletionSource _stdoutEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stderrEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    private ShowcaseWebHostProcess(Process process, string baseUrl, int port)
    {
        _process = process;
        BaseUrl = baseUrl;
        Port = port;
    }

    public string BaseUrl { get; }
    public int Port { get; }
    public bool HasExited => _disposed || _process.HasExited;

    public static async Task<ShowcaseWebHostProcess> StartAsync(
        string bundleDirectory,
        ShowcaseWebHostTarget target,
        int? explicitPort,
        int startupTimeoutSeconds = ShowcaseCliConstants.DefaultHostStartupTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(target);
        if (startupTimeoutSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startupTimeoutSeconds), "Startup timeout must be positive.");
        }

        var fullBundleDir = Path.GetFullPath(bundleDirectory);
        var mainDbPath = Path.Combine(fullBundleDir, ShowcaseOptions.DefaultMainDbFileName);
        if (!File.Exists(mainDbPath))
        {
            throw new ShowcaseCliException($"Showcase bundle is missing '{ShowcaseOptions.DefaultMainDbFileName}' in '{fullBundleDir}'.");
        }

        var maxAttempts = explicitPort.HasValue ? 1 : MaxEphemeralPortAttempts;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var port = explicitPort ?? GetFreeLoopbackPort();
            try
            {
                return await StartSingleAttemptAsync(fullBundleDir, target, port, startupTimeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ShowcaseCliException) when (!explicitPort.HasValue && attempt < maxAttempts)
            {
                // Ephemeral loopback port may have been claimed between GetFreeLoopbackPort and Kestrel bind; retry with a new port.
            }
        }

        throw new ShowcaseCliException("Exhausted ephemeral port attempts starting NightCodeForge.Web showcase host.");
    }

    private static async Task<ShowcaseWebHostProcess> StartSingleAttemptAsync(
        string fullBundleDir,
        ShowcaseWebHostTarget target,
        int port,
        int startupTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        var baseUrl = $"http://127.0.0.1:{port}";

        var psi = new ProcessStartInfo(DotnetExecutable)
        {
            WorkingDirectory = target.ContentRootPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add(target.WebDllPath);
        psi.ArgumentList.Add(ShowcaseFlag);
        psi.ArgumentList.Add(ShowcaseDirFlag);
        psi.ArgumentList.Add(fullBundleDir);
        psi.ArgumentList.Add(UrlsFlag);
        psi.ArgumentList.Add(baseUrl);
        psi.ArgumentList.Add(ContentRootFlag);
        psi.ArgumentList.Add(target.ContentRootPath);

        psi.Environment[AspNetCoreEnvironmentVar] = target.EnvironmentName;

        var process = new Process { StartInfo = psi };
        var host = new ShowcaseWebHostProcess(process, baseUrl, port);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                host._stdoutEof.TrySetResult();
            }
            else
            {
                host.AppendLog("[STDOUT] ", e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                host._stderrEof.TrySetResult();
            }
            else
            {
                host.AppendLog("[STDERR] ", e.Data);
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new ShowcaseCliException($"Failed to launch NightCodeForge.Web showcase host at '{target.WebDllPath}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await host.WaitForHttpReadyAsync(TimeSpan.FromSeconds(startupTimeoutSeconds), cancellationToken).ConfigureAwait(false);
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await FlushOutputStreamsAsync().ConfigureAwait(false);
        return _process.ExitCode;
    }

    public string GetCapturedLogs()
    {
        lock (_logLock)
        {
            return _logBuffer.ToString();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(ProcessExitWaitSeconds));
                await _process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited concurrently.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[{ShowcaseCliConstants.ToolName}] WARNING: Failed to cleanly terminate showcase host process: {ex.Message}");
        }
        finally
        {
            _process.Dispose();
        }
    }

    private async Task WaitForHttpReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(ProbeTimeoutSeconds) };
        var sw = Stopwatch.StartNew();
        HttpStatusCode? lastStatus = null;

        while (sw.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_process.HasExited)
            {
                await FlushOutputStreamsAsync().ConfigureAwait(false);
                throw new ShowcaseCliException(
                    $"NightCodeForge.Web showcase host exited prematurely with code {_process.ExitCode}.\n{GetCapturedLogs()}");
            }

            try
            {
                using var response = await http.GetAsync(BaseUrl, cancellationToken).ConfigureAwait(false);
                lastStatus = response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Server is still booting.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Individual health probe timed out while server is starting.
            }

            await Task.Delay(ReadinessPollIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        var statusNote = lastStatus.HasValue ? $" (last HTTP status: {(int)lastStatus.Value} {lastStatus.Value})" : string.Empty;
        throw new ShowcaseCliException(
            $"Timed out after {timeout.TotalSeconds:0}s waiting for NightCodeForge.Web showcase host at {BaseUrl}{statusNote}.\n{GetCapturedLogs()}");
    }

    private async Task FlushOutputStreamsAsync()
    {
        try
        {
            await Task.WhenAll(_stdoutEof.Task, _stderrEof.Task)
                .WaitAsync(TimeSpan.FromMilliseconds(StreamFlushWaitMs))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Streams did not signal EOF within flush window; return buffered logs collected so far.
        }
    }

    private void AppendLog(string prefix, string line)
    {
        lock (_logLock)
        {
            _logBuffer.Append(prefix).AppendLine(line);
            if (_logBuffer.Length > MaxCapturedLogChars)
            {
                var excess = _logBuffer.Length - MaxCapturedLogChars;
                _logBuffer.Remove(0, excess);
            }
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
