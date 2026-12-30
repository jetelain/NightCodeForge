using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Memory;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Unified virtual path resolver and boundary guard for Host C# file tools and non-container WSL2/BareHost bash commands.
/// Eliminates the need for on-disk symlinks.
/// </summary>
public interface ISandboxPathResolver
{
    SandboxScopeDescriptor Scope { get; }

    SandboxMountTable MountTable { get; }

    /// <summary>
    /// Resolves any agent-supplied path (relative to VirtualRootPath, absolute /workspace/..., /nightcodeforge/..., or /tmp/...)
    /// to its backing Host C# filesystem path, enforcing strict mount boundaries and read-only guards.
    /// </summary>
    string ResolveHostPath(string path, bool forWrite = false);

    /// <summary>
    /// Resolves the effective working directory for a bash command on the given execution tier.
    /// </summary>
    string ResolveBashWorkingDirectory(string? workingDirectory, ExecutionTier targetTier);

    /// <summary>
    /// Translates explicit virtual path prefixes (/workspace/... or /nightcodeforge/&lt;subpath&gt;/...) in bash commands
    /// to their backing WSL2 or Host directory paths when executing outside a container.
    /// In ContainerSandbox mode, returns the command unchanged.
    /// </summary>
    string TranslateBashCommand(string command, ExecutionTier targetTier);
}

/// <summary>
/// Default implementation of <see cref="ISandboxPathResolver"/> performing longest-prefix virtual mount matching,
/// strict path traversal boundary validation, read-only enforcement, and non-container bash command path rewriting.
/// </summary>
public sealed partial class SandboxPathResolver : ISandboxPathResolver
{
    private const string WorkspacesRelativeMarker = ".nightcodeforge/wks/";
    private const int MaxNestedShellDepth = 8;

    [GeneratedRegex(
        @"(?<=^|[\s'""=:;(\[{,+|&><`-])(?:/workspace/attachments|workspace/attachments|[^\s'""]*\.nightcodeforge/wks/\d+/attachments)(?=$|/|[\s'""=:;)\]}},|&><`])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentsReferenceRegex();

    [GeneratedRegex(
        @"(?<=^|[\s'""=:;(\[{,+|&><`-])(?:/workspace/refs|workspace/refs|[^\s'""]*\.nightcodeforge/wks/\d+/refs)(?=$|/|[\s'""=:;)\]}},|&><`])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceMountsRegex();

    [GeneratedRegex(
        @"open\s*\([^)]*(?:['""][wax][bt+]*['""]|['""]r\+[bt]*['""]|mode\s*=\s*['""][^'""]*[wax+])|\.(?:write_text|write_bytes)\s*\(|\b(?:os\.(?:unlink|remove|rename|replace|mkdir|makedirs|rmdir|chmod|chown|truncate|symlink|link)|shutil\.)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex PythonWritePrimitiveRegex();

    [GeneratedRegex(
        @"\b(?:writeFile(?:Sync)?|appendFile(?:Sync)?|unlink(?:Sync)?|rm(?:Sync)?|rmdir(?:Sync)?|rename(?:Sync)?|mkdir(?:Sync)?|truncate(?:Sync)?|chmod(?:Sync)?|chown(?:Sync)?|copyFile(?:Sync)?|createWriteStream|openSync)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex NodeWritePrimitiveRegex();

    [GeneratedRegex(
        @"\b(?:File\.(?:write|delete|unlink|rename|truncate|chmod|chown|utime|symlink|link)|FileUtils\.|Dir\.(?:mkdir|rmdir|delete|unlink)|IO\.write)\b|File\.open\s*\([^)]*['""](?:[wax]|r\+)[bt+]*['""]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex RubyWritePrimitiveRegex();

    [GeneratedRegex(
        @"\b(?:unlink|rename|mkdir|rmdir|chmod|chown|truncate|symlink|link)\b|\bopen\s*\([^)]*['""](?:>{1,2}|\+>|\+<|\+>>)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex PerlWritePrimitiveRegex();

    private static readonly HashSet<string> NestedShellBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "zsh", "dash"
    };

    private static readonly HashSet<string> MutatingBashBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "rmdir", "mv", "touch", "mkdir", "chmod", "chown", "chgrp",
        "ln", "truncate", "dd", "tee", "install", "unlink", "shred", "mktemp", "cpio"
    };

    private readonly ConcurrentDictionary<ExecutionTier, (Regex? Pattern, IReadOnlyList<(string VirtualPrefix, string TargetPrefix)> OrderedMappings)> _compiledTierPatterns = new();

    private enum BashQuoteState
    {
        None,
        Single,
        Double
    }

    public SandboxScopeDescriptor Scope { get; }
    public SandboxMountTable MountTable => Scope.MountTable;

    internal bool? IsWindowsOverride { get; init; }

    public SandboxPathResolver(SandboxScopeDescriptor scope)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
    }

    public string ResolveHostPath(string path, bool forWrite = false)
    {
        var raw = (path ?? string.Empty).Trim();
        var normalized = raw.Replace('\\', '/');

        // 1. Check if the path is already a rooted host/WSL path inside one of our configured mounts
        if (!string.IsNullOrEmpty(raw) && TryResolveAlreadyMappedHostOrWslPath(raw, normalized, forWrite, out var mappedHostPath))
        {
            return mappedHostPath;
        }

        // 2. Check virtual /tmp path
        if (normalized.Equals("/tmp", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveVirtualTmpPath(raw, forWrite);
        }

        // 3. Strip leading ./ or .\
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            raw = raw[2..].TrimStart('/', '\\');
            normalized = raw.Replace('\\', '/');
        }

        // 4. Determine whether the path is an explicit virtual path (/workspace..., /nightcodeforge..., /clone...) or a relative path
        var virtualRoot = Scope.VirtualRootPath;
        var virtualRootNoSlash = virtualRoot.TrimStart('/');

        bool isVirtualPrefixed =
            normalized.Equals(virtualRoot, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(virtualRoot + "/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(virtualRootNoSlash, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(virtualRootNoSlash + "/", StringComparison.OrdinalIgnoreCase) ||
            (virtualRoot.Equals(SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase) &&
             (normalized.Equals("/clone", StringComparison.OrdinalIgnoreCase) ||
              normalized.StartsWith("/clone/", StringComparison.OrdinalIgnoreCase)));

        if (isVirtualPrefixed)
        {
            var canonicalVirtual = CanonicalizeExplicitVirtualPath(normalized, path ?? string.Empty);
            return ResolveCanonicalVirtualPathToHost(canonicalVirtual, path ?? string.Empty, forWrite);
        }

        // 5. Reject rooted paths that do not belong to the virtual root or any configured mount
        if (IsRootedNonVirtualPath(raw, normalized))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{path}' resolves outside the allowed workspace sandbox.");
        }

        // 6. Relative path: resolve relative to DefaultWorkingDirectory and match longest prefix in MountTable
        if (!TryNormalizeRelativeSegments(normalized, out var cleanRel))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{path}' resolves outside the allowed workspace sandbox.");
        }

        var baseVirtual = !string.IsNullOrWhiteSpace(Scope.DefaultWorkingDirectory)
            ? Scope.DefaultWorkingDirectory.TrimEnd('/')
            : virtualRoot;

        var synthesizedVirtual = string.IsNullOrEmpty(cleanRel)
            ? baseVirtual
            : $"{baseVirtual}/{cleanRel}";

        return ResolveCanonicalVirtualPathToHost(synthesizedVirtual, path ?? string.Empty, forWrite);
    }

    public string ResolveBashWorkingDirectory(string? workingDirectory, ExecutionTier targetTier)
    {
        if (targetTier == ExecutionTier.ContainerSandbox)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) ||
                workingDirectory.Trim() is "." or "./")
            {
                return Scope.DefaultWorkingDirectory;
            }

            var trimmed = workingDirectory.Trim();
            var norm = trimmed.Replace('\\', '/');
            if (norm.Length > 1)
            {
                norm = norm.TrimEnd('/');
            }

            if (norm.Equals(Scope.VirtualRootPath, StringComparison.OrdinalIgnoreCase))
            {
                return Scope.DefaultWorkingDirectory;
            }

            if (TryResolveAlreadyMappedHostOrWslPath(trimmed, norm, forWrite: false, out _))
            {
                return MapHostOrWslDirectoryToVirtual(norm);
            }

            if (norm.Equals("/tmp", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveTmpSubPath(trimmed, out var tmpSub))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{workingDirectory}' resolves outside the allowed workspace sandbox.");
                }
                return string.IsNullOrEmpty(tmpSub) ? "/tmp" : $"/tmp/{tmpSub}";
            }

            if (norm.StartsWith(Scope.VirtualRootPath + "/", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("/clone", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("/clone/", StringComparison.OrdinalIgnoreCase))
            {
                var canonical = CanonicalizeExplicitVirtualPath(norm, workingDirectory);
                if (IsVirtualAttachmentsPath(canonical) && !MountTable.HasAttachmentsMount)
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
                }
                if (!MountTable.TryMatchLongestPrefix(canonical, out var matchedWorkDirMount, out _) ||
                    (SandboxMountTable.IsVirtualReferenceMountPath(canonical) &&
                     !SandboxMountTable.IsVirtualReferenceMountPath(matchedWorkDirMount?.VirtualMountPath)))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{workingDirectory}' resolves outside the allowed workspace sandbox.");
                }
                return canonical;
            }

            if (!IsRootedNonVirtualPath(trimmed, norm))
            {
                var rel = norm;
                while (rel.StartsWith("./", StringComparison.Ordinal))
                {
                    rel = rel[2..].TrimStart('/');
                }
                if (!TryNormalizeRelativeSegments(rel, out var cleanRel))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{workingDirectory}' resolves outside the allowed workspace sandbox.");
                }
                if (string.IsNullOrEmpty(cleanRel))
                {
                    return Scope.DefaultWorkingDirectory;
                }

                var candidateVirtual = $"{Scope.DefaultWorkingDirectory.TrimEnd('/')}/{cleanRel}";
                if (IsVirtualAttachmentsPath(candidateVirtual) && !MountTable.HasAttachmentsMount)
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
                }
                if (!MountTable.TryMatchLongestPrefix(candidateVirtual, out var matchedCandidateMount, out _) ||
                    (SandboxMountTable.IsVirtualReferenceMountPath(candidateVirtual) &&
                     !SandboxMountTable.IsVirtualReferenceMountPath(matchedCandidateMount?.VirtualMountPath)))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{workingDirectory}' resolves outside the allowed workspace sandbox.");
                }
                return candidateVirtual;
            }

            // Host or WSL path supplied as workingDirectory: verify it maps to an allowed mount
            _ = ResolveHostPath(workingDirectory, forWrite: false);
            return MapHostOrWslDirectoryToVirtual(norm);
        }

        // Non-container execution tier (WslDirect or BareHost)
        if (string.IsNullOrWhiteSpace(workingDirectory) ||
            workingDirectory.Trim() is "." or "./" ||
            string.Equals(workingDirectory.Trim().Replace('\\', '/').TrimEnd('/'), Scope.VirtualRootPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(workingDirectory.Trim().Replace('\\', '/').TrimEnd('/'), Scope.DefaultWorkingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            if (MountTable.TryMatchLongestPrefix(Scope.DefaultWorkingDirectory, out var defaultMount, out var rem) &&
                defaultMount != null)
            {
                return CombineTargetDirectory(defaultMount, rem, targetTier);
            }

            if (!string.IsNullOrWhiteSpace(MountTable.NonContainerFallbackWorkingDirectory))
            {
                return ResolveFallbackWorkingDirectory(MountTable.NonContainerFallbackWorkingDirectory, targetTier);
            }

            throw new UnauthorizedAccessException(
                $"Access denied: Default working directory '{Scope.DefaultWorkingDirectory}' is not mapped in scope '{Scope.ScopeCacheKey}'.");
        }

        if (targetTier == ExecutionTier.BareHost)
        {
            return ResolveHostPath(workingDirectory, forWrite: false);
        }

        // WslDirect with explicit workingDirectory
        return ResolveWslPath(workingDirectory);
    }

    public string TranslateBashCommand(string command, ExecutionTier targetTier)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return command;
        }

        ValidateBashAttachmentsAccess(command, MountTable, Scope.ScopeCacheKey);
        ValidateBashReferenceMountsAccess(command, MountTable, Scope.ScopeCacheKey);

        if (targetTier == ExecutionTier.ContainerSandbox)
        {
            return command;
        }

        var (regex, ordered) = _compiledTierPatterns.GetOrAdd(targetTier, BuildTierTranslationPattern);
        if (regex == null || ordered.Count == 0)
        {
            return command;
        }

        var matches = regex.Matches(command);
        if (matches.Count == 0)
        {
            return command;
        }

        var isWindowsBareHost = targetTier == ExecutionTier.BareHost && (IsWindowsOverride ?? OperatingSystem.IsWindows());
        var sb = new StringBuilder(command.Length + 32);
        var cursor = 0;
        var quoteState = BashQuoteState.None;

        foreach (Match match in matches)
        {
            if (match.Index > cursor)
            {
                quoteState = AdvanceQuoteState(command, cursor, match.Index, quoteState, isWindowsBareHost);
                sb.Append(command, cursor, match.Index - cursor);
            }

            var mapping = ordered.First(c => string.Equals(c.VirtualPrefix, match.Value, StringComparison.OrdinalIgnoreCase));
            sb.Append(FormatTranslatedTarget(mapping.TargetPrefix, quoteState, isWindowsBareHost));
            cursor = match.Index + match.Length;
        }

        if (cursor < command.Length)
        {
            sb.Append(command, cursor, command.Length - cursor);
        }

        return sb.ToString();
    }

    private static BashQuoteState AdvanceQuoteState(
        string command,
        int startIndex,
        int endIndex,
        BashQuoteState initialState,
        bool isWindowsBareHost)
    {
        var state = initialState;
        for (var i = startIndex; i < endIndex; i++)
        {
            var ch = command[i];
            switch (state)
            {
                case BashQuoteState.None:
                    if (!isWindowsBareHost && ch == '\\' && i + 1 < endIndex)
                    {
                        i++;
                    }
                    else if (ch == '\'')
                    {
                        state = BashQuoteState.Single;
                    }
                    else if (ch == '"')
                    {
                        state = BashQuoteState.Double;
                    }
                    break;

                case BashQuoteState.Single:
                    if (ch == '\'')
                    {
                        state = BashQuoteState.None;
                    }
                    break;

                case BashQuoteState.Double:
                    if (ch == '\\' && i + 1 < endIndex && (!isWindowsBareHost || command[i + 1] == '"'))
                    {
                        i++;
                    }
                    else if (ch == '"')
                    {
                        state = BashQuoteState.None;
                    }
                    break;
            }
        }

        return state;
    }

    private static string FormatTranslatedTarget(string targetPrefix, BashQuoteState quoteState, bool isWindowsBareHost)
    {
        if (!RequiresShellQuoting(targetPrefix))
        {
            return targetPrefix;
        }

        return quoteState switch
        {
            BashQuoteState.None => isWindowsBareHost
                ? QuoteWindowsCmdArgument(targetPrefix)
                : ShellQuoting.QuotePosix(targetPrefix),
            BashQuoteState.Single => isWindowsBareHost
                ? targetPrefix
                : targetPrefix.Replace("'", "'\\''", StringComparison.Ordinal),
            BashQuoteState.Double => isWindowsBareHost
                ? targetPrefix.Replace("\"", "\\\"", StringComparison.Ordinal)
                : EscapePosixDoubleQuoted(targetPrefix),
            _ => targetPrefix
        };
    }

    private static bool RequiresShellQuoting(string path)
    {
        foreach (var ch in path)
        {
            if (char.IsWhiteSpace(ch) ||
                ch is '\'' or '"' or '\\' or '$' or '`' or '&' or '|' or ';' or
                '(' or ')' or '<' or '>' or '*' or '?' or '[' or ']' or
                '{' or '}' or '#' or '!' or '~' or '%' or '^' or '=')
            {
                return true;
            }
        }

        return false;
    }

    private static string QuoteWindowsCmdArgument(string value) =>
        "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string EscapePosixDoubleQuoted(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal);

    private (Regex? Pattern, IReadOnlyList<(string VirtualPrefix, string TargetPrefix)> OrderedMappings) BuildTierTranslationPattern(ExecutionTier targetTier)
    {
        var candidates = new List<(string VirtualPrefix, string TargetPrefix)>();
        foreach (var entry in MountTable.Entries)
        {
            var target = targetTier == ExecutionTier.WslDirect
                ? entry.WslTargetDirectoryPath
                : entry.HostDirectoryPath;

            if (!string.IsNullOrWhiteSpace(entry.VirtualMountPath) && !string.IsNullOrWhiteSpace(target))
            {
                var normalizedTarget = target.Replace('\\', '/').TrimEnd('/');
                candidates.Add((entry.VirtualMountPath, normalizedTarget));
            }
        }

        if (MountTable.SandboxTmpMount != null)
        {
            var tmpTarget = targetTier == ExecutionTier.WslDirect
                ? MountTable.SandboxTmpMount.WslTargetDirectoryPath
                : MountTable.SandboxTmpMount.HostDirectoryPath;

            var normalizedTmpTarget = tmpTarget?.Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(normalizedTmpTarget) &&
                !string.Equals(normalizedTmpTarget, "/tmp", StringComparison.Ordinal))
            {
                candidates.Add(("/tmp", normalizedTmpTarget));
            }
        }

        if (candidates.Count == 0)
        {
            return (null, []);
        }

        var ordered = candidates
            .OrderByDescending(c => c.VirtualPrefix.Length)
            .ToList();

        var pattern = string.Join("|", ordered.Select(c => Regex.Escape(c.VirtualPrefix)));
        var regex = new Regex(
            $@"(?<=^|[\s'""=:;(\[{{,+|&><`-])({pattern})(?=$|/|[\s'""=:;)\]}},|&><`])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        return (regex, ordered);
    }

    private string ResolveWslPath(string path)
    {
        var raw = path.Trim();
        var normalized = raw.Replace('\\', '/');

        if (normalized.Equals("/tmp", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryResolveTmpSubPath(raw, out var tmpSub))
            {
                throw new UnauthorizedAccessException(
                    $"Access denied: Path '{path}' resolves outside the allowed workspace sandbox.");
            }
            if (MountTable.SandboxTmpMount != null && !string.IsNullOrWhiteSpace(MountTable.SandboxTmpMount.WslTargetDirectoryPath))
            {
                var baseTmp = MountTable.SandboxTmpMount.WslTargetDirectoryPath.Replace('\\', '/').TrimEnd('/');
                return string.IsNullOrEmpty(tmpSub) ? baseTmp : $"{baseTmp}/{tmpSub}";
            }
            return string.IsNullOrEmpty(tmpSub) ? "/tmp" : $"/tmp/{tmpSub}";
        }

        // First validate via ResolveHostPath (enforces boundary & mount existence)
        _ = ResolveHostPath(path, forWrite: false);

        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            raw = raw[2..].TrimStart('/', '\\');
            normalized = raw.Replace('\\', '/');
        }

        var virtualRoot = Scope.VirtualRootPath;
        var virtualRootNoSlash = virtualRoot.TrimStart('/');
        bool isVirtualPrefixed =
            normalized.Equals(virtualRoot, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(virtualRoot + "/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(virtualRootNoSlash, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(virtualRootNoSlash + "/", StringComparison.OrdinalIgnoreCase) ||
            (virtualRoot.Equals(SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase) &&
             (normalized.Equals("/clone", StringComparison.OrdinalIgnoreCase) ||
              normalized.StartsWith("/clone/", StringComparison.OrdinalIgnoreCase)));

        string canonicalVirtual;
        if (isVirtualPrefixed)
        {
            canonicalVirtual = CanonicalizeExplicitVirtualPath(normalized, path);
        }
        else if (!IsRootedNonVirtualPath(raw, normalized))
        {
            TryNormalizeRelativeSegments(normalized, out var cleanRel);
            canonicalVirtual = string.IsNullOrEmpty(cleanRel)
                ? Scope.DefaultWorkingDirectory
                : $"{Scope.DefaultWorkingDirectory.TrimEnd('/')}/{cleanRel}";
        }
        else
        {
            return normalized;
        }

        if (MountTable.TryMatchLongestPrefix(canonicalVirtual, out var matched, out var rem) && matched != null)
        {
            return CombineTargetDirectory(matched, rem, ExecutionTier.WslDirect);
        }

        throw new UnauthorizedAccessException(
            $"Access denied: Path '{path}' resolves outside the allowed workspace sandbox.");
    }

    private string ResolveCanonicalVirtualPathToHost(string canonicalVirtualPath, string originalPath, bool forWrite)
    {
        if (IsVirtualAttachmentsPath(canonicalVirtualPath) && !MountTable.HasAttachmentsMount)
        {
            throw new UnauthorizedAccessException(
                $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
        }

        if (!MountTable.TryMatchLongestPrefix(canonicalVirtualPath, out var matchedMount, out var remainder) ||
            matchedMount == null)
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{originalPath}' is not mapped in the sandbox mount table and resolves outside the allowed workspace sandbox.");
        }

        if (SandboxMountTable.IsVirtualReferenceMountPath(canonicalVirtualPath) &&
            !SandboxMountTable.IsVirtualReferenceMountPath(matchedMount.VirtualMountPath))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: '{canonicalVirtualPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
        }

        if (forWrite && IsEffectivelyReadOnly(matchedMount))
        {
            throw new UnauthorizedAccessException(
                ReadOnlyMountMessage(matchedMount.VirtualMountPath));
        }

        if (!TryNormalizeRelativeSegments(remainder, out var cleanRemainder))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{originalPath}' resolves outside the allowed workspace sandbox.");
        }

        return CombineAndValidateMountHostPath(matchedMount, cleanRemainder, originalPath);
    }

    private string CanonicalizeExplicitVirtualPath(string normalized, string originalPath)
    {
        var virtualRoot = Scope.VirtualRootPath;
        var virtualRootNoSlash = virtualRoot.TrimStart('/');

        if (virtualRoot.Equals(SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (normalized.Equals("/clone", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "/workspace/clone";
            }
            else if (normalized.StartsWith("/clone/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "/workspace/clone/" + normalized["/clone/".Length..].TrimStart('/');
            }
        }

        if (normalized.Equals(virtualRootNoSlash, StringComparison.OrdinalIgnoreCase))
        {
            normalized = virtualRoot;
        }
        else if (normalized.StartsWith(virtualRootNoSlash + "/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "/" + normalized;
        }

        var afterRoot = normalized.Length > virtualRoot.Length
            ? normalized[virtualRoot.Length..].TrimStart('/')
            : string.Empty;

        // Prevent '..' traversal from silently escaping out of a /workspace/refs/<alias> mount into /workspace/*.
        if (virtualRoot.Equals(SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase))
        {
            var refsPrefix = SandboxMountTable.VirtualRefsDirectoryName + "/";
            if (afterRoot.StartsWith(refsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var afterRefs = afterRoot[refsPrefix.Length..];
                var slashAfterAlias = afterRefs.IndexOf('/');
                if (slashAfterAlias > 0)
                {
                    var alias = afterRefs[..slashAfterAlias];
                    var afterAlias = afterRefs[(slashAfterAlias + 1)..];
                    if (alias is ".." or ".")
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: Path '{originalPath}' resolves outside the allowed workspace sandbox.");
                    }

                    if (!TryNormalizeRelativeSegments(afterAlias, out var cleanAfterAlias))
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: Path '{originalPath}' traverses outside read-only reference mount '{SandboxMountTable.BuildVirtualReferenceMountPath(alias)}'.");
                    }

                    return string.IsNullOrEmpty(cleanAfterAlias)
                        ? SandboxMountTable.BuildVirtualReferenceMountPath(alias)
                        : $"{SandboxMountTable.BuildVirtualReferenceMountPath(alias)}/{cleanAfterAlias}";
                }
            }
        }

        if (!TryNormalizeRelativeSegments(afterRoot, out var cleanAfterRoot))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{originalPath}' resolves outside the allowed workspace sandbox.");
        }

        return string.IsNullOrEmpty(cleanAfterRoot)
            ? virtualRoot
            : $"{virtualRoot}/{cleanAfterRoot}";
    }

    private string ResolveVirtualTmpPath(string rawPath, bool forWrite)
    {
        if (!TryResolveTmpSubPath(rawPath, out var tmpSubPath))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{rawPath}' resolves outside the allowed workspace sandbox.");
        }

        var tmpMount = MountTable.SandboxTmpMount
            ?? MountTable.Entries.FirstOrDefault(e => string.Equals(e.VirtualMountPath, "/tmp", StringComparison.OrdinalIgnoreCase));

        if (tmpMount == null || string.IsNullOrWhiteSpace(tmpMount.HostDirectoryPath))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: '/tmp' is not mounted in scope '{Scope.ScopeCacheKey}'.");
        }

        if (forWrite && IsEffectivelyReadOnly(tmpMount))
        {
            throw new UnauthorizedAccessException(ReadOnlyMountMessage("/tmp"));
        }

        return CombineAndValidateHostPath(tmpMount.HostDirectoryPath, tmpSubPath, rawPath);
    }

    private bool TryResolveAlreadyMappedHostOrWslPath(
        string raw,
        string normalized,
        bool forWrite,
        out string resolvedHostPath)
    {
        resolvedHostPath = string.Empty;

        if (Scope.WorkspaceId.HasValue)
        {
            var wksMarker = $"{WorkspacesRelativeMarker}{Scope.WorkspaceId.Value}/";
            var wksIdx = normalized.IndexOf(wksMarker, StringComparison.OrdinalIgnoreCase);
            if (wksIdx >= 0)
            {
                var afterMarker = normalized[(wksIdx + wksMarker.Length)..].TrimStart('/');
                if (!TryNormalizeRelativeSegments(afterMarker, out var normalizedAfterMarker))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{raw}' resolves outside the allowed workspace sandbox.");
                }

                if (normalizedAfterMarker.Equals("tmp", StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.StartsWith("tmp/", StringComparison.OrdinalIgnoreCase))
                {
                    resolvedHostPath = ResolveVirtualTmpPath("/" + normalizedAfterMarker, forWrite);
                    return true;
                }

                if (normalizedAfterMarker.Equals(AttachmentConstants.AttachmentsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.StartsWith(AttachmentConstants.AttachmentsDirectoryName + "/", StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.Equals(SandboxMountTable.VirtualRefsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.StartsWith(SandboxMountTable.VirtualRefsDirectoryName + "/", StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.Equals(AgentMemoryConstants.LocalMemoryDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                    normalizedAfterMarker.StartsWith(AgentMemoryConstants.LocalMemoryDirectoryName + "/", StringComparison.OrdinalIgnoreCase) ||
                    (MountTable.HasSkillsMount &&
                     (normalizedAfterMarker.Equals(SandboxMountTable.GlobalSkillsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                      normalizedAfterMarker.StartsWith(SandboxMountTable.GlobalSkillsDirectoryName + "/", StringComparison.OrdinalIgnoreCase))))
                {
                    var canonicalVirtual = CanonicalizeExplicitVirtualPath(
                        $"{SandboxMountTable.WorkspaceVirtualRoot}/{normalizedAfterMarker}",
                        raw);
                    resolvedHostPath = ResolveCanonicalVirtualPathToHost(canonicalVirtual, raw, forWrite);
                    return true;
                }
            }
        }

        var allMounts = new List<VirtualMountEntry>(MountTable.Entries);
        if (MountTable.SandboxTmpMount != null)
        {
            allMounts.Add(MountTable.SandboxTmpMount);
        }

        foreach (var entry in allMounts.OrderByDescending(e => e.HostDirectoryPath.Length))
        {
            if (TryMatchBackingDirectory(raw, normalized, entry.HostDirectoryPath, out var relFromHost))
            {
                if (string.Equals(entry.VirtualMountPath, SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase) &&
                    IsRelativeAttachmentsSubPath(relFromHost))
                {
                    if (!MountTable.HasAttachmentsMount)
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
                    }

                    if (forWrite)
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: Mount '{AttachmentConstants.VirtualAttachmentsMountPath}' is read-only.");
                    }
                }

                if (forWrite && IsEffectivelyReadOnly(entry))
                {
                    throw new UnauthorizedAccessException(
                        ReadOnlyMountMessage(entry.VirtualMountPath));
                }
                resolvedHostPath = CombineAndValidateMountHostPath(entry, relFromHost, raw);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath) &&
                !string.Equals(entry.WslTargetDirectoryPath, "/tmp", StringComparison.OrdinalIgnoreCase) &&
                TryMatchBackingDirectory(raw, normalized, entry.WslTargetDirectoryPath, out var relFromWsl))
            {
                if (string.Equals(entry.VirtualMountPath, SandboxMountTable.WorkspaceVirtualRoot, StringComparison.OrdinalIgnoreCase) &&
                    IsRelativeAttachmentsSubPath(relFromWsl))
                {
                    if (!MountTable.HasAttachmentsMount)
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{Scope.ScopeCacheKey}'.");
                    }

                    if (forWrite)
                    {
                        throw new UnauthorizedAccessException(
                            $"Access denied: Mount '{AttachmentConstants.VirtualAttachmentsMountPath}' is read-only.");
                    }
                }

                if (forWrite && IsEffectivelyReadOnly(entry))
                {
                    throw new UnauthorizedAccessException(
                        ReadOnlyMountMessage(entry.VirtualMountPath));
                }
                resolvedHostPath = CombineAndValidateMountHostPath(entry, relFromWsl, raw);
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchBackingDirectory(
        string raw,
        string normalizedInput,
        string backingDir,
        out string cleanRelativeRemainder)
    {
        cleanRelativeRemainder = string.Empty;
        if (string.IsNullOrWhiteSpace(backingDir))
        {
            return false;
        }

        var normBacking = backingDir.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normBacking))
        {
            return false;
        }

        if (normalizedInput.Equals(normBacking, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalizedInput.StartsWith(normBacking + "/", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = normalizedInput[(normBacking.Length + 1)..];
            return TryNormalizeRelativeSegments(remainder, out cleanRelativeRemainder);
        }

        // Also check resolved full path on local OS when input contains relative segments under backingDir
        if (Path.IsPathRooted(raw) && !normalizedInput.StartsWith("//") && !backingDir.StartsWith(@"\\"))
        {
            try
            {
                var fullInput = Path.GetFullPath(raw).Replace('\\', '/').TrimEnd('/');
                var fullBacking = Path.GetFullPath(backingDir).Replace('\\', '/').TrimEnd('/');
                if (fullInput.Equals(fullBacking, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (fullInput.StartsWith(fullBacking + "/", StringComparison.OrdinalIgnoreCase))
                {
                    var remainder = fullInput[(fullBacking.Length + 1)..];
                    return TryNormalizeRelativeSegments(remainder, out cleanRelativeRemainder);
                }
                if (normalizedInput.StartsWith(fullBacking + "/", StringComparison.OrdinalIgnoreCase))
                {
                    // Had '..' that escaped fullBacking!
                    throw new UnauthorizedAccessException(
                        $"Access denied: Path '{raw}' resolves outside the allowed workspace sandbox.");
                }
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Non-local path syntax (e.g., POSIX paths tested on Windows) cannot be canonicalized via Path.GetFullPath; fall back to false.
            }
        }

        return false;
    }

    private string MapHostOrWslDirectoryToVirtual(string normalizedPath)
    {
        var allMounts = new List<VirtualMountEntry>(MountTable.Entries);
        if (MountTable.SandboxTmpMount != null)
        {
            allMounts.Add(MountTable.SandboxTmpMount);
        }

        var orderedByBackingLength = allMounts
            .OrderByDescending(e => Math.Max(e.HostDirectoryPath.Length, e.WslTargetDirectoryPath.Length))
            .ThenByDescending(e => e.VirtualMountPath.Length);

        foreach (var entry in orderedByBackingLength)
        {
            if (TryMatchBackingDirectory(normalizedPath, normalizedPath, entry.HostDirectoryPath, out var rel) ||
                (!string.Equals(entry.WslTargetDirectoryPath, "/tmp", StringComparison.OrdinalIgnoreCase) &&
                 TryMatchBackingDirectory(normalizedPath, normalizedPath, entry.WslTargetDirectoryPath, out rel)))
            {
                return string.IsNullOrEmpty(rel)
                    ? entry.VirtualMountPath
                    : $"{entry.VirtualMountPath.TrimEnd('/')}/{rel}";
            }
        }

        return Scope.DefaultWorkingDirectory;
    }

    private static string CombineTargetDirectory(VirtualMountEntry entry, string relativeRemainder, ExecutionTier targetTier)
    {
        var baseDir = targetTier == ExecutionTier.WslDirect
            ? entry.WslTargetDirectoryPath
            : entry.HostDirectoryPath;

        if (string.IsNullOrEmpty(relativeRemainder))
        {
            return FormatHostPath(baseDir, string.Empty);
        }

        return FormatHostPath(baseDir, relativeRemainder);
    }

    private static string ResolveFallbackWorkingDirectory(string fallbackDir, ExecutionTier targetTier)
    {
        if (targetTier == ExecutionTier.WslDirect)
        {
            return fallbackDir.Replace('\\', '/');
        }

        string hostFallback = fallbackDir;
        if (fallbackDir.StartsWith("~/", StringComparison.Ordinal) || fallbackDir.StartsWith("~\\", StringComparison.Ordinal))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                hostFallback = Path.Combine(profile, fallbackDir[2..].Replace('/', Path.DirectorySeparatorChar));
            }
        }

        try
        {
            if (!Directory.Exists(hostFallback))
            {
                Directory.CreateDirectory(hostFallback);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Best-effort creation of empty marker directory on BareHost when host filesystem is read-only or synthetic in tests.
        }

        return hostFallback;
    }

    private bool IsEffectivelyReadOnly(VirtualMountEntry mount) =>
        mount.IsReadOnly || (Scope.IsReadOnly && !mount.AllowWriteInReadOnlyScope);

    private string ReadOnlyMountMessage(string virtualMountPath)
    {
        var message = $"Access denied: Mount '{virtualMountPath}' is read-only.";
        if (Scope.IsReadOnly && MountTable.Entries.Any(e => !e.IsReadOnly && e.AllowWriteInReadOnlyScope))
        {
            message += $" In read-only mode, only '{AgentMemoryConstants.VirtualLocalMemoryPath}/*{AgentMemoryConstants.MarkdownExtension}' is writable.";
        }

        return message;
    }

    private static string CombineAndValidateMountHostPath(VirtualMountEntry mount, string cleanRelativeSubPath, string originalPath)
    {
        var host = CombineAndValidateHostPath(mount.HostDirectoryPath, cleanRelativeSubPath, originalPath);
        RejectMemoryReparsePoints(mount, cleanRelativeSubPath, originalPath);
        RejectReferenceMountSymlinkEscape(mount, cleanRelativeSubPath, originalPath);
        return host;
    }

    /// <summary>
    /// Rejects symlinks or reparse points below a <c>/workspace/refs/&lt;alias&gt;</c> mount root whose resolved
    /// target escapes outside the mount's backing directory (or cannot be verified as staying inside it).
    /// </summary>
    private static void RejectReferenceMountSymlinkEscape(VirtualMountEntry mount, string cleanRelativeSubPath, string originalPath)
    {
        if (!SandboxMountTable.IsVirtualReferenceMountPath(mount.VirtualMountPath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(mount.HostDirectoryPath) || string.IsNullOrWhiteSpace(cleanRelativeSubPath))
        {
            return;
        }

        var current = mount.HostDirectoryPath;
        var segments = cleanRelativeSubPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            current = FormatHostPath(current, segment);
            if (!AgentMemoryReparseGuard.IsReparsePoint(current))
            {
                continue;
            }

            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : (File.Exists(current) ? new FileInfo(current) : null);

            if (info == null)
            {
                throw new UnauthorizedAccessException(
                    $"Access denied: Path '{originalPath}' traverses a symbolic link or reparse point inside read-only reference mount '{mount.VirtualMountPath}'.");
            }

            FileSystemInfo? resolvedTarget;
            try
            {
                resolvedTarget = info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                throw new UnauthorizedAccessException(
                    $"Access denied: Path '{originalPath}' traverses an unresolvable symbolic link inside read-only reference mount '{mount.VirtualMountPath}'.",
                    ex);
            }

            if (resolvedTarget == null || !IsPathInsideDirectory(resolvedTarget.FullName, mount.HostDirectoryPath))
            {
                throw new UnauthorizedAccessException(
                    $"Access denied: Path '{originalPath}' traverses a symbolic link escaping outside read-only reference mount '{mount.VirtualMountPath}'.");
            }
        }
    }

    /// <summary>
    /// Rejects symlinks / reparse points on every existing segment of a memory path
    /// (<c>/workspace/memory</c> mount, <c>.agents/memory</c>, <c>AGENTS.md</c>, or <c>.agents/AGENTS.md</c>).
    /// </summary>
    private static void RejectMemoryReparsePoints(VirtualMountEntry mount, string cleanRelativeSubPath, string originalPath)
    {
        var segments = cleanRelativeSubPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var isLocalMemoryMount = string.Equals(
            mount.VirtualMountPath, AgentMemoryConstants.VirtualLocalMemoryPath, StringComparison.OrdinalIgnoreCase);

        var sharedSegments = AgentMemoryConstants.SharedMemoryDirectory.Split('/');
        var agentsRulesSegments = AgentMemoryConstants.AgentsRulesFilePath.Split('/');
        var isSharedMemory =
            (segments.Length == 1 && string.Equals(segments[0], AgentMemoryConstants.RootRulesFileName, StringComparison.OrdinalIgnoreCase)) ||
            (segments.Length == agentsRulesSegments.Length &&
             agentsRulesSegments.Select((s, i) => string.Equals(s, segments[i], StringComparison.OrdinalIgnoreCase)).All(x => x)) ||
            (segments.Length >= sharedSegments.Length &&
             sharedSegments.Select((s, i) => string.Equals(s, segments[i], StringComparison.OrdinalIgnoreCase)).All(x => x));

        if (!isLocalMemoryMount && !isSharedMemory)
        {
            return;
        }

        var current = mount.HostDirectoryPath;
        if (isLocalMemoryMount && AgentMemoryReparseGuard.IsReparsePoint(current))
        {
            throw MemoryReparsePointException(originalPath);
        }

        foreach (var segment in segments)
        {
            current = FormatHostPath(current, segment);
            if (AgentMemoryReparseGuard.IsReparsePoint(current))
            {
                throw MemoryReparsePointException(originalPath);
            }
        }
    }

    private static UnauthorizedAccessException MemoryReparsePointException(string originalPath) =>
        new($"Access denied: Path '{originalPath}' traverses a symbolic link or reparse point inside agent memory.");
    private static string CombineAndValidateHostPath(string baseHostDir, string cleanRelativeSubPath, string originalPath)
    {
        if (string.IsNullOrWhiteSpace(baseHostDir))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{originalPath}' resolves outside the allowed workspace sandbox.");
        }

        var formatted = FormatHostPath(baseHostDir, cleanRelativeSubPath);

        var normBase = NormalizePathForComparison(baseHostDir);
        var normFormatted = NormalizePathForComparison(formatted);

        if (!normFormatted.Equals(normBase, StringComparison.OrdinalIgnoreCase) &&
            !normFormatted.StartsWith(normBase + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Path '{originalPath}' resolves outside the allowed workspace sandbox.");
        }

        return formatted;
    }

    private static string FormatHostPath(string baseDir, string subPath)
    {
        bool isUnc = baseDir.StartsWith(@"\\", StringComparison.Ordinal) || baseDir.StartsWith("//", StringComparison.Ordinal);
        bool isUnix = !isUnc && (baseDir.StartsWith('/') || baseDir.StartsWith('~'));

        if (string.IsNullOrEmpty(subPath))
        {
            if (isUnc) return baseDir.Replace('/', '\\').TrimEnd('\\');
            if (isUnix) return baseDir.Replace('\\', '/').TrimEnd('/');
            return Path.GetFullPath(baseDir);
        }

        if (isUnc)
        {
            var cleanBase = baseDir.Replace('/', '\\').TrimEnd('\\');
            var cleanSub = subPath.Replace('/', '\\').TrimStart('\\');
            return $@"{cleanBase}\{cleanSub}";
        }

        if (isUnix)
        {
            var cleanBase = baseDir.Replace('\\', '/').TrimEnd('/');
            var cleanSub = subPath.Replace('\\', '/').TrimStart('/');
            return $"{cleanBase}/{cleanSub}";
        }

        return Path.GetFullPath(Path.Combine(baseDir, subPath.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string NormalizePathForComparison(string path)
    {
        var norm = path.Replace('\\', '/').TrimEnd('/');
        if (!norm.StartsWith("//", StringComparison.Ordinal) &&
            !norm.StartsWith('/') &&
            !norm.StartsWith('~') &&
            Path.IsPathRooted(path))
        {
            try
            {
                norm = Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Keep slash-normalized string when path uses non-local platform syntax.
            }
        }
        return norm;
    }

    private static bool IsRootedNonVirtualPath(string raw, string normalized)
    {
        if (normalized.StartsWith('/') || normalized.StartsWith(@"\\") || normalized.StartsWith("//"))
        {
            return true;
        }

        if (raw.Length >= 2 && char.IsLetter(raw[0]) && raw[1] == ':')
        {
            return true;
        }

        return false;
    }

    public static bool TryNormalizeRelativeSegments(string? relativePath, out string normalizedSubPath)
    {
        normalizedSubPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return true;
        }

        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);

        foreach (var seg in segments)
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                if (stack.Count == 0)
                {
                    return false;
                }
                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg);
        }

        normalizedSubPath = string.Join("/", stack);
        return true;
    }

    /// <summary>
    /// Verifies that <paramref name="candidatePath"/> resolves to or inside <paramref name="directoryPath"/>
    /// using full canonical filesystem paths and platform-appropriate case sensitivity.
    /// </summary>
    public static bool IsPathInsideDirectory(string candidatePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (string.Equals(fullCandidate, fullDir, comparison))
            {
                return true;
            }

            return fullCandidate.StartsWith(fullDir + Path.DirectorySeparatorChar, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool TryResolveTmpSubPath(string? path, out string subPath)
    {
        subPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Trim().Replace('\\', '/');
        if (!normalized.Equals("/tmp", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = normalized.Length > 4 ? normalized[4..].TrimStart('/') : string.Empty;
        if (string.IsNullOrEmpty(remainder))
        {
            return true;
        }

        return TryNormalizeRelativeSegments(remainder, out subPath);
    }

    public static bool IsVirtualAttachmentsPath(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        var normalized = virtualPath.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..].TrimStart('/');
        }

        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var trimmed = normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
        var withLeadingSlash = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;

        if (withLeadingSlash.Equals(AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase) ||
            withLeadingSlash.StartsWith(AttachmentConstants.VirtualAttachmentsMountPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var workspacePrefix = SandboxMountTable.WorkspaceVirtualRoot + "/";
        if (withLeadingSlash.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) &&
            TryNormalizeRelativeSegments(withLeadingSlash[workspacePrefix.Length..], out var collapsedUnderWorkspace) &&
            IsRelativeAttachmentsSubPath(collapsedUnderWorkspace))
        {
            return true;
        }

        var wksIdx = normalized.IndexOf(WorkspacesRelativeMarker, StringComparison.OrdinalIgnoreCase);
        if (wksIdx >= 0)
        {
            var afterWks = normalized[(wksIdx + WorkspacesRelativeMarker.Length)..];
            var slashIdx = afterWks.IndexOf('/');
            if (slashIdx > 0 &&
                long.TryParse(afterWks[..slashIdx], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                var afterId = afterWks[(slashIdx + 1)..];
                if (IsRelativeAttachmentsSubPath(afterId))
                {
                    return true;
                }

                if (TryNormalizeRelativeSegments(afterId, out var collapsedAfterId) &&
                    IsRelativeAttachmentsSubPath(collapsedAfterId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsAttachmentsPathOrReference(
        string? path,
        SandboxMountTable? mountTable = null,
        string? defaultWorkingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (IsVirtualAttachmentsPath(trimmed) || IsAttachmentsToken(trimmed, mountTable))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(defaultWorkingDirectory))
        {
            var norm = trimmed.Replace('\\', '/');
            if (!IsRootedNonVirtualPath(trimmed, norm))
            {
                var combined = $"{defaultWorkingDirectory.TrimEnd('/')}/{norm.TrimStart('/')}";
                if (IsVirtualAttachmentsPath(combined))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool ContainsAttachmentsReference(string? command, SandboxMountTable? mountTable = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (AttachmentsReferenceRegex().IsMatch(command) ||
            ReferencesMountedAttachmentsBackingDir(command, mountTable))
        {
            return true;
        }

        foreach (var segment in SplitShellSegments(command))
        {
            foreach (var token in TokenizeShellSegment(segment))
            {
                if (IsAttachmentsToken(token, mountTable))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsRelativeAttachmentsSubPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        return normalized.Equals(AttachmentConstants.AttachmentsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(AttachmentConstants.AttachmentsDirectoryName + "/", StringComparison.OrdinalIgnoreCase);
    }

    public static void ValidateBashAttachmentsAccess(
        string? command,
        SandboxMountTable? mountTable,
        string? scopeCacheKey = null,
        string? workingDirectory = null,
        string? defaultWorkingDirectory = null)
    {
        var workingDirIsAttachments = IsAttachmentsPathOrReference(workingDirectory, mountTable, defaultWorkingDirectory);
        if (workingDirIsAttachments && mountTable != null && !mountTable.HasAttachmentsMount)
        {
            throw new UnauthorizedAccessException(
                $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{scopeCacheKey ?? "default"}'.");
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        var hasAttachmentsRef = workingDirIsAttachments ||
                                ContainsAttachmentsReference(command, mountTable);
        if (!hasAttachmentsRef)
        {
            return;
        }

        if (mountTable != null && !mountTable.HasAttachmentsMount)
        {
            throw new UnauthorizedAccessException(
                $"Access denied: '{AttachmentConstants.VirtualAttachmentsMountPath}' is not mounted in scope '{scopeCacheKey ?? "default"}'.");
        }

        var initialVirtualWorkingDir = workingDirIsAttachments
            ? NormalizeInitialVirtualAttachmentsDir(workingDirectory, defaultWorkingDirectory)
            : null;

        if (TargetsAttachmentsForMutation(command, mountTable, workingDirIsAttachments, initialVirtualWorkingDir))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Mount '{AttachmentConstants.VirtualAttachmentsMountPath}' is read-only.");
        }
    }

    private static string? NormalizeInitialVirtualAttachmentsDir(string? workingDirectory, string? defaultWorkingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        var norm = workingDirectory.Trim().Replace('\\', '/');
        while (norm.StartsWith("./", StringComparison.Ordinal))
        {
            norm = norm[2..].TrimStart('/');
        }

        if (!IsRootedNonVirtualPath(workingDirectory.Trim(), norm) && !string.IsNullOrWhiteSpace(defaultWorkingDirectory))
        {
            norm = $"{defaultWorkingDirectory.TrimEnd('/')}/{norm.TrimStart('/')}";
        }

        var withSlash = norm.StartsWith('/') ? norm : "/" + norm;
        if (withSlash.StartsWith(SandboxMountTable.WorkspaceVirtualRoot + "/", StringComparison.OrdinalIgnoreCase) &&
            TryNormalizeRelativeSegments(withSlash[(SandboxMountTable.WorkspaceVirtualRoot.Length + 1)..], out var collapsed) &&
            IsRelativeAttachmentsSubPath(collapsed))
        {
            return $"{SandboxMountTable.WorkspaceVirtualRoot}/{collapsed}";
        }

        return null;
    }

    private static bool ReferencesMountedAttachmentsBackingDir(string command, SandboxMountTable? mountTable)
    {
        var attachEntry = mountTable?.Entries.FirstOrDefault(e =>
            string.Equals(e.VirtualMountPath, AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));
        if (attachEntry == null)
        {
            return false;
        }

        var normCommand = command.Replace('\\', '/');
        return ContainsPathPrefix(normCommand, attachEntry.HostDirectoryPath) ||
               ContainsPathPrefix(normCommand, attachEntry.WslTargetDirectoryPath);
    }

    private static bool ContainsPathPrefix(string normalizedCommand, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }

        var normDir = dir.Replace('\\', '/').TrimEnd('/');
        if (normDir.Length <= 1)
        {
            return false;
        }

        var idx = 0;
        while ((idx = normalizedCommand.IndexOf(normDir, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var endIdx = idx + normDir.Length;
            var hasValidBoundaryAfter = endIdx == normalizedCommand.Length ||
                                        normalizedCommand[endIdx] is '/' or ' ' or '\t' or '\r' or '\n' or '\'' or '"' or '=' or ':' or ';' or ')' or ']' or '}' or ',' or '|' or '&' or '>' or '<' or '`';
            if (hasValidBoundaryAfter)
            {
                return true;
            }

            idx = endIdx;
        }

        return false;
    }

    public static void ValidateBashReferenceMountsAccess(
        string? command,
        SandboxMountTable? mountTable,
        string? scopeCacheKey = null,
        string? workingDirectory = null,
        string? defaultWorkingDirectory = null)
    {
        bool IsRefToken(string token) => IsReferenceMountToken(token, mountTable);

        var workingDirIsRef = !string.IsNullOrWhiteSpace(workingDirectory) &&
                              IsReferenceMountPathOrReference(workingDirectory, mountTable, defaultWorkingDirectory);

        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        var hasRefReference = workingDirIsRef || ContainsReferenceMountReference(command, mountTable);
        if (!hasRefReference)
        {
            return;
        }

        var initialVirtualWorkingDir = workingDirIsRef
            ? NormalizeInitialVirtualSubPathDir(workingDirectory, defaultWorkingDirectory, SandboxMountTable.VirtualRefsDirectoryName)
            : null;

        if (TargetsProtectedMountForMutation(
                command,
                IsRefToken,
                text => ContainsReferenceMountReference(text, mountTable),
                SandboxMountTable.VirtualRefsDirectoryName,
                SandboxMountTable.VirtualRefsRoot,
                workingDirIsRef,
                initialVirtualWorkingDir))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: Mount '{SandboxMountTable.VirtualRefsRoot}' is read-only.");
        }
    }

    public static bool IsVirtualReferencePath(string? virtualPath) =>
        IsVirtualWorkspaceSubPath(virtualPath, SandboxMountTable.VirtualRefsDirectoryName, SandboxMountTable.VirtualRefsRoot);

    public static bool IsReferenceMountPathOrReference(
        string? path,
        SandboxMountTable? mountTable = null,
        string? defaultWorkingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (IsVirtualReferencePath(trimmed) || IsReferenceMountToken(trimmed, mountTable))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(defaultWorkingDirectory))
        {
            var norm = trimmed.Replace('\\', '/');
            if (!IsRootedNonVirtualPath(trimmed, norm))
            {
                var combined = $"{defaultWorkingDirectory.TrimEnd('/')}/{norm.TrimStart('/')}";
                if (IsVirtualReferencePath(combined))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool ContainsReferenceMountReference(string? command, SandboxMountTable? mountTable = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (ReferenceMountsRegex().IsMatch(command) ||
            ReferencesMountedReferenceBackingDir(command, mountTable))
        {
            return true;
        }

        foreach (var segment in SplitShellSegments(command))
        {
            foreach (var token in TokenizeShellSegment(segment))
            {
                if (IsReferenceMountToken(token, mountTable))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsVirtualWorkspaceSubPath(string? virtualPath, string directoryName, string virtualMountPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        var normalized = virtualPath.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..].TrimStart('/');
        }

        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var trimmed = normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
        var withLeadingSlash = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;

        if (withLeadingSlash.Equals(virtualMountPath, StringComparison.OrdinalIgnoreCase) ||
            withLeadingSlash.StartsWith(virtualMountPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var workspacePrefix = SandboxMountTable.WorkspaceVirtualRoot + "/";
        if (withLeadingSlash.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) &&
            TryNormalizeRelativeSegments(withLeadingSlash[workspacePrefix.Length..], out var collapsedUnderWorkspace) &&
            IsRelativeSubPath(collapsedUnderWorkspace, directoryName))
        {
            return true;
        }

        var wksIdx = normalized.IndexOf(WorkspacesRelativeMarker, StringComparison.OrdinalIgnoreCase);
        if (wksIdx >= 0)
        {
            var afterWks = normalized[(wksIdx + WorkspacesRelativeMarker.Length)..];
            var slashIdx = afterWks.IndexOf('/');
            if (slashIdx > 0 &&
                long.TryParse(afterWks[..slashIdx], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                var afterId = afterWks[(slashIdx + 1)..];
                if (IsRelativeSubPath(afterId, directoryName))
                {
                    return true;
                }

                if (TryNormalizeRelativeSegments(afterId, out var collapsedAfterId) &&
                    IsRelativeSubPath(collapsedAfterId, directoryName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsRelativeSubPath(string? relativePath, string directoryName)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        return normalized.Equals(directoryName, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(directoryName + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReferencesMountedReferenceBackingDir(string command, SandboxMountTable? mountTable)
    {
        if (mountTable == null)
        {
            return false;
        }

        var normCommand = command.Replace('\\', '/');
        foreach (var entry in mountTable.Entries)
        {
            if (!SandboxMountTable.IsVirtualReferenceMountPath(entry.VirtualMountPath))
            {
                continue;
            }

            if (ContainsPathPrefix(normCommand, entry.HostDirectoryPath) ||
                ContainsPathPrefix(normCommand, entry.WslTargetDirectoryPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReferenceMountToken(string token, SandboxMountTable? mountTable)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (TryExtractInlineRedirectTarget(token, out var inlineTarget))
        {
            token = inlineTarget;
        }
        else if (!token.StartsWith('/') && !token.StartsWith('\\'))
        {
            var eqIdx = token.IndexOf('=');
            if (eqIdx > 0 && eqIdx < token.Length - 1)
            {
                token = token[(eqIdx + 1)..];
            }
        }

        if (IsVirtualReferencePath(token) || ReferenceMountsRegex().IsMatch(token))
        {
            return true;
        }

        if (mountTable == null)
        {
            return false;
        }

        var normToken = token.Replace('\\', '/');
        var hasDotSegments =
            normToken.Contains("/../", StringComparison.Ordinal) ||
            normToken.Contains("/./", StringComparison.Ordinal) ||
            normToken.EndsWith("/..", StringComparison.Ordinal);
        string? collapsedToken = null;
        if (hasDotSegments && TryCollapseRootedPath(normToken, out var collapsed))
        {
            collapsedToken = collapsed;
        }

        foreach (var entry in mountTable.Entries)
        {
            if (!SandboxMountTable.IsVirtualReferenceMountPath(entry.VirtualMountPath))
            {
                continue;
            }

            if (ContainsPathPrefix(normToken, entry.HostDirectoryPath) ||
                ContainsPathPrefix(normToken, entry.WslTargetDirectoryPath))
            {
                return true;
            }

            if (collapsedToken != null &&
                (ContainsPathPrefix(collapsedToken, entry.HostDirectoryPath) ||
                 ContainsPathPrefix(collapsedToken, entry.WslTargetDirectoryPath)))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeInitialVirtualSubPathDir(
        string? workingDirectory,
        string? defaultWorkingDirectory,
        string directoryName)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        var norm = workingDirectory.Trim().Replace('\\', '/');
        while (norm.StartsWith("./", StringComparison.Ordinal))
        {
            norm = norm[2..].TrimStart('/');
        }

        if (!IsRootedNonVirtualPath(workingDirectory.Trim(), norm) && !string.IsNullOrWhiteSpace(defaultWorkingDirectory))
        {
            norm = $"{defaultWorkingDirectory.TrimEnd('/')}/{norm.TrimStart('/')}";
        }

        var withSlash = norm.StartsWith('/') ? norm : "/" + norm;
        if (withSlash.StartsWith(SandboxMountTable.WorkspaceVirtualRoot + "/", StringComparison.OrdinalIgnoreCase) &&
            TryNormalizeRelativeSegments(withSlash[(SandboxMountTable.WorkspaceVirtualRoot.Length + 1)..], out var collapsed) &&
            IsRelativeSubPath(collapsed, directoryName))
        {
            return $"{SandboxMountTable.WorkspaceVirtualRoot}/{collapsed}";
        }

        return null;
    }

    private static bool TargetsAttachmentsForMutation(
        string command,
        SandboxMountTable? mountTable,
        bool workingDirectoryIsAttachments = false,
        string? currentVirtualAttachmentsDir = null) =>
        TargetsProtectedMountForMutation(
            command,
            token => IsAttachmentsToken(token, mountTable),
            text => ContainsAttachmentsReference(text, mountTable),
            AttachmentConstants.AttachmentsDirectoryName,
            AttachmentConstants.VirtualAttachmentsMountPath,
            workingDirectoryIsAttachments,
            currentVirtualAttachmentsDir);

    private static bool TargetsProtectedMountForMutation(
        string command,
        Func<string, bool> isProtectedToken,
        Func<string, bool> containsProtectedReference,
        string directoryName,
        string defaultVirtualMountPath,
        bool workingDirectoryIsProtected = false,
        string? currentVirtualProtectedDir = null,
        int nestingDepth = 0)
    {
        if (nestingDepth > MaxNestedShellDepth)
        {
            return true;
        }

        bool inProtectedWorkingDir = workingDirectoryIsProtected;
        var activeVirtualDir = currentVirtualProtectedDir;

        foreach (var segment in SplitShellSegments(command))
        {
            var tokens = TokenizeShellSegment(segment);
            if (tokens.Count == 0)
            {
                continue;
            }

            // 1. Output redirections (> / >> / 1> / 1>>) targeting protected mount
            for (int i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (IsRedirectOperatorToken(token))
                {
                    if (i + 1 < tokens.Count &&
                        TokenTargetsProtectedMount(tokens[i + 1], isProtectedToken, inProtectedWorkingDir))
                    {
                        return true;
                    }
                }
                else if (TryExtractInlineRedirectTarget(token, out var inlineTarget) &&
                         TokenTargetsProtectedMount(inlineTarget, isProtectedToken, inProtectedWorkingDir))
                {
                    return true;
                }
            }

            // 2. Command binary & arguments
            var cmdIndex = 0;
            while (cmdIndex < tokens.Count && IsEnvironmentAssignmentToken(tokens[cmdIndex]))
            {
                cmdIndex++;
            }

            if (cmdIndex >= tokens.Count)
            {
                continue;
            }

            var binaryToken = tokens[cmdIndex];
            var binaryName = binaryToken.Contains('/')
                ? binaryToken[(binaryToken.LastIndexOf('/') + 1)..]
                : binaryToken;

            var args = tokens.Skip(cmdIndex + 1).ToList();

            if (string.Equals(binaryName, "cd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(binaryName, "pushd", StringComparison.OrdinalIgnoreCase))
            {
                var targetDir = args.FirstOrDefault(a => !a.StartsWith('-'));
                (inProtectedWorkingDir, activeVirtualDir) = ResolveWorkingDirectoryTransition(
                    targetDir,
                    isProtectedToken,
                    directoryName,
                    defaultVirtualMountPath,
                    inProtectedWorkingDir,
                    activeVirtualDir);
                continue;
            }

            if (TryExtractNestedShellCommand(binaryName, args, out var nestedCommand))
            {
                if (TargetsProtectedMountForMutation(
                        nestedCommand,
                        isProtectedToken,
                        containsProtectedReference,
                        directoryName,
                        defaultVirtualMountPath,
                        inProtectedWorkingDir,
                        activeVirtualDir,
                        nestingDepth + 1))
                {
                    return true;
                }

                continue;
            }

            if (TryExtractInlineInterpreterCode(binaryName, args, out var interpreterKind, out var inlineCode))
            {
                var targetsProtected = inProtectedWorkingDir ||
                                       containsProtectedReference(inlineCode) ||
                                       args.Any(a => containsProtectedReference(a) || TokenTargetsProtectedMount(a, isProtectedToken, inProtectedWorkingDir));
                if (targetsProtected && InlineCodeContainsWritePrimitive(interpreterKind, inlineCode))
                {
                    return true;
                }
            }

            if (!args.Any(a => TokenTargetsProtectedMount(a, isProtectedToken, inProtectedWorkingDir)))
            {
                continue;
            }

            if (MutatingBashBinaries.Contains(binaryName))
            {
                return true;
            }

            if (string.Equals(binaryName, "sed", StringComparison.OrdinalIgnoreCase) &&
                args.Any(IsSedInPlaceFlag))
            {
                return true;
            }

            if (string.Equals(binaryName, "perl", StringComparison.OrdinalIgnoreCase) &&
                args.Any(a => a.StartsWith("-", StringComparison.Ordinal) &&
                              !a.StartsWith("--", StringComparison.Ordinal) &&
                              a.Contains('i')))
            {
                return true;
            }

            if (string.Equals(binaryName, "find", StringComparison.OrdinalIgnoreCase) &&
                IsMutatingFindCommand(args))
            {
                return true;
            }

            if (string.Equals(binaryName, "cp", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < args.Count; i++)
                {
                    var arg = args[i];
                    if ((arg == "-t" || arg == "--target-directory") &&
                        i + 1 < args.Count &&
                        TokenTargetsProtectedMount(args[i + 1], isProtectedToken, inProtectedWorkingDir))
                    {
                        return true;
                    }
                    if (arg.StartsWith("--target-directory=", StringComparison.Ordinal) &&
                        TokenTargetsProtectedMount(arg["--target-directory=".Length..], isProtectedToken, inProtectedWorkingDir))
                    {
                        return true;
                    }
                }

                var positionalArgs = args.Where(a => !a.StartsWith('-')).ToList();
                if (positionalArgs.Count >= 1 &&
                    TokenTargetsProtectedMount(positionalArgs[^1], isProtectedToken, inProtectedWorkingDir))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (bool InProtected, string? VirtualDir) ResolveWorkingDirectoryTransition(
        string? targetDir,
        Func<string, bool> isProtectedToken,
        string directoryName,
        string defaultVirtualMountPath,
        bool currentlyInProtected,
        string? currentVirtualDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return (false, null);
        }

        if (isProtectedToken(targetDir))
        {
            return (true, NormalizeInitialVirtualSubPathDir(targetDir, null, directoryName) ?? defaultVirtualMountPath);
        }

        if (!currentlyInProtected)
        {
            return (false, null);
        }

        var norm = targetDir.Trim().Replace('\\', '/');
        if (IsRootedNonVirtualPath(targetDir.Trim(), norm) || norm.StartsWith('~'))
        {
            return (false, null);
        }

        if (!string.IsNullOrWhiteSpace(currentVirtualDir))
        {
            var combined = $"{currentVirtualDir.TrimEnd('/')}/{norm}";
            var workspacePrefix = SandboxMountTable.WorkspaceVirtualRoot + "/";
            if (combined.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) &&
                TryNormalizeRelativeSegments(combined[workspacePrefix.Length..], out var collapsed) &&
                IsRelativeSubPath(collapsed, directoryName))
            {
                return (true, $"{SandboxMountTable.WorkspaceVirtualRoot}/{collapsed}");
            }

            return (false, null);
        }

        return !norm.StartsWith("..", StringComparison.Ordinal)
            ? (true, null)
            : (false, null);
    }

    private static bool TokenTargetsProtectedMount(
        string token,
        Func<string, bool> isProtectedToken,
        bool inProtectedWorkingDir)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (isProtectedToken(token))
        {
            return true;
        }

        if (!inProtectedWorkingDir)
        {
            return false;
        }

        if (token.StartsWith('-'))
        {
            var eqInFlag = token.IndexOf('=');
            if (eqInFlag > 0)
            {
                var flagValue = token[(eqInFlag + 1)..];
                return IsRelativeWorkingDirTarget(flagValue);
            }
            return false;
        }

        var eqIdx = token.IndexOf('=');
        if (eqIdx > 0 && !token.StartsWith('/'))
        {
            return IsRelativeWorkingDirTarget(token[(eqIdx + 1)..]);
        }

        return IsRelativeWorkingDirTarget(token);
    }

    private static bool IsRelativeWorkingDirTarget(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        var norm = trimmed.Replace('\\', '/');
        return !norm.StartsWith('/') &&
               !norm.StartsWith('~') &&
               !IsRootedNonVirtualPath(trimmed, norm);
    }

    private enum InlineInterpreterKind
    {
        Python,
        Node,
        Ruby,
        Perl
    }

    private static bool TryExtractNestedShellCommand(
        string binaryName,
        IReadOnlyList<string> args,
        out string nestedCommand)
    {
        nestedCommand = string.Empty;
        if (!NestedShellBinaries.Contains(binaryName))
        {
            return false;
        }

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                break;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal) &&
                !arg.StartsWith("--", StringComparison.Ordinal) &&
                arg.Contains('c') &&
                i + 1 < args.Count)
            {
                nestedCommand = args[i + 1];
                return !string.IsNullOrWhiteSpace(nestedCommand);
            }
        }

        return false;
    }

    private static bool TryExtractInlineInterpreterCode(
        string binaryName,
        IReadOnlyList<string> args,
        out InlineInterpreterKind kind,
        out string code)
    {
        kind = default;
        code = string.Empty;

        if (binaryName.Equals("python", StringComparison.OrdinalIgnoreCase) ||
            binaryName.Equals("python3", StringComparison.OrdinalIgnoreCase) ||
            (binaryName.StartsWith("python3.", StringComparison.OrdinalIgnoreCase) &&
             binaryName.Length > "python3.".Length &&
             char.IsDigit(binaryName["python3.".Length])))
        {
            kind = InlineInterpreterKind.Python;
            return TryExtractFlagValue(args, "-c", out code);
        }

        if (binaryName.Equals("node", StringComparison.OrdinalIgnoreCase))
        {
            kind = InlineInterpreterKind.Node;
            return TryExtractFlagValue(args, "-e", out code) ||
                   TryExtractFlagValue(args, "--eval", out code) ||
                   TryExtractFlagValue(args, "-p", out code) ||
                   TryExtractFlagValue(args, "--print", out code);
        }

        if (binaryName.Equals("ruby", StringComparison.OrdinalIgnoreCase))
        {
            kind = InlineInterpreterKind.Ruby;
            return TryExtractFlagValue(args, "-e", out code);
        }

        if (binaryName.Equals("perl", StringComparison.OrdinalIgnoreCase))
        {
            kind = InlineInterpreterKind.Perl;
            return TryExtractFlagValue(args, "-e", out code) ||
                   TryExtractFlagValue(args, "-E", out code);
        }

        return false;
    }

    private static bool TryExtractFlagValue(IReadOnlyList<string> args, string flag, out string value)
    {
        value = string.Empty;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                break;
            }

            if (string.Equals(arg, flag, StringComparison.Ordinal) && i + 1 < args.Count)
            {
                value = args[i + 1];
                return true;
            }

            if (flag.StartsWith("--", StringComparison.Ordinal) &&
                arg.StartsWith(flag + "=", StringComparison.Ordinal))
            {
                value = arg[(flag.Length + 1)..];
                return true;
            }
        }

        return false;
    }

    private static bool InlineCodeContainsWritePrimitive(InlineInterpreterKind kind, string code) =>
        kind switch
        {
            InlineInterpreterKind.Python => PythonWritePrimitiveRegex().IsMatch(code),
            InlineInterpreterKind.Node => NodeWritePrimitiveRegex().IsMatch(code),
            InlineInterpreterKind.Ruby => RubyWritePrimitiveRegex().IsMatch(code),
            InlineInterpreterKind.Perl => PerlWritePrimitiveRegex().IsMatch(code),
            _ => false
        };

    private static bool IsSedInPlaceFlag(string arg) =>
        arg.StartsWith("--in-place", StringComparison.Ordinal) ||
        (arg.StartsWith("-", StringComparison.Ordinal) &&
         !arg.StartsWith("--", StringComparison.Ordinal) &&
         !arg.StartsWith("-e", StringComparison.Ordinal) &&
         !arg.StartsWith("-f", StringComparison.Ordinal) &&
         arg.Contains('i'));

    private static bool IsMutatingFindCommand(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Equals("-delete", StringComparison.Ordinal))
            {
                return true;
            }

            if ((arg.Equals("-exec", StringComparison.Ordinal) ||
                 arg.Equals("-execdir", StringComparison.Ordinal) ||
                 arg.Equals("-ok", StringComparison.Ordinal) ||
                 arg.Equals("-okdir", StringComparison.Ordinal)) &&
                i + 1 < args.Count)
            {
                var execBinary = args[i + 1];
                var execName = execBinary.Contains('/')
                    ? execBinary[(execBinary.LastIndexOf('/') + 1)..]
                    : execBinary;
                if (MutatingBashBinaries.Contains(execName) ||
                    string.Equals(execName, "sed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(execName, "perl", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsAttachmentsToken(string token, SandboxMountTable? mountTable)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (TryExtractInlineRedirectTarget(token, out var inlineTarget))
        {
            token = inlineTarget;
        }
        else if (!token.StartsWith('/') && !token.StartsWith('\\'))
        {
            var eqIdx = token.IndexOf('=');
            if (eqIdx > 0 && eqIdx < token.Length - 1)
            {
                token = token[(eqIdx + 1)..];
            }
        }

        if (IsVirtualAttachmentsPath(token) || AttachmentsReferenceRegex().IsMatch(token))
        {
            return true;
        }

        var normToken = token.Replace('\\', '/');
        var attachEntry = mountTable?.Entries.FirstOrDefault(e =>
            string.Equals(e.VirtualMountPath, AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));
        if (attachEntry == null)
        {
            return false;
        }

        if (ContainsPathPrefix(normToken, attachEntry.HostDirectoryPath) ||
            ContainsPathPrefix(normToken, attachEntry.WslTargetDirectoryPath))
        {
            return true;
        }

        if (normToken.Contains("/../", StringComparison.Ordinal) ||
            normToken.Contains("/./", StringComparison.Ordinal) ||
            normToken.EndsWith("/..", StringComparison.Ordinal))
        {
            if (TryCollapseRootedPath(normToken, out var collapsedToken) &&
                (ContainsPathPrefix(collapsedToken, attachEntry.HostDirectoryPath) ||
                 ContainsPathPrefix(collapsedToken, attachEntry.WslTargetDirectoryPath)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryCollapseRootedPath(string normalizedPath, out string collapsedPath)
    {
        collapsedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        if (normalizedPath.StartsWith("//", StringComparison.Ordinal))
        {
            var afterLeading = normalizedPath[2..];
            var serverEnd = afterLeading.IndexOf('/');
            if (serverEnd <= 0 || serverEnd >= afterLeading.Length - 1)
            {
                return false;
            }
            var shareEnd = afterLeading.IndexOf('/', serverEnd + 1);
            if (shareEnd <= 0)
            {
                return false;
            }
            var rootPrefix = normalizedPath[..(2 + shareEnd)];
            var rest = afterLeading[(shareEnd + 1)..];
            if (!TryNormalizeRelativeSegments(rest, out var cleanRest))
            {
                return false;
            }
            collapsedPath = string.IsNullOrEmpty(cleanRest) ? rootPrefix : $"{rootPrefix}/{cleanRest}";
            return true;
        }

        if (normalizedPath.StartsWith('/'))
        {
            if (!TryNormalizeRelativeSegments(normalizedPath[1..], out var cleanRest))
            {
                return false;
            }
            collapsedPath = string.IsNullOrEmpty(cleanRest) ? "/" : "/" + cleanRest;
            return true;
        }

        if (normalizedPath.Length >= 3 && char.IsAsciiLetter(normalizedPath[0]) && normalizedPath[1] == ':' && normalizedPath[2] == '/')
        {
            if (!TryNormalizeRelativeSegments(normalizedPath[3..], out var cleanRest))
            {
                return false;
            }
            collapsedPath = normalizedPath[..3] + cleanRest;
            return true;
        }

        return false;
    }

    private static bool IsRedirectOperatorToken(string token) =>
        token is ">" or ">>" or "1>" or "1>>" or "&>" or "&>>" or ">|" or "2>" or "2>>";

    private static bool TryExtractInlineRedirectTarget(string token, out string target)
    {
        target = string.Empty;
        string[] prefixes = ["1>>", "2>>", "&>>", "1>", "2>", "&>", ">>", ">|", ">"];
        foreach (var prefix in prefixes)
        {
            if (token.StartsWith(prefix, StringComparison.Ordinal) && token.Length > prefix.Length)
            {
                target = token[prefix.Length..];
                return true;
            }
        }

        return false;
    }

    private static bool IsEnvironmentAssignmentToken(string token)
    {
        var eqIdx = token.IndexOf('=');
        return eqIdx > 0 && !token.StartsWith('/') && !token.StartsWith('-');
    }

    private static List<string> SplitShellSegments(string command)
    {
        var segments = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"' && i + 1 < command.Length)
                {
                    current.Append(c);
                    current.Append(command[++i]);
                    continue;
                }
                if (c == quote)
                {
                    quote = '\0';
                }
                current.Append(c);
                continue;
            }

            if (c == '\\' && i + 1 < command.Length && command[i + 1] is ';' or '|' or '&' or '(' or ')')
            {
                current.Append(c);
                current.Append(command[++i]);
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                current.Append(c);
                continue;
            }

            if (c is ';' or '\n' or '\r' or '|' or '(' or ')')
            {
                if (c == '|' && i + 1 < command.Length && command[i + 1] == '|')
                {
                    i++;
                }
                segments.Add(current.ToString());
                current.Clear();
                continue;
            }

            if (c == '&')
            {
                if (i + 1 < command.Length && command[i + 1] == '&')
                {
                    i++;
                    segments.Add(current.ToString());
                    current.Clear();
                    continue;
                }

                var isRedirectionAmp = (i + 1 < command.Length && command[i + 1] == '>') ||
                                       (i > 0 && command[i - 1] == '>');
                if (!isRedirectionAmp)
                {
                    segments.Add(current.ToString());
                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            segments.Add(current.ToString());
        }

        return segments;
    }

    private static List<string> TokenizeShellSegment(string segment)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';

        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"' && i + 1 < segment.Length)
                {
                    current.Append(segment[++i]);
                    continue;
                }
                if (c == quote)
                {
                    quote = '\0';
                    continue;
                }
                current.Append(c);
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c == '>' && current.Length > 0 && current.ToString() is not ("1" or "2" or "&" or ">"))
            {
                tokens.Add(current.ToString());
                current.Clear();
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}

