using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Represents a submodule declaration parsed from a repository's <c>.gitmodules</c> file.
/// </summary>
public sealed record GitSubmoduleEntry(
    string Name,
    string Path,
    string? Url);

/// <summary>
/// Parsed summary of <c>git submodule status --recursive</c> output.
/// </summary>
public sealed record GitSubmoduleStatusSummary(
    int TotalCount,
    IReadOnlyList<string> UninitializedPaths,
    IReadOnlyList<string> ModifiedOrDirtyPaths,
    IReadOnlyList<string> ConflictPaths)
{
    public bool HasIssues =>
        UninitializedPaths.Count > 0 ||
        ModifiedOrDirtyPaths.Count > 0 ||
        ConflictPaths.Count > 0;
}

/// <summary>
/// Pure parsing, validation, classification, and diagnostic formatting helpers for Git submodules.
/// </summary>
public static partial class GitSubmoduleHelper
{
    private static readonly string[] RemoteNetworkSchemes = ["https://", "http://", "ssh://", "git://"];

    [GeneratedRegex(@"^\s*\[submodule\s+""([^""]+)""\s*\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SubmoduleSectionRegex();

    [GeneratedRegex(@"^\s*\[submodule\s+([^\s\]]+)\s*\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex UnquotedSubmoduleSectionRegex();

    [GeneratedRegex(@"^\s*\[.+\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex AnyIniSectionRegex();

    [GeneratedRegex(@"^\s*([A-Za-z0-9_-]+)\s*=\s*(.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex IniKeyValueRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{40,64}\s+(.+?)(?:\s+\([^()]+\))?$")]
    private static partial Regex StatusLineBodyRegex();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex WindowsDrivePrefixRegex();

    [GeneratedRegex(@"^[^/\s:@]+@[^/\s:]+:.+")]
    private static partial Regex ScpStyleSshUrlRegex();

    /// <summary>
    /// Reads and parses declared <c>submodule.*.path</c> entries from <c>&lt;repoPath&gt;/.gitmodules</c>.
    /// Returns an empty list if <c>.gitmodules</c> is missing, empty, whitespace-only, or comment-only.
    /// </summary>
    public static IReadOnlyList<GitSubmoduleEntry> ReadDeclaredSubmodules(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return [];
        }

        var gitModulesPath = Path.Combine(repoPath, GitSubmoduleConstants.GitModulesFileName);
        if (!File.Exists(gitModulesPath))
        {
            return [];
        }

        var content = File.ReadAllText(gitModulesPath);
        return ParseDeclaredSubmodules(content);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <c>&lt;repoPath&gt;/.gitmodules</c> declares at least one
    /// <c>submodule.*.path</c> entry.
    /// </summary>
    public static bool HasDeclaredSubmodules(string repoPath) =>
        ReadDeclaredSubmodules(repoPath).Count > 0;

    /// <summary>
    /// Parses declared <c>submodule.*.path</c> entries from raw <c>.gitmodules</c> content.
    /// Entries without a non-empty <c>path</c> are excluded.
    /// Throws <see cref="InvalidOperationException"/> if any declared submodule <c>name</c> or <c>path</c>
    /// contains path traversal (<c>..</c>) segments or is rooted.
    /// </summary>
    public static IReadOnlyList<GitSubmoduleEntry> ParseDeclaredSubmodules(string? gitModulesContent)
    {
        if (string.IsNullOrWhiteSpace(gitModulesContent))
        {
            return [];
        }

        var entries = new List<GitSubmoduleEntry>();
        string? currentName = null;
        string? currentPath = null;
        string? currentUrl = null;

        void FlushCurrent()
        {
            if (!string.IsNullOrWhiteSpace(currentName) && !string.IsNullOrWhiteSpace(currentPath))
            {
                var safeName = ValidateSafeRelativeSubmodulePath(currentName, "submodule name");
                var safePath = ValidateSafeRelativeSubmodulePath(currentPath, "submodule path");
                entries.Add(new GitSubmoduleEntry(
                    safeName,
                    safePath,
                    string.IsNullOrWhiteSpace(currentUrl) ? null : currentUrl.Trim()));
            }

            currentName = null;
            currentPath = null;
            currentUrl = null;
        }

        var lines = gitModulesContent.Split(['\r', '\n']);
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            var quotedSection = SubmoduleSectionRegex().Match(trimmed);
            if (quotedSection.Success)
            {
                FlushCurrent();
                currentName = quotedSection.Groups[1].Value;
                continue;
            }

            var unquotedSection = UnquotedSubmoduleSectionRegex().Match(trimmed);
            if (unquotedSection.Success)
            {
                FlushCurrent();
                currentName = unquotedSection.Groups[1].Value;
                continue;
            }

            if (AnyIniSectionRegex().IsMatch(trimmed))
            {
                FlushCurrent();
                continue;
            }

            if (currentName is null)
            {
                continue;
            }

            var kv = IniKeyValueRegex().Match(trimmed);
            if (!kv.Success)
            {
                continue;
            }

            var key = kv.Groups[1].Value;
            var value = StripQuotes(kv.Groups[2].Value);

            if (string.Equals(key, "path", StringComparison.OrdinalIgnoreCase))
            {
                currentPath = value;
            }
            else if (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
            {
                currentUrl = value;
            }
        }

        FlushCurrent();
        return entries;
    }

    /// <summary>
    /// Parses the output of <c>git submodule status --recursive</c> into categorized submodule path lists.
    /// Preserves leading status prefix characters (<c>' '</c>, <c>'-'</c>, <c>'+'</c>, <c>'U'</c>) and supports paths containing spaces.
    /// </summary>
    public static GitSubmoduleStatusSummary ParseSubmoduleStatusOutput(string? statusOutput)
    {
        if (string.IsNullOrWhiteSpace(statusOutput))
        {
            return new GitSubmoduleStatusSummary(0, [], [], []);
        }

        var total = 0;
        var uninitialized = new List<string>();
        var modified = new List<string>();
        var conflicts = new List<string>();

        foreach (var rawLine in statusOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Length < 2)
            {
                continue;
            }

            var prefix = rawLine[0];
            var body = rawLine[1..];
            var match = StatusLineBodyRegex().Match(body);
            if (!match.Success)
            {
                continue;
            }

            var subPath = NormalizeSubmodulePath(match.Groups[1].Value);
            total++;

            switch (prefix)
            {
                case GitSubmoduleConstants.UninitializedPrefix:
                    uninitialized.Add(subPath);
                    break;
                case GitSubmoduleConstants.ModifiedPrefix:
                    modified.Add(subPath);
                    break;
                case GitSubmoduleConstants.ConflictPrefix:
                    conflicts.Add(subPath);
                    break;
            }
        }

        return new GitSubmoduleStatusSummary(total, uninitialized, modified, conflicts);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="path"/> is a safe relative submodule path/name
    /// with no rooted prefix or <c>..</c> traversal segments.
    /// </summary>
    public static bool IsSafeRelativeSubmodulePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim().Replace('\\', '/');
        if (trimmed.StartsWith('/') || WindowsDrivePrefixRegex().IsMatch(trimmed))
        {
            return false;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        return !segments.Any(s => s == "..");
    }

    /// <summary>
    /// Normalizes a submodule path or name and throws <see cref="InvalidOperationException"/>
    /// if it is empty, rooted, or contains <c>..</c> path traversal segments.
    /// </summary>
    public static string ValidateSafeRelativeSubmodulePath(string? rawValue, string label)
    {
        if (!IsSafeRelativeSubmodulePath(rawValue))
        {
            var redacted = GitCredentialRedactor.Redact(rawValue ?? "<empty>");
            throw new InvalidOperationException(
                $"Invalid {label} '{redacted}': submodule names and paths must be relative and must not contain '..' traversal segments.");
        }

        return NormalizeSubmodulePath(rawValue!);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="path"/> points to an initialized Git directory
    /// containing both <c>HEAD</c> and an <c>objects</c> directory.
    /// </summary>
    public static bool IsInitializedGitDir(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Directory.Exists(path) &&
        File.Exists(Path.Combine(path, GitSubmoduleConstants.HeadFileName)) &&
        Directory.Exists(Path.Combine(path, GitSubmoduleConstants.ObjectsDirectoryName));

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="path"/> is a submodule working tree containing a <c>.git</c> file or directory.
    /// </summary>
    public static bool IsInitializedSubmoduleWorkingTree(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        var gitEntry = Path.Combine(path, GitSubmoduleConstants.GitDirectoryName);
        return File.Exists(gitEntry) || Directory.Exists(gitEntry);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="url"/> is a relative Git submodule URL
    /// (<c>./...</c> or <c>../...</c>) resolved relative to the superproject's <c>origin</c>.
    /// </summary>
    public static bool IsRelativeSubmoduleUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var normalized = url.Trim().Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ||
               normalized.StartsWith("../", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="url"/> points to a local filesystem path or <c>file://</c> URL.
    /// </summary>
    public static bool IsLocalFilesystemUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (IsRelativeSubmoduleUrl(trimmed))
        {
            return true;
        }

        if (trimmed.StartsWith(GitSubmoduleConstants.FileUrlSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.StartsWith('/') || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        return WindowsDrivePrefixRegex().IsMatch(trimmed);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="url"/> references an external network transport
    /// (HTTP/HTTPS/SSH/Git/SCP-style remote).
    /// </summary>
    public static bool IsRemoteNetworkUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (IsLocalFilesystemUrl(trimmed))
        {
            return false;
        }

        foreach (var scheme in RemoteNetworkSchemes)
        {
            if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ScpStyleSshUrlRegex().IsMatch(trimmed);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="submoduleUrl"/> resolves over an external network transport,
    /// including relative URLs (<c>./...</c>, <c>../...</c>) whose enclosing <paramref name="parentOriginUrl"/> is a remote network URL.
    /// </summary>
    public static bool IsEffectiveRemoteNetworkUrl(string? submoduleUrl, string? parentOriginUrl) =>
        IsRemoteNetworkUrl(submoduleUrl) ||
        (IsRelativeSubmoduleUrl(submoduleUrl) && IsRemoteNetworkUrl(parentOriginUrl));

    /// <summary>
    /// Resolves a submodule URL against its enclosing repository's origin URL for propagating <c>parentOriginUrl</c> into nested submodules.
    /// </summary>
    public static string? ResolveChildParentOriginUrl(string? parentOriginUrl, string? submoduleUrl)
    {
        if (string.IsNullOrWhiteSpace(submoduleUrl))
        {
            return parentOriginUrl;
        }

        if (!IsRelativeSubmoduleUrl(submoduleUrl))
        {
            return submoduleUrl.Trim();
        }

        if (string.IsNullOrWhiteSpace(parentOriginUrl))
        {
            return submoduleUrl.Trim();
        }

        var trimmedParent = parentOriginUrl.Trim();
        if (IsRemoteNetworkUrl(trimmedParent))
        {
            if (Uri.TryCreate(trimmedParent.EndsWith('/') ? trimmedParent : trimmedParent + "/", UriKind.Absolute, out var baseUri) &&
                Uri.TryCreate(baseUri, submoduleUrl.Trim().Replace('\\', '/'), out var resolvedUri))
            {
                return resolvedUri.ToString().TrimEnd('/');
            }

            // SCP-style SSH URL (e.g., git@github.com:org/repo.git) — preserve remote classification
            return trimmedParent;
        }

        if (trimmedParent.StartsWith(GitSubmoduleConstants.FileUrlSchemePrefix, StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmedParent, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            return Path.GetFullPath(Path.Combine(fileUri.LocalPath, submoduleUrl.Trim()));
        }

        try
        {
            return Path.GetFullPath(Path.Combine(trimmedParent, submoduleUrl.Trim()));
        }
        catch (ArgumentException)
        {
            return trimmedParent;
        }
    }

    /// <summary>
    /// Formats a concise, credential-redacted warning describing submodule health issues and remediation guidance.
    /// </summary>
    public static string? BuildSubmoduleWarning(GitSubmoduleStatusSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (!summary.HasIssues)
        {
            return null;
        }

        var parts = new List<string>();
        if (summary.ConflictPaths.Count > 0)
        {
            parts.Add($"conflicted submodule(s): {string.Join(", ", summary.ConflictPaths)}");
        }

        if (summary.UninitializedPaths.Count > 0)
        {
            parts.Add($"uninitialized submodule(s): {string.Join(", ", summary.UninitializedPaths)}");
        }

        if (summary.ModifiedOrDirtyPaths.Count > 0)
        {
            parts.Add($"dirty or pointer-mismatched submodule(s): {string.Join(", ", summary.ModifiedOrDirtyPaths)}");
        }

        var message = $"Submodule issues detected ({string.Join("; ", parts)}). Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}' to synchronize submodules.";
        return GitCredentialRedactor.Redact(message);
    }

    /// <summary>
    /// Normalizes a submodule path to forward slashes without leading <c>./</c> or trailing slashes.
    /// </summary>
    public static string NormalizeSubmodulePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/').TrimEnd('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    /// <summary>
    /// Prepends <c>-c core.fsmonitor=false</c> to the provided Git argument list.
    /// </summary>
    public static string[] PrependNoFsMonitor(params string[] args)
    {
        var result = new string[2 + args.Length];
        result[0] = GitSubmoduleConstants.ConfigFlag;
        result[1] = GitSubmoduleConstants.NoFsMonitorConfigArg;
        Array.Copy(args, 0, result, 2, args.Length);
        return result;
    }

    private static string StripQuotes(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }
}
