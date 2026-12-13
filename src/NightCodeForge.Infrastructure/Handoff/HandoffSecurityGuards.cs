using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Enforces Zip-Slip prevention, zero-secret archive auditing, Git remote credential sanitization,
/// symlink/reparse point rejection, and SHA-256 verification for handoff bundles.
/// </summary>
public static partial class HandoffSecurityGuards
{
    [GeneratedRegex(@"^[^/\s:@]+:[^@\s/]+@[^/\s:]+:", RegexOptions.CultureInvariant)]
    private static partial Regex ScpPasswordUrlRegex();

    private static readonly HashSet<string> AlwaysForbiddenExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        HandoffConstants.DefaultKeyFileName,
        HandoffConstants.UserKeysFileName,
        HandoffConstants.LegacyApiKeysFileName,
        HandoffConstants.MachineBindingsFileName,
        HandoffConstants.HandoffStateFileName,
        "secrets.json",
        "credentials.json",
        ".env",
        "id_rsa",
        "id_ed25519",
        "id_ecdsa",
        "id_dsa"
    };

    private static readonly HashSet<string> AlwaysForbiddenExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pfx",
        ".p12",
        ".pem",
        ".key",
        ".kdbx"
    };

    private static readonly HashSet<string> ExcludedBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db",
        ".db-wal",
        ".db-shm",
        ".bundle",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".webp",
        ".bmp",
        ".ico",
        ".pdf",
        ".zip",
        ".gz",
        ".tar",
        ".7z",
        ".exe",
        ".dll",
        ".so",
        ".dylib",
        ".pdb",
        ".bin",
        ".woff",
        ".woff2",
        ".ttf",
        ".otf",
        ".mp3",
        ".mp4",
        ".wav"
    };

    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding StrictUtf8WithBom = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private const int BinaryHeaderProbeBytes = 8192;

    private static readonly HashSet<string> SensitiveQueryParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "access_token",
        "auth",
        "apikey",
        "api_key",
        "password",
        "passwd",
        "secret",
        "private_token",
        "pat"
    };

    public static string ValidateAndNormalizeArchiveEntryPath(string rawEntryPath)
    {
        if (string.IsNullOrWhiteSpace(rawEntryPath))
        {
            throw new HandoffSecurityException("Archive entry path cannot be empty.");
        }

        if (rawEntryPath.Contains('\\') || rawEntryPath.Contains(':'))
        {
            throw new HandoffSecurityException($"Archive entry '{rawEntryPath}' contains forbidden backslash or drive/colon prefix.");
        }

        foreach (var ch in rawEntryPath)
        {
            if (char.IsControl(ch))
            {
                throw new HandoffSecurityException($"Archive entry '{rawEntryPath}' contains control characters.");
            }
        }

        if (rawEntryPath.StartsWith('/') || rawEntryPath.StartsWith('~') || rawEntryPath.EndsWith('/'))
        {
            throw new HandoffSecurityException($"Archive entry '{rawEntryPath}' must be a relative file path without leading or trailing slashes.");
        }

        var segments = rawEntryPath.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment == "." || segment == "..")
            {
                throw new HandoffSecurityException($"Archive entry '{rawEntryPath}' contains invalid path traversal segment '{segment}'.");
            }
        }

        return string.Join('/', segments);
    }

    public static string ResolveSafeExtractionPath(string extractionRoot, string rawEntryPath)
    {
        if (string.IsNullOrWhiteSpace(extractionRoot))
        {
            throw new ArgumentException("Extraction root cannot be empty.", nameof(extractionRoot));
        }

        var normalized = ValidateAndNormalizeArchiveEntryPath(rawEntryPath);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractionRoot));
        var fullRootWithSep = fullRoot + Path.DirectorySeparatorChar;
        var relativeOsPath = normalized.Replace('/', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativeOsPath));

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!combined.StartsWith(fullRootWithSep, pathComparison))
        {
            throw new HandoffSecurityException($"Archive entry '{rawEntryPath}' escapes extraction root '{fullRoot}'.");
        }

        return combined;
    }

    public static bool IsForbiddenSecretPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        if (string.Equals(segments[0], HandoffConstants.ConfigDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = segments[^1];
        if (AlwaysForbiddenExactFileNames.Contains(fileName) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && AlwaysForbiddenExtensions.Contains(ext))
        {
            return true;
        }

        var isNcfConfigScope = segments.Length == 1 ||
            segments[..^1].Any(s =>
                string.Equals(s, HandoffConstants.DotNightCodeForgeEntryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, HandoffConstants.DotNightCodeForgeDiskName, StringComparison.OrdinalIgnoreCase));

        if (isNcfConfigScope &&
            (string.Equals(fileName, HandoffConstants.ConfigJsonFileName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(ext, ".dat", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static void AssertZeroSecrets(IEnumerable<string> archiveRelativePaths)
    {
        ArgumentNullException.ThrowIfNull(archiveRelativePaths);

        foreach (var path in archiveRelativePaths)
        {
            if (IsForbiddenSecretPath(path))
            {
                throw new HandoffSecurityException(
                    $"Zero-secret handoff violation: forbidden secret/configuration path '{path}' cannot be packaged or imported.");
            }
        }
    }

    public static void EnsureNoReparsePoints(string rootDirectory, string targetPath)
    {
        if (AgentMemoryReparseGuard.HasReparsePointInChain(rootDirectory, targetPath, includeRoot: true))
        {
            throw new HandoffSecurityException(
                $"Symbolic link or reparse point detected at '{targetPath}' (under '{rootDirectory}'), which is forbidden in handoff payloads.");
        }
    }

    public static string SanitizeRemoteUrl(string rawUrl, string remoteName)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new HandoffSecurityException($"Git remote '{remoteName}' URL cannot be empty.");
        }

        var trimmed = rawUrl.Trim();
        if (ScpPasswordUrlRegex().IsMatch(trimmed))
        {
            throw new HandoffSecurityException(
                $"Git remote '{remoteName}' SCP URL contains an embedded password that cannot be transferred.");
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                if (HasSensitiveQueryParameters(uri.Query))
                {
                    throw new HandoffSecurityException(
                        $"Git remote '{remoteName}' URL contains sensitive credential query parameters that cannot be safely transferred.");
                }

                var builder = new UriBuilder(uri);
                if (!string.IsNullOrEmpty(builder.UserName) || !string.IsNullOrEmpty(builder.Password))
                {
                    builder.UserName = string.Empty;
                    builder.Password = string.Empty;
                }

                var sanitized = builder.Uri.AbsoluteUri;
                if (!string.Equals(GitCredentialRedactor.Redact(sanitized), sanitized, StringComparison.Ordinal))
                {
                    throw new HandoffSecurityException(
                        $"Git remote '{remoteName}' URL contains embedded token material that cannot be safely transferred.");
                }

                return sanitized;
            }

            if (string.Equals(uri.Scheme, "ssh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, "git", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(uri.UserInfo) && uri.UserInfo.Contains(':', StringComparison.Ordinal))
                {
                    throw new HandoffSecurityException(
                        $"Git remote '{remoteName}' SSH/Git URL contains an embedded password in userinfo.");
                }

                if (!string.Equals(GitCredentialRedactor.Redact(trimmed), trimmed, StringComparison.Ordinal))
                {
                    throw new HandoffSecurityException(
                        $"Git remote '{remoteName}' URL contains embedded token material.");
                }

                return trimmed;
            }
        }

        if (!string.Equals(GitCredentialRedactor.Redact(trimmed), trimmed, StringComparison.Ordinal))
        {
            throw new HandoffSecurityException(
                $"Git remote '{remoteName}' URL contains embedded credential material.");
        }

        return trimmed;
    }

    private static bool HasSensitiveQueryParameters(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIdx = pair.IndexOf('=', StringComparison.Ordinal);
            var rawKey = eqIdx >= 0 ? pair[..eqIdx] : pair;
            var decodedKey = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
            if (SensitiveQueryParamNames.Contains(decodedKey))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static bool IsExcludedFromTextSecretScan(string archiveRelativePath)
    {
        if (string.IsNullOrWhiteSpace(archiveRelativePath))
        {
            return true;
        }

        var ext = Path.GetExtension(archiveRelativePath.Trim());
        return !string.IsNullOrEmpty(ext) && ExcludedBinaryExtensions.Contains(ext);
    }

    /// <summary>
    /// Scans and redacts staged UTF-8 text artifacts (transcripts, dirty patches, untracked files, memory, etc.)
    /// in place prior to manifest SHA-256 digest calculation, skipping binary files (<c>*.db</c>, <c>*.bundle</c>, images, archives).
    /// </summary>
    public static async Task<IReadOnlyList<string>> SanitizeStagedTextArtifactsAsync(
        string stagingRoot,
        IEnumerable<string> archiveRelativePaths,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        ArgumentNullException.ThrowIfNull(archiveRelativePaths);
        ArgumentNullException.ThrowIfNull(secretRedactor);

        var redactedPaths = new List<string>();
        foreach (var relPath in archiveRelativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsExcludedFromTextSecretScan(relPath))
            {
                continue;
            }

            var fullPath = ResolveSafeExtractionPath(stagingRoot, relPath);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            var rawBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (rawBytes.Length == 0)
            {
                continue;
            }

            var probeLen = Math.Min(rawBytes.Length, BinaryHeaderProbeBytes);
            if (rawBytes.AsSpan(0, probeLen).IndexOf((byte)0) >= 0)
            {
                continue;
            }

            var hasUtf8Bom = rawBytes.Length >= 3 &&
                rawBytes[0] == 0xEF &&
                rawBytes[1] == 0xBB &&
                rawBytes[2] == 0xBF;
            var textBytes = hasUtf8Bom ? rawBytes.AsSpan(3) : rawBytes.AsSpan();

            string decoded;
            try
            {
                decoded = StrictUtf8NoBom.GetString(textBytes);
            }
            catch (DecoderFallbackException)
            {
                // Binary or non-UTF-8 file: skip text redaction safely.
                continue;
            }

            var redacted = relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? SecretRedactor.RedactJson(secretRedactor, decoded)
                : secretRedactor.Redact(decoded);
            if (!string.Equals(redacted, decoded, StringComparison.Ordinal))
            {
                var writeEncoding = hasUtf8Bom ? StrictUtf8WithBom : StrictUtf8NoBom;
                await File.WriteAllTextAsync(fullPath, redacted, writeEncoding, cancellationToken).ConfigureAwait(false);
                redactedPaths.Add(relPath);
            }
        }

        return redactedPaths;
    }

    /// <summary>
    /// Sanitizes persisted agent text columns in a staged SQLite snapshot (<c>db/nightcodeforge.db</c>)
    /// before manifest hashing and bundling.
    /// </summary>
    public static async Task<int> SanitizeStagedDatabaseAsync(
        string sqliteDbPath,
        ISecretRedactor secretRedactor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqliteDbPath);
        ArgumentNullException.ThrowIfNull(secretRedactor);

        if (!File.Exists(sqliteDbPath))
        {
            return 0;
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = sqliteDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };

        int updatedRows = 0;
        try
        {
            await using var conn = new SqliteConnection(builder.ConnectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var tablesCmd = conn.CreateCommand())
            {
                tablesCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
                await using var tableReader = await tablesCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await tableReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!tableReader.IsDBNull(0))
                    {
                        existingTables.Add(tableReader.GetString(0));
                    }
                }
            }

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "ConversationTurns", "Id",
                [
                    new("Content", IsJson: false),
                    new("ThinkingTrace", IsJson: false),
                    new("ToolArguments", IsJson: true),
                    new("ToolResult", IsJson: true),
                    new("MetadataJson", IsJson: true)
                ],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "Conversations", "Id",
                [new("Summary", IsJson: false)],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "ExecutionLogs", "Id",
                [
                    new("Message", IsJson: false),
                    new("PayloadJson", IsJson: true)
                ],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "StageCheckpoints", "Id",
                [new("SerializedMemory", IsJson: true)],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "StageExecutionRecords", "Id",
                [new("OutputDataJson", IsJson: true)],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "Tasks", "Id",
                [new("PipelineDataJson", IsJson: true)],
                cancellationToken).ConfigureAwait(false);

            updatedRows += await SanitizeTableColumnsAsync(
                conn, tx, existingTables, secretRedactor,
                "Questions", "Id",
                [
                    new("Prompt", IsJson: false),
                    new("Rationale", IsJson: false),
                    new("OptionsJson", IsJson: true),
                    new("Answer", IsJson: false)
                ],
                cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

            if (updatedRows > 0)
            {
                await using var vacuumCmd = conn.CreateCommand();
                vacuumCmd.CommandText = "VACUUM;";
                await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }

        return updatedRows;
    }

    private readonly record struct SanitizedColumn(string Name, bool IsJson);

    private static async Task<int> SanitizeTableColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> existingTables,
        ISecretRedactor secretRedactor,
        string tableName,
        string keyColumn,
        SanitizedColumn[] columns,
        CancellationToken cancellationToken)
    {
        if (!existingTables.Contains(tableName))
        {
            return 0;
        }

        var updates = new List<(long Id, string?[] Values)>();
        var selectCols = string.Join(", ", columns.Select(c => c.Name));
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {keyColumn}, {selectCols} FROM {tableName};";
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var rowValues = new string?[columns.Length];
                var changed = false;

                for (int i = 0; i < columns.Length; i++)
                {
                    if (reader.IsDBNull(i + 1))
                    {
                        rowValues[i] = null;
                        continue;
                    }

                    var raw = reader.GetString(i + 1);
                    var redacted = columns[i].IsJson
                        ? SecretRedactor.RedactJson(secretRedactor, raw)
                        : secretRedactor.Redact(raw);
                    rowValues[i] = redacted;
                    if (!string.Equals(redacted, raw, StringComparison.Ordinal))
                    {
                        changed = true;
                    }
                }

                if (changed)
                {
                    updates.Add((id, rowValues));
                }
            }
        }

        if (updates.Count == 0)
        {
            return 0;
        }

        var setClause = string.Join(", ", columns.Select((col, idx) => $"{col.Name} = @p{idx}"));
        await using var updateCmd = conn.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = $"UPDATE {tableName} SET {setClause} WHERE {keyColumn} = @id;";

        var colParams = new SqliteParameter[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            colParams[i] = updateCmd.Parameters.Add($"@p{i}", SqliteType.Text);
        }
        var idParam = updateCmd.Parameters.Add("@id", SqliteType.Integer);

        foreach (var (id, values) in updates)
        {
            idParam.Value = id;
            for (int i = 0; i < colParams.Length; i++)
            {
                colParams[i].Value = (object?)values[i] ?? DBNull.Value;
            }
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return updates.Count;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));
}
