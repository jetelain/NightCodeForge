using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Standard exit codes shared across Step 12.68A–E control-plane CLI commands.
/// </summary>
public static class ControlPlaneExitCodes
{
    public const int Success = 0;
    public const int RuntimeError = 1;
    public const int UsageError = 2;
    public const int UnhealthyDoctor = 3;
}

/// <summary>
/// Shared connection and output flags accepted by all control-plane CLI commands.
/// </summary>
public sealed class ControlPlaneConnectionOptions
{
    public const string ApiKeyStdinConflictMessage =
        "Cannot combine '--api-key-stdin' with '--stdin'. Use '--api-key-file <path>' or the NCF_API_KEY environment variable for authentication instead.";

    public string? InstallDir { get; set; }
    public string? Url { get; set; }
    public string? ApiKeyFile { get; set; }
    public bool ApiKeyStdin { get; set; }
    public bool AllowInsecureHttp { get; set; }
    public bool Json { get; set; }
    public string? ActorHeader { get; set; }

    /// <summary>
    /// Parses a shared connection or output flag at <paramref name="args"/>[<paramref name="index"/>].
    /// Returns <see langword="true"/> if the token was recognized (whether valid or invalid).
    /// Explicitly rejects raw <c>--api-key</c> arguments to prevent credential exposure in process lists.
    /// </summary>
    public bool TryParseSharedOption(string[] args, ref int index, out string? error)
    {
        error = null;
        var arg = args[index].Trim();

        if (arg.Equals("--api-key", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("--api-key=", StringComparison.OrdinalIgnoreCase))
        {
            error = "Passing raw API keys via '--api-key' is not allowed (exposes secrets in process lists and shell history). " +
                    "Use '--api-key-file <path>', '--api-key-stdin', or the NCF_API_KEY environment variable.";
            return true;
        }

        if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
        {
            Json = true;
            return true;
        }

        if (arg.Equals("--api-key-stdin", StringComparison.OrdinalIgnoreCase))
        {
            ApiKeyStdin = true;
            return true;
        }

        if (arg.Equals("--allow-insecure-http", StringComparison.OrdinalIgnoreCase))
        {
            AllowInsecureHttp = true;
            return true;
        }

        if (TryReadValue(args, ref index, "--install-dir", out var installDirVal, out error))
        {
            if (error == null) InstallDir = installDirVal;
            return true;
        }

        if (TryReadValue(args, ref index, "--url", out var urlVal, out error))
        {
            if (error == null) Url = urlVal;
            return true;
        }

        if (TryReadValue(args, ref index, "--api-key-file", out var keyFileVal, out error))
        {
            if (error == null) ApiKeyFile = keyFileVal;
            return true;
        }

        if (TryReadValue(args, ref index, "--as", out var asVal, out error))
        {
            if (error == null)
            {
                var normalized = asVal!.Trim().ToLowerInvariant();
                if (normalized == "user")
                {
                    ActorHeader = ControlPlaneActorValues.CliUser;
                }
                else if (normalized == "agent")
                {
                    ActorHeader = ControlPlaneActorValues.CliAgent;
                }
                else
                {
                    error = $"Invalid '--as' value '{asVal}'. Expected 'user' or 'agent'.";
                }
            }
            return true;
        }

        return false;
    }

    public static bool TryReadValue(
        string[] args,
        ref int index,
        string flagName,
        out string? value,
        out string? error) =>
        TryReadValue(args, ref index, flagName, out value, out error, allowLeadingDashValue: false);

    public static bool TryReadValue(
        string[] args,
        ref int index,
        string flagName,
        out string? value,
        out string? error,
        bool allowLeadingDashValue)
    {
        value = null;
        error = null;
        var arg = args[index].Trim();
        var prefix = flagName + "=";

        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var inline = arg[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(inline))
            {
                error = $"Missing value for '{flagName}' option.";
                return true;
            }

            value = inline;
            return true;
        }

        if (!arg.Equals(flagName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            error = $"Missing value for '{flagName}' option.";
            return true;
        }

        var next = args[index + 1].Trim();
        if ((!allowLeadingDashValue && next.StartsWith('-')) ||
            (allowLeadingDashValue && next.StartsWith("--", StringComparison.Ordinal)))
        {
            error = $"Missing value for '{flagName}' option.";
            return true;
        }

        index++;
        value = next;
        return true;
    }
}
