using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Groups container-level network safety options and <c>mdfetch</c> safety config materialization
/// for <see cref="ContainerEnvironmentFactory"/>.
/// </summary>
public interface IContainerNetworkSafetyConfigurator
{
    SecurityOptions SecurityOptions { get; }
    IMarkdownFetchSafetyService MarkdownFetchSafetyService { get; }
    Task<(string ConfigFilePath, string ConfigSha256)> EnsureMdfetchSafetyConfigAsync(CancellationToken cancellationToken = default);
}
