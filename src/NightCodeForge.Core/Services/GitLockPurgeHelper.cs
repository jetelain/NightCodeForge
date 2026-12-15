using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Helper to purge dangling Git lock files (index.lock, HEAD.lock, refs/heads/*.lock) across
/// normal git directories, worktree gitdir pointers, and WSL Ext4 mirrors.
/// </summary>
public static class GitLockPurgeHelper
{
    internal static bool? IsWindowsOverride { get; set; }

    /// <summary>
    /// Purges all dangling *.lock files located in the target repository or worktree .git directory.
    /// Resolves worktree gitdir pointer files and translates WSL paths if running on Windows.
    /// </summary>
    /// <returns>The total number of lock files purged.</returns>
    public static int PurgeDanglingLocks(
        string repoPath,
        int workspaceId,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(logger);

        var purgedCount = 0;
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var effectiveDistro = !string.IsNullOrWhiteSpace(wslDistribution)
            ? wslDistribution.Trim()
            : (isWindows ? TryExtractWslUncDistribution(repoPath) : null);
        try
        {
            var effectivePath = TranslatePathToHostIfNeeded(repoPath, pathResolver, effectiveDistro, isWindows);

            if (!Directory.Exists(effectivePath) && !File.Exists(effectivePath))
            {
                logger.LogDebug("Target repository path '{RepoPath}' does not exist; skipping lock purging.", effectivePath);
                return 0;
            }

            var gitDir = Path.Combine(effectivePath, ".git");
            if (File.Exists(gitDir))
            {
                // Worktree pointer file: "gitdir: <path>"
                try
                {
                    var lines = File.ReadAllLines(gitDir);
                    var gitDirLine = lines.FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
                    if (gitDirLine != null)
                    {
                        var targetGitDir = gitDirLine[7..].Trim();
                        if ((isWindows && (targetGitDir.StartsWith('/') || targetGitDir.StartsWith('~'))) ||
                            (!isWindows && (targetGitDir == "~" || targetGitDir.StartsWith("~/", StringComparison.Ordinal))))
                        {
                            targetGitDir = TranslatePathToHostIfNeeded(targetGitDir, pathResolver, effectiveDistro, isWindows);
                        }
                        else if (!Path.IsPathRooted(targetGitDir))
                        {
                            targetGitDir = Path.GetFullPath(Path.Combine(effectivePath, targetGitDir.Replace('/', Path.DirectorySeparatorChar)));
                        }

                        if (Directory.Exists(targetGitDir))
                        {
                            gitDir = targetGitDir;
                        }
                        else
                        {
                            logger.LogWarning("Resolved gitdir directory '{TargetGitDir}' from '{GitDirFile}' does not exist.", targetGitDir, gitDir);
                        }
                    }
                    else
                    {
                        logger.LogWarning("File '{GitDirFile}' did not contain a valid 'gitdir:' pointer.", gitDir);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to read or parse gitdir reference from '{GitDirFile}' in workspace #{WorkspaceId}", gitDir, workspaceId);
                }
            }
            else if (!Directory.Exists(gitDir) && effectivePath.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && Directory.Exists(effectivePath))
            {
                gitDir = effectivePath;
            }

            if (!Directory.Exists(gitDir))
            {
                return 0;
            }

            var lockFiles = Directory.GetFiles(gitDir, "*.lock", SearchOption.AllDirectories);
            foreach (var lockFile in lockFiles)
            {
                try
                {
                    File.Delete(lockFile);
                    purgedCount++;
                    logger.LogWarning("Purged stale Git lockfile: {LockFile}", lockFile);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete lockfile {LockFile}", lockFile);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error scanning for lock files in {RepoPath}", repoPath);
        }

        return purgedCount;
    }

    internal static string? TryExtractWslUncDistribution(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('/', '\\');
        string? remainder = null;
        if (normalized.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase))
        {
            remainder = normalized[@"\\wsl.localhost\".Length..];
        }
        else if (normalized.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase))
        {
            remainder = normalized[@"\\wsl$\".Length..];
        }

        if (string.IsNullOrWhiteSpace(remainder))
        {
            return null;
        }

        var slashIndex = remainder.IndexOf('\\');
        var distro = (slashIndex >= 0 ? remainder[..slashIndex] : remainder).Trim();
        return string.IsNullOrWhiteSpace(distro) ? null : distro;
    }

    private static string TranslatePathToHostIfNeeded(
        string path,
        IWorkspacePathResolver pathResolver,
        string? wslDistribution,
        bool isWindows)
    {
        if (isWindows && (path.StartsWith('/') || path.StartsWith('~')))
        {
            var resolved = !string.IsNullOrWhiteSpace(wslDistribution)
                ? pathResolver.ToHostPath(path, wslDistribution.Trim())
                : pathResolver.ToHostPath(path);
            return !string.IsNullOrWhiteSpace(resolved) ? resolved : path;
        }

        if (!isWindows && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)))
        {
            var resolved = pathResolver.ToHostPath(path);
            return !string.IsNullOrWhiteSpace(resolved) ? resolved : path;
        }

        return path;
    }
}
