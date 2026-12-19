using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Provider-agnostic service for probing OpenAI-compatible endpoints (<c>/models</c>, <c>/v1/models</c>, <c>/api/v1/models</c>)
/// using live or unsaved configuration parameters without mutating the active allowlist cache.
/// </summary>
public sealed class OpenAiEndpointProbeService : IOpenAiEndpointProbeService
{
    internal static readonly TimeSpan OpenAiProbeTimeout = TimeSpan.FromSeconds(15);
    private const string BearerScheme = "Bearer";
    private const string OrganizationHeaderName = "OpenAI-Organization";
    private const string V1PathSuffix = "/v1";
    private const string ModelsPath = "models";
    private const string V1ModelsPath = "v1/models";
    private const string ApiV1ModelsPath = "api/v1/models";
    private const int MaxAsciiPrintable = 0x7E;

    private readonly HttpClient _httpClient;
    private readonly IApiKeySecretStore _secretStore;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly ILogger<OpenAiEndpointProbeService> _logger;

    public OpenAiEndpointProbeService(
        HttpClient httpClient,
        IApiKeySecretStore secretStore,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ILogger<OpenAiEndpointProbeService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<EndpointVerificationResult> ProbeEndpointAsync(
        OpenAiEndpointProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProbeAsync(
            _httpClient,
            _secretStore,
            _logger,
            request,
            fallbackBaseAddress: null,
            _securityOptions.CurrentValue.AirGappedMode,
            cancellationToken);
    }

    internal static Task<EndpointVerificationResult> ProbeAsync(
        HttpClient httpClient,
        IApiKeySecretStore secretStore,
        ILogger logger,
        OpenAiEndpointProbeRequest request,
        Uri? fallbackBaseAddress,
        bool airGappedMode,
        CancellationToken cancellationToken) =>
        ProbeAsync(httpClient, secretStore, logger, request, fallbackBaseAddress, OpenAiProbeTimeout, airGappedMode, cancellationToken);

    internal static async Task<EndpointVerificationResult> ProbeAsync(
        HttpClient httpClient,
        IApiKeySecretStore secretStore,
        ILogger logger,
        OpenAiEndpointProbeRequest request,
        Uri? fallbackBaseAddress,
        TimeSpan probeTimeout,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(request);

        var (baseUri, secretScopeEndpoint) = ResolveEndpointTarget(request.Endpoint, fallbackBaseAddress);
        if (baseUri == null)
        {
            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                ErrorMessage: "No valid endpoint URI configured for OpenAI-compatible provider.");
        }

        if (airGappedMode && !SecurityOptions.IsExplicitLoopbackHttpUri(baseUri))
        {
            logger.LogWarning(
                "Security:AirGappedMode blocked OpenAI-compatible endpoint probe to non-loopback URI {Endpoint}.",
                baseUri);
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(airGappedMode, baseUri, "probing OpenAI-compatible endpoints");
        }

        var sanitizedEndpoint = baseUri.AbsoluteUri.TrimEnd('/');
        var candidates = GetCandidateUris(baseUri).ToList();
        if (candidates.Count == 0)
        {
            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                ErrorMessage: "No valid endpoint URI configured for OpenAI-compatible provider.");
        }

        string? apiKey;
        if (!string.IsNullOrWhiteSpace(request.ApiKeyOverride))
        {
            apiKey = request.ApiKeyOverride.Trim();
        }
        else
        {
            try
            {
                var resolvedKey = secretStore.ResolveEffectiveOpenAiApiKey(secretScopeEndpoint);
                apiKey = string.IsNullOrWhiteSpace(resolvedKey) ? null : resolvedKey.Trim();
            }
            catch (SecretStoreException ex)
            {
                logger.LogWarning(ex, "Failed to read OpenAI-compatible API key from OS keyring for {Endpoint}", sanitizedEndpoint);
                return new EndpointVerificationResult(
                    IsSuccess: false,
                    IsDiscoveryImplemented: false,
                    ErrorMessage: ex.Message);
            }
        }

        if (!string.IsNullOrEmpty(apiKey) && !IsValidApiKeyHeaderValue(apiKey))
        {
            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                ErrorMessage: ApiKeySecretConstants.InvalidApiKeyFormatErrorMessage);
        }

        var trimmedOrgId = string.IsNullOrWhiteSpace(request.OrganizationId) ? null : request.OrganizationId.Trim();
        if (trimmedOrgId != null && !IsValidOrganizationHeaderValue(trimmedOrgId))
        {
            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                ErrorMessage: "Organization ID must not contain control characters, line breaks, or unsupported HTTP header characters.");
        }

        var defaultTokens = request.DefaultDiscoveredContextTokens > 0
            ? request.DefaultDiscoveredContextTokens
            : LlmProviderOptions.DefaultContextWindowTokens;

        var effectiveTimeout = probeTimeout > TimeSpan.Zero ? probeTimeout : OpenAiProbeTimeout;
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(effectiveTimeout);

        var anyValidEmptyDiscoveryResponse = false;
        string? firstEmptyDiscoveryBaseUrl = null;
        var notFoundOrUnimplementedCount = 0;
        var probedCount = 0;
        string? lastError = null;

        foreach (var uri in candidates)
        {
            try
            {
                probedCount++;
                using var httpRequest = CreateProbeRequest(uri, apiKey, trimmedOrgId);
                using var response = await httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(probeCts.Token);
                    if (OpenAiModelsResponseParser.TryParse(json, defaultTokens, out var discovered))
                    {
                        if (discovered.Count > 0)
                        {
                            var finalModels = ApplyAllowedModelsFilter(request.AllowedModels, defaultTokens, discovered);

                            return new EndpointVerificationResult(
                                IsSuccess: true,
                                IsDiscoveryImplemented: true,
                                DiscoveredCount: discovered.Count,
                                VerifiedModels: finalModels,
                                ResolvedBaseUrl: DeriveCanonicalBaseUrlFromModelsUri(uri));
                        }

                        // Candidate returned 200 OK with a recognized catalog payload containing 0 models; continue probing other candidates
                        anyValidEmptyDiscoveryResponse = true;
                        firstEmptyDiscoveryBaseUrl ??= DeriveCanonicalBaseUrlFromModelsUri(uri);
                        continue;
                    }

                    // Candidate returned 200 OK with HTML or unrecognized JSON shape; treat as non-catalog and continue probing
                    lastError = $"Remote endpoint returned HTTP {(int)response.StatusCode} {response.StatusCode} with an unrecognized model catalog payload at {uri}.";
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
                {
                    // Candidate path not found on this server, continue trying next candidate
                    notFoundOrUnimplementedCount++;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return new EndpointVerificationResult(
                        IsSuccess: false,
                        IsDiscoveryImplemented: false,
                        ErrorMessage: "Authentication failed (HTTP 401 Unauthorized). Verify your API key in Settings.");
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    return new EndpointVerificationResult(
                        IsSuccess: false,
                        IsDiscoveryImplemented: false,
                        ErrorMessage: "Access forbidden (HTTP 403 Forbidden). Verify your API key permissions and Organization ID.");
                }

                lastError = $"Remote endpoint returned HTTP {(int)response.StatusCode} {response.StatusCode} at {uri}.";
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                if (ex is OperationCanceledException)
                {
                    logger.LogDebug(ex, "Probe timed out for URI {Uri} after {TimeoutSeconds}s", uri, effectiveTimeout.TotalSeconds);
                    lastError = $"Connection timed out at {uri} after {effectiveTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s.";
                    break;
                }

                logger.LogDebug(ex, "Probe failed for URI {Uri}", uri);
                lastError = $"Connection failed at {uri}: {ex.Message}";
            }
        }

        // Case 1: At least one candidate endpoint returned 200 OK with a recognized catalog payload, but 0 models were discovered across all candidates
        if (anyValidEmptyDiscoveryResponse)
        {
            var resolvedEmptyBaseUrl = firstEmptyDiscoveryBaseUrl ?? sanitizedEndpoint;
            var manual = GetManualAllowedModels(request.AllowedModels, defaultTokens);
            if (manual.Count > 0)
            {
                return new EndpointVerificationResult(
                    IsSuccess: true,
                    IsDiscoveryImplemented: true,
                    DiscoveredCount: 0,
                    VerifiedModels: manual,
                    WarningMessage: "Remote endpoint returned 0 models. Configured manual models are active.",
                    ResolvedBaseUrl: resolvedEmptyBaseUrl);
            }

            return new EndpointVerificationResult(
                IsSuccess: true,
                IsDiscoveryImplemented: true,
                DiscoveredCount: 0,
                VerifiedModels: [],
                WarningMessage: "Remote endpoint implements model discovery (HTTP 200) but returned 0 available models.",
                ResolvedBaseUrl: resolvedEmptyBaseUrl);
        }

        // Case 2: All probed candidates returned 404 Not Found or 501 Not Implemented
        if (probedCount > 0 && notFoundOrUnimplementedCount == probedCount)
        {
            var manual = GetManualAllowedModels(request.AllowedModels, defaultTokens);
            if (manual.Count > 0)
            {
                return new EndpointVerificationResult(
                    IsSuccess: true,
                    IsDiscoveryImplemented: false,
                    DiscoveredCount: 0,
                    VerifiedModels: manual,
                    WarningMessage: "Remote endpoint does not implement /api/v1/models (HTTP 404/501). Manual model configuration is active.",
                    ResolvedBaseUrl: sanitizedEndpoint);
            }

            return new EndpointVerificationResult(
                IsSuccess: false,
                IsDiscoveryImplemented: false,
                DiscoveredCount: 0,
                VerifiedModels: [],
                ErrorMessage: "The remote OpenAI-compatible endpoint does not implement /api/v1/models. Please manually configure allowed models and context window sizes under Settings.");
        }

        return new EndpointVerificationResult(
            IsSuccess: false,
            IsDiscoveryImplemented: false,
            ErrorMessage: lastError ?? $"Unable to reach endpoint {sanitizedEndpoint}");
    }

    internal static IReadOnlyList<AvailableModelInfo> GetManualAllowedModels(
        IReadOnlyList<OpenAiAllowedModel>? allowed,
        int defaultTokens)
    {
        if (allowed == null || allowed.Count == 0)
        {
            return Array.Empty<AvailableModelInfo>();
        }

        var effectiveDefaultTokens = defaultTokens > 0
            ? defaultTokens
            : LlmProviderOptions.DefaultContextWindowTokens;

        return allowed
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId))
            .Select(m => new AvailableModelInfo(
                ModelId: m.ModelId.Trim(),
                DisplayName: !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName.Trim() : m.ModelId.Trim(),
                ContextWindowTokens: m.ContextWindowTokens > 0 ? m.ContextWindowTokens : effectiveDefaultTokens,
                SizeBytes: null,
                ProviderType: LlmProviderType.OpenAiCompatible,
                SupportsReasoning: m.SupportsReasoning ?? ReasoningModelClassifier.IsReasoningModelName(m.ModelId),
                PromptCostPerMillion: m.PromptCostPerMillion,
                CompletionCostPerMillion: m.CompletionCostPerMillion,
                IsMoE: false,
                SupportsVision: m.SupportsVision ?? false,
                CachedInputCostPerMillion: m.CachedInputCostPerMillion))
            .ToList();
    }

    private static string DeriveCanonicalBaseUrlFromModelsUri(Uri modelsUri) =>
        ApiKeyEndpointNormalizer.TryNormalizeEndpoint(modelsUri.AbsoluteUri, out var resolved)
            ? resolved
            : modelsUri.AbsoluteUri.TrimEnd('/');

    private static (Uri? BaseUri, string? SecretScopeEndpoint) ResolveEndpointTarget(
        string? endpoint,
        Uri? fallbackBaseAddress)
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var canonicalInput) &&
                TryCreateCleanHttpBaseUri(canonicalInput, out var cleanBaseUri))
            {
                return (cleanBaseUri, canonicalInput);
            }

            return (null, null);
        }

        if (fallbackBaseAddress != null &&
            fallbackBaseAddress.IsAbsoluteUri &&
            IsSupportedHttpScheme(fallbackBaseAddress) &&
            !string.IsNullOrWhiteSpace(fallbackBaseAddress.Host) &&
            ApiKeyEndpointNormalizer.TryNormalizeEndpoint(fallbackBaseAddress.AbsoluteUri, out var canonicalFallback) &&
            TryCreateCleanHttpBaseUri(canonicalFallback, out var cleanFallbackUri))
        {
            return (cleanFallbackUri, canonicalFallback);
        }

        return (null, null);
    }

    private static bool TryCreateCleanHttpBaseUri(string rawUri, out Uri? cleanBaseUri)
    {
        cleanBaseUri = null;
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var parsed) ||
            !IsSupportedHttpScheme(parsed) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            return false;
        }

        return TryNormalizeHttpBaseUri(parsed, out cleanBaseUri);
    }

    private static bool TryNormalizeHttpBaseUri(Uri parsed, out Uri? cleanBaseUri)
    {
        var normalizedString = $"{parsed.Scheme}://{parsed.Authority}{parsed.AbsolutePath.TrimEnd('/')}/";
        return Uri.TryCreate(normalizedString, UriKind.Absolute, out cleanBaseUri);
    }

    private static bool IsSupportedHttpScheme(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidApiKeyHeaderValue(string apiKey)
    {
        foreach (var c in apiKey)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c > MaxAsciiPrintable)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidOrganizationHeaderValue(string organizationId)
    {
        foreach (var c in organizationId)
        {
            if (char.IsControl(c) || c > MaxAsciiPrintable)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<Uri> GetCandidateUris(Uri baseUri)
    {
        // Ensure baseUri ends with a trailing slash so relative Uri constructor doesn't strip the final path segment
        if (!baseUri.AbsoluteUri.EndsWith('/'))
        {
            baseUri = new Uri(baseUri.AbsoluteUri + "/");
        }

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = baseUri.AbsolutePath.TrimEnd('/');
        bool endsWithV1 = path.EndsWith(V1PathSuffix, StringComparison.OrdinalIgnoreCase);

        if (endsWithV1)
        {
            // Base URL already includes /v1 (e.g. https://api.openai.com/v1/ or https://openrouter.ai/api/v1/)
            var u1 = new Uri(baseUri, ModelsPath);
            if (distinct.Add(u1.AbsoluteUri)) yield return u1;
        }
        else
        {
            // Base URL is root (e.g. http://localhost:1234/ or http://localhost:8000/)
            var u1 = new Uri(baseUri, V1ModelsPath);
            if (distinct.Add(u1.AbsoluteUri)) yield return u1;

            var u2 = new Uri(baseUri, ApiV1ModelsPath);
            if (distinct.Add(u2.AbsoluteUri)) yield return u2;

            var u3 = new Uri(baseUri, ModelsPath);
            if (distinct.Add(u3.AbsoluteUri)) yield return u3;
        }

        // Absolute paths relative to root authority
        if (Uri.TryCreate(baseUri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute, out var authorityBase))
        {
            var uAuth1 = new Uri(authorityBase, ApiV1ModelsPath);
            if (distinct.Add(uAuth1.AbsoluteUri)) yield return uAuth1;

            var uAuth2 = new Uri(authorityBase, V1ModelsPath);
            if (distinct.Add(uAuth2.AbsoluteUri)) yield return uAuth2;

            var uAuth3 = new Uri(authorityBase, ModelsPath);
            if (distinct.Add(uAuth3.AbsoluteUri)) yield return uAuth3;
        }
    }

    private static HttpRequestMessage CreateProbeRequest(Uri requestUri, string? apiKey, string? organizationId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, apiKey);
        }

        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            request.Headers.TryAddWithoutValidation(OrganizationHeaderName, organizationId);
        }

        return request;
    }

    private static IReadOnlyList<AvailableModelInfo> ApplyAllowedModelsFilter(
        IReadOnlyList<OpenAiAllowedModel>? allowed,
        int defaultTokens,
        IReadOnlyList<AvailableModelInfo> discovered)
    {
        var validAllowed = allowed?.Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId)).ToList();
        if (validAllowed == null || validAllowed.Count == 0)
        {
            return discovered;
        }

        var result = new List<AvailableModelInfo>();
        foreach (var m in validAllowed)
        {
            var trimmedId = m.ModelId.Trim();

            var matched = discovered.FirstOrDefault(d => string.Equals(d.ModelId, trimmedId, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                result.Add(new AvailableModelInfo(
                    ModelId: matched.ModelId,
                    DisplayName: !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName.Trim() : matched.DisplayName,
                    ContextWindowTokens: m.ContextWindowTokens > 0 ? m.ContextWindowTokens : (matched.ContextWindowTokens ?? defaultTokens),
                    SizeBytes: matched.SizeBytes,
                    ProviderType: LlmProviderType.OpenAiCompatible,
                    SupportsReasoning: m.SupportsReasoning ?? matched.SupportsReasoning,
                    PromptCostPerMillion: m.PromptCostPerMillion ?? matched.PromptCostPerMillion,
                    CompletionCostPerMillion: m.CompletionCostPerMillion ?? matched.CompletionCostPerMillion,
                    IsMoE: matched.IsMoE,
                    SupportsVision: m.SupportsVision ?? matched.SupportsVision,
                    SupportsTextInput: matched.SupportsTextInput,
                    SupportsTextOutput: matched.SupportsTextOutput,
                    SupportsTools: matched.SupportsTools,
                    CachedInputCostPerMillion: m.CachedInputCostPerMillion ?? matched.CachedInputCostPerMillion));
            }
            else
            {
                result.Add(new AvailableModelInfo(
                    ModelId: trimmedId,
                    DisplayName: !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName.Trim() : trimmedId,
                    ContextWindowTokens: m.ContextWindowTokens > 0 ? m.ContextWindowTokens : defaultTokens,
                    SizeBytes: null,
                    ProviderType: LlmProviderType.OpenAiCompatible,
                    SupportsReasoning: m.SupportsReasoning ?? ReasoningModelClassifier.IsReasoningModelName(trimmedId),
                    PromptCostPerMillion: m.PromptCostPerMillion,
                    CompletionCostPerMillion: m.CompletionCostPerMillion,
                    IsMoE: false,
                    SupportsVision: m.SupportsVision ?? false,
                    CachedInputCostPerMillion: m.CachedInputCostPerMillion));
            }
        }

        return result;
    }
}
