using Microsoft.Extensions.Caching.Memory;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.Reasoning;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Singleton in-memory cache for discovered model context windows backed by <see cref="IMemoryCache"/>.
/// </summary>
public class LlmContextWindowCache : ILlmContextWindowCache
{
    public static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromMinutes(15);

    private const string KeyPrefix = "llm-ctx-window:";
    private const string ArchitecturalKeyPrefix = "llm-arch-ctx:";
    private const string ThinkingKeyPrefix = "llm-thinking-cap:";
    private const string VisionKeyPrefix = "llm-vision-cap:";
    private readonly IMemoryCache _memoryCache;

    private sealed record ArchitecturalContextEntry(int ArchitecturalTokens, int AppliedCeilingTokens);

    public LlmContextWindowCache(IMemoryCache memoryCache)
    {
        _memoryCache = memoryCache ?? throw new ArgumentNullException(nameof(memoryCache));
    }

    public bool TryGetContextWindow(string modelName, out int tokens)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            tokens = 0;
            return false;
        }

        var key = BuildKey(modelName);
        if (_memoryCache.TryGetValue(key, out int value) && value > 0)
        {
            tokens = value;
            return true;
        }

        tokens = 0;
        return false;
    }

    public void SetContextWindow(string modelName, int tokens)
    {
        if (string.IsNullOrWhiteSpace(modelName) || tokens <= 0)
        {
            return;
        }

        var key = BuildKey(modelName);
        _memoryCache.Set(key, tokens, CreateEntryOptions());
        _memoryCache.Remove(BuildArchitecturalKey(modelName));
    }

    public void SetArchitecturalContextWindow(string modelName, int effectiveTokens, int architecturalTokens, int appliedCeilingTokens)
    {
        if (string.IsNullOrWhiteSpace(modelName) || effectiveTokens <= 0)
        {
            return;
        }

        _memoryCache.Set(BuildKey(modelName), effectiveTokens, CreateEntryOptions());
        if (architecturalTokens > 0 && appliedCeilingTokens > 0)
        {
            _memoryCache.Set(
                BuildArchitecturalKey(modelName),
                new ArchitecturalContextEntry(architecturalTokens, appliedCeilingTokens),
                CreateEntryOptions());
        }
    }

    public bool TryGetContextWindowDetails(string modelName, out int tokens, out int? architecturalTokens, out int? appliedCeilingTokens)
    {
        architecturalTokens = null;
        appliedCeilingTokens = null;
        if (!TryGetContextWindow(modelName, out tokens))
        {
            return false;
        }

        if (_memoryCache.TryGetValue(BuildArchitecturalKey(modelName), out ArchitecturalContextEntry? entry) && entry != null)
        {
            architecturalTokens = entry.ArchitecturalTokens;
            appliedCeilingTokens = entry.AppliedCeilingTokens;
        }

        return true;
    }

    public bool TryGetThinkingCapability(string modelName, out ModelThinkingCapability capability)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            capability = ModelThinkingCapability.None;
            return false;
        }

        var key = BuildThinkingKey(modelName);
        if (_memoryCache.TryGetValue(key, out ModelThinkingCapability? value) && value != null)
        {
            capability = value;
            return true;
        }

        capability = ModelThinkingCapability.None;
        return false;
    }

    public void SetThinkingCapability(string modelName, ModelThinkingCapability capability)
    {
        if (string.IsNullOrWhiteSpace(modelName) || capability == null)
        {
            return;
        }

        var key = BuildThinkingKey(modelName);
        _memoryCache.Set(key, capability, CreateEntryOptions());
    }

    public bool TryGetVisionCapability(string modelName, out bool supportsVision)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            supportsVision = false;
            return false;
        }

        var key = BuildVisionKey(modelName);
        if (_memoryCache.TryGetValue(key, out bool value))
        {
            supportsVision = value;
            return true;
        }

        supportsVision = false;
        return false;
    }

    public void SetVisionCapability(string modelName, bool supportsVision)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return;
        }

        var key = BuildVisionKey(modelName);
        _memoryCache.Set(key, supportsVision, CreateEntryOptions());
    }

    private static MemoryCacheEntryOptions CreateEntryOptions() => new()
    {
        AbsoluteExpirationRelativeToNow = DefaultEntryTtl
    };

    private static string BuildKey(string modelName) => $"{KeyPrefix}{modelName.Trim().ToLowerInvariant()}";

    private static string BuildArchitecturalKey(string modelName) => $"{ArchitecturalKeyPrefix}{modelName.Trim().ToLowerInvariant()}";

    private static string BuildThinkingKey(string modelName) => $"{ThinkingKeyPrefix}{modelName.Trim().ToLowerInvariant()}";

    private static string BuildVisionKey(string modelName) => $"{VisionKeyPrefix}{modelName.Trim().ToLowerInvariant()}";
}
