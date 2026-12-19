using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class LlmContextWindowCacheTests
{
    private sealed class FakeSystemClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void Constructor_HasSingleMemoryCacheParameter_WithNoOptionalParameters()
    {
        var constructors = typeof(LlmContextWindowCache).GetConstructors();
        var ctor = Assert.Single(constructors);
        var parameters = ctor.GetParameters();
        var param = Assert.Single(parameters);
        Assert.Equal(typeof(IMemoryCache), param.ParameterType);
        Assert.False(param.HasDefaultValue);
    }

    [Fact]
    public void Entries_ExpireAfterDefaultEntryTtl()
    {
        var clock = new FakeSystemClock();
        using var memoryCache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var cache = new LlmContextWindowCache(memoryCache);

        cache.SetContextWindow("qwen3:32b", 65536);
        cache.SetThinkingCapability("qwen3:32b", new ModelThinkingCapability(true, ["low", "high"], false, "low"));
        cache.SetVisionCapability("qwen3:32b", true);

        Assert.True(cache.TryGetContextWindow("qwen3:32b", out var ctx));
        Assert.Equal(65536, ctx);
        Assert.True(cache.TryGetThinkingCapability("qwen3:32b", out var thinking));
        Assert.True(thinking.SupportsThinking);
        Assert.True(cache.TryGetVisionCapability("qwen3:32b", out var vision));
        Assert.True(vision);

        clock.UtcNow += LlmContextWindowCache.DefaultEntryTtl + TimeSpan.FromSeconds(1);

        Assert.False(cache.TryGetContextWindow("qwen3:32b", out _));
        Assert.False(cache.TryGetThinkingCapability("qwen3:32b", out _));
        Assert.False(cache.TryGetVisionCapability("qwen3:32b", out _));
    }
}
