using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Lazy <see cref="IChatClient"/> wrapper registered in DI so container build/resolution never
/// forces eager model resolution or synchronous catalog probing when no default model is configured yet.
/// Warms any provider catalog asynchronously on first inference call before resolving the underlying client.
/// </summary>
public sealed class DeferredLlmChatClient : IChatClient
{
    private readonly ILlmChatClientFactory _factory;

    public DeferredLlmChatClient(ILlmChatClientFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await _factory.EnsureModelCatalogWarmedAsync(cancellationToken).ConfigureAwait(false);
        var client = _factory.CreateClient(options?.ModelId);
        return await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _factory.EnsureModelCatalogWarmedAsync(cancellationToken).ConfigureAwait(false);
        var client = _factory.CreateClient(options?.ModelId);
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        // Underlying cached clients are owned and disposed by ILlmChatClientFactory.
    }
}
