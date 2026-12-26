namespace NightCodeForge.Installer.Core.Services;

using System.Globalization;

/// <summary>
/// Compares Semantic Versioning strings (with optional leading <c>v</c>/<c>V</c>, pre-release identifiers,
/// and build metadata) so release selection and upgrade checks share identical ordering semantics.
/// </summary>
internal static class SemanticVersionComparer
{
    public static bool IsPrerelease(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var dashIndex = version.IndexOf('-');
        if (dashIndex <= 0)
        {
            return false;
        }

        var plusIndex = version.IndexOf('+');
        return plusIndex < 0 || dashIndex < plusIndex;
    }

    public static bool IsNewer(string? availableVersion, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(availableVersion))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            return true;
        }

        return Compare(availableVersion, installedVersion) > 0;
    }

    public static int Compare(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right))
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(left))
        {
            return -1;
        }

        if (string.IsNullOrWhiteSpace(right))
        {
            return 1;
        }

        var leftParts = ParseVersionParts(left);
        var rightParts = ParseVersionParts(right);

        var maxNumericLength = Math.Max(leftParts.Numbers.Length, rightParts.Numbers.Length);
        for (var i = 0; i < maxNumericLength; i++)
        {
            var leftNum = i < leftParts.Numbers.Length ? leftParts.Numbers[i] : 0;
            var rightNum = i < rightParts.Numbers.Length ? rightParts.Numbers[i] : 0;
            if (leftNum != rightNum)
            {
                return leftNum.CompareTo(rightNum);
            }
        }

        // Stable release (no pre-release suffix) is newer than a pre-release with the same numeric version.
        if (string.IsNullOrEmpty(leftParts.PreRelease) != string.IsNullOrEmpty(rightParts.PreRelease))
        {
            return string.IsNullOrEmpty(leftParts.PreRelease) ? 1 : -1;
        }

        if (!string.IsNullOrEmpty(leftParts.PreRelease) && !string.IsNullOrEmpty(rightParts.PreRelease))
        {
            return ComparePreRelease(leftParts.PreRelease, rightParts.PreRelease);
        }

        return 0;
    }

    private static (long[] Numbers, string PreRelease) ParseVersionParts(string rawVersion)
    {
        var clean = rawVersion.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
        {
            clean = clean[1..];
        }

        var buildMetaIdx = clean.IndexOf('+');
        if (buildMetaIdx >= 0)
        {
            clean = clean[..buildMetaIdx];
        }

        var dashIdx = clean.IndexOf('-');
        var corePart = dashIdx >= 0 ? clean[..dashIdx] : clean;
        var preRelease = dashIdx >= 0 ? clean[(dashIdx + 1)..] : string.Empty;

        var segments = corePart.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var numbers = new long[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            if (long.TryParse(segments[i], NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                numbers[i] = num;
            }
        }

        return (numbers, preRelease);
    }

    private static int ComparePreRelease(string left, string right)
    {
        var leftParts = left.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var rightParts = right.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var count = Math.Max(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            if (i >= leftParts.Length)
            {
                return -1;
            }

            if (i >= rightParts.Length)
            {
                return 1;
            }

            var leftIsNum = long.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var leftNum);
            var rightIsNum = long.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rightNum);

            var cmp = (leftIsNum, rightIsNum) switch
            {
                (true, true) => leftNum.CompareTo(rightNum),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase)
            };

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }
}
