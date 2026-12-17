using System.Text;
using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Quote-aware helpers for inspecting and augmenting single <c>dotnet</c> CLI invocations
/// without mutating chained shell commands or RunSettings (<c>--</c>) arguments.
/// </summary>
public static partial class DotNetCliCommandHelper
{
    private static readonly char[] ShellSpecialChars =
        ['(', ')', '&', ';', '|', '<', '>', '\'', '#', '*', '?', '[', ']', '$', '`'];

    private static readonly string[] NativeMtpOptions =
    [
        "--coverage",
        "--report-trx",
        "--coverage-output-format",
        "--treenode-filter",
        "--filter-uid",
        "--filter-class",
        "--filter-namespace",
        "--filter-method",
        "--project",
        "--solution"
    ];

    [GeneratedRegex(@"(?:^|\s)--collect(?:$|\s|:|=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CollectOptionRegex();

    [GeneratedRegex(@"(?:^|\s)(?:--logger|-l)(?:\s+|:|=)[""']?trx\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrxLoggerOptionRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="commandLine"/> is a single <c>dotnet &lt;subcommand&gt;</c>
    /// invocation with no unquoted shell chaining or redirection operators.
    /// </summary>
    public static bool IsSingleDotNetSubcommand(string? commandLine, string subcommand)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(subcommand))
        {
            return false;
        }

        var trimmed = commandLine.Trim();
        var prefix = $"dotnet {subcommand.Trim()}";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Length > prefix.Length && !char.IsWhiteSpace(trimmed[prefix.Length]))
        {
            return false;
        }

        return !ContainsUnquotedShellOperators(trimmed);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="commandLine"/> contains unquoted shell operators
    /// (<c>;</c>, <c>|</c>, <c>&amp;</c>, <c>&gt;</c>, <c>&lt;</c>).
    /// </summary>
    public static bool ContainsUnquotedShellOperators(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];

            if (inDoubleQuote)
            {
                if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\')
                {
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            if (ch is ';' or '|' or '&' or '>' or '<')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the character index of a standalone <c>--</c> RunSettings separator outside quotes, or <c>-1</c> if absent.
    /// </summary>
    public static int FindRunSettingsSeparatorIndex(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return -1;
        }

        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];

            if (inDoubleQuote)
            {
                if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\')
                {
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            if (ch == '-' &&
                i + 1 < commandLine.Length &&
                commandLine[i + 1] == '-' &&
                (i == 0 || char.IsWhiteSpace(commandLine[i - 1])) &&
                (i + 2 == commandLine.Length || char.IsWhiteSpace(commandLine[i + 2])))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Inserts <paramref name="optionsToInsert"/> before any standalone <c>--</c> RunSettings separator,
    /// or appends them cleanly at the end when no separator is present.
    /// </summary>
    public static string InsertOptionsBeforeSeparator(string commandLine, IEnumerable<string> optionsToInsert)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(optionsToInsert);

        var options = optionsToInsert
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o.Trim())
            .ToList();

        var trimmed = commandLine.Trim();
        if (options.Count == 0)
        {
            return trimmed;
        }

        var insertedSegment = string.Join(' ', options);
        var separatorIdx = FindRunSettingsSeparatorIndex(trimmed);
        if (separatorIdx < 0)
        {
            return string.IsNullOrEmpty(trimmed) ? insertedSegment : $"{trimmed} {insertedSegment}";
        }

        var before = trimmed[..separatorIdx].TrimEnd();
        var after = trimmed[separatorIdx..].TrimStart();
        return string.IsNullOrEmpty(before)
            ? $"{insertedSegment} {after}"
            : $"{before} {insertedSegment} {after}";
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="optionName"/> appears as a standalone option token
    /// (or <c>--opt=...</c> / <c>--opt:...</c>) before any <c>--</c> separator.
    /// </summary>
    public static bool ContainsOptionBeforeSeparator(string? commandLine, string optionName)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(optionName))
        {
            return false;
        }

        var trimmed = commandLine.Trim();
        var separatorIdx = FindRunSettingsSeparatorIndex(trimmed);
        var prefix = separatorIdx >= 0 ? trimmed[..separatorIdx] : trimmed;
        return ContainsOptionInSegment(prefix, optionName);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="commandLine"/> is a single <c>dotnet test</c>
    /// invocation targeting Microsoft.Testing.Platform (MTP) rather than VSTest, either because tokens
    /// after standalone <c>--</c> start with <c>-</c> or because native .NET 10 MTP options are present.
    /// </summary>
    public static bool IsDotNetMtpTestCommand(string? commandLine)
    {
        if (!IsSingleDotNetSubcommand(commandLine, "test"))
        {
            return false;
        }

        var trimmed = commandLine!.Trim();
        foreach (var mtpOption in NativeMtpOptions)
        {
            if (ContainsOptionInSegment(trimmed, mtpOption))
            {
                return true;
            }
        }

        var separatorIdx = FindRunSettingsSeparatorIndex(trimmed);
        if (separatorIdx >= 0)
        {
            var afterSeparator = trimmed[(separatorIdx + 2)..];
            foreach (var token in TokenizeQuoteAware(afterSeparator))
            {
                if (token.StartsWith('-'))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsOptionInSegment(string segment, string optionName)
    {
        if (string.IsNullOrWhiteSpace(segment) || string.IsNullOrWhiteSpace(optionName))
        {
            return false;
        }

        var opt = optionName.Trim();
        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        for (int i = 0; i < segment.Length; i++)
        {
            var ch = segment[i];

            if (inDoubleQuote)
            {
                if (ch == '\\' && i + 1 < segment.Length && segment[i + 1] is '"' or '\\')
                {
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            bool validStart = i == 0 || char.IsWhiteSpace(segment[i - 1]);
            if (validStart &&
                i + opt.Length <= segment.Length &&
                segment.AsSpan(i, opt.Length).Equals(opt.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                int endIdx = i + opt.Length;
                bool validEnd = endIdx == segment.Length ||
                                char.IsWhiteSpace(segment[endIdx]) ||
                                segment[endIdx] is ':' or '=';
                if (validEnd)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<string> TokenizeQuoteAware(string input)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
        {
            return tokens;
        }

        var current = new StringBuilder();
        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        for (int i = 0; i < input.Length; i++)
        {
            var ch = input[i];

            if (inDoubleQuote)
            {
                current.Append(ch);
                if (ch == '\\' && i + 1 < input.Length && input[i + 1] is '"' or '\\')
                {
                    current.Append(input[i + 1]);
                    i++;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                current.Append(ch);
                if (ch == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                current.Append(ch);
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                current.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>
    /// Derives a coverage-collecting <c>dotnet test</c> command from a custom <paramref name="testCommand"/>
    /// by inserting <c>--collect:"XPlat Code Coverage"</c> and <c>--logger trx</c> before any <c>--</c>
    /// separator when absent, while preserving all existing arguments such as <c>--filter</c> or solution targets.
    /// Never mutates non-<c>dotnet test</c> or Microsoft.Testing.Platform (MTP) commands.
    /// </summary>
    public static bool TryDeriveDotNetCoverageCommand(string? testCommand, out string coverageCommand)
    {
        coverageCommand = string.Empty;
        if (!IsSingleDotNetSubcommand(testCommand, "test") || IsDotNetMtpTestCommand(testCommand))
        {
            return false;
        }

        var trimmed = testCommand!.Trim();
        var separatorIdx = FindRunSettingsSeparatorIndex(trimmed);
        var commandPartBeforeSeparator = separatorIdx >= 0 ? trimmed[..separatorIdx] : trimmed;

        var missingOptions = new List<string>(2);
        if (!CollectOptionRegex().IsMatch(commandPartBeforeSeparator))
        {
            missingOptions.Add("--collect:\"XPlat Code Coverage\"");
        }

        if (!TrxLoggerOptionRegex().IsMatch(commandPartBeforeSeparator))
        {
            missingOptions.Add("--logger trx");
        }

        coverageCommand = InsertOptionsBeforeSeparator(trimmed, missingOptions);
        return true;
    }

    /// <summary>
    /// Normalizes slashes and wraps <paramref name="path"/> in double quotes if it contains whitespace or shell metacharacters.
    /// </summary>
    public static string FormatPathArgument(string path)
    {
        var normalized = (path ?? string.Empty).Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        if (normalized.Length >= 2 && normalized[0] == '"' && normalized[^1] == '"')
        {
            return normalized;
        }

        return normalized.Any(ch => char.IsWhiteSpace(ch) || Array.IndexOf(ShellSpecialChars, ch) >= 0)
            ? $"\"{normalized}\""
            : normalized;
    }
}
