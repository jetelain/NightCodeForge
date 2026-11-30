using NightCodeForge.Core.Showcase;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Maps <c>--showcase*</c> host CLI arguments to <c>Showcase:*</c> configuration keys.
/// </summary>
public static class ShowcaseCommandLine
{
    public const string EnableFlag = "--showcase";
    public const string DirectoryFlag = "--showcase-dir";
    public const string OverlayFlag = "--showcase-overlay";
    public const string ConfigFlag = "--showcase-config";

    public const string EnabledConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.Enabled)}";
    public const string DirectoryConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.Directory)}";
    public const string OverlayPathConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.OverlayPath)}";
    public const string ConfigPathConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.ConfigPath)}";

    public static IReadOnlyDictionary<string, string?> ToConfiguration(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, EnableFlag, StringComparison.OrdinalIgnoreCase))
            {
                values[EnabledConfigKey] = bool.TrueString;
            }
            else if (TryReadFlagValue(args, ref i, DirectoryFlag, out var dirValue))
            {
                values[DirectoryConfigKey] = dirValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
            else if (TryReadFlagValue(args, ref i, OverlayFlag, out var overlayValue))
            {
                values[OverlayPathConfigKey] = overlayValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
            else if (TryReadFlagValue(args, ref i, ConfigFlag, out var configValue))
            {
                values[ConfigPathConfigKey] = configValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
        }

        return values;
    }

    private static bool TryReadFlagValue(IReadOnlyList<string> args, ref int index, string flagName, out string value)
    {
        var current = args[index];
        if (string.Equals(current, flagName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Count ||
                string.IsNullOrWhiteSpace(args[index + 1]) ||
                args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"CLI option '{flagName}' requires a non-empty path value.", nameof(args));
            }

            value = args[++index];
            return true;
        }

        var prefix = flagName + "=";
        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var raw = current[prefix.Length..];
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException($"CLI option '{flagName}' requires a non-empty path value.", nameof(args));
            }

            value = raw;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
