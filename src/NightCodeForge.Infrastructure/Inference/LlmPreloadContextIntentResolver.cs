using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Resolves preload context intent tokens using the active <see cref="ILlmGatewayService"/>
/// and live <see cref="LlmProviderOptions"/>.
/// </summary>
public sealed class LlmPreloadContextIntentResolver : ILlmPreloadContextIntentResolver
{
    private readonly ILlmGatewayService _gatewayService;
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly ILogger<LlmPreloadContextIntentResolver> _logger;

    public LlmPreloadContextIntentResolver(
        ILlmGatewayService gatewayService,
        IOptionsMonitor<LlmProviderOptions> options,
        ILogger<LlmPreloadContextIntentResolver> logger)
    {
        _gatewayService = gatewayService ?? throw new ArgumentNullException(nameof(gatewayService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<int?> ResolveContextIntentTokensAsync(
        string? modelName,
        int? explicitProfileContextTokens,
        int? defaultFallbackTokens,
        CancellationToken cancellationToken = default) =>
        PreloadContextIntentHelper.ResolveContextIntentTokensAsync(
            _gatewayService,
            _options.CurrentValue,
            modelName,
            explicitProfileContextTokens,
            defaultFallbackTokens,
            _logger,
            cancellationToken);
}
