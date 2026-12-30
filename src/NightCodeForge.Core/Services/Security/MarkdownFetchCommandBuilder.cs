using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Canonical builder for <c>mdfetch</c> CLI argument lists and POSIX shell commands
/// with <c>--safety-config</c> injected and safely quoted for container or host execution.
/// </summary>
public static class MarkdownFetchCommandBuilder
{
    public static IReadOnlyList<string> BuildArguments(
        string url,
        string safetyConfigPath,
        IReadOnlyList<string>? additionalArguments = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new MarkdownFetchSafetyConfigurationException("mdfetch target URL must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(safetyConfigPath))
        {
            throw new MarkdownFetchSafetyConfigurationException("mdfetch safety config path must not be empty.");
        }

        var args = new List<string>
        {
            url.Trim(),
            MarkdownFetchSafetyConstants.SafetyConfigCliOption,
            safetyConfigPath.Trim()
        };

        if (additionalArguments is { Count: > 0 })
        {
            foreach (var arg in additionalArguments)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    args.Add(arg);
                }
            }
        }

        return args;
    }

    public static string BuildShellCommand(
        string url,
        string safetyConfigPath,
        IReadOnlyList<string>? additionalArguments = null)
    {
        var args = BuildArguments(url, safetyConfigPath, additionalArguments);
        return $"{MarkdownFetchSafetyConstants.ToolCommand} {string.Join(' ', args.Select(ShellQuoting.QuotePosix))}";
    }
}
