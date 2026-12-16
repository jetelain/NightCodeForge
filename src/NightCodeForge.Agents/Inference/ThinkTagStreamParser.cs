namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Stateful streaming parser that separates inline <c>&lt;think&gt;...&lt;/think&gt;</c> blocks
/// from visible assistant text, buffering partial opening/closing tag prefixes across chunk boundaries.
/// </summary>
internal sealed class ThinkTagStreamParser
{
    private const string OpenTag = "<think>";
    private const string CloseTag = "</think>";

    private bool _inThinkTag;
    private string _pending = string.Empty;

    /// <summary>
    /// Processes a text chunk and emits zero or more segments tagged as reasoning or visible text.
    /// Any trailing partial tag prefix (e.g. <c>"&lt;thi"</c> or <c>"&lt;/th"</c>) is buffered until
    /// subsequent chunks arrive or <see cref="Flush"/> is called.
    /// </summary>
    public List<(string Text, bool IsReasoning)> ProcessChunk(string? chunk)
    {
        var segments = new List<(string Text, bool IsReasoning)>();
        if (string.IsNullOrEmpty(chunk))
        {
            return segments;
        }

        var data = string.IsNullOrEmpty(_pending) ? chunk : string.Concat(_pending, chunk);
        _pending = string.Empty;

        while (!string.IsNullOrEmpty(data))
        {
            var targetTag = _inThinkTag ? CloseTag : OpenTag;
            var tagIndex = data.IndexOf(targetTag, StringComparison.OrdinalIgnoreCase);
            if (tagIndex >= 0)
            {
                if (tagIndex > 0)
                {
                    AppendSegment(segments, data[..tagIndex], _inThinkTag);
                }

                _inThinkTag = !_inThinkTag;
                data = data[(tagIndex + targetTag.Length)..];
                continue;
            }

            var partialSuffixLen = FindLongestTagPrefixSuffix(data, targetTag);
            if (partialSuffixLen > 0)
            {
                var emitLength = data.Length - partialSuffixLen;
                if (emitLength > 0)
                {
                    AppendSegment(segments, data[..emitLength], _inThinkTag);
                }

                _pending = data[emitLength..];
            }
            else
            {
                AppendSegment(segments, data, _inThinkTag);
            }

            data = string.Empty;
        }

        return segments;
    }

    /// <summary>
    /// Flushes any remaining buffered partial-tag text at end-of-stream under the current tag state.
    /// </summary>
    public (string Text, bool IsReasoning)? Flush()
    {
        if (string.IsNullOrEmpty(_pending))
        {
            return null;
        }

        var flushed = (_pending, _inThinkTag);
        _pending = string.Empty;
        return flushed;
    }

    private static void AppendSegment(List<(string Text, bool IsReasoning)> segments, string text, bool isReasoning)
    {
        if (segments.Count > 0 && segments[^1].IsReasoning == isReasoning)
        {
            segments[^1] = (string.Concat(segments[^1].Text, text), isReasoning);
            return;
        }

        segments.Add((text, isReasoning));
    }

    private static int FindLongestTagPrefixSuffix(string data, string tag)
    {
        var maxLen = Math.Min(data.Length, tag.Length - 1);
        for (int len = maxLen; len >= 1; len--)
        {
            if (data.AsSpan(data.Length - len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
            {
                return len;
            }
        }

        return 0;
    }
}
