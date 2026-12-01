using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Showcase <see cref="ILlmModelPreloadService"/> that suppresses outbound preload requests.
/// </summary>
public sealed class ShowcaseLlmModelPreloadService : ILlmModelPreloadService
{
    private readonly ILogger<ShowcaseLlmModelPreloadService> _logger;

    public ShowcaseLlmModelPreloadService(ILogger<ShowcaseLlmModelPreloadService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<ModelPreloadResult> PreloadModelAsync(
        string modelName,
        ModelPreloadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed model preload for '{Model}' in showcase mode.", modelName);
        return Task.FromResult(new ModelPreloadResult(
            Success: false,
            Model: modelName,
            Reason: "Model preload is suppressed in showcase mode."));
    }
}
