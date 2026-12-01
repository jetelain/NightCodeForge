using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Guarded <see cref="ITailscaleConfigurationWriter"/> for showcase mode preventing mutations to <c>config/config.json</c>.
/// </summary>
public sealed class ShowcaseTailscaleConfigurationWriter : ITailscaleConfigurationWriter
{
    private readonly ILogger<ShowcaseTailscaleConfigurationWriter> _logger;

    public ShowcaseTailscaleConfigurationWriter(ILogger<ShowcaseTailscaleConfigurationWriter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task SaveTailscaleOptionsAsync(TailscaleOptions options, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked SaveTailscaleOptionsAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving Tailscale configuration is disabled in showcase mode.");
    }
}
