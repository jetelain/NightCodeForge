using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Guarded <see cref="ISecurityOptionsConfigurationWriter"/> for showcase mode preventing mutations to <c>config/config.json</c>.
/// </summary>
public sealed class ShowcaseSecurityOptionsConfigurationWriter : ISecurityOptionsConfigurationWriter
{
    private readonly ILogger<ShowcaseSecurityOptionsConfigurationWriter> _logger;

    public ShowcaseSecurityOptionsConfigurationWriter(ILogger<ShowcaseSecurityOptionsConfigurationWriter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task SaveSecurityOptionsAsync(Action<SecurityOptions> updateAction, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked SaveSecurityOptionsAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving security options configuration is disabled in showcase mode.");
    }
}
