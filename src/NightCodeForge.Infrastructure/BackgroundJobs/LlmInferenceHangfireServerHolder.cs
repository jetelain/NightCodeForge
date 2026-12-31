using Hangfire;
using Microsoft.Extensions.Hosting;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Lightweight <see cref="IHostedService"/> wrapper around a Hangfire <see cref="BackgroundJobServer"/>
/// used when recycling the flat <c>NCF-LLM-Inference-Worker</c> pool with a new <see cref="BackgroundJobServerOptions.WorkerCount"/>.
/// </summary>
internal sealed class HangfireBackgroundJobServerHostedService : IHostedService, IDisposable
{
    private readonly BackgroundJobServerOptions _options;
    private readonly JobStorage _jobStorage;
    private BackgroundJobServer? _server;

    public HangfireBackgroundJobServerHostedService(
        BackgroundJobServerOptions options,
        JobStorage jobStorage)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_server == null)
        {
            _server = new BackgroundJobServer(_options, _jobStorage);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var server = Interlocked.Exchange(ref _server, null);
        if (server == null)
        {
            return;
        }

        try
        {
            server.SendStop();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.ShutdownTimeout > TimeSpan.Zero)
            {
                timeoutCts.CancelAfter(_options.ShutdownTimeout);
            }

            await server.WaitForShutdownAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            server.Dispose();
        }
    }

    public void Dispose()
    {
        var server = Interlocked.Exchange(ref _server, null);
        server?.Dispose();
    }
}

/// <summary>
/// Provides controlled access to the <c>NCF-LLM-Inference-Worker</c> <see cref="GracefulHangfireServerHostedService"/>
/// instance and a factory for creating resized replacement servers.
/// </summary>
public interface ILlmInferenceHangfireServerHandle
{
    int InitialWorkerCount { get; }

    Task RecycleAsync(int targetWorkerCount, CancellationToken cancellationToken);
}

internal sealed class LlmInferenceHangfireServerHolder : ILlmInferenceHangfireServerHandle
{
    private readonly Func<int, IHostedService> _serverFactory;
    private GracefulHangfireServerHostedService? _server;

    public LlmInferenceHangfireServerHolder(
        int initialWorkerCount,
        Func<int, IHostedService> serverFactory)
    {
        InitialWorkerCount = Math.Clamp(
            initialWorkerCount,
            HangfireConfigurationExtensions.MinInferenceWorkerCount,
            HangfireConfigurationExtensions.MaxInferenceWorkerCount);
        _serverFactory = serverFactory ?? throw new ArgumentNullException(nameof(serverFactory));
    }

    public int InitialWorkerCount { get; }

    public void Register(GracefulHangfireServerHostedService server)
    {
        ArgumentNullException.ThrowIfNull(server);
        Interlocked.CompareExchange(ref _server, server, null);
    }

    public Task RecycleAsync(int targetWorkerCount, CancellationToken cancellationToken)
    {
        var server = Volatile.Read(ref _server)
            ?? throw new InvalidOperationException("NCF-LLM-Inference-Worker hosted service has not been initialized yet.");

        return server.RecycleAsync(() => _serverFactory(targetWorkerCount), cancellationToken);
    }
}
