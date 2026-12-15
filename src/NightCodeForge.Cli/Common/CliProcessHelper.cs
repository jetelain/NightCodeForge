namespace NightCodeForge.Cli.Common;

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

        if (ContainsUnquotedShellOperators(trimmed))
        {
            if (isWindows)
            {
                return new ProcessStartSpec
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /s /c \"{trimmed}\"",
                    WorkingDirectory = workingDirectory,
                    TimeoutSeconds = timeoutSeconds,
                    EnvironmentVariables = environmentVariables
                };
            }

            return new ProcessStartSpec
            {
                FileName = "/bin/sh",
                ArgumentList = ["-c", trimmed],
                WorkingDirectory = workingDirectory,
                TimeoutSeconds = timeoutSeconds,
                EnvironmentVariables = environmentVariables
            };
        }

        var (fileName, arguments) = SplitCommandLine(trimmed);
        return new ProcessStartSpec
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            TimeoutSeconds = timeoutSeconds,
            EnvironmentVariables = environmentVariables
        };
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
