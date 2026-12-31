using System.Diagnostics.CodeAnalysis;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Canonicalizes HTTP/HTTPS endpoint URLs used as scope keys for OpenAI-compatible API keys.
/// </summary>
public static class ApiKeyEndpointNormalizer
{
    private const string ChatCompletionsSuffix = "/chat/completions";
    private const string ModelsSuffix = "/models";
    private const string ApiV1Suffix = "/api/v1";
    private const string V1Suffix = "/v1";

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="uri"/> uses the <c>http</c> or <c>https</c> scheme.
    /// </summary>
    public static bool IsHttpOrHttps(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Attempts to canonicalize an OpenAI-compatible endpoint URL.
    /// Trims whitespace, lowercases scheme and host, omits default ports (80/443),
    /// strips trailing <c>/chat/completions</c> or <c>/models</c> resource suffixes and trailing path slashes,
    /// and removes userinfo, query strings, and fragments.
    /// </summary>
    public static bool TryNormalizeEndpoint(string? endpoint, [NotNullWhen(true)] out string? normalizedEndpoint)
    {
        normalizedEndpoint = null;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        var trimmed = endpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!IsHttpOrHttps(uri))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        var path = StripTrailingResourceSegments(uri.AbsolutePath);

        normalizedEndpoint = $"{scheme}://{host}{portPart}{path}";
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpoint"/> is a valid HTTP/HTTPS endpoint
    /// whose path does not yet terminate with a versioned OpenAI API segment (<c>/v1</c> or <c>/api/v1</c>).
    /// </summary>
    public static bool IsBareEndpoint(string? endpoint)
    {
        if (!TryNormalizeEndpoint(endpoint, out var canonical) ||
            !Uri.TryCreate(canonical, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return !path.EndsWith(V1Suffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Derives legacy un-normalized parent endpoint keys (e.g. root URL without <c>/v1</c> or <c>/api/v1</c>)
    /// for OS keyring fallback lookup when keys were stored prior to canonical base URL normalization.
    /// </summary>
    public static IReadOnlyList<string> GetLegacyFallbackEndpoints(string? normalizedEndpoint)
    {
        if (!TryNormalizeEndpoint(normalizedEndpoint, out var canonical) ||
            !Uri.TryCreate(canonical, UriKind.Absolute, out var uri))
        {
            return Array.Empty<string>();
        }

        var authority = $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}{(uri.IsDefaultPort ? string.Empty : $":{uri.Port}")}";
        var path = uri.AbsolutePath.TrimEnd('/');
        if (string.IsNullOrEmpty(path))
        {
            return Array.Empty<string>();
        }

        var fallbacks = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canonical };

        void AddFallbackPath(string fallbackPath)
        {
            var candidate = string.IsNullOrEmpty(fallbackPath)
                ? authority
                : $"{authority}{fallbackPath}";
            if (seen.Add(candidate))
            {
                fallbacks.Add(candidate);
            }
        }

        if (path.EndsWith(ApiV1Suffix, StringComparison.OrdinalIgnoreCase))
        {
            AddFallbackPath(path[..^ApiV1Suffix.Length]);
            AddFallbackPath(path[..^V1Suffix.Length]);
        }
        else if (path.EndsWith(V1Suffix, StringComparison.OrdinalIgnoreCase))
        {
            AddFallbackPath(path[..^V1Suffix.Length]);
        }

        return fallbacks;
    }

    private static string StripTrailingResourceSegments(string? absolutePath)
    {
        var path = (absolutePath ?? string.Empty).TrimEnd('/');
        while (path.Length > 0)
        {
            if (path.EndsWith(ChatCompletionsSuffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^ChatCompletionsSuffix.Length].TrimEnd('/');
                continue;
            }

            if (path.EndsWith(ModelsSuffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^ModelsSuffix.Length].TrimEnd('/');
                continue;
            }

            break;
        }

        return path;
    }

    /// <summary>
    /// Canonicalizes an OpenAI-compatible endpoint URL, failing fast with <see cref="ArgumentException"/>
    /// if the value is empty, whitespace, or not a valid HTTP/HTTPS absolute URI.
    /// </summary>
    public static string NormalizeEndpoint(string? endpoint)
    {
        if (!TryNormalizeEndpoint(endpoint, out var normalized))
        {
            throw new ArgumentException(
                "A valid HTTP or HTTPS OpenAI-compatible endpoint URL is required to scope API key credentials.",
                nameof(endpoint));
        }

        return normalized;
    }
}
