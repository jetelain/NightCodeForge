using System.Globalization;
using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Showcase;

/// <summary>
/// Parses showcase overlay timestamps expressed as ISO-8601 UTC strings or relative offsets.
/// </summary>
public static partial class ShowcaseTimestampParser
{
    [GeneratedRegex(@"^(?<sign>[+-])?(?<value>\d+(?:\.\d+)?)(?<unit>ms|s|m|h|d)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeOffsetRegex();

    /// <summary>
    /// Resolves a UTC <see cref="DateTime"/> from an optional numeric offset in seconds, an optional
    /// timestamp string (ISO-8601 or relative offset such as <c>-5m</c>, <c>+30s</c>, <c>-00:05:00</c>),
    /// or returns <paramref name="fallbackUtc"/> when both are omitted.
    /// </summary>
    public static DateTime ResolveUtc(string? rawTimestamp, double? offsetSeconds, DateTime utcNow, DateTime fallbackUtc)
    {
        var utcNowNormalized = EnsureUtc(utcNow);
        if (offsetSeconds.HasValue)
        {
            return utcNowNormalized.AddSeconds(offsetSeconds.Value);
        }

        if (string.IsNullOrWhiteSpace(rawTimestamp))
        {
            return EnsureUtc(fallbackUtc);
        }

        return ParseUtcOffset(rawTimestamp.Trim(), new DateTimeOffset(utcNowNormalized, TimeSpan.Zero)).UtcDateTime;
    }

    /// <summary>
    /// Resolves a nullable UTC <see cref="DateTimeOffset"/> from an optional numeric offset in seconds
    /// or timestamp string, returning <c>null</c> when both are omitted.
    /// </summary>
    public static DateTimeOffset? ResolveUtcOffset(string? rawTimestamp, double? offsetSeconds, DateTimeOffset utcNow)
    {
        var utcNowNormalized = utcNow.ToUniversalTime();
        if (offsetSeconds.HasValue)
        {
            return utcNowNormalized.AddSeconds(offsetSeconds.Value);
        }

        if (string.IsNullOrWhiteSpace(rawTimestamp))
        {
            return null;
        }

        return ParseUtcOffset(rawTimestamp.Trim(), utcNowNormalized);
    }

    private static DateTimeOffset ParseUtcOffset(string trimmed, DateTimeOffset utcNow)
    {
        var relativeMatch = RelativeOffsetRegex().Match(trimmed);
        if (relativeMatch.Success)
        {
            var sign = relativeMatch.Groups["sign"].Value == "-" ? -1.0 : 1.0;
            var magnitude = double.Parse(relativeMatch.Groups["value"].Value, CultureInfo.InvariantCulture) * sign;
            var unit = relativeMatch.Groups["unit"].Value.ToLowerInvariant();
            return unit switch
            {
                "ms" => utcNow.AddMilliseconds(magnitude),
                "s" => utcNow.AddSeconds(magnitude),
                "m" => utcNow.AddMinutes(magnitude),
                "h" => utcNow.AddHours(magnitude),
                "d" => utcNow.AddDays(magnitude),
                _ => throw new FormatException($"Unsupported relative timestamp unit '{unit}' in '{trimmed}'.")
            };
        }

        // Support signed TimeSpan offsets such as "-00:05:00" or "+01:00:00" while avoiding bare ISO dates.
        if ((trimmed.StartsWith('+') || trimmed.StartsWith('-')) &&
            trimmed.Contains(':') &&
            !trimmed.Contains('T', StringComparison.OrdinalIgnoreCase) &&
            TimeSpan.TryParse(trimmed.TrimStart('+'), CultureInfo.InvariantCulture, out var span))
        {
            return utcNow.Add(span);
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        throw new FormatException($"Invalid showcase timestamp '{trimmed}'. Expected ISO-8601 UTC timestamp or relative offset (e.g. '-5m', '-90s').");
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
