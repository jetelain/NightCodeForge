namespace NightCodeForge.Web.Lifecycle;

/// <summary>
/// Shared helper for parsing and stripping host-level <c>--flag</c> and <c>--flag=value</c> CLI options
/// before forwarding remaining arguments to <see cref="WebApplicationBuilder"/>.
/// </summary>
internal static class HostCommandLineFlagHelper
{
    public const string LongFlagPrefix = "--";
    public const char KeyValueSeparator = '=';

    public static string[] StripArguments(
        IReadOnlyList<string> args,
        IReadOnlyList<string> switchFlags,
        IReadOnlyList<string> valueFlags)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(switchFlags);
        ArgumentNullException.ThrowIfNull(valueFlags);

        var remaining = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is null)
            {
                continue;
            }

            if (ContainsExactFlag(switchFlags, arg))
            {
                continue;
            }

            if (ContainsExactFlag(valueFlags, arg))
            {
                if (i + 1 < args.Count && args[i + 1] is { } next && !next.StartsWith(LongFlagPrefix, StringComparison.Ordinal))
                {
                    i++;
                }

                continue;
            }

            if (MatchesEqualsValueFlag(valueFlags, arg))
            {
                continue;
            }

            remaining.Add(arg);
        }

        return remaining.ToArray();
    }

    public static bool TryReadFlagValue(
        IReadOnlyList<string> args,
        ref int index,
        string flagName,
        string valueDescription,
        out string value)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(flagName);
        ArgumentException.ThrowIfNullOrWhiteSpace(valueDescription);

        var current = args[index];
        if (current is null)
        {
            value = string.Empty;
            return false;
        }

        if (string.Equals(current, flagName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Count ||
                string.IsNullOrWhiteSpace(args[index + 1]) ||
                args[index + 1].StartsWith(LongFlagPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException($"CLI option '{flagName}' requires a non-empty {valueDescription}.", nameof(args));
            }

            value = args[++index];
            return true;
        }

        if (IsEqualsFlagMatch(current, flagName))
        {
            var raw = current[(flagName.Length + 1)..];
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException($"CLI option '{flagName}' requires a non-empty {valueDescription}.", nameof(args));
            }

            value = raw;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool ContainsExactFlag(IReadOnlyList<string> flags, string arg)
    {
        for (var i = 0; i < flags.Count; i++)
        {
            if (string.Equals(arg, flags[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesEqualsValueFlag(IReadOnlyList<string> flags, string arg)
    {
        for (var i = 0; i < flags.Count; i++)
        {
            if (IsEqualsFlagMatch(arg, flags[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEqualsFlagMatch(string arg, string flag) =>
        arg.Length > flag.Length &&
        arg[flag.Length] == KeyValueSeparator &&
        arg.StartsWith(flag, StringComparison.OrdinalIgnoreCase);
}
