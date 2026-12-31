using System.Text;

namespace NightCodeForge.Core.Memory;

/// <summary>Shared limits and summary constants for agent memory browsing and editing.</summary>
public static class MemoryLimits
{
    public const string SummaryPreviewEllipsis = "…";
    public const string OversizedFileSummary = "(Exceeds 256 KB preview limit)";
    public const int MaxSummaryLength = AgentMemoryConstants.MaxCatalogDescriptionLength;
    public const int MaxMemoryFileBytes = 262_144;
    public const int MaxFileNameLength = 100;
    public const double NearBudgetThresholdPercent = 80d;
    public const string FrontmatterDelimiter = "---";
    public const string FrontmatterDescriptionKey = "description:";
}

/// <summary>Line / byte budget of the pinned <c>MEMORY.md</c> file.</summary>
public sealed record MemoryBudget(int Lines, int Bytes, int MaxLines, int MaxBytes)
{
    public double LinesPercent => MaxLines <= 0 ? 0 : Math.Min(100d, Lines * 100d / MaxLines);
    public double BytesPercent => MaxBytes <= 0 ? 0 : Math.Min(100d, Bytes * 100d / MaxBytes);
    public bool IsOverBudget => Lines > MaxLines || Bytes > MaxBytes;
    public bool IsNearBudget => !IsOverBudget &&
        (LinesPercent >= MemoryLimits.NearBudgetThresholdPercent ||
         BytesPercent >= MemoryLimits.NearBudgetThresholdPercent);
}

/// <summary>Pure helper functions for agent memory summaries, budgets, and pinned-file identification.</summary>
public static class MemoryContentHelper
{
    public static bool IsPinnedMemoryFile(string? relativePath) =>
        string.Equals(relativePath, AgentMemoryConstants.PinnedMemoryFileName, StringComparison.OrdinalIgnoreCase);

    public static MemoryBudget ComputeBudget(string? content)
    {
        var text = content ?? string.Empty;
        var lines = text.Length == 0 ? 0 : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Length;
        return new MemoryBudget(
            lines,
            Encoding.UTF8.GetByteCount(text),
            AgentMemoryConstants.MaxPinnedMemoryLines,
            AgentMemoryConstants.MaxPinnedMemoryBytes);
    }

    public static MemoryBudget ComputeBudgetFromEntry(MemoryFileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new MemoryBudget(
            entry.LineCount,
            (int)Math.Min(entry.SizeBytes, int.MaxValue),
            AgentMemoryConstants.MaxPinnedMemoryLines,
            AgentMemoryConstants.MaxPinnedMemoryBytes);
    }

    /// <summary>Extracts a one-line summary: frontmatter <c>description:</c>, else first non-heading non-empty line, else first heading.</summary>
    public static string ExtractSummary(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var lines = content.Replace("\r\n", "\n").Split('\n');
        var start = 0;
        if (lines[0].Trim() == MemoryLimits.FrontmatterDelimiter)
        {
            var closingIndex = -1;
            for (var i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == MemoryLimits.FrontmatterDelimiter)
                {
                    closingIndex = i;
                    break;
                }
            }

            if (closingIndex > 0)
            {
                for (var i = 1; i < closingIndex; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith(MemoryLimits.FrontmatterDescriptionKey, StringComparison.OrdinalIgnoreCase))
                    {
                        var description = line[MemoryLimits.FrontmatterDescriptionKey.Length..].Trim().Trim('"', '\'');
                        if (description.Length > 0)
                        {
                            return Truncate(description);
                        }
                    }
                }

                start = closingIndex + 1;
            }
            else
            {
                // Lone leading '---' without a closing delimiter is a horizontal rule, not frontmatter.
                start = 1;
            }
        }

        string? firstHeading = null;
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line == MemoryLimits.FrontmatterDelimiter)
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                var headingText = line.TrimStart('#').Trim();
                if (headingText.Length > 0)
                {
                    firstHeading ??= headingText;
                }

                continue;
            }

            return Truncate(line);
        }

        return firstHeading != null ? Truncate(firstHeading) : string.Empty;
    }

    private static string Truncate(string value) =>
        value.Length <= MemoryLimits.MaxSummaryLength
            ? value
            : value[..MemoryLimits.MaxSummaryLength] + MemoryLimits.SummaryPreviewEllipsis;
}
