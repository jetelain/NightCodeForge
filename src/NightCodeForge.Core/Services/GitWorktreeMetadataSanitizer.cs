using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Sanitizes Git worktree administrative metadata (<c>.git/worktrees/*</c>) on the host/WSL repository
/// to recover from container-virtual paths (such as <c>/workspace/...</c>) written by sandboxed agents,
/// normalizes <c>commondir</c>, and backfills <c>locked</c> guards against accidental <c>git worktree prune</c>.
/// </summary>
public static partial class GitWorktreeMetadataSanitizer
{
    public const string ManagedWorktreeLockReason = "Managed by NightCodeForge";
    public const string ExpectedCommonDirContent = "../..";
    public const string GitDirFileName = "gitdir";
    public const string CommonDirFileName = "commondir";
    public const string LockedFileName = "locked";
    public const string WorktreePruneExpireConfigKey = "gc.worktreePruneExpire";
    public const string WorktreePruneExpireNeverValue = "never";
    public const string GitDirectoryName = ".git";
    public const string WorktreesDirectoryName = "worktrees";
    public const string ModulesDirectoryName = "modules";
    public const string ConfigFileName = "config";
    public const string HeadFileName = "HEAD";
    public const string ObjectsDirectoryName = "objects";

    private const string GitDirPrefix = "gitdir:";
    private const string TmpRootPath = "/tmp";
    private const string TmpPrefix = "/tmp/";
    private const string CoreSectionName = "core";
    private const string WorktreeKeyName = "worktree";

    private static readonly string[] ContainerVirtualPrefixes = ["/workspace", "/clone", "/nightcodeforge"];
    private static readonly string[] SiblingCanonicalDirNames = ["clone", "repo", "mirror"];

    private enum WorktreeLayoutKind
    {
        Sibling,
        Child,
        CustomRoot
    }

    [GeneratedRegex(@"^task-(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TaskWorktreeNameRegex();

    [GeneratedRegex(@"(?:^|[/\\])(task-\d+)[/\\]\.git$", RegexOptions.IgnoreCase)]
    private static partial Regex TaskGitDirTargetRegex();

    [GeneratedRegex(@"^[/\\]{2}wsl(?:\.localhost|\$)?[/\\]([^/\\]+)(?:[/\\](.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex WslUncPathRegex();

    [GeneratedRegex(@"^[A-Za-z]:[/\\]")]
    private static partial Regex WindowsDrivePathRegex();

    [GeneratedRegex(@"^\s*\[([^\]]+)\]\s*$")]
    private static partial Regex IniSectionHeaderRegex();

    [GeneratedRegex(@"^(\s*)worktree(\s*=\s*)(.*?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CoreWorktreeLineRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="dirName"/> is one of the canonical sibling repository
    /// directory names (<c>clone</c>, <c>repo</c>, or <c>mirror</c>) whose task worktrees sit beside it.
    /// </summary>
    public static bool IsSiblingCanonicalDirName(string? dirName) =>
        !string.IsNullOrWhiteSpace(dirName) &&
        SiblingCanonicalDirNames.Contains(dirName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> points inside a container-only virtual mount
    /// (<c>/workspace</c>, <c>/clone</c>, or <c>/nightcodeforge</c>) that does not exist on the host or WSL filesystem.
    /// </summary>
    public static bool IsContainerVirtualPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Trim().Replace('\\', '/');
        foreach (var prefix in ContainerVirtualPrefixes)
        {
            if (normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ensures <c>commondir</c> equals <see cref="ExpectedCommonDirContent"/> and creates the <c>locked</c>
    /// guard file if absent inside <paramref name="worktreeAdminDir"/>.
    /// </summary>
    public static void EnsureWorktreeCommonDirAndLock(string worktreeAdminDir, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (string.IsNullOrWhiteSpace(worktreeAdminDir) || !Directory.Exists(worktreeAdminDir))
        {
            return;
        }

        var commonDirPath = Path.Combine(worktreeAdminDir, CommonDirFileName);
        var currentCommonDir = TryReadTrimmedText(commonDirPath);
        if (!string.Equals(currentCommonDir, ExpectedCommonDirContent, StringComparison.Ordinal))
        {
            WriteNormalizedFile(commonDirPath, $"{ExpectedCommonDirContent}\n", logger);
            logger.LogWarning(
                "Repaired worktree commondir in '{WorktreeAdminDir}' from '{PreviousValue}' to '{ExpectedValue}'.",
                worktreeAdminDir,
                currentCommonDir ?? "<missing>",
                ExpectedCommonDirContent);
        }

        EnsureLockFileExists(worktreeAdminDir, logger);
    }

    /// <summary>
    /// Removes <c>locked</c> guard files from any <c>.git/worktrees/*</c> administrative directory associated
    /// with <paramref name="taskId"/> (exact <c>task-{taskId}</c> or Git-suffixed directories pointing to it).
    /// </summary>
    /// <returns>The number of lock files removed.</returns>
    public static int UnlockWorktreesForTask(
        string canonicalRepoPath,
        int taskId,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null) =>
        UnlockWorktreesByDirectoryName(canonicalRepoPath, $"task-{taskId}", pathResolver, logger, wslDistribution);

    /// <summary>
    /// Removes the <c>locked</c> guard file from administrative worktree metadata matching <paramref name="worktreeDirName"/>.
    /// </summary>
    /// <returns>The number of lock files removed.</returns>
    public static int UnlockWorktreesByDirectoryName(
        string canonicalRepoPath,
        string worktreeDirName,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRepoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeDirName);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(logger);

        var normalizedDistro = string.IsNullOrWhiteSpace(wslDistribution) ? null : wslDistribution.Trim();
        var (hostCanonicalPath, _) = ResolvePaths(canonicalRepoPath, pathResolver, logger, normalizedDistro);
        if (string.IsNullOrWhiteSpace(hostCanonicalPath) || !Directory.Exists(hostCanonicalPath))
        {
            return 0;
        }

        var worktreesDir = Path.Combine(hostCanonicalPath, GitDirectoryName, WorktreesDirectoryName);
        if (!Directory.Exists(worktreesDir))
        {
            return 0;
        }

        var targetDirName = worktreeDirName.Trim();
        var unlockedCount = 0;

        foreach (var subDir in Directory.EnumerateDirectories(worktreesDir))
        {
            var entryName = Path.GetFileName(subDir);
            var isMatch = string.Equals(entryName, targetDirName, StringComparison.OrdinalIgnoreCase);

            if (!isMatch)
            {
                var currentGitDir = TryReadTrimmedText(Path.Combine(subDir, GitDirFileName));
                if (!string.IsNullOrEmpty(currentGitDir))
                {
                    var normalizedGitDir = currentGitDir.Replace('\\', '/').TrimEnd('/');
                    isMatch = normalizedGitDir.EndsWith($"/{targetDirName}/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase) ||
                              normalizedGitDir.Equals($"{targetDirName}/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase);
                }
            }

            if (!isMatch)
            {
                continue;
            }

            var lockFilePath = Path.Combine(subDir, LockedFileName);
            if (!File.Exists(lockFilePath))
            {
                continue;
            }

            try
            {
                File.SetAttributes(lockFilePath, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to clear attributes on worktree lock file '{LockFilePath}'", lockFilePath);
            }

            File.Delete(lockFilePath);
            unlockedCount++;
            logger.LogDebug("Removed worktree lock file '{LockFilePath}' for worktree '{WorktreeDirName}'.", lockFilePath, targetDirName);
        }

        return unlockedCount;
    }

    /// <summary>
    /// Scans <c>&lt;canonicalRepoPath&gt;/.git/worktrees</c> and repairs any container-virtual <c>gitdir</c>,
    /// <c>commondir</c>, or forward <c>.git</c> pointers, removes orphaned or stray container-path entries,
    /// and backfills <c>locked</c> files on active managed task worktrees.
    /// </summary>
    /// <returns>The number of worktree metadata artifacts repaired or removed.</returns>
    public static int Sanitize(
        string canonicalRepoPath,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        bool? supportsRelativeWorktrees = null,
        string? worktreesRootPath = null,
        string? wslDistribution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRepoPath);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(logger);

        var normalizedDistro = string.IsNullOrWhiteSpace(wslDistribution) ? null : wslDistribution.Trim();
        var (hostCanonicalPath, executionCanonicalPath, extractedDistro) = ResolvePathsWithDistro(canonicalRepoPath, pathResolver, logger, normalizedDistro);
        var effectiveWslDistribution = normalizedDistro ?? extractedDistro;
        if (string.IsNullOrWhiteSpace(hostCanonicalPath) || !Directory.Exists(hostCanonicalPath))
        {
            return 0;
        }

        var worktreesDir = Path.Combine(hostCanonicalPath, GitDirectoryName, WorktreesDirectoryName);
        if (!Directory.Exists(worktreesDir))
        {
            return 0;
        }

        string? hostWorktreesRoot = null;
        string? normExecWorktreesRoot = null;
        if (!string.IsNullOrWhiteSpace(worktreesRootPath))
        {
            var (resolvedHostRoot, resolvedExecRoot) = ResolvePaths(worktreesRootPath, pathResolver, logger, effectiveWslDistribution);
            if (!string.IsNullOrWhiteSpace(resolvedHostRoot))
            {
                hostWorktreesRoot = resolvedHostRoot.TrimEnd('/', '\\');
                normExecWorktreesRoot = resolvedExecRoot.Replace('\\', '/').TrimEnd('/');
            }
        }

        var normExecCanonical = executionCanonicalPath.Replace('\\', '/').TrimEnd('/');
        var normHostCanonical = hostCanonicalPath.TrimEnd('/', '\\');
        var cloneDirName = Path.GetFileName(normExecCanonical);
        var execParent = GetPosixParent(normExecCanonical);
        var hostParent = Path.GetDirectoryName(normHostCanonical);
        var isSiblingLayout = !string.IsNullOrEmpty(execParent) &&
                              !string.IsNullOrEmpty(hostParent) &&
                              IsSiblingCanonicalDirName(cloneDirName);

        var repairedCount = 0;

        foreach (var entryDir in Directory.EnumerateDirectories(worktreesDir))
        {
            try
            {
                repairedCount += SanitizeWorktreeEntry(
                    worktreesDir,
                    entryDir,
                    cloneDirName,
                    execParent,
                    hostParent,
                    normExecCanonical,
                    normHostCanonical,
                    isSiblingLayout,
                    hostWorktreesRoot,
                    normExecWorktreesRoot,
                    supportsRelativeWorktrees,
                    pathResolver,
                    effectiveWslDistribution,
                    logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to sanitize worktree metadata entry '{EntryDir}'", entryDir);
            }
        }

        return repairedCount;
    }

    private static int SanitizeWorktreeEntry(
        string worktreesDir,
        string entryDir,
        string cloneDirName,
        string? execParent,
        string? hostParent,
        string normExecCanonical,
        string normHostCanonical,
        bool isSiblingLayout,
        string? hostWorktreesRoot,
        string? normExecWorktreesRoot,
        bool? supportsRelativeWorktrees,
        IWorkspacePathResolver pathResolver,
        string? wslDistribution,
        ILogger logger)
    {
        var entryName = Path.GetFileName(entryDir);
        var gitDirFilePath = Path.Combine(entryDir, GitDirFileName);
        var commonDirFilePath = Path.Combine(entryDir, CommonDirFileName);
        var currentGitDir = TryReadTrimmedText(gitDirFilePath);
        var currentCommonDir = TryReadTrimmedText(commonDirFilePath);

        if (TaskWorktreeNameRegex().IsMatch(entryName))
        {
            var (worktreeDirName, hostWorktreeDir, execWorktreeDir, layoutKind) = ResolveTaskWorktreeLocation(
                worktreesDir,
                entryName,
                currentGitDir,
                execParent,
                hostParent,
                normExecCanonical,
                normHostCanonical,
                isSiblingLayout,
                hostWorktreesRoot,
                normExecWorktreesRoot);

            // Git always expects forward slashes in .git/worktrees/<name>/gitdir, even on Windows.
            var expectedAbsoluteReverse = $"{execWorktreeDir.Replace('\\', '/').TrimEnd('/')}/{GitDirectoryName}\n";
            var expectedRelativeReverse = layoutKind switch
            {
                WorktreeLayoutKind.Sibling => $"../../../../{worktreeDirName}/{GitDirectoryName}\n",
                WorktreeLayoutKind.Child => $"../../../{worktreeDirName}/{GitDirectoryName}\n",
                WorktreeLayoutKind.CustomRoot => expectedAbsoluteReverse,
                _ => expectedAbsoluteReverse
            };
            var expectedRelativeForward = layoutKind switch
            {
                WorktreeLayoutKind.Sibling => $"gitdir: ../{cloneDirName}/{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}\n",
                WorktreeLayoutKind.Child => $"gitdir: ../{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}\n",
                WorktreeLayoutKind.CustomRoot => $"gitdir: {normExecCanonical}/{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}\n",
                _ => $"gitdir: ../{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}\n"
            };

            if (Directory.Exists(hostWorktreeDir))
            {
                var repairs = 0;

                if (!string.Equals(currentCommonDir, ExpectedCommonDirContent, StringComparison.Ordinal))
                {
                    WriteNormalizedFile(commonDirFilePath, $"{ExpectedCommonDirContent}\n", logger);
                    repairs++;
                    logger.LogWarning(
                        "Repaired worktree commondir in '{EntryDir}' from '{PreviousValue}' to '{ExpectedValue}'.",
                        entryDir,
                        currentCommonDir ?? "<missing>",
                        ExpectedCommonDirContent);
                }

                var (shouldRepairGitDir, targetGitDirContent) = EvaluateReverseGitDir(
                    currentGitDir,
                    expectedAbsoluteReverse,
                    expectedRelativeReverse,
                    supportsRelativeWorktrees);

                if (shouldRepairGitDir)
                {
                    WriteNormalizedFile(gitDirFilePath, targetGitDirContent, logger);
                    repairs++;
                    logger.LogWarning(
                        "Repaired worktree gitdir in '{EntryDir}' from '{PreviousValue}' to '{ExpectedValue}'.",
                        entryDir,
                        currentGitDir ?? "<missing>",
                        targetGitDirContent.Trim());
                }

                EnsureLockFileExists(entryDir, logger);

                var forwardGitFile = Path.Combine(hostWorktreeDir, GitDirectoryName);
                if (File.Exists(forwardGitFile))
                {
                    var currentForwardTarget = ExtractGitDirPointerTarget(TryReadTrimmedText(forwardGitFile));
                    if (IsContainerVirtualPath(currentForwardTarget))
                    {
                        WriteNormalizedFile(forwardGitFile, expectedRelativeForward, logger);
                        repairs++;
                        logger.LogWarning(
                            "Repaired forward worktree .git pointer in '{ForwardGitFile}' from '{PreviousValue}' to '{ExpectedValue}'.",
                            forwardGitFile,
                            currentForwardTarget,
                            expectedRelativeForward.Trim());
                    }
                }

                var execAdminDir = $"{normExecCanonical}/{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}";
                repairs += SanitizeWorktreeSubmodules(
                    hostWorktreeDir,
                    entryDir,
                    execWorktreeDir,
                    execAdminDir,
                    logger,
                    normalizeAbsoluteToRelative: supportsRelativeWorktrees != false);

                return repairs;
            }

            if (IsContainerVirtualPath(currentGitDir) || IsContainerVirtualPath(currentCommonDir))
            {
                DeleteDirectorySafe(entryDir, logger);
                logger.LogWarning(
                    "Removed orphaned task worktree metadata '{EntryDir}' with container-virtual pointer (gitdir: '{GitDir}', commondir: '{CommonDir}').",
                    entryDir,
                    currentGitDir ?? "<missing>",
                    currentCommonDir ?? "<missing>");
                return 1;
            }

            return 0;
        }

        if (IsContainerVirtualPath(currentGitDir) ||
            IsContainerVirtualPath(currentCommonDir) ||
            (IsTmpPath(currentGitDir) && !TargetExistsOnHost(currentGitDir!, pathResolver, wslDistribution, logger)))
        {
            DeleteDirectorySafe(entryDir, logger);
            logger.LogWarning(
                "Removed stray worktree metadata '{EntryDir}' (gitdir: '{GitDir}', commondir: '{CommonDir}').",
                entryDir,
                currentGitDir ?? "<missing>",
                currentCommonDir ?? "<missing>");
            return 1;
        }

        // Non-task managed worktrees (e.g., Step 12.75 verification worktrees): if the worktree exists on disk,
        // sanitize any submodule metadata (gitdir pointers and core.worktree entries) inside its admin dir.
        if (!string.IsNullOrWhiteSpace(currentGitDir))
        {
            var resolvedNonTaskWorktree = ResolveExistingWorktreeDirectoryFromGitDir(
                entryDir,
                currentGitDir,
                normExecCanonical,
                normHostCanonical,
                pathResolver,
                wslDistribution);

            if (resolvedNonTaskWorktree is not null)
            {
                var execAdminDir = $"{normExecCanonical}/{GitDirectoryName}/{WorktreesDirectoryName}/{entryName}";
                return SanitizeWorktreeSubmodules(
                    resolvedNonTaskWorktree.Value.HostWorktreeDir,
                    entryDir,
                    resolvedNonTaskWorktree.Value.ExecWorktreeDir,
                    execAdminDir,
                    logger,
                    normalizeAbsoluteToRelative: supportsRelativeWorktrees != false);
            }
        }

        return 0;
    }

    /// <summary>
    /// Normalizes submodule metadata for a named worktree (not restricted to <c>task-{id}</c> naming),
    /// rewriting both <c>&lt;worktree&gt;/&lt;submodule&gt;/.git</c> pointers and <c>core.worktree</c> entries inside
    /// <c>&lt;canonical&gt;/.git/worktrees/&lt;worktreeName&gt;/modules/&lt;submodule&gt;/config</c> (including nested
    /// <c>modules/*/modules/*</c>) to container-portable relative forward-slash paths.
    /// </summary>
    public static int SanitizeSubmodulesForWorktree(
        string canonicalRepoPath,
        string worktreeName,
        string worktreePath,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null,
        bool normalizeAbsoluteToRelative = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRepoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(logger);

        var normalizedDistro = string.IsNullOrWhiteSpace(wslDistribution) ? null : wslDistribution.Trim();
        var (hostCanonical, execCanonical, extractedDistro) = ResolvePathsWithDistro(canonicalRepoPath, pathResolver, logger, normalizedDistro);
        var effectiveDistro = normalizedDistro ?? extractedDistro;
        var (hostWorktree, execWorktree) = ResolvePaths(worktreePath, pathResolver, logger, effectiveDistro);

        if (string.IsNullOrWhiteSpace(hostCanonical) || string.IsNullOrWhiteSpace(hostWorktree))
        {
            return 0;
        }

        var hostAdminDir = Path.Combine(hostCanonical, GitDirectoryName, WorktreesDirectoryName, worktreeName);
        if (!Directory.Exists(hostAdminDir))
        {
            // Fallback: locate admin dir whose gitdir points to this worktree directory.
            var worktreesDir = Path.Combine(hostCanonical, GitDirectoryName, WorktreesDirectoryName);
            if (!Directory.Exists(worktreesDir))
            {
                return 0;
            }

            hostAdminDir = FindWorktreeAdminDirByTarget(worktreesDir, worktreeName, execWorktree);
            if (hostAdminDir is null)
            {
                return 0;
            }
        }

        var resolvedAdminName = Path.GetFileName(hostAdminDir);
        var execAdminDir = $"{execCanonical.Replace('\\', '/').TrimEnd('/')}/{GitDirectoryName}/{WorktreesDirectoryName}/{resolvedAdminName}";
        return SanitizeWorktreeSubmodules(
            hostWorktree,
            hostAdminDir,
            execWorktree,
            execAdminDir,
            logger,
            normalizeAbsoluteToRelative);
    }

    /// <summary>
    /// Recursively normalizes <c>&lt;worktree&gt;/&lt;submodule&gt;/.git</c> pointers and
    /// <c>core.worktree</c> entries inside <c>&lt;hostWorktreeAdminDir&gt;/modules/**/config</c>
    /// (including nested <c>modules/*/modules/*</c>) to relative forward-slash paths.
    /// </summary>
    public static int SanitizeWorktreeSubmodules(
        string hostWorktreeDir,
        string hostWorktreeAdminDir,
        string execWorktreeDir,
        string execWorktreeAdminDir,
        ILogger logger,
        bool normalizeAbsoluteToRelative = true)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (string.IsNullOrWhiteSpace(hostWorktreeDir) ||
            string.IsNullOrWhiteSpace(hostWorktreeAdminDir) ||
            string.IsNullOrWhiteSpace(execWorktreeDir) ||
            string.IsNullOrWhiteSpace(execWorktreeAdminDir))
        {
            return 0;
        }

        var hostModulesRoot = Path.Combine(hostWorktreeAdminDir, ModulesDirectoryName);
        if (!Directory.Exists(hostModulesRoot))
        {
            return 0;
        }

        var normExecWorktree = execWorktreeDir.Replace('\\', '/').TrimEnd('/');
        var normExecAdminDir = execWorktreeAdminDir.Replace('\\', '/').TrimEnd('/');
        var execModulesRoot = $"{normExecAdminDir}/{ModulesDirectoryName}";

        return SanitizeModulesRecursive(
            hostModulesRoot,
            hostModulesRoot,
            hostWorktreeDir,
            execModulesRoot,
            normExecWorktree,
            ReadSubmoduleNameToPathMap(hostWorktreeDir, logger),
            normalizeAbsoluteToRelative,
            logger);
    }

    private static Dictionary<string, string> ReadSubmoduleNameToPathMap(string hostWorktreeDir, ILogger logger)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in GitSubmoduleHelper.ReadDeclaredSubmodules(hostWorktreeDir))
            {
                map[entry.Name] = entry.Path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Failed to parse .gitmodules in '{HostWorktreeDir}' while normalizing submodule metadata.", hostWorktreeDir);
        }

        return map;
    }

    private static int SanitizeModulesRecursive(
        string currentHostDir,
        string enclosingHostModulesRoot,
        string enclosingHostWorktreeDir,
        string enclosingExecModulesRoot,
        string enclosingExecWorktreeDir,
        IReadOnlyDictionary<string, string> nameToPathMap,
        bool normalizeAbsoluteToRelative,
        ILogger logger)
    {
        var repairs = 0;
        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(currentHostDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            logger.LogDebug(ex, "Failed to enumerate submodule metadata directory '{Dir}'.", currentHostDir);
            return 0;
        }

        foreach (var subDir in subDirs)
        {
            var dirName = Path.GetFileName(subDir);
            if (IsSubmoduleGitDir(subDir))
            {
                var rawRelModuleName = Path.GetRelativePath(enclosingHostModulesRoot, subDir).Replace('\\', '/').Trim('/');
                if (!GitSubmoduleHelper.IsSafeRelativeSubmodulePath(rawRelModuleName))
                {
                    logger.LogWarning("Skipping unsafe submodule module directory name '{ModuleName}' under '{ModulesRoot}'.", rawRelModuleName, enclosingHostModulesRoot);
                    continue;
                }

                var relModuleName = GitSubmoduleHelper.NormalizeSubmodulePath(rawRelModuleName);
                var relWorktreePath = nameToPathMap.TryGetValue(relModuleName, out var mappedPath)
                    ? mappedPath
                    : relModuleName;

                if (!GitSubmoduleHelper.IsSafeRelativeSubmodulePath(relWorktreePath))
                {
                    logger.LogWarning("Skipping unsafe submodule working-tree path '{WorktreePath}' for module '{ModuleName}'.", relWorktreePath, relModuleName);
                    continue;
                }

                relWorktreePath = GitSubmoduleHelper.NormalizeSubmodulePath(relWorktreePath);
                var hostSubWorktreeDir = Path.Combine(enclosingHostWorktreeDir, relWorktreePath.Replace('/', Path.DirectorySeparatorChar));
                var execSubModuleDir = $"{enclosingExecModulesRoot}/{relModuleName}";
                var execSubWorktreeDir = $"{enclosingExecWorktreeDir}/{relWorktreePath}";

                repairs += NormalizeSubmodulePair(
                    subDir,
                    hostSubWorktreeDir,
                    execSubModuleDir,
                    execSubWorktreeDir,
                    normalizeAbsoluteToRelative,
                    logger);

                var nestedModulesRoot = Path.Combine(subDir, ModulesDirectoryName);
                if (Directory.Exists(nestedModulesRoot))
                {
                    repairs += SanitizeModulesRecursive(
                        nestedModulesRoot,
                        nestedModulesRoot,
                        hostSubWorktreeDir,
                        $"{execSubModuleDir}/{ModulesDirectoryName}",
                        execSubWorktreeDir,
                        ReadSubmoduleNameToPathMap(hostSubWorktreeDir, logger),
                        normalizeAbsoluteToRelative,
                        logger);
                }
            }
            else if (!string.Equals(dirName, ObjectsDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(dirName, "refs", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(dirName, "logs", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(dirName, "hooks", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(dirName, "info", StringComparison.OrdinalIgnoreCase))
            {
                repairs += SanitizeModulesRecursive(
                    subDir,
                    enclosingHostModulesRoot,
                    enclosingHostWorktreeDir,
                    enclosingExecModulesRoot,
                    enclosingExecWorktreeDir,
                    nameToPathMap,
                    normalizeAbsoluteToRelative,
                    logger);
            }
        }

        return repairs;
    }

    private static bool IsSubmoduleGitDir(string directoryPath)
    {
        var configPath = Path.Combine(directoryPath, ConfigFileName);
        if (!File.Exists(configPath))
        {
            return false;
        }

        return File.Exists(Path.Combine(directoryPath, HeadFileName)) ||
               Directory.Exists(Path.Combine(directoryPath, ObjectsDirectoryName));
    }

    private static int NormalizeSubmodulePair(
        string hostModuleDir,
        string hostSubWorktreeDir,
        string execSubModuleDir,
        string execSubWorktreeDir,
        bool normalizeAbsoluteToRelative,
        ILogger logger)
    {
        var repairs = 0;

        // 1. Normalize core.worktree inside <moduleDir>/config
        var configPath = Path.Combine(hostModuleDir, ConfigFileName);
        if (File.Exists(configPath))
        {
            var expectedCoreWorktree = ComputeRelativePosixPath(execSubModuleDir, execSubWorktreeDir);
            if (UpdateCoreWorktreeInConfig(configPath, expectedCoreWorktree, normalizeAbsoluteToRelative, logger))
            {
                repairs++;
            }
        }

        // 2. Normalize <worktree>/<submodule>/.git forward pointer
        var subGitFile = Path.Combine(hostSubWorktreeDir, GitDirectoryName);
        if (File.Exists(subGitFile))
        {
            var currentContent = TryReadTrimmedText(subGitFile);
            var currentTarget = ExtractGitDirPointerTarget(currentContent);
            var expectedRelativeTarget = ComputeRelativePosixPath(execSubWorktreeDir, execSubModuleDir);
            var expectedLine = $"{GitDirPrefix} {expectedRelativeTarget}\n";

            var shouldRewrite = false;
            if (string.IsNullOrWhiteSpace(currentTarget))
            {
                shouldRewrite = true;
            }
            else if (IsContainerVirtualPath(currentTarget) || currentTarget.Contains('\\'))
            {
                shouldRewrite = true;
            }
            else if (normalizeAbsoluteToRelative && !string.Equals(currentTarget, expectedRelativeTarget, StringComparison.Ordinal))
            {
                shouldRewrite = true;
            }
            else if (IsAbsoluteAnyPlatformPath(currentTarget))
            {
                shouldRewrite = true;
            }

            if (shouldRewrite)
            {
                WriteNormalizedFile(subGitFile, expectedLine, logger);
                repairs++;
                logger.LogWarning(
                    "Repaired submodule .git pointer in '{SubGitFile}' from '{PreviousValue}' to '{ExpectedValue}'.",
                    subGitFile,
                    currentTarget ?? "<missing>",
                    expectedRelativeTarget);
            }
        }

        return repairs;
    }

    private static bool UpdateCoreWorktreeInConfig(
        string configPath,
        string expectedCoreWorktree,
        bool normalizeAbsoluteToRelative,
        ILogger logger)
    {
        var original = File.ReadAllText(configPath);
        var lineEnding = "\n";
        var lines = original.Split(["\r\n", "\n"], StringSplitOptions.None);
        var inCoreSection = false;
        var changed = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var sectionMatch = IniSectionHeaderRegex().Match(line);
            if (sectionMatch.Success)
            {
                var sectionName = sectionMatch.Groups[1].Value.Trim();
                inCoreSection = string.Equals(sectionName, CoreSectionName, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inCoreSection)
            {
                continue;
            }

            var worktreeMatch = CoreWorktreeLineRegex().Match(line);
            if (!worktreeMatch.Success)
            {
                continue;
            }

            var currentValue = worktreeMatch.Groups[3].Value.Trim();
            var shouldRepair =
                IsContainerVirtualPath(currentValue) ||
                currentValue.Contains('\\') ||
                IsAbsoluteAnyPlatformPath(currentValue) ||
                (normalizeAbsoluteToRelative && !string.Equals(currentValue, expectedCoreWorktree, StringComparison.Ordinal));

            if (shouldRepair && !string.Equals(currentValue, expectedCoreWorktree, StringComparison.Ordinal))
            {
                lines[i] = $"{worktreeMatch.Groups[1].Value}{WorktreeKeyName}{worktreeMatch.Groups[2].Value}{expectedCoreWorktree}";
                changed = true;
                logger.LogWarning(
                    "Repaired submodule {ConfigKey} in '{ConfigPath}' from '{PreviousValue}' to '{ExpectedValue}'.",
                    $"{CoreSectionName}.{WorktreeKeyName}",
                    configPath,
                    currentValue,
                    expectedCoreWorktree);
            }
        }

        if (!changed)
        {
            return false;
        }

        var updated = string.Join(lineEnding, lines);
        if (!updated.EndsWith(lineEnding, StringComparison.Ordinal))
        {
            updated += lineEnding;
        }

        WriteNormalizedFile(configPath, updated, logger);
        return true;
    }

    private static string? FindWorktreeAdminDirByTarget(string worktreesDir, string worktreeName, string execWorktree)
    {
        var normExecWorktree = execWorktree.Replace('\\', '/').TrimEnd('/');
        foreach (var subDir in Directory.EnumerateDirectories(worktreesDir))
        {
            if (string.Equals(Path.GetFileName(subDir), worktreeName, StringComparison.OrdinalIgnoreCase))
            {
                return subDir;
            }

            var currentGitDir = TryReadTrimmedText(Path.Combine(subDir, GitDirFileName));
            if (string.IsNullOrWhiteSpace(currentGitDir))
            {
                continue;
            }

            var normalized = currentGitDir.Replace('\\', '/').TrimEnd('/');
            if (normalized.Equals($"{normExecWorktree}/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith($"/{worktreeName}/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals($"{worktreeName}/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase))
            {
                return subDir;
            }
        }

        return null;
    }

    private static (string HostWorktreeDir, string ExecWorktreeDir)? ResolveExistingWorktreeDirectoryFromGitDir(
        string entryDir,
        string currentGitDir,
        string normExecCanonical,
        string normHostCanonical,
        IWorkspacePathResolver pathResolver,
        string? wslDistribution)
    {
        var normalized = currentGitDir.Trim().Replace('\\', '/').TrimEnd('/');
        if (!normalized.EndsWith($"/{GitDirectoryName}", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var gitDirParent = normalized[..^(GitDirectoryName.Length + 1)];
        string execWorktreeDir;
        string hostWorktreeDir;

        if (normalized.StartsWith("..", StringComparison.Ordinal))
        {
            execWorktreeDir = ResolveRelativePosixPath($"{normExecCanonical}/{GitDirectoryName}/{WorktreesDirectoryName}/{Path.GetFileName(entryDir)}", gitDirParent);
            hostWorktreeDir = Path.GetFullPath(Path.Combine(entryDir, gitDirParent.Replace('/', Path.DirectorySeparatorChar)));
            if (!Directory.Exists(hostWorktreeDir) && !string.IsNullOrWhiteSpace(normHostCanonical))
            {
                var altHost = ResolveHostPath(pathResolver, execWorktreeDir, wslDistribution);
                if (!string.IsNullOrWhiteSpace(altHost))
                {
                    hostWorktreeDir = altHost;
                }
            }
        }
        else
        {
            execWorktreeDir = gitDirParent;
            hostWorktreeDir = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && execWorktreeDir.StartsWith('/')
                ? ResolveHostPath(pathResolver, execWorktreeDir, wslDistribution)
                : execWorktreeDir;
        }

        return Directory.Exists(hostWorktreeDir) ? (hostWorktreeDir, execWorktreeDir) : null;
    }

    private static string ResolveRelativePosixPath(string baseDir, string relativePath)
    {
        var baseParts = baseDir.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var isRootedPosix = baseDir.StartsWith('/');
        foreach (var part in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (baseParts.Count > 0)
                {
                    baseParts.RemoveAt(baseParts.Count - 1);
                }
            }
            else
            {
                baseParts.Add(part);
            }
        }

        var joined = string.Join('/', baseParts);
        return isRootedPosix ? $"/{joined}" : joined;
    }

    private static bool IsAbsoluteAnyPlatformPath(string path) =>
        path.StartsWith('/') ||
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        WindowsDrivePathRegex().IsMatch(path);

    /// <summary>
    /// Computes a forward-slash relative path from <paramref name="fromDir"/> to <paramref name="toPath"/>.
    /// Falls back to normalized <paramref name="toPath"/> when paths are on incompatible drives/styles.
    /// </summary>
    public static string ComputeRelativePosixPath(string fromDir, string toPath)
    {
        var normFrom = fromDir.Replace('\\', '/').TrimEnd('/');
        var normTo = toPath.Replace('\\', '/').TrimEnd('/');

        var fromIsWindows = WindowsDrivePathRegex().IsMatch(normFrom);
        var toIsWindows = WindowsDrivePathRegex().IsMatch(normTo);
        var fromParts = normFrom.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var toParts = normTo.Split('/', StringSplitOptions.RemoveEmptyEntries);

        var comparison = fromIsWindows || toIsWindows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var common = 0;
        var minLen = Math.Min(fromParts.Length, toParts.Length);
        while (common < minLen && string.Equals(fromParts[common], toParts[common], comparison))
        {
            common++;
        }

        if (common == 0 && (fromIsWindows || toIsWindows))
        {
            return normTo;
        }

        var parts = new List<string>(fromParts.Length - common + (toParts.Length - common));
        for (var i = common; i < fromParts.Length; i++)
        {
            parts.Add("..");
        }

        for (var i = common; i < toParts.Length; i++)
        {
            parts.Add(toParts[i]);
        }

        return parts.Count == 0 ? "." : string.Join('/', parts);
    }

    private static (string WorktreeDirName, string HostWorktreeDir, string ExecWorktreeDir, WorktreeLayoutKind LayoutKind)
        ResolveTaskWorktreeLocation(
            string worktreesDir,
            string entryName,
            string? currentGitDir,
            string? execParent,
            string? hostParent,
            string normExecCanonical,
            string normHostCanonical,
            bool isSiblingLayout,
            string? hostWorktreesRoot,
            string? normExecWorktreesRoot)
    {
        (string HostDir, string ExecDir, WorktreeLayoutKind Layout) GetPrimaryLocation(string dirName)
        {
            if (!string.IsNullOrEmpty(hostWorktreesRoot) && !string.IsNullOrEmpty(normExecWorktreesRoot))
            {
                return (Path.Combine(hostWorktreesRoot, dirName), $"{normExecWorktreesRoot}/{dirName}", WorktreeLayoutKind.CustomRoot);
            }

            if (isSiblingLayout)
            {
                return (Path.Combine(hostParent!, dirName), $"{execParent}/{dirName}", WorktreeLayoutKind.Sibling);
            }

            return (Path.Combine(normHostCanonical, dirName), $"{normExecCanonical}/{dirName}", WorktreeLayoutKind.Child);
        }

        var primary = GetPrimaryLocation(entryName);
        if (Directory.Exists(primary.HostDir))
        {
            return (entryName, primary.HostDir, primary.ExecDir, primary.Layout);
        }

        // Handle Git-suffixed admin dirs (e.g., ".git/worktrees/task-1711" pointing to "task-171/.git")
        var gitDirTaskMatch = !string.IsNullOrWhiteSpace(currentGitDir)
            ? TaskGitDirTargetRegex().Match(currentGitDir.Trim())
            : Match.Empty;
        var gitDirTaskName = gitDirTaskMatch.Success ? gitDirTaskMatch.Groups[1].Value : null;

        if (!string.IsNullOrEmpty(gitDirTaskName) &&
            !string.Equals(gitDirTaskName, entryName, StringComparison.OrdinalIgnoreCase))
        {
            var alt = GetPrimaryLocation(gitDirTaskName);
            if (Directory.Exists(alt.HostDir) && IsWorktreeOwnedByAdminEntry(worktreesDir, entryName, gitDirTaskName, alt.HostDir))
            {
                return (gitDirTaskName, alt.HostDir, alt.ExecDir, alt.Layout);
            }
        }

        // Non-sibling fallback: if canonical repo has a custom folder name and no explicit worktreesRootPath was supplied,
        // check whether a sibling directory exists whose .git forward pointer targets this admin entry.
        if (hostWorktreesRoot == null &&
            !isSiblingLayout &&
            !string.IsNullOrEmpty(hostParent) &&
            !string.IsNullOrEmpty(execParent))
        {
            foreach (var candidateDirName in GetDistinctCandidates(entryName, gitDirTaskName))
            {
                var siblingHostDir = Path.Combine(hostParent, candidateDirName);
                if (Directory.Exists(siblingHostDir) && ForwardPointerTargetsEntry(siblingHostDir, entryName))
                {
                    return (candidateDirName, siblingHostDir, $"{execParent}/{candidateDirName}", WorktreeLayoutKind.Sibling);
                }
            }
        }

        return (entryName, primary.HostDir, primary.ExecDir, primary.Layout);
    }

    private static IEnumerable<string> GetDistinctCandidates(string primaryName, string? secondaryName)
    {
        yield return primaryName;
        if (!string.IsNullOrEmpty(secondaryName) &&
            !string.Equals(secondaryName, primaryName, StringComparison.OrdinalIgnoreCase))
        {
            yield return secondaryName;
        }
    }

    private static bool IsWorktreeOwnedByAdminEntry(
        string worktreesDir,
        string entryName,
        string targetTaskName,
        string hostWorktreeDir)
    {
        if (!Directory.Exists(Path.Combine(worktreesDir, targetTaskName)))
        {
            return true;
        }

        return ForwardPointerTargetsEntry(hostWorktreeDir, entryName);
    }

    private static bool ForwardPointerTargetsEntry(string hostWorktreeDir, string entryName)
    {
        var forwardGitFile = Path.Combine(hostWorktreeDir, GitDirectoryName);
        var forwardTarget = ExtractGitDirPointerTarget(TryReadTrimmedText(forwardGitFile));
        if (string.IsNullOrEmpty(forwardTarget))
        {
            return false;
        }

        var normalizedForward = forwardTarget.Replace('\\', '/').TrimEnd('/');
        return normalizedForward.EndsWith($"/{WorktreesDirectoryName}/{entryName}", StringComparison.OrdinalIgnoreCase);
    }

    private static (bool ShouldRepair, string TargetContent) EvaluateReverseGitDir(
        string? currentGitDir,
        string expectedAbsoluteReverse,
        string expectedRelativeReverse,
        bool? supportsRelativeWorktrees)
    {
        if (supportsRelativeWorktrees == true)
        {
            var expectedTrimmed = expectedRelativeReverse.Trim();
            return (!string.Equals(currentGitDir, expectedTrimmed, StringComparison.Ordinal), expectedRelativeReverse);
        }

        if (supportsRelativeWorktrees == false)
        {
            var expectedTrimmed = expectedAbsoluteReverse.Trim();
            return (!PathsEqualNormalized(currentGitDir, expectedTrimmed), expectedAbsoluteReverse);
        }

        if (string.IsNullOrWhiteSpace(currentGitDir) || IsContainerVirtualPath(currentGitDir))
        {
            return (true, expectedAbsoluteReverse);
        }

        if (!currentGitDir.StartsWith("..", StringComparison.Ordinal) &&
            !PathsEqualNormalized(currentGitDir, expectedAbsoluteReverse.Trim()))
        {
            return (true, expectedAbsoluteReverse);
        }

        return (false, expectedAbsoluteReverse);
    }

    private static (string HostCanonicalPath, string ExecutionCanonicalPath) ResolvePaths(
        string canonicalRepoPath,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null)
    {
        var (hostPath, execPath, _) = ResolvePathsWithDistro(canonicalRepoPath, pathResolver, logger, wslDistribution);
        return (hostPath, execPath);
    }

    private static (string HostCanonicalPath, string ExecutionCanonicalPath, string? ExtractedDistro) ResolvePathsWithDistro(
        string canonicalRepoPath,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null)
    {
        if (TryExtractWslExecutionPath(canonicalRepoPath, out var uncExecPath, out var extractedDistro))
        {
            return (canonicalRepoPath, uncExecPath, extractedDistro);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            (canonicalRepoPath.StartsWith('/') || canonicalRepoPath.StartsWith('~')))
        {
            var hostPath = ResolveHostPath(pathResolver, canonicalRepoPath, wslDistribution);
            var execPath = TryExtractWslExecutionPath(hostPath, out var mappedExecPath, out var mappedDistro)
                ? mappedExecPath
                : ExpandPosixTilde(canonicalRepoPath, pathResolver, wslDistribution, logger);
            return (hostPath, execPath, mappedDistro);
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && IsTildePath(canonicalRepoPath))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var expanded = CombinePosixTildeBase(userProfile.Replace('\\', '/').TrimEnd('/'), canonicalRepoPath);
                return (expanded, expanded, null);
            }
        }

        return (canonicalRepoPath, canonicalRepoPath, null);
    }

    private static bool TryExtractWslExecutionPath(string? path, out string executionPath, out string? distribution)
    {
        executionPath = string.Empty;
        distribution = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var uncMatch = WslUncPathRegex().Match(path);
        if (!uncMatch.Success)
        {
            return false;
        }

        distribution = uncMatch.Groups[1].Value;
        var rest = uncMatch.Groups[2].Value.Replace('\\', '/').TrimStart('/');
        executionPath = string.IsNullOrEmpty(rest) ? "/" : $"/{rest}";
        return true;
    }

    private static string ResolveHostPath(IWorkspacePathResolver pathResolver, string path, string? wslDistribution)
    {
        if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            var resolved = pathResolver.ToHostPath(path, wslDistribution);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return pathResolver.ToHostPath(path);
    }

    private static string ResolveWslUserName(IWorkspacePathResolver pathResolver, string? wslDistribution)
    {
        if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            var resolved = pathResolver.GetWslUserName(wslDistribution);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return pathResolver.GetWslUserName();
    }

    private static bool IsTildePath(string path) =>
        path == "~" ||
        path.StartsWith("~/", StringComparison.Ordinal) ||
        path.StartsWith("~\\", StringComparison.Ordinal);

    private static string CombinePosixTildeBase(string homeBase, string tildePath)
    {
        if (tildePath.Length == 1)
        {
            return homeBase;
        }

        var rel = tildePath[1..].TrimStart('/', '\\').Replace('\\', '/');
        return string.IsNullOrEmpty(rel) ? homeBase : $"{homeBase}/{rel}";
    }

    private static string ExpandPosixTilde(string path, IWorkspacePathResolver pathResolver, string? wslDistribution, ILogger logger)
    {
        if (!IsTildePath(path))
        {
            return path;
        }

        try
        {
            var wslUser = ResolveWslUserName(pathResolver, wslDistribution);
            if (string.IsNullOrWhiteSpace(wslUser))
            {
                return path;
            }

            return CombinePosixTildeBase(WslHomePathHelper.GetLinuxHomeDirectory(wslUser), path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to expand tilde path '{Path}' via WSL user lookup.", path);
            return path;
        }
    }

    private static string? GetPosixParent(string normalizedPath)
    {
        var trimmed = normalizedPath.TrimEnd('/');
        var lastSlash = trimmed.LastIndexOf('/');
        return lastSlash > 0 ? trimmed[..lastSlash] : null;
    }

    private static bool PathsEqualNormalized(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        var normLeft = left.Trim().Replace('\\', '/');
        var normRight = right.Trim().Replace('\\', '/');
        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                         !normLeft.StartsWith('/') &&
                         !normRight.StartsWith('/')
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(normLeft, normRight, comparison);
    }

    private static bool IsTmpPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Trim().Replace('\\', '/');
        return normalized.Equals(TmpRootPath, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(TmpPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TargetExistsOnHost(string targetPath, IWorkspacePathResolver pathResolver, string? wslDistribution, ILogger logger)
    {
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return true;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && targetPath.StartsWith('/'))
        {
            try
            {
                var hostPath = ResolveHostPath(pathResolver, targetPath, wslDistribution);
                if (!string.IsNullOrWhiteSpace(hostPath) &&
                    !string.Equals(hostPath, targetPath, StringComparison.OrdinalIgnoreCase) &&
                    (File.Exists(hostPath) || Directory.Exists(hostPath)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to resolve host path for worktree target '{TargetPath}'; treating target as present to avoid deleting metadata.",
                    targetPath);
                return true;
            }
        }

        return false;
    }

    private static string? ExtractGitDirPointerTarget(string? fileContent)
    {
        if (string.IsNullOrWhiteSpace(fileContent))
        {
            return null;
        }

        foreach (var line in fileContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith(GitDirPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[GitDirPrefix.Length..].Trim();
            }
        }

        return null;
    }

    private static void EnsureLockFileExists(string worktreeAdminDir, ILogger logger)
    {
        var lockFilePath = Path.Combine(worktreeAdminDir, LockedFileName);
        if (File.Exists(lockFilePath))
        {
            return;
        }

        WriteNormalizedFile(lockFilePath, $"{ManagedWorktreeLockReason}\n", logger);
        logger.LogDebug("Backfilled worktree lock file at '{LockFilePath}'.", lockFilePath);
    }

    private static string? TryReadTrimmedText(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        return File.ReadAllText(filePath).Trim();
    }

    private static void WriteNormalizedFile(string filePath, string content, ILogger logger)
    {
        if (File.Exists(filePath))
        {
            try
            {
                File.SetAttributes(filePath, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to clear attributes on '{FilePath}'", filePath);
            }
        }

        File.WriteAllText(filePath, content);
    }

    private static void DeleteDirectorySafe(string directoryPath, ILogger logger)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to clear attributes on '{FilePath}' before deletion.", file);
            }
        }

        Directory.Delete(directoryPath, recursive: true);
    }
}
