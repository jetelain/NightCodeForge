namespace NightCodeForge.Core.Inference;

/// <summary>
/// Token-boundary model family classifier for detecting reasoning-capable models
/// (such as OpenAI o1/o3/o4/gpt-5, DeepSeek R1/Reasoner, and QwQ) without raw substring false positives.
/// </summary>
public static class ReasoningModelClassifier
{
    private static readonly string[] SubstringMarkers = ["reasoning", "thinking", "qwq"];
    private static readonly string[] TokenMarkers = ["r1", "o1", "o3", "o4", "gpt-5", "reasoner"];
    private static readonly string[] TemperatureRestrictedTokenMarkers = ["o1", "o3", "o4", "gpt-5"];

    /// <summary>
    /// Determines whether <paramref name="modelId"/> (or an architecture instruction type string)
    /// indicates a reasoning model family.
    /// </summary>
    public static bool IsReasoningModelName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        foreach (var marker in SubstringMarkers)
        {
            if (modelId.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var token in TokenMarkers)
        {
            if (IsTokenMatch(modelId, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="modelId"/> belongs to an OpenAI-style reasoning family
    /// (<c>o1</c>, <c>o3</c>, <c>o4</c>, <c>gpt-5</c>) that rejects explicit <c>temperature</c> sampling parameters.
    /// </summary>
    public static bool IsTemperatureRestrictedModelName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        foreach (var token in TemperatureRestrictedTokenMarkers)
        {
            if (IsTokenMatch(modelId, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches <paramref name="token"/> case-insensitively inside <paramref name="text"/>
    /// only when bounded by non-alphanumeric characters (or string start/end).
    /// </summary>
    public static bool IsTokenMatch(string? text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token))
        {
            return false;
        }

        int index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            int afterIndex = index + token.Length;
            bool endOk = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);

            if (startOk && endOk)
            {
                return true;
            }

            index++;
        }

        return false;
    }
}
