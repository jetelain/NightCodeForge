using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Ensures the Ollama / OllamaRouter model catalog is lazily warmed asynchronously before inference
/// when <see cref="LlmProviderOptions.DefaultModelId"/> is unset.
/// </summary>
public interface IOllamaModelCatalogWarmupCoordinator
{
    /// <summary>
    /// Performs a single-flight catalog warmup when <see cref="LlmProviderOptions.DefaultModelId"/> is unset
    /// and no discovered models are cached yet.
    /// </summary>
    Task EnsureWarmedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a snapshot of the lazily discovered Ollama / OllamaRouter models.
    /// </summary>
    IReadOnlyList<AvailableModelInfo> GetDiscoveredModels();

    /// <summary>
    /// Clears cached discovered models (e.g. when endpoint or provider configuration changes).
    /// </summary>
    void InvalidateCache();
}

/// <summary>
/// Thread-safe, single-flight lazy warmup coordinator for Ollama and OllamaRouter chat client factories.
/// Resolves transient <see cref="ILlmModelCatalogService"/> instances inside a dedicated DI scope
/// to avoid captive <see cref="HttpClient"/> dependencies on singleton factories.
/// </summary>
public sealed class OllamaModelCatalogWarmupCoordinator : IOllamaModelCatalogWarmupCoordinator
{
    public static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(15);

    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OllamaModelCatalogWarmupCoordinator> _logger;
    private readonly object _gate = new();
    private volatile IReadOnlyList<AvailableModelInfo> _discoveredModels = Array.Empty<AvailableModelInfo>();
    private Task? _inFlightWarmup;
    private long _generation;

    public OllamaModelCatalogWarmupCoordinator(
        IOptionsMonitor<LlmProviderOptions> options,
        IServiceScopeFactory scopeFactory,
        ILogger<OllamaModelCatalogWarmupCoordinator> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<AvailableModelInfo> GetDiscoveredModels() => _discoveredModels;

    public void InvalidateCache()
    {
        lock (_gate)
        {
            _generation++;
            _discoveredModels = Array.Empty<AvailableModelInfo>();
        }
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
                var capturedGeneration = _generation;
                _inFlightWarmup = RunWarmupCoreAsync(capturedGeneration);
            }

            warmupTask = _inFlightWarmup;
        }

        return warmupTask.WaitAsync(cancellationToken);
    }

    private bool NeedsWarmup() =>
        string.IsNullOrWhiteSpace(_options.CurrentValue.DefaultModelId) &&
        _discoveredModels.Count == 0;

    private async Task RunWarmupCoreAsync(long capturedGeneration)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalogService = scope.ServiceProvider.GetService<ILlmModelCatalogService>();
            if (catalogService == null)
            {
                _logger.LogWarning(
                    "Cannot warm Ollama model catalog cache: ILlmModelCatalogService is not registered.");
                return;
            }

            using var timeoutCts = new CancellationTokenSource(WarmupTimeout);
            var models = await catalogService.GetAvailableModelsAsync(timeoutCts.Token).ConfigureAwait(false);
            if (models is { Count: > 0 })
            {
                var snapshot = models.Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)).ToList();
                if (snapshot.Count > 0)
                {
                    lock (_gate)
                    {
                        if (_generation == capturedGeneration && _discoveredModels.Count == 0)
                        {
                            _discoveredModels = snapshot;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not AirGappedOperationException)
        {
            _logger.LogWarning(
                ex,
                "Lazy Ollama model catalog warmup failed for endpoint {Endpoint}.",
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
