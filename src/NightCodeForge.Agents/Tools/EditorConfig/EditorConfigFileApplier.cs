using System.Text;
using System.Text.RegularExpressions;

namespace NightCodeForge.Agents.Tools.EditorConfig;

/// <summary>
/// Enforces EditorConfig formatting rules (EOL, indentation, trailing whitespace, final newline, charset).
/// </summary>
public partial class EditorConfigFileApplier : IEditorConfigFileApplier
{
    private static readonly string[] CSharpLiteralTrackingExtensions = [".cs", ".csx", ".razor"];
    private static readonly string[] CrLfRequiredExtensions = [".bat", ".cmd"];

    [GeneratedRegex(@"\r\n|\r|\n")]
    private static partial Regex NewlineRegex();

    public string ApplyFormatting(string content, EditorConfigSettings settings, string? existingContent = null, string? targetPath = null)
    {
        if (content == null)
        {
            return string.Empty;
        }

        // 1. Determine target line ending:
        //    - explicit .editorconfig end_of_line wins everywhere (including WSL UNC paths)
        //    - formats inherently requiring CRLF (.bat, .cmd) emit CRLF when unconfigured
        //    - existing files preserve their dominant EOL when unconfigured
        //    - new files with a target path default to LF
        var eolSample = existingContent ?? (string.IsNullOrWhiteSpace(targetPath) ? content : null);
        string targetEol = ResolveTargetEol(settings.EndOfLine, eolSample, targetPath);

        // 2. Split content into lines preserving empty lines
        var rawLines = NewlineRegex().Split(content);
        var processedLines = new List<string>(rawLines.Length);

        int indentSize = settings.IndentSize ?? settings.TabWidth ?? 4;
        if (indentSize <= 0) indentSize = 4;

        var trackCSharpLiterals = ShouldTrackCSharpMultilineLiterals(targetPath);
        bool inBlockComment = false;
        bool inVerbatimString = false;
        bool inInterpolatedVerbatimString = false;
        int verbatimInterpolationDepth = 0;
        int rawStringQuoteCount = 0;

        foreach (var rawLine in rawLines)
        {
            var line = rawLine;
            bool startsInsideMultilineLiteral = trackCSharpLiterals && (rawStringQuoteCount > 0 || inVerbatimString);

            // Trim trailing whitespace if enabled (skip inside multiline C# string literals to avoid corrupting literal values)
            if (settings.TrimTrailingWhitespace == true && !startsInsideMultilineLiteral)
            {
                line = line.TrimEnd(' ', '\t');
            }

            // Indentation conversion (skip inside multiline C# raw/verbatim string literals so embedded tabs are preserved)
            if (!startsInsideMultilineLiteral)
            {
                if (settings.IndentStyle == IndentStyle.Tab)
                {
                    line = ConvertSpacesToTabs(line, indentSize);
                }
                else if (settings.IndentStyle == IndentStyle.Space)
                {
                    line = ConvertTabsToSpaces(line, indentSize);
                }
            }

            if (trackCSharpLiterals)
            {
                AdvanceCSharpMultilineState(
                    rawLine,
                    ref inBlockComment,
                    ref inVerbatimString,
                    ref inInterpolatedVerbatimString,
                    ref verbatimInterpolationDepth,
                    ref rawStringQuoteCount);
            }

            processedLines.Add(line);
        }

        // Remove trailing empty lines if final newline is false, or trim down to single empty end
        if (settings.InsertFinalNewline == false)
        {
            while (processedLines.Count > 0 && string.IsNullOrEmpty(processedLines[^1]))
            {
                processedLines.RemoveAt(processedLines.Count - 1);
            }
            return string.Join(targetEol, processedLines);
        }

        // Default or InsertFinalNewline == true: ensure terminating newline
        while (processedLines.Count > 0 && string.IsNullOrEmpty(processedLines[^1]))
        {
            processedLines.RemoveAt(processedLines.Count - 1);
        }

        if (processedLines.Count == 0)
        {
            return settings.InsertFinalNewline == true ? targetEol : string.Empty;
        }

        var result = string.Join(targetEol, processedLines);
        if (settings.InsertFinalNewline == true || settings.InsertFinalNewline == null)
        {
            result += targetEol;
        }

        return result;
    }

    public byte[] ApplyFormattingAndEncode(
        string content,
        EditorConfigSettings settings,
        string? existingContent = null,
        string? targetPath = null,
        bool preserveUtf8Bom = false)
    {
        var formatted = ApplyFormatting(content, settings, existingContent, targetPath);
        var encoding = settings.Charset ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: preserveUtf8Bom);
        var preamble = encoding.GetPreamble();
        var bodyBytes = encoding.GetBytes(formatted);
        if (preamble.Length == 0)
        {
            return bodyBytes;
        }

        var result = new byte[preamble.Length + bodyBytes.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(bodyBytes, 0, result, preamble.Length, bodyBytes.Length);
        return result;
    }

    /// <summary>
    /// Decodes UTF-8 bytes and reports whether a leading UTF-8 BOM (<c>EF BB BF</c>) was present.
    /// </summary>
    public static (string Text, bool HasUtf8Bom) DecodeUtf8AndDetectBom(byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);

        bool hasUtf8Bom = rawBytes.Length >= 3 &&
                          rawBytes[0] == 0xEF &&
                          rawBytes[1] == 0xBB &&
                          rawBytes[2] == 0xBF;
        int offset = hasUtf8Bom ? 3 : 0;
        var text = Encoding.UTF8.GetString(rawBytes, offset, rawBytes.Length - offset);
        return (text, hasUtf8Bom);
    }

    public static string ResolveTargetEol(EndOfLine? setting, string? sample, string? targetPath = null)
    {
        if (setting.HasValue)
        {
            return setting.Value switch
            {
                EndOfLine.CrLf => "\r\n",
                EndOfLine.Cr => "\r",
                _ => "\n"
            };
        }

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            var ext = Path.GetExtension(targetPath.Trim());
            if (CrLfRequiredExtensions.Any(required => string.Equals(ext, required, StringComparison.OrdinalIgnoreCase)))
            {
                return "\r\n";
            }
        }

        // Auto-detect dominant EOL from existing file content
        if (!string.IsNullOrEmpty(sample))
        {
            int crlfCount = 0;
            int lfCount = 0;
            for (int i = 0; i < sample.Length; i++)
            {
                if (sample[i] == '\r' && i + 1 < sample.Length && sample[i + 1] == '\n')
                {
                    crlfCount++;
                    i++;
                }
                else if (sample[i] == '\n')
                {
                    lfCount++;
                }
            }

            if (crlfCount > lfCount) return "\r\n";
            if (lfCount > 0) return "\n";
        }

        return "\n";
    }

    private static bool ShouldTrackCSharpMultilineLiterals(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return true;
        }

        var ext = Path.GetExtension(targetPath.Trim());
        return CSharpLiteralTrackingExtensions.Any(e => string.Equals(ext, e, StringComparison.OrdinalIgnoreCase));
    }

    private static void AdvanceCSharpMultilineState(
        string line,
        ref bool inBlockComment,
        ref bool inVerbatimString,
        ref bool inInterpolatedVerbatimString,
        ref int verbatimInterpolationDepth,
        ref int rawStringQuoteCount)
    {
        int i = 0;
        while (i < line.Length)
        {
            if (inBlockComment)
            {
                if (line[i] == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i += 2;
                }
                else
                {
                    i++;
                }

                continue;
            }

            if (rawStringQuoteCount > 0)
            {
                if (line[i] == '"')
                {
                    int run = 0;
                    while (i + run < line.Length && line[i + run] == '"')
                    {
                        run++;
                    }

                    if (run >= rawStringQuoteCount)
                    {
                        rawStringQuoteCount = 0;
                    }

                    i += run;
                }
                else
                {
                    i++;
                }

                continue;
            }

            if (inVerbatimString)
            {
                if (inInterpolatedVerbatimString && verbatimInterpolationDepth > 0)
                {
                    if (line[i] == '/' && i + 1 < line.Length)
                    {
                        if (line[i + 1] == '/')
                        {
                            break;
                        }

                        if (line[i + 1] == '*')
                        {
                            inBlockComment = true;
                            i += 2;
                            continue;
                        }
                    }

                    if (line[i] is '\'' or '"')
                    {
                        i = SkipQuotedLiteral(line, i, line[i]);
                        continue;
                    }

                    if (line[i] == '{')
                    {
                        verbatimInterpolationDepth++;
                    }
                    else if (line[i] == '}')
                    {
                        verbatimInterpolationDepth--;
                    }

                    i++;
                    continue;
                }

                if (inInterpolatedVerbatimString && line[i] == '{')
                {
                    if (i + 1 < line.Length && line[i + 1] == '{')
                    {
                        i += 2;
                    }
                    else
                    {
                        verbatimInterpolationDepth++;
                        i++;
                    }

                    continue;
                }

                if (line[i] == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i += 2;
                    }
                    else
                    {
                        inVerbatimString = false;
                        inInterpolatedVerbatimString = false;
                        verbatimInterpolationDepth = 0;
                        i++;
                    }
                }
                else
                {
                    i++;
                }

                continue;
            }

            if (line[i] == '/' && i + 1 < line.Length)
            {
                if (line[i + 1] == '/')
                {
                    break;
                }

                if (line[i + 1] == '*')
                {
                    inBlockComment = true;
                    i += 2;
                    continue;
                }
            }

            if (line[i] == '\'')
            {
                i = SkipQuotedLiteral(line, i, '\'');
                continue;
            }

            if ((line[i] == '@' && i + 1 < line.Length && line[i + 1] == '"') ||
                (line[i] == '$' && i + 2 < line.Length && line[i + 1] == '@' && line[i + 2] == '"') ||
                (line[i] == '@' && i + 2 < line.Length && line[i + 1] == '$' && line[i + 2] == '"'))
            {
                bool isInterpolated = !(line[i] == '@' && line[i + 1] == '"');
                int quotePos = isInterpolated ? i + 2 : i + 1;
                inVerbatimString = true;
                inInterpolatedVerbatimString = isInterpolated;
                verbatimInterpolationDepth = 0;
                i = quotePos + 1;
                continue;
            }

            if (line[i] == '"')
            {
                int run = 0;
                while (i + run < line.Length && line[i + run] == '"')
                {
                    run++;
                }

                if (run >= 3)
                {
                    rawStringQuoteCount = run;
                    i += run;
                    continue;
                }

                if (run == 2)
                {
                    i += 2;
                    continue;
                }

                i = SkipQuotedLiteral(line, i, '"');
                continue;
            }

            i++;
        }
    }

    private static int SkipQuotedLiteral(string line, int startIndex, char quoteChar)
    {
        int i = startIndex + 1;
        while (i < line.Length)
        {
            if (line[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (line[i] == quoteChar)
            {
                return i + 1;
            }

            i++;
        }

        return i;
    }

    private static string ConvertSpacesToTabs(string line, int indentSize)
    {
        int spaceCount = 0;
        int i = 0;
        while (i < line.Length && line[i] == ' ')
        {
            spaceCount++;
            i++;
        }

        if (spaceCount == 0) return line;

        int tabs = spaceCount / indentSize;
        int remainingSpaces = spaceCount % indentSize;
        return new string('\t', tabs) + new string(' ', remainingSpaces) + line.Substring(i);
    }

    private static string ConvertTabsToSpaces(string line, int indentSize)
    {
        int tabCount = 0;
        int i = 0;
        while (i < line.Length && line[i] == '\t')
        {
            tabCount++;
            i++;
        }

        if (tabCount == 0) return line;

        return new string(' ', tabCount * indentSize) + line.Substring(i);
    }
}
