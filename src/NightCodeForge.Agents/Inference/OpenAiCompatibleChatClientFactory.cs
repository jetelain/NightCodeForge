using System.ClientModel;
using System.ClientModel.Primitives;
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
using OpenAI;
using OpenAI.Chat;
using Pmad.AI;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Cohesive OpenAI-compatible dependencies injected into <see cref="OpenAiCompatibleChatClientFactory"/>.
/// </summary>
public sealed class OpenAiChatClientDependencies
{
    public OpenAiChatClientDependencies(
        IOpenAiModelAllowlistCache allowlistCache,
        IDefaultModelSelector defaultModelSelector,
        IApiKeySecretStore secretStore,
        IOpenAiCallCostCalculator callCostCalculator,
        IOpenAiSessionUsageStore sessionUsageStore,
        IOpenAiAllowlistWarmupCoordinator allowlistWarmupCoordinator,
        IOptionsMonitor<SecurityOptions> securityOptions)
    {
        AllowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        DefaultModelSelector = defaultModelSelector ?? throw new ArgumentNullException(nameof(defaultModelSelector));
        SecretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        CallCostCalculator = callCostCalculator ?? throw new ArgumentNullException(nameof(callCostCalculator));
        SessionUsageStore = sessionUsageStore ?? throw new ArgumentNullException(nameof(sessionUsageStore));
        AllowlistWarmupCoordinator = allowlistWarmupCoordinator ?? throw new ArgumentNullException(nameof(allowlistWarmupCoordinator));
        SecurityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
    }

    public IOpenAiModelAllowlistCache AllowlistCache { get; }
    public IDefaultModelSelector DefaultModelSelector { get; }
    public IApiKeySecretStore SecretStore { get; }
    public IOpenAiCallCostCalculator CallCostCalculator { get; }
    public IOpenAiSessionUsageStore SessionUsageStore { get; }
    public IOpenAiAllowlistWarmupCoordinator AllowlistWarmupCoordinator { get; }
    public IOptionsMonitor<SecurityOptions> SecurityOptions { get; }
}

/// <summary>
/// Chat client factory for OpenAI-compatible inference endpoints (vLLM, LM Studio, OpenRouter, DeepSeek, OpenAI).
/// Validates models synchronously against the allowlist cache and manual model configuration before construction,
/// resolves endpoint-scoped API keys via <see cref="IApiKeySecretStore"/> (with <c>OPENAI_API_KEY</c> fallback),
/// evicts cached session-less clients on credential change, and enforces clean header hygiene.
/// </summary>
public sealed class OpenAiCompatibleChatClientFactory : LlmChatClientFactoryBase
{
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly IDefaultModelSelector _defaultModelSelector;
    private readonly IApiKeySecretStore _secretStore;
    private readonly IOpenAiCallCostCalculator _callCostCalculator;
    private readonly IOpenAiSessionUsageStore _sessionUsageStore;
    private readonly IOpenAiAllowlistWarmupCoordinator _allowlistWarmupCoordinator;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly object _optionsStateGate = new();
    private string _lastObservedEndpoint;
    private LlmProviderType _lastObservedProviderType;
    private IReadOnlyList<OpenAiAllowedModel> _lastObservedAllowedModels;
    private IDisposable? _securityOptionsSubscription;
    private IDisposable? _openAiOptionsSubscription;

    public OpenAiCompatibleChatClientFactory(
        IOptionsMonitor<LlmProviderOptions> options,
        ILoggerFactory loggerFactory,
        IOperationsTelemetryService telemetryService,
        IOperationsControlService operationsControlService,
        TimeProvider timeProvider,
        IOptions<LlmRetryPolicyOptions> retryOptions,
        IAgentActivityStreamer activityStreamer,
        IMachineRoutingOverrideProvider routingOverrideProvider,
        OpenAiChatClientDependencies openAiDependencies)
        : base(options, loggerFactory, telemetryService, operationsControlService, timeProvider, retryOptions, activityStreamer, routingOverrideProvider)
    {
        ArgumentNullException.ThrowIfNull(openAiDependencies);
        _allowlistCache = openAiDependencies.AllowlistCache;
        _defaultModelSelector = openAiDependencies.DefaultModelSelector;
        _secretStore = openAiDependencies.SecretStore;
        _callCostCalculator = openAiDependencies.CallCostCalculator;
        _sessionUsageStore = openAiDependencies.SessionUsageStore;
        _allowlistWarmupCoordinator = openAiDependencies.AllowlistWarmupCoordinator;
        _securityOptions = openAiDependencies.SecurityOptions;
        var initialOptions = options.CurrentValue;
        _lastObservedEndpoint = NormalizeEndpointOrRaw(initialOptions.EffectiveEndpoint);
        _lastObservedProviderType = initialOptions.ProviderType;
        _lastObservedAllowedModels = OpenAiModelAllowlistValidator.SnapshotAllowedModels(initialOptions.OpenAiCompatible?.AllowedModels);
        _secretStore.SecretChanged += OnSecretChanged;
        _securityOptionsSubscription = _securityOptions.OnChange(OnSecurityOptionsChanged);
        _openAiOptionsSubscription = _options.OnChange(OnOpenAiOptionsChanged);
    }

    public override async Task EnsureModelCatalogWarmedAsync(CancellationToken cancellationToken = default)
    {
        EnforceAirGappedPolicy(_options.CurrentValue);
        await _allowlistWarmupCoordinator.EnsureWarmedAsync(cancellationToken).ConfigureAwait(false);
    }

    private void OnOpenAiOptionsChanged(LlmProviderOptions updatedOptions, string? name)
    {
        var nextEndpoint = NormalizeEndpointOrRaw(updatedOptions.EffectiveEndpoint);
        var nextProviderType = updatedOptions.ProviderType;
        var nextAllowedModels = OpenAiModelAllowlistValidator.SnapshotAllowedModels(updatedOptions.OpenAiCompatible?.AllowedModels);
        bool endpointOrProviderChanged;
        bool allowedModelsChanged;
        lock (_optionsStateGate)
        {
            endpointOrProviderChanged = !string.Equals(_lastObservedEndpoint, nextEndpoint, StringComparison.OrdinalIgnoreCase) ||
                                        _lastObservedProviderType != nextProviderType;
            allowedModelsChanged = !OpenAiModelAllowlistValidator.AreAllowedModelsEqual(_lastObservedAllowedModels, nextAllowedModels);
            _lastObservedEndpoint = nextEndpoint;
            _lastObservedProviderType = nextProviderType;
            _lastObservedAllowedModels = nextAllowedModels;
        }

        if (endpointOrProviderChanged)
        {
            _allowlistCache.SetDiscoveredModels(Array.Empty<AvailableModelInfo>());
            _allowlistCache.SetResolvedBaseUrl(null, null);
        }
        else if (allowedModelsChanged)
        {
            _allowlistCache.SetDiscoveredModels(Array.Empty<AvailableModelInfo>());
        }
    }

    protected override IOpenAiCallCostCalculator? CallCostCalculator => _callCostCalculator;
    protected override IOpenAiSessionUsageStore? SessionUsageStore => _sessionUsageStore;
    protected override string GetTelemetryEndpoint(LlmProviderOptions options) => ResolveEffectiveEndpoint(options);

    private void OnSecretChanged(object? sender, ApiKeySecretChangedEventArgs e)
    {
        if (e.Kind == ApiKeySecretKind.OpenAiCompatible)
        {
            InvalidateClientCache();
        }
    }

    private void OnSecurityOptionsChanged(SecurityOptions options, string? _)
    {
        if (options.AirGappedMode)
        {
            InvalidateClientCache();
        }
    }

    protected override void ValidateBeforeCreateClient(LlmProviderOptions options) =>
        EnforceAirGappedPolicy(options);

    private void EnforceAirGappedPolicy(LlmProviderOptions options)
    {
        if (!_securityOptions.CurrentValue.AirGappedMode)
        {
            return;
        }

        if (!SecurityOptions.IsExplicitLoopbackHttpUrl(options.EffectiveEndpoint))
        {
            InvalidateClientCache();
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(
                airGappedMode: true,
                options.EffectiveEndpoint,
                "creating OpenAI-compatible inference clients");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _secretStore.SecretChanged -= OnSecretChanged;
            Interlocked.Exchange(ref _securityOptionsSubscription, null)?.Dispose();
            Interlocked.Exchange(ref _openAiOptionsSubscription, null)?.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override string ResolveEffectiveModelId(string? modelId, LlmProviderOptions options) =>
        TryResolveEffectiveModelId(modelId, options) ?? throw new ModelNotConfiguredException(LlmProviderType.OpenAiCompatible);

    protected override string? TryResolveEffectiveModelId(string? modelId, LlmProviderOptions options)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            return modelId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.DefaultModelId))
        {
            return options.DefaultModelId.Trim();
        }

        return OpenAiModelAllowlistValidator.SelectAutoDefaultModelId(options, _allowlistCache, _defaultModelSelector);
    }

    protected override IChatClient CreateRawChatClient(
        LlmProviderOptions options,
        string effectiveModel,
        OllamaRoutingTarget routingTarget,
        string? sessionId,
        SocketsHttpHandler socketsHandler)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(effectiveModel);

        // 0. Enforce air-gap policy before allowlist or keyring lookups
        EnforceAirGappedPolicy(options);

        // 1. Fail-fast allowlist check
        OpenAiModelAllowlistValidator.ValidateModelAllowed(options, _allowlistCache, effectiveModel);

        // 2. Resolve endpoint-scoped key from OS keyring (or OPENAI_API_KEY env fallback);
        //    ApiKeyCredential throws ArgumentException on null/empty strings, so unauthenticated
        //    local endpoints (LM Studio, local vLLM) fall back to KnownDefaultModels.LocalAuthBypassKey.
        var normalizedEndpoint = ResolveEffectiveEndpoint(options);
        var resolvedKey = _secretStore.ResolveEffectiveOpenAiApiKey(normalizedEndpoint);
        var apiKey = !string.IsNullOrWhiteSpace(resolvedKey)
            ? resolvedKey
            : KnownDefaultModels.LocalAuthBypassKey;

        // 3. Pipeline transport using shared SocketsHttpHandler and TransientHttpErrorRetryHandler
        var effectiveRetryOptions = CreateEffectiveRetryOptions(sessionId);
        var timeoutMinutes = Math.Max(1, options.RequestTimeoutMinutes);
        effectiveRetryOptions.PerAttemptTimeout ??= TimeSpan.FromMinutes(timeoutMinutes);

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(normalizedEndpoint.TrimEnd('/') + "/"),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = effectiveRetryOptions.PerAttemptTimeout.HasValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(timeoutMinutes)
        };

        if (!string.IsNullOrWhiteSpace(options.OpenAiCompatible?.OrganizationId))
        {
            clientOptions.OrganizationId = options.OpenAiCompatible.OrganizationId.Trim();
        }

        var retryHandler = new TransientHttpErrorRetryHandler(
            socketsHandler,
            _loggerFactory.CreateLogger("OpenAiApiClient"),
            _timeProvider,
            effectiveRetryOptions,
            _operationsControlService);

        var httpClient = new HttpClient(retryHandler, disposeHandler: false)
        {
            Timeout = effectiveRetryOptions.PerAttemptTimeout.HasValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(timeoutMinutes)
        };

        // Suppress internal X-NCF-* correlation headers on external non-loopback endpoints;
        // retry notices preserve correlation via LlmChatClientFactoryBase's captured sessionId fallback.
        if (ShouldAttachCorrelationHeaders(normalizedEndpoint))
        {
            LlmCorrelationHeaders.Apply(httpClient, sessionId);
        }

        // Strict header hygiene: suppress X-OllamaRouter-* headers
        clientOptions.Transport = new HttpClientPipelineTransport(httpClient);

        var openAiClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
        var rawChatClient = openAiClient.GetChatClient(effectiveModel).AsIChatClient();
        return new ChatClientBuilder(rawChatClient)
            .UseOpenAiReasoningNormalization()
            .Build();
    }

    internal static bool ShouldAttachCorrelationHeaders(string? normalizedEndpoint) =>
        SecurityOptions.IsExplicitLoopbackHttpUrl(normalizedEndpoint);

    private string ResolveEffectiveEndpoint(LlmProviderOptions options)
    {
        var configuredEndpoint = NormalizeEndpointOrRaw(options.EffectiveEndpoint);
        var resolvedBaseUrl = _allowlistCache.GetResolvedBaseUrl(configuredEndpoint);
        return !string.IsNullOrWhiteSpace(resolvedBaseUrl)
            ? NormalizeEndpointOrRaw(resolvedBaseUrl)
            : configuredEndpoint;
    }

    private static string NormalizeEndpointOrRaw(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return string.Empty;
        }

        return ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalized)
            ? normalized
            : endpoint.Trim().TrimEnd('/');
    }
}
