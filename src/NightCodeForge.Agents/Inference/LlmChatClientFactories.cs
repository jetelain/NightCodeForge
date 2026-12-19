using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using Pmad.AI;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Base for the provider-specific chat client factories. Caches session-less clients by
/// (model, routing target), shares one <see cref="SocketsHttpHandler"/>, and wraps clients with
/// telemetry and pause gating. Subclasses create provider-specific raw chat client instances.
/// </summary>
public abstract class LlmChatClientFactoryBase : ILlmChatClientFactory, IDisposable
{
    protected readonly IOptionsMonitor<LlmProviderOptions> _options;
    protected readonly ILoggerFactory _loggerFactory;
    protected readonly IOperationsTelemetryService _telemetryService;
    protected readonly IOperationsControlService _operationsControlService;
    protected readonly TimeProvider _timeProvider;
    protected readonly IOptions<LlmRetryPolicyOptions> _retryOptions;
    protected readonly IAgentActivityStreamer _activityStreamer;
    protected readonly IMachineRoutingOverrideProvider _routingOverrideProvider;
    private readonly ConcurrentDictionary<string, IChatClient> _clientCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SocketsHttpHandler _sharedSocketsHandler;
    private IDisposable? _llmOptionsSubscription;
    private long _cacheGeneration;
    private bool _disposed;

    protected LlmChatClientFactoryBase(
        IOptionsMonitor<LlmProviderOptions> options,
        ILoggerFactory loggerFactory,
        IOperationsTelemetryService telemetryService,
        IOperationsControlService operationsControlService,
        TimeProvider timeProvider,
        IOptions<LlmRetryPolicyOptions> retryOptions,
        IAgentActivityStreamer activityStreamer,
        IMachineRoutingOverrideProvider routingOverrideProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _retryOptions = retryOptions ?? throw new ArgumentNullException(nameof(retryOptions));
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _routingOverrideProvider = routingOverrideProvider ?? throw new ArgumentNullException(nameof(routingOverrideProvider));

        _sharedSocketsHandler = OllamaHttpConstants.CreateSocketsHttpHandler();
        _routingOverrideProvider.RoutingOverrideChanged += OnRoutingOverrideChanged;
        _llmOptionsSubscription = _options.OnChange(OnLlmProviderOptionsChanged);
    }

    public IChatClient CreateClient(string? modelId = null) =>
        CreateClient(modelId, OllamaRoutingTarget.Auto, sessionId: null);

    public IChatClient CreateClient(string? modelId, OllamaRoutingTarget routingTarget) =>
        CreateClient(modelId, routingTarget, sessionId: null);

    public IChatClient CreateClient(AgentProfile? profile) =>
        CreateClient(profile, sessionId: null);

    public IChatClient CreateClient(AgentProfile? profile, string? sessionId) =>
        CreateClient(profile?.ModelName, profile?.RoutingTarget ?? OllamaRoutingTarget.Auto, sessionId);

    public virtual Task EnsureModelCatalogWarmedAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public string? TryResolveEffectiveModelId(string? modelId = null) =>
        TryResolveEffectiveModelId(modelId, _options.CurrentValue);

    public IChatClient CreateClient(string? modelId, OllamaRoutingTarget routingTarget, string? sessionId)
    {
        var options = _options.CurrentValue;
        ValidateBeforeCreateClient(options);
        var effectiveModel = ResolveEffectiveModelId(modelId, options);
        var effectiveRoutingTarget = MachineRoutingOverrideResolver.Apply(routingTarget, _routingOverrideProvider.CurrentOverride);
        ValidateBeforeCreateClient(options, effectiveRoutingTarget);

        // Session-bound clients are not cached: session ids are unbounded (one per task stage).
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return BuildClient(options, effectiveModel, effectiveRoutingTarget, sessionId);
        }

        var generation = Volatile.Read(ref _cacheGeneration);
        var cacheKey = $"{generation}:{effectiveModel}:{effectiveRoutingTarget}";
        var client = _clientCache.GetOrAdd(cacheKey, _ => BuildClient(options, effectiveModel, effectiveRoutingTarget, null));
        if (Volatile.Read(ref _cacheGeneration) != generation)
        {
            _clientCache.TryRemove(cacheKey, out _);
        }

        return client;
    }

    /// <summary>
    /// Resolves the effective model identifier to instantiate. Subclasses can specialize model resolution
    /// according to provider-specific strategies (e.g. dynamic discovery / allowlist cache).
    /// </summary>
    protected virtual string ResolveEffectiveModelId(string? modelId, LlmProviderOptions options) =>
        TryResolveEffectiveModelId(modelId, options) ?? throw new ModelNotConfiguredException(options.ProviderType);

    /// <summary>
    /// Resolves the effective model identifier without throwing if no model is configured or discovered.
    /// </summary>
    protected virtual string? TryResolveEffectiveModelId(string? modelId, LlmProviderOptions options)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            return modelId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.DefaultModelId))
        {
            return options.DefaultModelId.Trim();
        }

        return null;
    }

    protected virtual void ValidateBeforeCreateClient(LlmProviderOptions options)
    {
    }

    protected virtual void ValidateBeforeCreateClient(LlmProviderOptions options, OllamaRoutingTarget effectiveRoutingTarget)
    {
    }

    protected virtual IOpenAiCallCostCalculator? CallCostCalculator => null;
    protected virtual IOpenAiSessionUsageStore? SessionUsageStore => null;
    protected virtual string GetTelemetryEndpoint(LlmProviderOptions options) => options.EffectiveEndpoint;

    private IChatClient BuildClient(LlmProviderOptions options, string effectiveModel, OllamaRoutingTarget routingTarget, string? sessionId)
    {
        var rawClient = CreateRawChatClient(options, effectiveModel, routingTarget, sessionId, _sharedSocketsHandler);
        var normalizedClient = new ChatClientBuilder(rawClient)
            .UseOpenAiReasoningNormalization()
            .Build();
        var targetLabel = options.ProviderType == LlmProviderType.OpenAiCompatible ? "OpenAI Compatible" : routingTarget.ToString();
        var timeoutMinutes = Math.Max(1, options.RequestTimeoutMinutes);
        var firstTokenTimeout = _retryOptions.Value.PerAttemptTimeout ?? TimeSpan.FromMinutes(timeoutMinutes);
        var streamIdleTimeout = _retryOptions.Value.IsStreamIdleTimeoutExplicitlySet && _retryOptions.Value.StreamIdleTimeout > TimeSpan.Zero
            ? _retryOptions.Value.StreamIdleTimeout
            : TimeSpan.FromMinutes(options.StreamIdleTimeoutMinutes > 0 ? options.StreamIdleTimeoutMinutes : LlmProviderOptions.DefaultStreamIdleTimeoutMinutes);

        var telemetryClient = new TelemetryChatClient(
            normalizedClient,
            _telemetryService,
            _loggerFactory.CreateLogger<TelemetryChatClient>(),
            _timeProvider,
            new TelemetryChatClientSettings(
                DefaultModel: effectiveModel,
                DefaultTarget: targetLabel,
                Endpoint: GetTelemetryEndpoint(options),
                SessionId: sessionId,
                FirstTokenTimeout: firstTokenTimeout,
                StreamIdleTimeout: streamIdleTimeout,
                ProviderType: options.ProviderType,
                OpenAiCallCostCalculator: CallCostCalculator,
                OpenAiSessionUsageStore: SessionUsageStore));
        return new OperationsPauseGatingChatClient(telemetryClient, _operationsControlService);
    }

    /// <summary>
    /// Creates effective retry options configured with an activity streamer callback.
    /// </summary>
    protected LlmRetryPolicyOptions CreateEffectiveRetryOptions(string? sessionId)
    {
        var baseOptions = _retryOptions.Value;
        var effective = new LlmRetryPolicyOptions
        {
            MaxRetries = baseOptions.MaxRetries,
            BaseDelay = baseOptions.BaseDelay,
            MaxDelay = baseOptions.MaxDelay,
            MaxRetryAfterDelay = baseOptions.MaxRetryAfterDelay,
            MaxRetryDuration = baseOptions.MaxRetryDuration,
            MaxTimeoutRetries = baseOptions.MaxTimeoutRetries,
            PerAttemptTimeout = baseOptions.PerAttemptTimeout,
            OnRetry = baseOptions.OnRetry,
            OnRetryAsync = async (retryCtx, ct) =>
            {
                if (baseOptions.OnRetryAsync != null)
                {
                    await baseOptions.OnRetryAsync(retryCtx, ct);
                }
                await BroadcastRetryNoticeAsync(retryCtx, sessionId, ct);
            }
        };

        if (baseOptions.IsStreamIdleTimeoutExplicitlySet)
        {
            effective.StreamIdleTimeout = baseOptions.StreamIdleTimeout;
        }

        return effective;
    }

    /// <summary>
    /// Broadcasts an activity notice when an inference endpoint is unreachable and retrying.
    /// </summary>
    protected async Task BroadcastRetryNoticeAsync(
        RetryNotificationContext retryCtx,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        if (_operationsControlService.IsPaused)
        {
            throw new OperationsPausedException();
        }

        // 1. Resolve correlation from HTTP request headers
        string? effectiveSessionId = null;
        int effectiveTaskId = 0;
        string? effectiveStageId = null;

        if (retryCtx.Headers != null)
        {
            if (retryCtx.Headers.TryGetValues(LlmCorrelationHeaders.SessionId, out var sessionVals))
            {
                effectiveSessionId = sessionVals.FirstOrDefault();
            }
            else if (retryCtx.Headers.TryGetValues(OllamaRoutingHeaders.SessionId, out var routerSessionVals))
            {
                effectiveSessionId = routerSessionVals.FirstOrDefault();
            }

            if (retryCtx.Headers.TryGetValues(LlmCorrelationHeaders.TaskId, out var taskVals)
                && int.TryParse(taskVals.FirstOrDefault(), out var parsedTaskId))
            {
                effectiveTaskId = parsedTaskId;
            }

            if (retryCtx.Headers.TryGetValues(LlmCorrelationHeaders.StageId, out var stageVals))
            {
                effectiveStageId = stageVals.FirstOrDefault();
            }
        }

        // 2. Fallback to session-bound client's captured sessionId
        if (string.IsNullOrWhiteSpace(effectiveSessionId) && !string.IsNullOrWhiteSpace(sessionId))
        {
            effectiveSessionId = sessionId;
        }

        if (effectiveTaskId == 0 && !string.IsNullOrWhiteSpace(effectiveSessionId))
        {
            var (parsedId, parsedStage) = LlmCorrelationHeaders.ParseSessionId(effectiveSessionId);
            if (parsedId.HasValue) effectiveTaskId = parsedId.Value;
            if (!string.IsNullOrWhiteSpace(parsedStage) && string.IsNullOrWhiteSpace(effectiveStageId))
            {
                effectiveStageId = parsedStage;
            }
        }

        // 3. Fallback to active task from telemetry service
        if (effectiveTaskId == 0)
        {
            var activeTask = _telemetryService.GetActiveTask();
            if (activeTask != null)
            {
                effectiveTaskId = activeTask.TaskId;
                if (string.IsNullOrWhiteSpace(effectiveStageId) || effectiveStageId == LlmCorrelationHeaders.DefaultStageId)
                {
                    effectiveStageId = activeTask.CurrentStageId;
                }
            }
        }
        else if (string.IsNullOrWhiteSpace(effectiveStageId) || effectiveStageId == LlmCorrelationHeaders.DefaultStageId)
        {
            var matchedActiveTask = _telemetryService.GetActiveTask(effectiveTaskId);
            if (!string.IsNullOrWhiteSpace(matchedActiveTask?.CurrentStageId))
            {
                effectiveStageId = matchedActiveTask.CurrentStageId;
            }
        }

        if (string.IsNullOrWhiteSpace(effectiveSessionId))
        {
            effectiveSessionId = $"task-{effectiveTaskId}";
        }

        if (string.IsNullOrWhiteSpace(effectiveStageId))
        {
            effectiveStageId = LlmCorrelationHeaders.DefaultStageId;
        }

        _telemetryService.RecordLlmCallRetry(
            retryCtx,
            effectiveTaskId > 0 ? effectiveTaskId : null,
            effectiveStageId,
            effectiveSessionId);

        var endpointStr = retryCtx.RequestUri?.ToString() ?? _options.CurrentValue.EffectiveEndpoint;
        var statusOrError = retryCtx.StatusCode.HasValue
            ? $"HTTP {(int)retryCtx.StatusCode.Value} {retryCtx.StatusCode.Value} at {endpointStr}"
            : $"{retryCtx.ErrorMessage} at {endpointStr}";

        var message = $"Inference endpoint unreachable ({statusOrError}). Retrying attempt {retryCtx.Attempt}/{retryCtx.MaxRetries} in {Math.Round(retryCtx.Delay.TotalSeconds, 1)}s (elapsed {Math.Round(retryCtx.ElapsedDuration.TotalSeconds, 0)}s / {Math.Round(retryCtx.MaxDuration.TotalSeconds, 0)}s)...";

        var metadata = new Dictionary<string, object?>
        {
            [AgentActivityMetadataKeys.Attempt] = retryCtx.Attempt,
            [AgentActivityMetadataKeys.MaxRetries] = retryCtx.MaxRetries
        };

        var activityEvent = new AgentActivityEvent(
            effectiveSessionId,
            effectiveTaskId,
            effectiveStageId,
            AgentActivityKind.Notice,
            message,
            _timeProvider.GetUtcNow().UtcDateTime,
            metadata);

        await _activityStreamer.BroadcastAsync(activityEvent, cancellationToken);
    }

    /// <summary>
    /// Creates the provider-specific raw IChatClient instance (OllamaApiClient or OpenAIClient).
    /// </summary>
    protected abstract IChatClient CreateRawChatClient(
        LlmProviderOptions options,
        string effectiveModel,
        OllamaRoutingTarget routingTarget,
        string? sessionId,
        SocketsHttpHandler socketsHandler);

    private void OnRoutingOverrideChanged(MachineRoutingTargetOverride _) => InvalidateClientCache();

    protected virtual void OnLlmProviderOptionsChanged(LlmProviderOptions updatedOptions, string? name) =>
        InvalidateClientCache();

    protected void InvalidateClientCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        _clientCache.Clear();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;

        if (disposing)
        {
            _routingOverrideProvider.RoutingOverrideChanged -= OnRoutingOverrideChanged;
            Interlocked.Exchange(ref _llmOptionsSubscription, null)?.Dispose();
            foreach (var client in _clientCache.Values)
            {
                if (client is IDisposable d)
                {
                    d.Dispose();
                }
            }
            _clientCache.Clear();
            _sharedSocketsHandler.Dispose();
        }
    }
}

/// <summary>
/// Cohesive dependencies injected into <see cref="OllamaChatClientFactoryBase"/> for lazy catalog warmup
/// and automatic default model resolution while keeping constructor arity within limits.
/// </summary>
public sealed class OllamaChatClientDependencies
{
    public OllamaChatClientDependencies(
        IDefaultModelSelector defaultModelSelector,
        IOllamaModelCatalogWarmupCoordinator warmupCoordinator)
    {
        DefaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        WarmupCoordinator = warmupCoordinator ?? throw new ArgumentNullException(nameof(warmupCoordinator));
    }

    public IDefaultModelSelector DefaultModelSelector { get; }
    public IOllamaModelCatalogWarmupCoordinator WarmupCoordinator { get; }
}

/// <summary>
/// Common base for Ollama-based chat client factories (standalone and router).
/// </summary>
public abstract class OllamaChatClientFactoryBase : LlmChatClientFactoryBase
{
    private readonly IDefaultModelSelector _defaultModelSelector;
    private readonly IOllamaModelCatalogWarmupCoordinator _warmupCoordinator;
    private readonly object _optionsStateGate = new();
    private string _lastObservedEndpoint;
    private LlmProviderType _lastObservedProviderType;

    protected OllamaChatClientFactoryBase(
        IOptionsMonitor<LlmProviderOptions> options,
        ILoggerFactory loggerFactory,
        IOperationsTelemetryService telemetryService,
        IOperationsControlService operationsControlService,
        TimeProvider timeProvider,
        IOptions<LlmRetryPolicyOptions> retryOptions,
        IAgentActivityStreamer activityStreamer,
        IMachineRoutingOverrideProvider routingOverrideProvider,
        OllamaChatClientDependencies ollamaDependencies)
        : base(options, loggerFactory, telemetryService, operationsControlService, timeProvider, retryOptions, activityStreamer, routingOverrideProvider)
    {
        ArgumentNullException.ThrowIfNull(ollamaDependencies);
        _defaultModelSelector = ollamaDependencies.DefaultModelSelector;
        _warmupCoordinator = ollamaDependencies.WarmupCoordinator;
        var initialOptions = options.CurrentValue;
        _lastObservedEndpoint = NormalizeEndpointOrRaw(initialOptions.EffectiveEndpoint);
        _lastObservedProviderType = initialOptions.ProviderType;
    }

    public override Task EnsureModelCatalogWarmedAsync(CancellationToken cancellationToken = default) =>
        _warmupCoordinator.EnsureWarmedAsync(cancellationToken);

    protected override string? TryResolveEffectiveModelId(string? modelId, LlmProviderOptions options)
    {
        var explicitOrDefault = base.TryResolveEffectiveModelId(modelId, options);
        if (!string.IsNullOrWhiteSpace(explicitOrDefault))
        {
            return explicitOrDefault;
        }

        var discovered = _warmupCoordinator.GetDiscoveredModels();
        if (discovered.Count > 0)
        {
            var selected = _defaultModelSelector.SelectDefaultModel(discovered);
            if (selected != null && !string.IsNullOrWhiteSpace(selected.ModelId))
            {
                return selected.ModelId;
            }
        }

        return null;
    }

    protected override void OnLlmProviderOptionsChanged(LlmProviderOptions updatedOptions, string? name)
    {
        base.OnLlmProviderOptionsChanged(updatedOptions, name);

        var nextEndpoint = NormalizeEndpointOrRaw(updatedOptions.EffectiveEndpoint);
        var nextProviderType = updatedOptions.ProviderType;
        bool shouldClearCatalog;
        lock (_optionsStateGate)
        {
            shouldClearCatalog = !string.Equals(_lastObservedEndpoint, nextEndpoint, StringComparison.OrdinalIgnoreCase) ||
                                 _lastObservedProviderType != nextProviderType;
            _lastObservedEndpoint = nextEndpoint;
            _lastObservedProviderType = nextProviderType;
        }

        if (shouldClearCatalog)
        {
            _warmupCoordinator.InvalidateCache();
        }
    }

    private static string NormalizeEndpointOrRaw(string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? string.Empty : endpoint.Trim().TrimEnd('/');

    protected override IChatClient CreateRawChatClient(
        LlmProviderOptions options,
        string effectiveModel,
        OllamaRoutingTarget routingTarget,
        string? sessionId,
        SocketsHttpHandler socketsHandler)
    {
        var effectiveRetryOptions = CreateEffectiveRetryOptions(sessionId);

        return OllamaChatClientFactory.CreateOllama(
            options,
            effectiveModel,
            _loggerFactory.CreateLogger("OllamaApiClient"),
            _timeProvider,
            effectiveRetryOptions,
            routingTarget,
            socketsHandler,
            httpClient =>
            {
                ConfigureRouting(httpClient, routingTarget, sessionId);
                LlmCorrelationHeaders.Apply(httpClient, sessionId);
            },
            _operationsControlService);
    }

    /// <summary>Attaches the provider-specific routing/session headers to the client.</summary>
    protected abstract void ConfigureRouting(HttpClient httpClient, OllamaRoutingTarget routingTarget, string? sessionId);
}

/// <summary>Chat client factory for OllamaRouter: pins targets and sets the session id for affinity/KV cache.</summary>
public sealed class OllamaRouterChatClientFactory : OllamaChatClientFactoryBase
{
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private IDisposable? _securityOptionsSubscription;

    public OllamaRouterChatClientFactory(
        IOptionsMonitor<LlmProviderOptions> options,
        ILoggerFactory loggerFactory,
        IOperationsTelemetryService telemetryService,
        IOperationsControlService operationsControlService,
        TimeProvider timeProvider,
        IOptions<LlmRetryPolicyOptions> retryOptions,
        IAgentActivityStreamer activityStreamer,
        IMachineRoutingOverrideProvider routingOverrideProvider,
        IOptionsMonitor<SecurityOptions> securityOptions,
        OllamaChatClientDependencies ollamaDependencies)
        : base(options, loggerFactory, telemetryService, operationsControlService, timeProvider, retryOptions, activityStreamer, routingOverrideProvider, ollamaDependencies)
    {
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _securityOptionsSubscription = _securityOptions.OnChange(OnSecurityOptionsChanged);
    }

    protected override void ValidateBeforeCreateClient(LlmProviderOptions options, OllamaRoutingTarget effectiveRoutingTarget)
    {
        base.ValidateBeforeCreateClient(options, effectiveRoutingTarget);

        if (_securityOptions.CurrentValue.AirGappedMode && effectiveRoutingTarget == OllamaRoutingTarget.Cloud)
        {
            InvalidateClientCache();
            throw new AirGappedOperationException(
                "Air-Gapped mode (Security:AirGappedMode) prohibits OllamaRouter Cloud overflow dispatch (OllamaRoutingTarget.Cloud).");
        }
    }

    private void OnSecurityOptionsChanged(SecurityOptions options, string? _)
    {
        if (options.AirGappedMode)
        {
            InvalidateClientCache();
        }
    }

    protected override void ConfigureRouting(HttpClient httpClient, OllamaRoutingTarget routingTarget, string? sessionId) =>
        OllamaRoutingHeaders.Apply(httpClient, routingTarget, sessionId);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Exchange(ref _securityOptionsSubscription, null)?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Chat client factory for a standalone Ollama server: no router headers are sent.</summary>
public sealed class StandaloneOllamaChatClientFactory : OllamaChatClientFactoryBase
{
    public StandaloneOllamaChatClientFactory(
        IOptionsMonitor<LlmProviderOptions> options,
        ILoggerFactory loggerFactory,
        IOperationsTelemetryService telemetryService,
        IOperationsControlService operationsControlService,
        TimeProvider timeProvider,
        IOptions<LlmRetryPolicyOptions> retryOptions,
        IAgentActivityStreamer activityStreamer,
        IMachineRoutingOverrideProvider routingOverrideProvider,
        OllamaChatClientDependencies ollamaDependencies)
        : base(options, loggerFactory, telemetryService, operationsControlService, timeProvider, retryOptions, activityStreamer, routingOverrideProvider, ollamaDependencies)
    {
    }

    protected override void ConfigureRouting(HttpClient httpClient, OllamaRoutingTarget routingTarget, string? sessionId)
    {
        // Standalone Ollama has no routing or session-affinity concept.
    }
}
