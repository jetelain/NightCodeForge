using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Cross-platform glob pattern matcher supporting <c>**</c>, <c>*</c>, and <c>?</c> wildcards on normalized repository-relative paths.
/// </summary>
public static class GlobPatternMatcher
{
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Determines whether <paramref name="relativePath"/> matches the given <paramref name="globPattern"/>.
    /// </summary>
    public static bool IsMatch(string? relativePath, string? globPattern)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || string.IsNullOrWhiteSpace(globPattern))
        {
            return false;
        }

        var normalizedPath = NormalizePath(relativePath);
        var normalizedPattern = NormalizePath(globPattern);
        if (normalizedPath.Length == 0 || normalizedPattern.Length == 0)
        {
            return false;
        }

        var regex = RegexCache.GetOrAdd(normalizedPattern, CompileGlobRegex);
        return regex.IsMatch(normalizedPath);
    }

    /// <summary>
    /// Determines whether <paramref name="relativePath"/> matches any glob in <paramref name="globPatterns"/>.
    /// </summary>
    public static bool MatchesAny(string? relativePath, IEnumerable<string>? globPatterns)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || globPatterns == null)
        {
            return false;
        }

        var normalizedPath = NormalizePath(relativePath);
        if (normalizedPath.Length == 0)
        {
            return false;
        }

        foreach (var pattern in globPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var normalizedPattern = NormalizePath(pattern);
            if (normalizedPattern.Length == 0)
            {
                continue;
            }

            var regex = RegexCache.GetOrAdd(normalizedPattern, CompileGlobRegex);
            if (regex.IsMatch(normalizedPath))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    private static Regex CompileGlobRegex(string pattern)
    {
        var sb = new StringBuilder("^");
        var i = 0;

        while (i < pattern.Length)
        {
            if (i + 1 < pattern.Length && pattern[i] == '*' && pattern[i + 1] == '*')
            {
                var hasTrailingSlash = false;
                var sawStandaloneDoubleStar = false;

                while (i + 1 < pattern.Length && pattern[i] == '*' && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        hasTrailingSlash = true;
                        i += 3;
                    }
                    else
                    {
                        sawStandaloneDoubleStar = true;
                        i += 2;
                    }
                }

                // Collapse consecutive "**/" or "**" wildcards to avoid exponential regex state expansion
                sb.Append(!sawStandaloneDoubleStar && hasTrailingSlash ? "(?:.*/)?" : ".*");
                continue;
            }

            var ch = pattern[i];
            switch (ch)
            {
                case '*':
                    sb.Append("[^/]*");
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                default:
                    sb.Append(Regex.Escape(ch.ToString()));
                    break;
            }

            i++;
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }
}
