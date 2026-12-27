using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Cli.Web;

/// <summary>
/// Detects the NightCodeForge workspace ID corresponding to the current Git repository
/// using strictly read-only SQLite access and optional <c>config/machine-bindings.json</c>.
/// Fails open cleanly (returns <c>null</c>) when outside a repo or when the DB is missing/unmigrated.
/// </summary>
public static class WorkspaceContextDetector
{
    private const string InMemorySqliteDataSource = ":memory:";
    private const string WorkspacesQuery = "SELECT Id, Uid, RepositoryPath FROM Workspaces;";

    private static readonly JsonSerializerOptions BindingsJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string? FindGitRepositoryRoot(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        string current;
        try
        {
            current = Path.GetFullPath(startDirectory.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Justification: Invalid start directory fails open to unprefixed root route.
            _ = ex;
            return null;
        }

        if (!Directory.Exists(current))
        {
            return null;
        }

        var dir = new DirectoryInfo(current);
        while (dir is not null)
        {
            var gitPath = Path.Combine(dir.FullName, WebConstants.GitMarkerName);
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static int? TryDetectWorkspaceId(CliResolvedInstance instance, string? startDirectory) =>
        TryDetectWorkspaceId(
            instance,
            startDirectory,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

    internal static int? TryDetectWorkspaceId(
        CliResolvedInstance instance,
        string? startDirectory,
        bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var repoRoot = FindGitRepositoryRoot(startDirectory);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            return null;
        }

        var dbPath = TryExtractSqliteFilePath(instance.DefaultConnectionString);
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return null;
        }

        var bindings = TryLoadMachineBindings(instance.ConfigDirectory);
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRepoRoot = NormalizePath(repoRoot);
        if (string.IsNullOrWhiteSpace(normalizedRepoRoot))
        {
            return null;
        }

        // Security & safety invariant: strictly ReadOnly and Pooling=False so we never create or lock/migrate the DB.
        var readOnlyConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString;

        try
        {
            using var connection = new SqliteConnection(readOnlyConnStr);
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = WorkspacesQuery;

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                var uidRaw = reader.IsDBNull(1) ? null : reader.GetString(1);
                var dbRepoPath = reader.IsDBNull(2) ? null : reader.GetString(2);

                if (!string.IsNullOrWhiteSpace(dbRepoPath) &&
                    PathsMatch(normalizedRepoRoot, dbRepoPath, comparison))
                {
                    return id;
                }

                if (!string.IsNullOrWhiteSpace(uidRaw) &&
                    Guid.TryParse(uidRaw, out var uid) &&
                    bindings.TryGetValue(uid, out var boundRepoPath) &&
                    !string.IsNullOrWhiteSpace(boundRepoPath) &&
                    PathsMatch(normalizedRepoRoot, boundRepoPath, comparison))
                {
                    return id;
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or FormatException or InvalidCastException)
        {
            // Justification: Missing table, unmigrated schema, or unreadable DB fails open to the unprefixed route.
            _ = ex;
            return null;
        }

        return null;
    }

    private static string? TryExtractSqliteFilePath(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            var dataSource = builder.DataSource?.Trim();
            if (string.IsNullOrWhiteSpace(dataSource) ||
                string.Equals(dataSource, InMemorySqliteDataSource, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return dataSource;
        }
        catch (ArgumentException)
        {
            // Justification: Invalid connection string fails open to unprefixed route.
            return null;
        }
    }

    private static Dictionary<Guid, string> TryLoadMachineBindings(string configDirectory)
    {
        var result = new Dictionary<Guid, string>();
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return result;
        }

        var bindingsPath = Path.Combine(configDirectory, HandoffConstants.MachineBindingsFileName);
        if (!File.Exists(bindingsPath))
        {
            return result;
        }

        try
        {
            var json = File.ReadAllText(bindingsPath);
            var doc = JsonSerializer.Deserialize<MachineBindingsDocument>(json, BindingsJsonOptions);
            if (doc?.Workspaces is null)
            {
                return result;
            }

            foreach (var (uid, binding) in doc.Workspaces)
            {
                if (uid != Guid.Empty && !string.IsNullOrWhiteSpace(binding?.RepositoryPath))
                {
                    result[uid] = binding.RepositoryPath.Trim();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Justification: Optional machine-bindings.json may be missing/corrupt; fail open to DB paths.
            _ = ex;
        }

        return result;
    }

    private static bool PathsMatch(string normalizedRepoRoot, string candidatePath, StringComparison comparison)
    {
        var normalizedCandidate = NormalizePath(candidatePath);
        return !string.IsNullOrWhiteSpace(normalizedCandidate) &&
               string.Equals(normalizedRepoRoot, normalizedCandidate, comparison);
    }

    private static string? NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var trimmed = path.Trim();
            if (!Path.IsPathRooted(trimmed))
            {
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Justification: Malformed repository path in DB or bindings cannot match current repo root.
            _ = ex;
            return null;
        }
    }
}
