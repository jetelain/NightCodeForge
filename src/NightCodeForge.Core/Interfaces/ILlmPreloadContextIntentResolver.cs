using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Resolves JIT model preload <c>ContextIntentTokens</c> so Standalone Ollama preloads
/// match Turn 1's effective <c>options.num_ctx</c> without evicting and reloading weights.
/// </summary>
public interface ILlmPreloadContextIntentResolver
{
    Task<int?> ResolveContextIntentTokensAsync(
        string? modelName,
        int? explicitProfileContextTokens,
        int? defaultFallbackTokens,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared resolution helper ensuring Turn 1 preload context intent parity across
/// <see cref="Workflow.Stages.DeterministicBuildStage"/> and ideation coordinators.
/// </summary>
public static class PreloadContextIntentHelper
{
    public static async Task<int?> ResolveContextIntentTokensAsync(
        ILlmGatewayService? gatewayService,
        LlmProviderOptions? options,
        string? modelName,
        int? explicitProfileContextTokens,
        int? defaultFallbackTokens,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (explicitProfileContextTokens is > 0)
        {
            return explicitProfileContextTokens.Value;
        }

        if (options?.ProviderType != LlmProviderType.Ollama)
        {
            return defaultFallbackTokens;
        }

        var trimmedModel = string.IsNullOrWhiteSpace(modelName) ? options.DefaultModelId?.Trim() : modelName.Trim();
        if (gatewayService != null && !string.IsNullOrWhiteSpace(trimmedModel))
        {
            try
            {
                var discovered = await gatewayService.ResolveContextWindowAsync(trimmedModel, cancellationToken).ConfigureAwait(false);
                if (discovered > 0)
                {
                    return discovered;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to resolve Standalone Ollama context window for preload of '{Model}'.", trimmedModel);
            }
        }

        var modelProfile = options.FindModelProfile(trimmedModel);
        if (modelProfile?.ContextWindowTokens is > 0)
        {
            return modelProfile.ContextWindowTokens.Value;
        }

        return options.ContextWindowTokens > 0
            ? options.ContextWindowTokens
            : LlmProviderOptions.DefaultContextWindowTokens;
    }
}
