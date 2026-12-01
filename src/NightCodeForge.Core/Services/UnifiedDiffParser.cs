using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Pure parser converting unified <c>git diff</c> output into structured <see cref="FileDiffSummary"/> records.
/// </summary>
public static partial class UnifiedDiffParser
{
    private const string DiffGitPrefix = "diff --git ";
    private const string NewFileModePrefix = "new file mode ";
    private const string DeletedFileModePrefix = "deleted file mode ";
    private const string RenameToPrefix = "rename to ";
    private const string SimilarityIndexPrefix = "similarity index ";
    private const string BinaryFilesPrefix = "Binary files ";
    private const string OldFileHeaderPrefix = "--- ";
    private const string NewFileHeaderPrefix = "+++ ";
    private const string DevNullPath = "/dev/null";
    private const string NoNewlineMarker = @"\ No newline at end of file";

    [GeneratedRegex(@"(?=^diff --git )", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DiffSectionSplitRegex();

    /// <summary>
    /// Parses unified git diff text into per-file diff summaries.
    /// </summary>
    public static IReadOnlyList<FileDiffSummary> Parse(string diffText)
    {
        var results = new List<FileDiffSummary>();
        if (string.IsNullOrWhiteSpace(diffText))
        {
            return results;
        }

        var normalizedDiff = diffText.Replace("\r\n", "\n").Replace('\r', '\n');
        var fileSections = DiffSectionSplitRegex().Split(normalizedDiff);

        foreach (var section in fileSections)
        {
            if (string.IsNullOrWhiteSpace(section) || !section.StartsWith(DiffGitPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var lines = section.Split('\n');
            var headerLine = lines[0];

            var isNewFile = false;
            var isDeletedFile = false;
            var isRenamedFile = false;
            string? oldHeaderPath = null;
            string? newHeaderPath = null;
            string? renameToPath = null;

            var oldBuilder = new StringBuilder();
            var newBuilder = new StringBuilder();
            int additions = 0;
            int deletions = 0;
            bool inHunk = false;

            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i];

                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    inHunk = true;
                    continue;
                }

                if (!inHunk)
                {
                    if (line.StartsWith(NewFileModePrefix, StringComparison.Ordinal))
                    {
                        isNewFile = true;
                    }
                    else if (line.StartsWith(DeletedFileModePrefix, StringComparison.Ordinal))
                    {
                        isDeletedFile = true;
                    }
                    else if (line.StartsWith(RenameToPrefix, StringComparison.Ordinal))
                    {
                        isRenamedFile = true;
                        renameToPath = UnquoteGitPath(line[RenameToPrefix.Length..].Trim());
                    }
                    else if (line.StartsWith(SimilarityIndexPrefix, StringComparison.Ordinal))
                    {
                        isRenamedFile = true;
                    }
                    else if (line.StartsWith(OldFileHeaderPrefix, StringComparison.Ordinal))
                    {
                        oldHeaderPath = ParseDiffFileHeaderPath(line[OldFileHeaderPrefix.Length..], expectedPrefix: "a/");
                    }
                    else if (line.StartsWith(NewFileHeaderPrefix, StringComparison.Ordinal))
                    {
                        newHeaderPath = ParseDiffFileHeaderPath(line[NewFileHeaderPrefix.Length..], expectedPrefix: "b/");
                    }
                    else if (line.StartsWith(BinaryFilesPrefix, StringComparison.Ordinal))
                    {
                        // Binary diff marker; changeType and path come from headers/mode lines.
                    }

                    continue;
                }

                if (line.StartsWith(NoNewlineMarker, StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.StartsWith('+') )
                {
                    additions++;
                    newBuilder.Append(line.Length > 1 ? line[1..] : string.Empty).Append('\n');
                }
                else if (line.StartsWith('-'))
                {
                    deletions++;
                    oldBuilder.Append(line.Length > 1 ? line[1..] : string.Empty).Append('\n');
                }
                else if (line.StartsWith(' '))
                {
                    var content = line.Length > 1 ? line[1..] : string.Empty;
                    oldBuilder.Append(content).Append('\n');
                    newBuilder.Append(content).Append('\n');
                }
            }

            var (headerOldPath, headerNewPath) = ParseDiffGitHeaderPaths(headerLine);
            var filePath = newHeaderPath
                ?? renameToPath
                ?? oldHeaderPath
                ?? headerNewPath
                ?? headerOldPath;

            if (string.IsNullOrWhiteSpace(filePath))
            {
                continue;
            }

            var changeType = isNewFile ? FileChangeType.Added
                : isDeletedFile ? FileChangeType.Deleted
                : isRenamedFile ? FileChangeType.Renamed
                : FileChangeType.Modified;

            results.Add(new FileDiffSummary(
                Path: filePath,
                ChangeType: changeType,
                Additions: additions,
                Deletions: deletions,
                OldContent: TrimSingleTrailingNewline(oldBuilder),
                NewContent: TrimSingleTrailingNewline(newBuilder)));
        }

        return results;
    }

    private static string TrimSingleTrailingNewline(StringBuilder builder)
    {
        if (builder.Length == 0)
        {
            return string.Empty;
        }

        var len = builder.Length;
        if (builder[len - 1] == '\n')
        {
            len--;
        }

        return builder.ToString(0, len);
    }

    private static string? ParseDiffFileHeaderPath(string rawToken, string expectedPrefix)
    {
        var trimmed = rawToken.Trim();
        // Strip optional timestamp suffix separated by tab if present in standard unified diffs
        var tabIdx = trimmed.IndexOf('\t');
        if (tabIdx >= 0 && !trimmed.StartsWith('"'))
        {
            trimmed = trimmed[..tabIdx].Trim();
        }

        if (string.Equals(trimmed, DevNullPath, StringComparison.Ordinal))
        {
            return null;
        }

        var unquoted = UnquoteGitPath(trimmed);
        if (unquoted.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            return unquoted[expectedPrefix.Length..];
        }

        return unquoted;
    }

    private static (string? OldPath, string? NewPath) ParseDiffGitHeaderPaths(string headerLine)
    {
        if (!headerLine.StartsWith(DiffGitPrefix, StringComparison.Ordinal))
        {
            return (null, null);
        }

        var remainder = headerLine[DiffGitPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(remainder))
        {
            return (null, null);
        }

        if (remainder.StartsWith('"'))
        {
            var firstToken = ReadQuotedOrUnquotedToken(remainder, 0, out var nextIndex);
            var secondToken = nextIndex < remainder.Length
                ? ReadQuotedOrUnquotedToken(remainder, nextIndex, out _)
                : null;

            return (StripDiffPrefix(firstToken, "a/"), StripDiffPrefix(secondToken, "b/"));
        }

        // Unquoted paths: handle identical paths that themselves contain " b/" by checking exact symmetry first.
        var searchFrom = 0;
        string? firstSplitNew = null;
        string? firstSplitOld = null;
        while (searchFrom < remainder.Length)
        {
            var splitIdx = remainder.IndexOf(" b/", searchFrom, StringComparison.Ordinal);
            if (splitIdx < 0)
            {
                break;
            }

            var candidateOld = StripDiffPrefix(remainder[..splitIdx], "a/");
            var candidateNew = StripDiffPrefix(remainder[(splitIdx + 1)..], "b/");
            firstSplitOld ??= candidateOld;
            firstSplitNew ??= candidateNew;

            if (!string.IsNullOrEmpty(candidateOld) &&
                string.Equals(candidateOld, candidateNew, StringComparison.Ordinal))
            {
                return (candidateOld, candidateNew);
            }

            searchFrom = splitIdx + 3;
        }

        return (firstSplitOld, firstSplitNew);
    }

    private static string? ReadQuotedOrUnquotedToken(string text, int startIndex, out int nextIndex)
    {
        while (startIndex < text.Length && text[startIndex] == ' ')
        {
            startIndex++;
        }

        if (startIndex >= text.Length)
        {
            nextIndex = text.Length;
            return null;
        }

        if (text[startIndex] != '"')
        {
            var spaceIdx = text.IndexOf(' ', startIndex);
            if (spaceIdx < 0)
            {
                nextIndex = text.Length;
                return text[startIndex..];
            }

            nextIndex = spaceIdx + 1;
            return text[startIndex..spaceIdx];
        }

        var i = startIndex + 1;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i += 2;
                continue;
            }

            if (text[i] == '"')
            {
                var token = text[startIndex..(i + 1)];
                nextIndex = i + 1;
                return UnquoteGitPath(token);
            }

            i++;
        }

        nextIndex = text.Length;
        return UnquoteGitPath(text[startIndex..]);
    }

    private static string? StripDiffPrefix(string? value, string prefix)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.StartsWith(prefix, StringComparison.Ordinal)
            ? value[prefix.Length..]
            : value;
    }

    private static string UnquoteGitPath(string pathToken)
    {
        if (pathToken.Length < 2 || pathToken[0] != '"' || pathToken[^1] != '"')
        {
            return pathToken;
        }

        var inner = pathToken[1..^1];
        var bytes = new List<byte>(inner.Length);
        Span<byte> utf8Buf = stackalloc byte[4];

        for (int i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (ch == '\\' && i + 1 < inner.Length)
            {
                var next = inner[i + 1];
                if (IsOctalDigit(next) && i + 3 < inner.Length && IsOctalDigit(inner[i + 2]) && IsOctalDigit(inner[i + 3]))
                {
                    var octalVal = ((next - '0') << 6) | ((inner[i + 2] - '0') << 3) | (inner[i + 3] - '0');
                    bytes.Add((byte)octalVal);
                    i += 3;
                    continue;
                }

                byte? escapedByte = next switch
                {
                    'a' => (byte)'\a',
                    'b' => (byte)'\b',
                    'f' => (byte)'\f',
                    'n' => (byte)'\n',
                    'r' => (byte)'\r',
                    't' => (byte)'\t',
                    'v' => (byte)'\v',
                    '\\' => (byte)'\\',
                    '"' => (byte)'"',
                    _ => null
                };

                if (escapedByte.HasValue)
                {
                    bytes.Add(escapedByte.Value);
                    i++;
                    continue;
                }
            }

            if (char.IsHighSurrogate(ch) && i + 1 < inner.Length && char.IsLowSurrogate(inner[i + 1]))
            {
                var rune = new Rune(ch, inner[i + 1]);
                var written = rune.EncodeToUtf8(utf8Buf);
                for (int b = 0; b < written; b++) bytes.Add(utf8Buf[b]);
                i++;
            }
            else
            {
                var written = Encoding.UTF8.GetBytes(inner.AsSpan(i, 1), utf8Buf);
                for (int b = 0; b < written; b++) bytes.Add(utf8Buf[b]);
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool IsOctalDigit(char c) => c is >= '0' and <= '7';
}
