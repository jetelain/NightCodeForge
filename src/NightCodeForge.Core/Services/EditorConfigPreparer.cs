namespace NightCodeForge.Core.Services;

using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;

/// <summary>
/// Prepares and synchronizes repository .editorconfig with the Domain baseline configuration,
/// keeping top-level <c>root</c> precedence intact and inserting managed defaults before user sections.
/// </summary>
public static partial class EditorConfigPreparer
{
    public const string DefaultEditorConfigBlock = EditorConfigConstants.BaselineEditorConfigRules;

    [GeneratedRegex(@"^\s*root\s*=\s*(?:true|false)(?:\s*(?:[#;].*)?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TopLevelRootDirectiveRegex();

    public static string Prepare(string? existingContent)
    {
        var normalizedBlock = DefaultEditorConfigBlock.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var fullManagedBlock = $"{ManagedBlockConstants.Header}\n{normalizedBlock}\n{ManagedBlockConstants.Footer}";

        if (string.IsNullOrWhiteSpace(existingContent))
        {
            return $"{EditorConfigConstants.RootTrueDirective}\n\n{fullManagedBlock}\n";
        }

        var normalizedExisting = existingContent.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        var remaining = RemoveExistingManagedBlock(normalizedExisting);
        if (string.IsNullOrWhiteSpace(remaining))
        {
            return $"{EditorConfigConstants.RootTrueDirective}\n\n{fullManagedBlock}\n";
        }

        var lines = remaining.Split('\n');
        var firstSectionIndex = FindFirstSectionHeaderIndex(lines);

        var preambleLines = firstSectionIndex >= 0
            ? TrimOuterBlankLines(lines[..firstSectionIndex])
            : TrimOuterBlankLines(lines);

        var sectionLines = firstSectionIndex >= 0
            ? TrimOuterBlankLines(lines[firstSectionIndex..])
            : [];

        var hasTopLevelRoot = preambleLines.Any(line =>
        {
            var trimmed = line.TrimStart();
            return !trimmed.StartsWith('#') &&
                   !trimmed.StartsWith(';') &&
                   TopLevelRootDirectiveRegex().IsMatch(line);
        });

        var finalPreambleLines = new List<string>();
        if (!hasTopLevelRoot)
        {
            finalPreambleLines.Add(EditorConfigConstants.RootTrueDirective);
            if (preambleLines.Count > 0)
            {
                finalPreambleLines.Add(string.Empty);
            }
        }
        finalPreambleLines.AddRange(preambleLines);

        var sb = new StringBuilder();
        sb.Append(string.Join('\n', finalPreambleLines));
        sb.Append("\n\n");
        sb.Append(fullManagedBlock);
        sb.Append('\n');

        if (sectionLines.Count > 0)
        {
            sb.Append('\n');
            sb.Append(string.Join('\n', sectionLines));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string RemoveExistingManagedBlock(string normalizedContent)
    {
        var current = normalizedContent;
        while (true)
        {
            var startIndex = current.IndexOf(ManagedBlockConstants.Header, StringComparison.Ordinal);
            if (startIndex < 0)
            {
                return current;
            }

            var endIndex = current.IndexOf(ManagedBlockConstants.Footer, startIndex, StringComparison.Ordinal);
            if (endIndex < startIndex)
            {
                return current;
            }

            var before = current.Substring(0, startIndex).TrimEnd();
            var afterStart = endIndex + ManagedBlockConstants.Footer.Length;
            var after = afterStart < current.Length
                ? current.Substring(afterStart).TrimStart(' ', '\t').TrimStart('\n')
                : string.Empty;

            if (string.IsNullOrEmpty(before))
            {
                current = after;
            }
            else if (string.IsNullOrEmpty(after))
            {
                current = before;
            }
            else
            {
                current = $"{before}\n\n{after}";
            }
        }
    }

    private static int FindFirstSectionHeaderIndex(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.IndexOf(']') > 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static List<string> TrimOuterBlankLines(IEnumerable<string> lines)
    {
        var list = lines.ToList();
        while (list.Count > 0 && string.IsNullOrWhiteSpace(list[0]))
        {
            list.RemoveAt(0);
        }

        while (list.Count > 0 && string.IsNullOrWhiteSpace(list[^1]))
        {
            list.RemoveAt(list.Count - 1);
        }

        return list;
    }
}
