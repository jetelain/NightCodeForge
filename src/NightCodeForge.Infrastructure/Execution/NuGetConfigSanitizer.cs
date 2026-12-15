using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Result of sanitizing a Windows <c>NuGet.Config</c> document for use inside a Linux container.
/// </summary>
public sealed record NuGetConfigSanitizationResult(
    string SanitizedXml,
    IReadOnlyList<string> StrippedPackageSources,
    IReadOnlyList<string> StrippedFallbackFolders,
    IReadOnlyList<string> StrippedDpapiCredentialSources);

/// <summary>
/// Sanitizes Windows <c>NuGet.Config</c> files so Linux <c>dotnet restore</c> inside containers
/// retains HTTP(S) feeds, mappings, disabled sources, and cleartext credentials while stripping
/// Windows-rooted paths and DPAPI-encrypted passwords.
/// </summary>
public static partial class NuGetConfigSanitizer
{
    private const string PackageSourcesElementName = "packageSources";
    private const string FallbackPackageFoldersElementName = "fallbackPackageFolders";
    private const string ConfigElementName = "config";
    private const string PackageSourceMappingElementName = "packageSourceMapping";
    private const string PackageSourceCredentialsElementName = "packageSourceCredentials";
    private const string DisabledPackageSourcesElementName = "disabledPackageSources";
    private const string PackageSourceElementName = "packageSource";
    private const string AddElementName = "add";
    private const string ClearElementName = "clear";
    private const string KeyAttributeName = "key";
    private const string ValueAttributeName = "value";
    private const string PasswordKeyName = "Password";
    private const string ClearTextPasswordKeyName = "ClearTextPassword";
    private const string DefaultXmlVersion = "1.0";
    private const string Utf8EncodingName = "utf-8";
    private const string ConfigurationElementName = "configuration";
    private const string DefaultNuGetOrgSourceUrl = "https://api.nuget.org/v3/index.json";
    private const string OfflineLocalCacheSourceKey = "ncf-local-cache";
    private const string OfflineLocalFallbackSourceKey = "ncf-local-fallback";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock SanitizedFileWriteLock = new();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsDrivePathRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> is a Windows drive path,
    /// backslash-rooted/UNC path, or a <c>file://</c> URI targeting a Windows drive.
    /// </summary>
    public static bool IsWindowsRootedPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (WindowsDrivePathRegex().IsMatch(trimmed) || trimmed.StartsWith('\\'))
        {
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            var localPath = uri.LocalPath;
            var normalizedLocalPath = localPath.TrimStart('/');
            return WindowsDrivePathRegex().IsMatch(normalizedLocalPath) ||
                   localPath.StartsWith('\\') ||
                   uri.IsUnc;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> is an absolute HTTP or HTTPS URI.
    /// </summary>
    public static bool IsHttpOrHttpsUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Sanitizes <paramref name="xmlContent"/> into a Linux-compatible <c>NuGet.Config</c> document.
    /// </summary>
    public static NuGetConfigSanitizationResult SanitizeXml(string xmlContent, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(xmlContent);

        var doc = XDocument.Parse(xmlContent, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new XmlException("NuGet.Config XML document has no root element.");

        var strippedSources = new List<string>();
        var strippedSourceSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedFallbackFolders = new List<string>();
        var strippedDpapiSources = new List<string>();

        SanitizePackageSources(root, strippedSources, strippedSourceSet);
        SanitizeFallbackPackageFolders(root, strippedFallbackFolders);
        SanitizeConfigSection(root);
        SanitizePackageSourceMapping(root, strippedSourceSet);
        SanitizePackageSourceCredentials(root, strippedSourceSet, strippedDpapiSources, logger);

        doc.Declaration = new XDeclaration(
            doc.Declaration?.Version ?? DefaultXmlVersion,
            Utf8EncodingName,
            doc.Declaration?.Standalone);
        var serialized = $"{doc.Declaration}\n{doc}";

        return new NuGetConfigSanitizationResult(
            serialized,
            strippedSources,
            strippedFallbackFolders,
            strippedDpapiSources);
    }

    /// <summary>
    /// Reads <paramref name="sourceWindowsConfigPath"/>, sanitizes it, and writes the result to
    /// <paramref name="destinationPath"/> only when the content has changed.
    /// </summary>
    public static bool TryGenerateSanitizedConfigFile(
        string sourceWindowsConfigPath,
        string destinationPath,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceWindowsConfigPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            var rawXml = File.ReadAllText(sourceWindowsConfigPath, Encoding.UTF8);
            var sanitized = SanitizeXml(rawXml, logger);

            var parentDir = Path.GetDirectoryName(destinationPath);
            lock (SanitizedFileWriteLock)
            {
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (File.Exists(destinationPath))
                {
                    var existing = File.ReadAllText(destinationPath, Encoding.UTF8);
                    if (string.Equals(existing, sanitized.SanitizedXml, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                File.WriteAllText(destinationPath, sanitized.SanitizedXml, Utf8NoBom);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(
                ex,
                "Failed to sanitize Windows NuGet.Config from '{SourcePath}' to '{DestinationPath}'",
                sourceWindowsConfigPath,
                destinationPath);
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="xmlContent"/> represents a default
    /// auto-generated NuGet.Config containing only <c>https://api.nuget.org/v3/index.json</c>
    /// with no custom feeds, credentials, mappings, disabled sources, fallback folders, or config entries.
    /// </summary>
    public static bool IsDefaultNuGetOrgOnlyConfig(string? xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return false;
        }

        try
        {
            var doc = XDocument.Parse(xmlContent);
            var root = doc.Root;
            if (root == null)
            {
                return false;
            }

            if (FindChildElements(root, PackageSourceCredentialsElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, PackageSourceMappingElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, DisabledPackageSourcesElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, FallbackPackageFoldersElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, ConfigElementName).Any(e => e.Elements().Any()))
            {
                return false;
            }

            var adds = FindChildElements(root, PackageSourcesElementName)
                .SelectMany(s => FindChildElements(s, AddElementName))
                .ToList();

            if (adds.Count != 1)
            {
                return false;
            }

            var sourceValue = GetAttributeValueCaseInsensitive(adds[0], ValueAttributeName)?.Trim();
            return string.Equals(sourceValue, DefaultNuGetOrgSourceUrl, StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="xmlContent"/> contains sanitized HTTP(S) feeds
    /// beyond the default <c>nuget.org</c> source, or credentials/mappings/disabled sources worth importing.
    /// </summary>
    public static bool HasCustomHttpSourcesOrCredentials(string? xmlContent, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return false;
        }

        try
        {
            var sanitized = SanitizeXml(xmlContent, logger);
            var doc = XDocument.Parse(sanitized.SanitizedXml);
            var root = doc.Root;
            if (root == null)
            {
                return false;
            }

            if (FindChildElements(root, PackageSourceCredentialsElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, PackageSourceMappingElementName).Any(e => e.Elements().Any()) ||
                FindChildElements(root, DisabledPackageSourcesElementName).Any(e => e.Elements().Any()))
            {
                return true;
            }

            return FindChildElements(root, PackageSourcesElementName)
                .SelectMany(s => FindChildElements(s, AddElementName))
                .Select(a => GetAttributeValueCaseInsensitive(a, ValueAttributeName)?.Trim())
                .Any(val => IsHttpOrHttpsUri(val) && !string.Equals(val, DefaultNuGetOrgSourceUrl, StringComparison.OrdinalIgnoreCase));
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds an offline-only <c>NuGet.Config</c> pointing exclusively to container cache directories.
    /// </summary>
    public static string BuildOfflineConfigXml(bool includeFallbackPackages)
    {
        var packageSources = new XElement(
            PackageSourcesElementName,
            new XElement(ClearElementName),
            new XElement(
                AddElementName,
                new XAttribute(KeyAttributeName, OfflineLocalCacheSourceKey),
                new XAttribute(ValueAttributeName, ContainerExecutorOptions.ContainerNuGetCachePath)));

        if (includeFallbackPackages)
        {
            packageSources.Add(new XElement(
                AddElementName,
                new XAttribute(KeyAttributeName, OfflineLocalFallbackSourceKey),
                new XAttribute(ValueAttributeName, ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath)));
        }

        var doc = new XDocument(
            new XDeclaration(DefaultXmlVersion, Utf8EncodingName, null),
            new XElement(ConfigurationElementName, packageSources));

        return ($"{doc.Declaration}\n{doc}\n").Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Writes an offline-only <c>NuGet.Config</c> file to <paramref name="destinationPath"/> when content changed.
    /// </summary>
    public static bool TryGenerateOfflineConfigFile(
        string destinationPath,
        bool includeFallbackPackages,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            var offlineXml = BuildOfflineConfigXml(includeFallbackPackages);
            var parentDir = Path.GetDirectoryName(destinationPath);
            lock (SanitizedFileWriteLock)
            {
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (File.Exists(destinationPath))
                {
                    var existing = File.ReadAllText(destinationPath, Encoding.UTF8);
                    if (string.Equals(existing, offlineXml, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                File.WriteAllText(destinationPath, offlineXml, Utf8NoBom);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Failed to generate offline NuGet.Config at '{DestinationPath}'", destinationPath);
            return false;
        }
    }

    private static void SanitizePackageSources(
        XElement root,
        List<string> strippedSources,
        HashSet<string> strippedSourceSet)
    {
        var packageSources = FindChildElements(root, PackageSourcesElementName).ToList();
        foreach (var section in packageSources)
        {
            var adds = FindChildElements(section, AddElementName).ToList();
            var remainingAdds = 0;
            var strippedInSection = 0;

            foreach (var add in adds)
            {
                var key = GetAttributeValueCaseInsensitive(add, KeyAttributeName);
                var value = GetAttributeValueCaseInsensitive(add, ValueAttributeName);

                if (IsHttpOrHttpsUri(value))
                {
                    remainingAdds++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(key) && strippedSourceSet.Add(key))
                {
                    strippedSources.Add(key);
                }

                strippedInSection++;
                add.Remove();
            }

            if (remainingAdds == 0 && strippedInSection > 0)
            {
                foreach (var clear in FindChildElements(section, ClearElementName).ToList())
                {
                    clear.Remove();
                }
            }
        }
    }

    private static void SanitizeFallbackPackageFolders(
        XElement root,
        List<string> strippedFallbackFolders)
    {
        foreach (var section in FindChildElements(root, FallbackPackageFoldersElementName).ToList())
        {
            var remainingAdds = 0;
            var strippedInSection = 0;

            foreach (var add in FindChildElements(section, AddElementName).ToList())
            {
                var key = GetAttributeValueCaseInsensitive(add, KeyAttributeName);
                var value = GetAttributeValueCaseInsensitive(add, ValueAttributeName);

                if (!IsLinuxRootedPosixPath(value))
                {
                    var label = !string.IsNullOrWhiteSpace(key) ? key : (value ?? string.Empty);
                    strippedFallbackFolders.Add(label);
                    strippedInSection++;
                    add.Remove();
                }
                else
                {
                    remainingAdds++;
                }
            }

            if (remainingAdds == 0 && strippedInSection > 0)
            {
                foreach (var clear in FindChildElements(section, ClearElementName).ToList())
                {
                    clear.Remove();
                }
            }

            if (!section.Elements().Any())
            {
                section.Remove();
            }
        }
    }

    private static void SanitizeConfigSection(XElement root)
    {
        foreach (var section in FindChildElements(root, ConfigElementName).ToList())
        {
            foreach (var add in FindChildElements(section, AddElementName).ToList())
            {
                var value = GetAttributeValueCaseInsensitive(add, ValueAttributeName);
                if (IsWindowsRootedPath(value))
                {
                    add.Remove();
                }
            }

            if (!section.Elements().Any())
            {
                section.Remove();
            }
        }
    }

    private static void SanitizePackageSourceMapping(
        XElement root,
        HashSet<string> strippedSourceSet)
    {
        foreach (var section in FindChildElements(root, PackageSourceMappingElementName).ToList())
        {
            var remainingSources = 0;
            var strippedInSection = 0;

            foreach (var sourceEl in FindChildElements(section, PackageSourceElementName).ToList())
            {
                var key = GetAttributeValueCaseInsensitive(sourceEl, KeyAttributeName);
                if (!string.IsNullOrWhiteSpace(key) && strippedSourceSet.Contains(key))
                {
                    strippedInSection++;
                    sourceEl.Remove();
                }
                else
                {
                    remainingSources++;
                }
            }

            if (remainingSources == 0 && strippedInSection > 0)
            {
                foreach (var clear in FindChildElements(section, ClearElementName).ToList())
                {
                    clear.Remove();
                }
            }

            if (!section.Elements().Any())
            {
                section.Remove();
            }
        }
    }

    private static void SanitizePackageSourceCredentials(
        XElement root,
        HashSet<string> strippedSourceSet,
        List<string> strippedDpapiSources,
        ILogger? logger)
    {
        foreach (var section in FindChildElements(root, PackageSourceCredentialsElementName).ToList())
        {
            foreach (var sourceEl in section.Elements().ToList())
            {
                var sourceName = DecodeXmlElementName(sourceEl.Name.LocalName);
                if (strippedSourceSet.Contains(sourceName))
                {
                    sourceEl.Remove();
                    continue;
                }

                var hasClearTextPassword = false;
                var dpapiEntries = new List<XElement>();

                foreach (var add in FindChildElements(sourceEl, AddElementName))
                {
                    var key = GetAttributeValueCaseInsensitive(add, KeyAttributeName);
                    if (string.Equals(key, ClearTextPasswordKeyName, StringComparison.OrdinalIgnoreCase))
                    {
                        hasClearTextPassword = true;
                    }
                    else if (string.Equals(key, PasswordKeyName, StringComparison.OrdinalIgnoreCase))
                    {
                        dpapiEntries.Add(add);
                    }
                }

                if (dpapiEntries.Count > 0)
                {
                    foreach (var entry in dpapiEntries)
                    {
                        entry.Remove();
                    }

                    strippedDpapiSources.Add(sourceName);
                    logger?.LogWarning(
                        "Stripped Windows DPAPI-encrypted <Password> credential for NuGet source '{SourceName}' when generating Linux container NuGet.Config. Configure <ClearTextPassword> or provide a native WSL ~/.nuget/NuGet/NuGet.Config.",
                        sourceName);

                    if (!hasClearTextPassword)
                    {
                        sourceEl.Remove();
                    }
                }
            }

            if (!section.Elements().Any())
            {
                section.Remove();
            }
        }
    }

    private static bool IsLinuxRootedPosixPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || IsWindowsRootedPath(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal);
    }

    private static IEnumerable<XElement> FindChildElements(XElement parent, string localName) =>
        parent.Elements().Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static string? GetAttributeValueCaseInsensitive(XElement element, string attributeName) =>
        element.Attributes()
            .FirstOrDefault(a => string.Equals(a.Name.LocalName, attributeName, StringComparison.OrdinalIgnoreCase))
            ?.Value;

    private static string DecodeXmlElementName(string encodedName)
    {
        try
        {
            return XmlConvert.DecodeName(encodedName);
        }
        catch (FormatException)
        {
            return encodedName;
        }
    }
}
