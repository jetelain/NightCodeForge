namespace NightCodeForge.Cli.Common;

using System.Text;
using NightCodeForge.Core.Interfaces;

public static class CliProcessHelper
{
    public static (string FileName, string Arguments) SplitCommandLine(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (string.Empty, string.Empty);
        }

        if (trimmed.StartsWith('\"') || trimmed.StartsWith('\''))
        {
            var quote = trimmed[0];
            var closingQuote = trimmed.IndexOf(quote, 1);
            if (closingQuote > 0)
            {
                var fileName = trimmed.Substring(1, closingQuote - 1);
                var arguments = trimmed.Substring(closingQuote + 1).Trim();
                return (fileName, arguments);
            }
        }

        var spaceIndex = trimmed.IndexOf(' ');
        if (spaceIndex < 0)
        {
            return (trimmed, string.Empty);
        }

        return (trimmed.Substring(0, spaceIndex), trimmed.Substring(spaceIndex + 1).Trim());
    }

    public static bool ContainsUnquotedShellOperators(string commandLine)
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

    public static ProcessStartSpec CreateCommandSpec(
        string commandLine,
        string workingDirectory,
        int timeoutSeconds = Constants.DefaultCliCommandTimeoutSeconds,
        IReadOnlyDictionary<string, string>? environmentVariables = null) =>
        CreateCommandSpec(commandLine, workingDirectory, timeoutSeconds, OperatingSystem.IsWindows(), environmentVariables);

    internal static ProcessStartSpec CreateCommandSpec(
        string commandLine,
        string workingDirectory,
        int timeoutSeconds,
        bool isWindows,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        var trimmed = (commandLine ?? string.Empty).Trim();
        var (effectiveEnv, effectiveCommand) = ExtractLeadingEnvironmentVariables(trimmed, environmentVariables, isWindows);

        if (ContainsUnquotedShellOperators(effectiveCommand))
        {
            if (isWindows)
            {
                return new ProcessStartSpec
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /s /c \"{effectiveCommand}\"",
                    WorkingDirectory = workingDirectory,
                    TimeoutSeconds = timeoutSeconds,
                    EnvironmentVariables = effectiveEnv
                };
            }

            return new ProcessStartSpec
            {
                FileName = "/bin/sh",
                ArgumentList = ["-c", effectiveCommand],
                WorkingDirectory = workingDirectory,
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = effectiveEnv
            };
        }

        var (fileName, arguments) = SplitCommandLine(effectiveCommand);
        return new ProcessStartSpec
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            TimeoutSeconds = timeoutSeconds,
            EnvironmentVariables = effectiveEnv
        };
    }

    internal static (IReadOnlyDictionary<string, string>? EnvironmentVariables, string RemainingCommand) ExtractLeadingEnvironmentVariables(
        string commandLine,
        IReadOnlyDictionary<string, string>? baseEnvironmentVariables,
        bool isWindows)
    {
        var trimmed = (commandLine ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (baseEnvironmentVariables, string.Empty);
        }

        var parsed = new List<KeyValuePair<string, string>>();
        int index = 0;

        while (index < trimmed.Length)
        {
            while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
            {
                index++;
            }

            if (index >= trimmed.Length)
            {
                break;
            }

            if (!TryParseLeadingEnvAssignment(trimmed, index, out var key, out var value, out var nextIndex))
            {
                break;
            }

            // Require a non-whitespace command (not starting with a shell operator) following the env assignment(s)
            int afterWhitespace = nextIndex;
            while (afterWhitespace < trimmed.Length && char.IsWhiteSpace(trimmed[afterWhitespace]))
            {
                afterWhitespace++;
            }

            if (afterWhitespace >= trimmed.Length ||
                trimmed[afterWhitespace] is ';' or '|' or '&' or '>' or '<')
            {
                return (baseEnvironmentVariables, trimmed);
            }

            parsed.Add(new KeyValuePair<string, string>(key, value));
            index = afterWhitespace;
        }

        if (parsed.Count == 0)
        {
            return (baseEnvironmentVariables, trimmed);
        }

        var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var merged = new Dictionary<string, string>(comparer);
        if (baseEnvironmentVariables != null)
        {
            foreach (var kvp in baseEnvironmentVariables)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        foreach (var kvp in parsed)
        {
            merged[kvp.Key] = kvp.Value;
        }

        return (merged, trimmed[index..].Trim());
    }

    private static bool TryParseLeadingEnvAssignment(
        string input,
        int startIndex,
        out string key,
        out string value,
        out int nextIndex)
    {
        key = string.Empty;
        value = string.Empty;
        nextIndex = startIndex;

        if (startIndex >= input.Length)
        {
            return false;
        }

        char first = input[startIndex];
        if (!(char.IsAsciiLetter(first) || first == '_'))
        {
            return false;
        }

        int pos = startIndex + 1;
        while (pos < input.Length && (char.IsAsciiLetterOrDigit(input[pos]) || input[pos] == '_'))
        {
            pos++;
        }

        if (pos >= input.Length || input[pos] != '=')
        {
            return false;
        }

        key = input[startIndex..pos];
        pos++; // skip '='

        var valueBuilder = new StringBuilder();
        bool inSingleQuote = false;
        bool inDoubleQuote = false;

        while (pos < input.Length)
        {
            char ch = input[pos];

            if (inDoubleQuote)
            {
                if (ch == '\\' && pos + 1 < input.Length && input[pos + 1] is '"' or '\\' or '$')
                {
                    valueBuilder.Append(input[pos + 1]);
                    pos += 2;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                    pos++;
                    continue;
                }

                valueBuilder.Append(ch);
                pos++;
                continue;
            }

            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    inSingleQuote = false;
                    pos++;
                    continue;
                }

                valueBuilder.Append(ch);
                pos++;
                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                pos++;
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                pos++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                break;
            }

            if (ch is ';' or '|' or '&' or '>' or '<')
            {
                return false;
            }

            if (ch == '\\' && pos + 1 < input.Length)
            {
                valueBuilder.Append(input[pos + 1]);
                pos += 2;
                continue;
            }

            valueBuilder.Append(ch);
            pos++;
        }

        if (inSingleQuote || inDoubleQuote)
        {
            return false;
        }

        value = valueBuilder.ToString();
        nextIndex = pos;
        return true;
    }

    public static async Task<ProcessExecutionResult> RunCommandAsync(
        IProcessRunner runner,
        string commandLine,
        string workingDirectory,
        int timeoutSeconds = Constants.DefaultCliCommandTimeoutSeconds,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        var spec = CreateCommandSpec(commandLine, workingDirectory, timeoutSeconds, environmentVariables);
        return await runner.RunAsync(spec, cancellationToken);
    }
}
