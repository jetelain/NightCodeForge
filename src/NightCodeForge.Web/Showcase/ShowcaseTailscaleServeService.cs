using Microsoft.Extensions.Logging;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Offline <see cref="ITailscaleServeService"/> for showcase mode (never starts a hosted service or invokes tailscale CLI).
/// </summary>
public sealed class ShowcaseTailscaleServeService : ITailscaleServeService
{
    private readonly ILogger<ShowcaseTailscaleServeService> _logger;

    public ShowcaseTailscaleServeService(ILogger<ShowcaseTailscaleServeService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public TailscaleOptions GetCurrentOptions() => new() { AutoServe = false };

    public bool IsRouteActive => false;

    public Task ApplyConfigurationAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed Tailscale ApplyConfigurationAsync in showcase mode.");
        return Task.CompletedTask;
    }

    public Task ApplyConfigurationAsync(TailscaleOptions overrideOptions, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Suppressed Tailscale ApplyConfigurationAsync override in showcase mode.");
        return Task.CompletedTask;
    }

    public Task<TailscaleStatusSnapshot> GetStatusSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new TailscaleStatusSnapshot(
            State: TailscaleDaemonState.Inactive,
            CliVersion: null,
            NodeDnsName: null,
            TailnetDomain: null,
            TailscaleIpv4: null,
            LoopbackTarget: null,
            MagicDnsUrl: null,
            LastErrorMessage: null,
            IsTaggedNode: false));
}
