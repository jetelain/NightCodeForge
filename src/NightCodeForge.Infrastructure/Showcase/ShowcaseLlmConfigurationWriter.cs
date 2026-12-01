using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Infrastructure.Configuration;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Guarded <see cref="ILlmConfigurationWriter"/> for showcase mode preventing mutations to <c>config/config.json</c>.
/// </summary>
public sealed class ShowcaseLlmConfigurationWriter : ILlmConfigurationWriter
{
    private readonly ILogger<ShowcaseLlmConfigurationWriter> _logger;

    public ShowcaseLlmConfigurationWriter(ILogger<ShowcaseLlmConfigurationWriter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task SaveProviderConfigurationAsync(Action<LlmProviderOptions> updateAction, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked SaveProviderConfigurationAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving LLM provider configuration is disabled in showcase mode.");
    }

    public Task SaveAllowedModelsAsync(IEnumerable<OpenAiAllowedModel> allowedModels, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked SaveAllowedModelsAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Saving allowed models configuration is disabled in showcase mode.");
    }
}
