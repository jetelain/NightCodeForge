using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when LLM inference is attempted without a configured or discovered model identifier.
/// </summary>
public class ModelNotConfiguredException : InvalidOperationException
{
    public ModelNotConfiguredException(LlmProviderType providerType)
        : base($"No LLM model is configured or discovered for provider '{providerType}'. Configure a default model or verify endpoint connectivity under Settings → Gateway.")
    {
        ProviderType = providerType;
    }

    public LlmProviderType ProviderType { get; }
}
