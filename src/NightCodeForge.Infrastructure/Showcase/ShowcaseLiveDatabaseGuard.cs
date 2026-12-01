using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Showcase;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Fail-fast guard preventing showcase mode from opening or mutating default live SQLite databases.
/// </summary>
public static class ShowcaseLiveDatabaseGuard
{
    private const string InMemoryDataSource = ":memory:";
    private const string FileUriSchemePrefix = "file:";

    /// <summary>
    /// Extracts the <c>Data Source</c> path from a SQLite connection string.
    /// </summary>
    public static string? ExtractSqliteDataSourcePath(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        var trimmed = connectionString.Trim();

        // Bare path fallback if connection string is not key-value pairs.
        if (!trimmed.Contains('='))
        {
            return NormalizeDataSource(trimmed);
        }

        try
        {
            var builder = new SqliteConnectionStringBuilder(trimmed);
            return NormalizeDataSource(builder.DataSource);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates that neither <paramref name="defaultConnectionString"/> nor <paramref name="hangfireConnectionString"/>
    /// targets a default live database file inside any of <paramref name="liveHostDirectories"/>.
    /// </summary>
    public static void EnsureNotLiveDatabase(
        string? defaultConnectionString,
        string? hangfireConnectionString,
        IEnumerable<string> liveHostDirectories)
    {
        ArgumentNullException.ThrowIfNull(liveHostDirectories);

        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var forbiddenPaths = new HashSet<string>(
            comparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var dir in liveHostDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var fullDir = Path.GetFullPath(dir);
            forbiddenPaths.Add(Path.GetFullPath(Path.Combine(fullDir, ShowcaseOptions.DefaultMainDbFileName)));
            forbiddenPaths.Add(Path.GetFullPath(Path.Combine(fullDir, ShowcaseOptions.DefaultHangfireDbFileName)));
        }

        ValidateConnection("DefaultConnection", defaultConnectionString, forbiddenPaths);
        ValidateConnection("HangfireConnection", hangfireConnectionString, forbiddenPaths);
    }

    private static string? NormalizeDataSource(string? rawDataSource)
    {
        if (string.IsNullOrWhiteSpace(rawDataSource))
        {
            return null;
        }

        var value = rawDataSource.Trim();
        if (value.StartsWith(FileUriSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var queryIndex = value.IndexOfAny(['?', '#']);
            var withoutQuery = queryIndex >= 0 ? value[..queryIndex] : value;

            if (string.Equals(withoutQuery, $"{FileUriSchemePrefix}{InMemoryDataSource}", StringComparison.OrdinalIgnoreCase))
            {
                return InMemoryDataSource;
            }

            if (Uri.TryCreate(withoutQuery, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                return string.IsNullOrWhiteSpace(uri.LocalPath) ? null : uri.LocalPath;
            }

            var stripped = Uri.UnescapeDataString(withoutQuery[FileUriSchemePrefix.Length..]);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                stripped.Length >= 3 &&
                stripped[0] == '/' &&
                char.IsAsciiLetter(stripped[1]) &&
                stripped[2] == ':')
            {
                stripped = stripped[1..];
            }

            return string.IsNullOrWhiteSpace(stripped) ? null : stripped;
        }

        return value;
    }

    private static void ValidateConnection(
        string connectionName,
        string? connectionString,
        IReadOnlySet<string> forbiddenPaths)
    {
        var dataSource = ExtractSqliteDataSourcePath(connectionString);
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            throw new ShowcaseLiveDatabaseGuardException(
                $"Showcase mode refused to start because '{connectionName}' has no SQLite Data Source path.");
        }

        if (string.Equals(dataSource, InMemoryDataSource, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string fullDataSource;
        try
        {
            fullDataSource = Path.GetFullPath(dataSource);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ShowcaseLiveDatabaseGuardException(
                $"Showcase mode refused to start because '{connectionName}' has an invalid SQLite path '{dataSource}': {ex.Message}",
                ex);
        }

        if (forbiddenPaths.Contains(fullDataSource))
        {
            throw new ShowcaseLiveDatabaseGuardException(
                $"Showcase mode refused to start against live database '{fullDataSource}' ({connectionName}). " +
                "Pass --showcase-dir <bundlePath> or configure isolated ConnectionStrings to avoid touching live data.");
        }
    }
}
