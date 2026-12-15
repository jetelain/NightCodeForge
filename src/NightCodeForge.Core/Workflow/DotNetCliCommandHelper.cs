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
        var opt = optionName.Trim();

        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        for (int i = 0; i < prefix.Length; i++)
        {
            var ch = prefix[i];

            if (inDoubleQuote)
            {
                if (ch == '\\' && i + 1 < prefix.Length && prefix[i + 1] is '"' or '\\')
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

            bool validStart = i == 0 || char.IsWhiteSpace(prefix[i - 1]);
            if (validStart &&
                i + opt.Length <= prefix.Length &&
                prefix.AsSpan(i, opt.Length).Equals(opt.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                int endIdx = i + opt.Length;
                bool validEnd = endIdx == prefix.Length ||
                                char.IsWhiteSpace(prefix[endIdx]) ||
                                prefix[endIdx] is ':' or '=';
                if (validEnd)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Derives a coverage-collecting <c>dotnet test</c> command from a custom <paramref name="testCommand"/>
    /// by inserting <c>--collect:"XPlat Code Coverage"</c> and <c>--logger trx</c> before any <c>--</c>
    /// separator when absent, while preserving all existing arguments such as <c>--filter</c> or solution targets.
    /// Never mutates non-<c>dotnet test</c> commands.
    /// </summary>
    public static bool TryDeriveDotNetCoverageCommand(string? testCommand, out string coverageCommand)
    {
        coverageCommand = string.Empty;
        if (!IsSingleDotNetSubcommand(testCommand, "test"))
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
