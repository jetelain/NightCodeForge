namespace NightCodeForge.Core.Security;

/// <summary>
/// Normalizes LLM model identifiers into canonical base model family names
/// to detect when a DiffGuard LLM judge shares the same family as the coding model.
/// </summary>
public static class ModelFamilyNormalizer
{
    private static readonly string[] VersionedShortPrefixes = ["o1", "o3", "o4"];

    /// <summary>
    /// Extracts a normalized lowercase model family identifier (e.g. <c>org/Gemma-4-26B-A4B</c> -> <c>gemma</c>).
    /// Returns <see langword="null"/> when <paramref name="modelId"/> is null or whitespace.
    /// </summary>
    public static string? ExtractFamily(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        var slashIndex = trimmed.LastIndexOf('/');
        if (slashIndex >= 0 && slashIndex + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slashIndex + 1)..];
        }

        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex > 0)
        {
            trimmed = trimmed[..colonIndex];
        }

        var lower = trimmed.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower))
        {
            return null;
        }

        if (lower.StartsWith("meta-", StringComparison.Ordinal) &&
            lower.Length > "meta-".Length &&
            char.IsAsciiLetter(lower["meta-".Length]))
        {
            lower = lower["meta-".Length..];
        }

        foreach (var shortPrefix in VersionedShortPrefixes)
        {
            if (lower == shortPrefix ||
                lower.StartsWith(shortPrefix + "-", StringComparison.Ordinal) ||
                lower.StartsWith(shortPrefix + ".", StringComparison.Ordinal) ||
                lower.StartsWith(shortPrefix + "_", StringComparison.Ordinal))
            {
                return shortPrefix;
            }
        }

        var letterPrefixLength = 0;
        while (letterPrefixLength < lower.Length && char.IsAsciiLetter(lower[letterPrefixLength]))
        {
            letterPrefixLength++;
        }

        if (letterPrefixLength > 0)
        {
            return lower[..letterPrefixLength];
        }

        var sepIndex = lower.IndexOfAny(['-', '_', '.']);
        return sepIndex > 0 ? lower[..sepIndex] : lower;
    }

    /// <summary>
    /// Returns <see langword="true"/> when both model identifiers resolve to the same non-empty base family.
    /// </summary>
    public static bool IsSameFamily(string? modelA, string? modelB)
    {
        var familyA = ExtractFamily(modelA);
        var familyB = ExtractFamily(modelB);
        return !string.IsNullOrEmpty(familyA) &&
               !string.IsNullOrEmpty(familyB) &&
               string.Equals(familyA, familyB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="id"/> matches a registry-prefixed form of
    /// <paramref name="candidate"/> or its untagged <paramref name="baseCandidate"/>.
    /// </summary>
    public static bool MatchesRegistryPrefixedModelId(string id, string candidate, string baseCandidate)
    {
        if (string.IsNullOrWhiteSpace(id) ||
            string.IsNullOrWhiteSpace(candidate) ||
            string.IsNullOrWhiteSpace(baseCandidate))
        {
            return false;
        }

        return id.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase) ||
               id.EndsWith("/" + baseCandidate, StringComparison.OrdinalIgnoreCase) ||
               (!candidate.Contains(':', StringComparison.Ordinal) &&
                id.Contains("/" + baseCandidate + ":", StringComparison.OrdinalIgnoreCase));
    }
}
