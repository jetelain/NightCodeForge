using NightCodeForge.Core.Showcase;
using NightCodeForge.Web.Lifecycle;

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
    private const string PathValueDescription = "path value";

    public const string EnabledConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.Enabled)}";
    public const string DirectoryConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.Directory)}";
    public const string OverlayPathConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.OverlayPath)}";
    public const string ConfigPathConfigKey = $"{ShowcaseOptions.SectionName}:{nameof(ShowcaseOptions.ConfigPath)}";

    private static readonly string[] SwitchFlags = [EnableFlag];
    private static readonly string[] ValueFlags = [DirectoryFlag, OverlayFlag, ConfigFlag];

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
            else if (HostCommandLineFlagHelper.TryReadFlagValue(args, ref i, DirectoryFlag, PathValueDescription, out var dirValue))
            {
                values[DirectoryConfigKey] = dirValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
            else if (HostCommandLineFlagHelper.TryReadFlagValue(args, ref i, OverlayFlag, PathValueDescription, out var overlayValue))
            {
                values[OverlayPathConfigKey] = overlayValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
            else if (HostCommandLineFlagHelper.TryReadFlagValue(args, ref i, ConfigFlag, PathValueDescription, out var configValue))
            {
                values[ConfigPathConfigKey] = configValue;
                values[EnabledConfigKey] = bool.TrueString;
            }
        }

        return values;
    }

    public static string[] StripArguments(IReadOnlyList<string> args) =>
        HostCommandLineFlagHelper.StripArguments(args, SwitchFlags, ValueFlags);
}
