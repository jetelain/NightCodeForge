using NightCodeForge.Core.Showcase;
using Xunit;

namespace NightCodeForge.Core.Tests.Showcase;

public class ShowcaseTimestampParserTests
{
    private static readonly DateTime FixedUtcNow = new(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset FixedUtcNowOffset = new(FixedUtcNow, TimeSpan.Zero);

    [Fact]
    public void ResolveUtc_WithNullOrWhitespaceAndNoOffset_ReturnsFallbackUtc()
    {
        var fallback = FixedUtcNow.AddMinutes(-10);

        Assert.Equal(fallback, ShowcaseTimestampParser.ResolveUtc(null, null, FixedUtcNow, fallback));
        Assert.Equal(fallback, ShowcaseTimestampParser.ResolveUtc("   ", null, FixedUtcNow, fallback));
    }

    [Fact]
    public void ResolveUtc_WithOffsetSeconds_TakesPrecedenceAndShiftsFromUtcNow()
    {
        var fallback = FixedUtcNow.AddHours(-1);

        var resolved = ShowcaseTimestampParser.ResolveUtc("2025-01-01T00:00:00Z", -90, FixedUtcNow, fallback);

        Assert.Equal(FixedUtcNow.AddSeconds(-90), resolved);
        Assert.Equal(DateTimeKind.Utc, resolved.Kind);
    }

    [Theory]
    [InlineData("-5m", -300)]
    [InlineData("-90s", -90)]
    [InlineData("+1h", 3600)]
    [InlineData("2h", 7200)]
    [InlineData("-1.5d", -129600)]
    [InlineData("-500ms", -0.5)]
    [InlineData("-00:05:00", -300)]
    public void ResolveUtc_WithRelativeOffsetString_ShiftsFromUtcNow(string raw, double expectedDeltaSeconds)
    {
        var resolved = ShowcaseTimestampParser.ResolveUtc(raw, null, FixedUtcNow, FixedUtcNow);

        Assert.Equal(FixedUtcNow.AddSeconds(expectedDeltaSeconds), resolved);
    }

    [Fact]
    public void ResolveUtc_WithIso8601String_ParsesAsUtc()
    {
        var resolved = ShowcaseTimestampParser.ResolveUtc("2026-11-30T17:15:30+01:00", null, FixedUtcNow, FixedUtcNow);

        Assert.Equal(new DateTime(2026, 11, 30, 16, 15, 30, DateTimeKind.Utc), resolved);
        Assert.Equal(DateTimeKind.Utc, resolved.Kind);
    }

    [Fact]
    public void ResolveUtc_WithMalformedString_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() =>
            ShowcaseTimestampParser.ResolveUtc("not-a-timestamp", null, FixedUtcNow, FixedUtcNow));
    }

    [Fact]
    public void ResolveUtcOffset_WithNullAndNoOffset_ReturnsNull()
    {
        Assert.Null(ShowcaseTimestampParser.ResolveUtcOffset(null, null, FixedUtcNowOffset));
        Assert.Null(ShowcaseTimestampParser.ResolveUtcOffset("", null, FixedUtcNowOffset));
    }

    [Fact]
    public void ResolveUtcOffset_WithRelativeOffset_ReturnsShiftedOffset()
    {
        var resolved = ShowcaseTimestampParser.ResolveUtcOffset("+15m", null, FixedUtcNowOffset);

        Assert.Equal(FixedUtcNowOffset.AddMinutes(15), resolved);
    }
}
