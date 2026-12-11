using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="IWslMetadataService"/> for showcase mode that never invokes <c>wsl.exe</c>.
/// </summary>
public sealed class ShowcaseWslMetadataService : IWslMetadataService
{
    public string GetDefaultDistributionName() => string.Empty;

    public string GetDefaultUserName(string? distribution = null) => string.Empty;

    public void ClearCache()
    {
    }
}
