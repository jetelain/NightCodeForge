using System;
using System.Collections.Generic;
using System.Linq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Thread-safe in-memory cache storing models discovered from an OpenAI-compatible endpoint.
/// Uses an atomic reference swap on updates so concurrent readers never observe a cleared or partial cache.
/// </summary>
public class OpenAiModelAllowlistCache : IOpenAiModelAllowlistCache
{
    private sealed record ResolvedBaseUrlEntry(string ConfiguredEndpoint, string ResolvedBaseUrl);

    private volatile IReadOnlyDictionary<string, AvailableModelInfo> _models =
        new Dictionary<string, AvailableModelInfo>(StringComparer.OrdinalIgnoreCase);
    private volatile ResolvedBaseUrlEntry? _resolvedBaseUrl;

    public bool IsModelAllowed(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        return _models.ContainsKey(modelId.Trim());
    }

    public bool TryGetModel(string modelId, out AvailableModelInfo? modelInfo)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            modelInfo = null;
            return false;
        }

        return _models.TryGetValue(modelId.Trim(), out modelInfo);
    }

    public void SetDiscoveredModels(IEnumerable<AvailableModelInfo> discoveredModels)
    {
        ArgumentNullException.ThrowIfNull(discoveredModels);

        var next = new Dictionary<string, AvailableModelInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in discoveredModels)
        {
            if (model != null && !string.IsNullOrWhiteSpace(model.ModelId))
            {
                var trimmedId = model.ModelId.Trim();
                var normalized = model.ModelId == trimmedId ? model : model with { ModelId = trimmedId };
                next[trimmedId] = normalized;
            }
        }

        // Atomic reference swap: readers never observe an empty or partially populated dictionary.
        _models = next;
    }

    public IReadOnlyList<AvailableModelInfo> GetDiscoveredModels() =>
        _models.Values.ToList();

    public string? GetResolvedBaseUrl(string? configuredEndpoint)
    {
        var entry = _resolvedBaseUrl;
        if (entry == null || string.IsNullOrWhiteSpace(configuredEndpoint))
        {
            return null;
        }

        var normalizedConfigured = NormalizeEndpointOrRaw(configuredEndpoint);
        return string.Equals(entry.ConfiguredEndpoint, normalizedConfigured, StringComparison.OrdinalIgnoreCase)
            ? entry.ResolvedBaseUrl
            : null;
    }

    public void SetResolvedBaseUrl(string? configuredEndpoint, string? resolvedBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(configuredEndpoint) || string.IsNullOrWhiteSpace(resolvedBaseUrl))
        {
            _resolvedBaseUrl = null;
            return;
        }

        var normalizedConfigured = NormalizeEndpointOrRaw(configuredEndpoint);
        var normalizedResolved = NormalizeEndpointOrRaw(resolvedBaseUrl);
        if (string.IsNullOrEmpty(normalizedConfigured) || string.IsNullOrEmpty(normalizedResolved))
        {
            _resolvedBaseUrl = null;
            return;
        }

        _resolvedBaseUrl = new ResolvedBaseUrlEntry(normalizedConfigured, normalizedResolved);
    }

    private static string NormalizeEndpointOrRaw(string endpoint) =>
        ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalized)
            ? normalized
            : endpoint.Trim().TrimEnd('/');
}
