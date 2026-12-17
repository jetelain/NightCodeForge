using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Web.Services;

public sealed record GatewayReadinessWarning(
    string Title,
    string Message,
    string ActionLabel,
    string ActionHref);

public interface IGatewayReadinessUiService
{
    Task<GatewayReadinessWarning?> CheckReadinessAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Evaluates active LLM gateway readiness for Home and Ideation without blocking page navigation
/// on slow HTTP probes or unconfigured remote OpenAI endpoints.
/// </summary>
public sealed class GatewayReadinessUiService : IGatewayReadinessUiService
{
    public const string SettingsHref = "/settings";
    public static readonly TimeSpan StatusProbeTimeout = TimeSpan.FromSeconds(2.5);
    public static readonly TimeSpan OpenAiStatusProbeTimeout = TimeSpan.FromSeconds(15);

    private readonly ILlmGatewayService _gatewayService;
    private readonly IOptionsMonitor<LlmProviderOptions> _llmOptions;
    private readonly IApiKeySettingsUiService _apiKeySettingsUi;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;
    private readonly ILogger<GatewayReadinessUiService> _logger;

    public GatewayReadinessUiService(
        ILlmGatewayService gatewayService,
        IOptionsMonitor<LlmProviderOptions> llmOptions,
        IApiKeySettingsUiService apiKeySettingsUi,
        IOpenAiModelAllowlistCache allowlistCache,
        ILogger<GatewayReadinessUiService> logger)
    {
        _gatewayService = gatewayService ?? throw new ArgumentNullException(nameof(gatewayService));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _apiKeySettingsUi = apiKeySettingsUi ?? throw new ArgumentNullException(nameof(apiKeySettingsUi));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<GatewayReadinessWarning?> CheckReadinessAsync(CancellationToken cancellationToken = default)
    {
        if (_gatewayService.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            return await CheckOpenAiCompatibleReadinessAsync(cancellationToken).ConfigureAwait(false);
        }

        return await CheckOllamaFamilyReadinessAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<GatewayReadinessWarning?> CheckOpenAiCompatibleReadinessAsync(CancellationToken cancellationToken)
    {
        var options = _llmOptions.CurrentValue;
        var endpoint = options.OpenAiCompatible?.Endpoint?.Trim() ?? string.Empty;

        if (!ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out _) ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
        {
            return new GatewayReadinessWarning(
                Title: "OpenAI-Compatible Endpoint Not Configured",
                Message: "Configure a valid OpenAI-compatible endpoint URL in Settings before starting inference or Ideation chat.",
                ActionLabel: "⚙️ Configure in Settings",
                ActionHref: SettingsHref);
        }

        if (!PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(endpointUri))
        {
            bool hasApiKey;
            try
            {
                var credStatus = _apiKeySettingsUi.GetOpenAiCredentialStatus(endpoint);
                hasApiKey = credStatus.HasKeyringEntry || credStatus.HasEnvironmentFallback;
            }
            catch (SecretStoreException ex)
            {
                _logger.LogWarning(ex, "Failed to inspect OpenAI-compatible API key status for {Endpoint}.", endpoint);
                hasApiKey = false;
            }

            if (!hasApiKey)
            {
                return new GatewayReadinessWarning(
                    Title: "OpenAI-Compatible API Key Missing",
                    Message: $"No API key is configured for remote endpoint '{endpoint}'. Add an API key in Settings (or set {ApiKeySecretConstants.OpenAiApiKeyEnvironmentVariable}) before running inference.",
                    ActionLabel: "⚙️ Configure in Settings",
                    ActionHref: SettingsHref);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(OpenAiStatusProbeTimeout);

        try
        {
            var status = await _gatewayService.GetGatewayStatusAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!status.IsConnected)
            {
                var hasManualAllowedModels = options.OpenAiCompatible?.AllowedModels?
                    .Any(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)) == true;
                var hasDiscoveredModels = _allowlistCache.GetDiscoveredModels().Count > 0;

                if (!hasManualAllowedModels && !hasDiscoveredModels)
                {
                    return new GatewayReadinessWarning(
                        Title: "OpenAI-Compatible Gateway Unverified",
                        Message: $"No discovered or manual models are available for '{endpoint}'. Test your connection or configure allowed models in Settings.",
                        ActionLabel: "⚙️ Configure in Settings",
                        ActionHref: SettingsHref);
                }

                return new GatewayReadinessWarning(
                    Title: "OpenAI-Compatible Gateway Offline",
                    Message: $"OpenAI-compatible gateway at '{endpoint}' is not ready. Verify your endpoint and credentials in Settings.",
                    ActionLabel: "⚙️ Configure in Settings",
                    ActionHref: SettingsHref);
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gateway readiness probe failed for {ProviderType} at {Endpoint}.", _gatewayService.ProviderType, endpoint);
            return new GatewayReadinessWarning(
                Title: "OpenAI-Compatible Gateway Unreachable",
                Message: $"Could not verify OpenAI-compatible gateway readiness at '{endpoint}'. Check Settings.",
                ActionLabel: "⚙️ Configure in Settings",
                ActionHref: SettingsHref);
        }
    }

    private async Task<GatewayReadinessWarning?> CheckOllamaFamilyReadinessAsync(CancellationToken cancellationToken)
    {
        var providerLabel = _gatewayService.ProviderType == LlmProviderType.OllamaRouter
            ? "OllamaRouter"
            : "Standalone Ollama";
        var configuredEndpoint = _llmOptions.CurrentValue.EffectiveEndpoint;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(StatusProbeTimeout);

        try
        {
            var status = await _gatewayService.GetGatewayStatusAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!status.IsConnected)
            {
                var endpointText = string.IsNullOrWhiteSpace(status.BaseUrl)
                    ? configuredEndpoint
                    : status.BaseUrl;
                return new GatewayReadinessWarning(
                    Title: $"{providerLabel} Gateway Offline",
                    Message: $"Could not reach {providerLabel} at '{endpointText}'. Start the inference gateway or verify your endpoint in Settings before running tasks or chat.",
                    ActionLabel: "⚙️ Gateway Settings",
                    ActionHref: SettingsHref);
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gateway readiness probe failed for {ProviderType} at {Endpoint}.", _gatewayService.ProviderType, configuredEndpoint);
            return new GatewayReadinessWarning(
                Title: $"{providerLabel} Gateway Unreachable",
                Message: $"Could not verify {providerLabel} readiness at '{configuredEndpoint}'. Start the gateway or check Settings.",
                ActionLabel: "⚙️ Gateway Settings",
                ActionHref: SettingsHref);
        }
    }
}
