using NightCodeForge.Core.Handoff;
using NightCodeForge.Web.Lifecycle;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Detects Launcher supervision (<c>NCF_SUPERVISED_BY_LAUNCHER=1</c>) and triggers
/// an intentional exit-code-75 restart-swap when running under <c>NightCodeForge.Launcher</c>.
/// </summary>
public interface IHandoffHostRestartService
{
    bool IsSupervisedByLauncher { get; }

    void RequestRestartSwap();
}

public sealed class HandoffHostRestartService : IHandoffHostRestartService
{
    private static readonly TimeSpan ShutdownFlushDelay = TimeSpan.FromMilliseconds(400);

    private readonly HostLifecycleMonitor _lifecycleMonitor;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<HandoffHostRestartService> _logger;

    public HandoffHostRestartService(
        HostLifecycleMonitor lifecycleMonitor,
        IHostApplicationLifetime lifetime,
        ILogger<HandoffHostRestartService> logger)
    {
        _lifecycleMonitor = lifecycleMonitor ?? throw new ArgumentNullException(nameof(lifecycleMonitor));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsSupervisedByLauncher =>
        string.Equals(
            Environment.GetEnvironmentVariable(HandoffConstants.SupervisedByLauncherEnvironmentVariable),
            HandoffConstants.SupervisedByLauncherValue,
            StringComparison.Ordinal);

    public void RequestRestartSwap()
    {
        _lifecycleMonitor.RequestPlannedExit(
            HandoffConstants.ExitCodeRestartRequested,
            HostLifecycleMonitor.TriggerHandoffRestart);

        _logger.LogInformation(
            "Handoff restart-swap requested (Supervised={Supervised}); stopping host with exit code {ExitCode}.",
            IsSupervisedByLauncher,
            HandoffConstants.ExitCodeRestartRequested);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ShutdownFlushDelay, _lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Host is already stopping.
            }

            _lifetime.StopApplication();
        });
    }
}
