using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Configuration;

/// <summary>
/// Persists mutated <see cref="SecurityOptions"/> values to the user-owned <c>config/config.json</c> file.
/// </summary>
public interface ISecurityOptionsConfigurationWriter
{
    Task SaveSecurityOptionsAsync(Action<SecurityOptions> updateAction, CancellationToken cancellationToken = default);
}
