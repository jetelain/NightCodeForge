using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Ensures the OpenAI-compatible dynamic model allowlist cache is warmed asynchronously before inference.
/// </summary>
public interface IOpenAiAllowlistWarmupCoordinator
{
    /// <summary>
    /// Performs a single-flight catalog warmup when no manual allowlist is configured and the cache is empty.
    /// </summary>
    Task EnsureWarmedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe, single-flight lazy warmup coordinator for <see cref="IOpenAiModelAllowlistCache"/>.
/// Resolves transient <see cref="ILlmModelCatalogService"/> instances inside a dedicated DI scope
/// to avoid captive <see cref="HttpClient"/> dependencies on singleton factories.
/// </summary>
public sealed class OpenAiAllowlistWarmupCoordinator : IOpenAiAllowlistWarmupCoordinator
{
    public static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(15);

    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OpenAiAllowlistWarmupCoordinator> _logger;
    private readonly object _gate = new();
    private Task? _inFlightWarmup;

    public OpenAiAllowlistWarmupCoordinator(
        IOptionsMonitor<LlmProviderOptions> options,
        IOpenAiModelAllowlistCache allowlistCache,
        IServiceScopeFactory scopeFactory,
        ILogger<OpenAiAllowlistWarmupCoordinator> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task EnsureWarmedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!NeedsWarmup())
        {
            return Task.CompletedTask;
        }

        Task warmupTask;
        lock (_gate)
        {
            if (!NeedsWarmup())
            {
                return Task.CompletedTask;
            }

            if (_inFlightWarmup is null || _inFlightWarmup.IsCompleted)
            {
                _inFlightWarmup = RunWarmupCoreAsync();
            }

            warmupTask = _inFlightWarmup;
        }

        return warmupTask.WaitAsync(cancellationToken);
    }

    private bool NeedsWarmup()
    {
        var current = _options.CurrentValue;
        var endpoint = current.EffectiveEndpoint;
        if (ApiKeyEndpointNormalizer.IsBareEndpoint(endpoint) &&
            string.IsNullOrWhiteSpace(_allowlistCache.GetResolvedBaseUrl(endpoint)))
        {
            return true;
        }

        var allowedModels = current.OpenAiCompatible?.AllowedModels;
        if (allowedModels != null && allowedModels.Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)))
        {
            return false;
        }

        return _allowlistCache.GetDiscoveredModels().Count == 0;
    }

    private async Task RunWarmupCoreAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalogService = scope.ServiceProvider.GetService<ILlmModelCatalogService>();
            if (catalogService == null)
            {
                _logger.LogWarning(
                    "Cannot warm OpenAI-compatible model allowlist cache: ILlmModelCatalogService is not registered.");
                return;
            }

            using var timeoutCts = new CancellationTokenSource(WarmupTimeout);
            var models = await catalogService.GetAvailableModelsAsync(timeoutCts.Token).ConfigureAwait(false);
            if (models is { Count: > 0 } && _allowlistCache.GetDiscoveredModels().Count == 0)
            {
                _allowlistCache.SetDiscoveredModels(models);
            }
        }
        catch (Exception ex) when (ex is not AirGappedOperationException)
        {
            _logger.LogWarning(
                ex,
                "Lazy OpenAI-compatible model catalog warmup failed for endpoint {Endpoint}.",
                _options.CurrentValue.EffectiveEndpoint);
        }
        finally
        {
            lock (_gate)
            {
                _inFlightWarmup = null;
            }
        }
    }
}
