using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Manages persisted container egress proxy configuration (<c>~/.nightcodeforge/container-egress.json</c>).
/// </summary>
public interface IContainerEgressSettingsService
{
    ContainerEgressOptions GetConfig();
    Task<ContainerEgressOptions> GetConfigAsync(CancellationToken ct = default);
    Task SaveConfigAsync(ContainerEgressOptions config, CancellationToken ct = default);
    string GetConfigFilepath();
    event Action<ContainerEgressOptions>? OnConfigChanged;
}
