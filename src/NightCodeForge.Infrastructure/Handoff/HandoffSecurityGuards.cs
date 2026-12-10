using System.Security.Cryptography;
using System.Text.RegularExpressions;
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

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));
}
