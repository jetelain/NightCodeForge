using System.Reflection;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Resolves and formats the display version for the Web UI without build metadata suffixes.
/// </summary>
public static class ProductVersionHelper
{
    private const string FallbackVersion = "v0.0.0";

    public static string CurrentDisplayVersion { get; } =
        GetAssemblyDisplayVersion(typeof(ProductVersionHelper).Assembly);

    public static string GetAssemblyDisplayVersion(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return FormatDisplayVersion(informational);
        }

        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion != null)
        {
            return FormatDisplayVersion($"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}");
        }

        return FallbackVersion;
    }

    public static string FormatDisplayVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return FallbackVersion;
        }

        var cleaned = rawVersion.Trim();
        var plusIndex = cleaned.IndexOf('+');
        if (plusIndex >= 0)
        {
            cleaned = cleaned[..plusIndex].Trim();
        }

        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[1..].Trim();
        }

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return FallbackVersion;
        }

        return $"v{cleaned}";
    }
}
