using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Default implementation of <see cref="IContainerNetworkSafetyConfigurator"/> encapsulating
/// <see cref="SecurityOptions"/> and atomic, serialized <c>mdfetch-safety.json</c> materialization.
/// </summary>
public sealed class ContainerNetworkSafetyConfigurator : IContainerNetworkSafetyConfigurator
{
    private readonly SecurityOptions _securityOptions;
    private readonly IMarkdownFetchSafetyService _markdownFetchSafetyService;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);

    public ContainerNetworkSafetyConfigurator(
        IOptions<SecurityOptions> securityOptions,
        IMarkdownFetchSafetyService markdownFetchSafetyService)
    {
        _securityOptions = (securityOptions ?? throw new ArgumentNullException(nameof(securityOptions))).Value
            ?? throw new ArgumentException("SecurityOptions value cannot be null.", nameof(securityOptions));
        _markdownFetchSafetyService = markdownFetchSafetyService
            ?? throw new ArgumentNullException(nameof(markdownFetchSafetyService));
    }

    public SecurityOptions SecurityOptions => _securityOptions;

    public IMarkdownFetchSafetyService MarkdownFetchSafetyService => _markdownFetchSafetyService;

    public async Task<(string ConfigFilePath, string ConfigSha256)> EnsureMdfetchSafetyConfigAsync(
        CancellationToken cancellationToken = default)
    {
        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configPath = _markdownFetchSafetyService.GetSafetyConfigFilepath();
            var config = await _markdownFetchSafetyService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
            if (!File.Exists(configPath))
            {
                await _markdownFetchSafetyService.SaveConfigAsync(config, cancellationToken).ConfigureAwait(false);
            }

            var bytes = await File.ReadAllBytesAsync(configPath, cancellationToken).ConfigureAwait(false);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return (configPath, hash);
        }
        finally
        {
            _ensureLock.Release();
        }
    }
}
