using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Groups container-level network safety options, <c>mdfetch</c> safety config materialization,
/// and opt-in Envoy egress proxy sidecar management for <see cref="ContainerEnvironmentFactory"/>.
/// </summary>
public interface IContainerNetworkSafetyConfigurator
{
    SecurityOptions SecurityOptions { get; }
    IMarkdownFetchSafetyService MarkdownFetchSafetyService { get; }
    ContainerEgressOptions EgressOptions { get; }
    IContainerEgressSettingsService EgressSettingsService { get; }
    IEnvoyEgressProxyManager EnvoyEgressProxyManager { get; }
    Task<(string ConfigFilePath, string ConfigSha256)> EnsureMdfetchSafetyConfigAsync(CancellationToken cancellationToken = default);
}
