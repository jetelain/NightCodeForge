using Microsoft.Extensions.Options;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Connection settings of the configured LLM inference endpoint (standalone Ollama or OllamaRouter).
/// Bound by key name from the <c>LlmProvider</c> configuration section, the single source of truth
/// shared with the chat client factory.
/// </summary>
public class LlmEndpointOptions
{
    public const string DefaultEndpoint = "http://localhost:11434";
    public const int DefaultContextWindowTokens = 32768;
    public const double DefaultRequestTimeoutMinutes = 10;
    public const double MinRequestTimeoutMinutes = 1;
    public const double MaxRequestTimeoutMinutes = 35_791;

    /// <summary>Base HTTP/HTTPS endpoint of the Ollama or OllamaRouter server.</summary>
    public string Endpoint { get; set; } = DefaultEndpoint;

    /// <summary>Baseline context window (tokens) used when no model name is available to probe.</summary>
    public int ContextWindowTokens { get; set; } = DefaultContextWindowTokens;

    /// <summary>HTTP request timeout in minutes for long-running LLM endpoint operations such as JIT model preload.</summary>
    public double RequestTimeoutMinutes { get; set; } = DefaultRequestTimeoutMinutes;

    private string? _defaultModelId;
    private bool _hasExplicitDefaultModelId;

    /// <summary>Default model identifier configured in LlmProvider section.</summary>
    public string? DefaultModelId
    {
        get => _defaultModelId;
        set
        {
            _defaultModelId = value;
            _hasExplicitDefaultModelId = true;
        }
    }

    /// <summary>Legacy ModelId property forwarding to DefaultModelId for backwards compatibility.</summary>
    public string? ModelId
    {
        get => _defaultModelId;
        set
        {
            if (!_hasExplicitDefaultModelId)
            {
                _defaultModelId = value;
            }
        }
    }
}

/// <summary>Shared HTTP plumbing for services talking to the configured LLM endpoint.</summary>
internal static class LlmEndpointHttpClient
{
    /// <summary>
    /// Validates the configured endpoint and returns the initial endpoint URL without mutating
    /// <see cref="HttpClient.BaseAddress"/> on subsequent live option reloads.
    /// </summary>
    public static string Configure(HttpClient httpClient, IOptionsMonitor<LlmEndpointOptions> options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        var endpoint = options.CurrentValue.Endpoint;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("The LlmProvider endpoint must be configured.", nameof(options));
        }

        var trimmed = endpoint.Trim();
        if (httpClient.BaseAddress == null)
        {
            httpClient.BaseAddress = new Uri(trimmed.TrimEnd('/') + "/");
        }

        return trimmed;
    }

    public static string GetCurrentEndpoint(IOptionsMonitor<LlmEndpointOptions> options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var endpoint = options.CurrentValue?.Endpoint;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            return endpoint.Trim();
        }

        return httpClient?.BaseAddress?.AbsoluteUri.TrimEnd('/') ?? string.Empty;
    }

    public static Uri BuildRequestUri(
        IOptionsMonitor<LlmEndpointOptions> options,
        HttpClient httpClient,
        string relativePath)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var currentEndpoint = GetCurrentEndpoint(options, httpClient);
        if (string.IsNullOrWhiteSpace(currentEndpoint) ||
            !Uri.TryCreate(currentEndpoint.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException("The LlmProvider endpoint must be configured as an absolute HTTP/HTTPS URI.");
        }

        return new Uri(baseUri, relativePath.TrimStart('/'));
    }
}

/// <summary>Relative paths of the Ollama and OllamaRouter HTTP APIs.</summary>
internal static class OllamaApiPaths
{
    public const string Version = "api/version";
    public const string Tags = "api/tags";
    public const string Show = "api/show";
    public const string Ps = "api/ps";
    public const string Generate = "api/generate";
    public const string RouterInfo = "api/router/info";
    public const string RouterFleet = "api/router/fleet";
    public const string RouterModels = "api/router/models";
    public const string RouterRecommendations = "api/router/recommendations";
    public const string RouterVramReclaim = "api/router/vram/reclaim";
    public const string RouterSessionAffinityRelease = "api/router/sessions/affinity/release";
    public const string RouterMonitorSessionsPrefix = "api/router/monitor/sessions/";
    public const string PreloadSuffix = "preload";

    public static string RouterModelPreload(string modelName) => $"{RouterModels}/{Uri.EscapeDataString(modelName.Trim())}/{PreloadSuffix}";
}
