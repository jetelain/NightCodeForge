using System.Diagnostics;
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
    /// Optional test seam overriding active <c>git</c> process lock detection for a lock file path.
    /// </summary>
    internal static Func<string, bool>? IsGitLockHeldByActiveProcessOverride { get; set; }

    /// <summary>
    /// Optional test seam overriding Windows→WSL <c>git</c> process probing (distro, linuxRepoPath, linuxGitDir).
    /// </summary>
    internal static Func<string, string, string, bool>? IsWslGitProcessActiveOverride { get; set; }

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
        string? wslDistribution = null) =>
        PurgeDanglingLocksWithPaths(repoPath, workspaceId, pathResolver, logger, wslDistribution).Count;

    /// <summary>
    /// Purges all dangling *.lock files located in the target repository or worktree .git directory,
    /// skipping any lock file held by an active running <c>git</c> process or open OS file handle.
    /// </summary>
    /// <returns>The exact list of removed lock file paths.</returns>
    public static IReadOnlyList<string> PurgeDanglingLocksWithPaths(
        string repoPath,
        int workspaceId,
        IWorkspacePathResolver pathResolver,
        ILogger logger,
        string? wslDistribution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(logger);

        var purgedPaths = new List<string>();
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
                return purgedPaths;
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
                return purgedPaths;
            }

            var lockFiles = Directory.GetFiles(gitDir, "*.lock", SearchOption.AllDirectories);
            foreach (var lockFile in lockFiles)
            {
                if (IsLockHeldByActiveProcess(lockFile, effectivePath, gitDir, effectiveDistro, isWindows, logger))
                {
                    logger.LogWarning("Skipping active Git lockfile held by a running process: {LockFile}", lockFile);
                    continue;
                }

                try
                {
                    File.Delete(lockFile);
                    purgedPaths.Add(lockFile);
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

        return purgedPaths;
    }

    private static bool IsLockHeldByActiveProcess(
        string lockFile,
        string repoPath,
        string gitDir,
        string? effectiveDistro,
        bool isWindows,
        ILogger logger)
    {
        var overrideCheck = IsGitLockHeldByActiveProcessOverride;
        if (overrideCheck != null)
        {
            return overrideCheck(lockFile);
        }

        // Check if another process currently holds an open handle on the lock file.
        try
        {
            using var _ = File.Open(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogDebug(ex, "Insufficient permissions to probe lockfile handle '{LockFile}'.", lockFile);
            return true;
        }

        // When running on Windows against a WSL ext4 path, FileShare.None cannot detect POSIX locks held by Linux git.
        if (isWindows && !string.IsNullOrWhiteSpace(effectiveDistro))
        {
            var linuxRepo = TryConvertWslUncToLinuxPath(repoPath) ?? repoPath.Replace('\\', '/');
            var linuxGitDir = TryConvertWslUncToLinuxPath(gitDir) ?? gitDir.Replace('\\', '/');
            return HasActiveWslGitProcessForRepo(effectiveDistro, linuxRepo, linuxGitDir, lockFile, logger);
        }

        // On Unix/Linux/WSL, inspect running git processes via /proc to avoid deleting a lock created by an active git command.
        if (!isWindows && Directory.Exists("/proc"))
        {
            return HasActiveUnixGitProcessForRepo(repoPath, gitDir, lockFile, logger);
        }

        return false;
    }

    internal static bool IsPathWithinOrEqual(string candidate, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(targetDir))
        {
            return false;
        }

        var normalizedCandidate = candidate.TrimEnd('/');
        var normalizedTarget = targetDir.TrimEnd('/');
        if (normalizedTarget.Length == 0)
        {
            return false;
        }

        return string.Equals(normalizedCandidate, normalizedTarget, StringComparison.Ordinal) ||
               normalizedCandidate.StartsWith(normalizedTarget + "/", StringComparison.Ordinal);
    }

    internal static bool CommandLineReferencesPath(string cmdline, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(cmdline) || string.IsNullOrWhiteSpace(targetDir))
        {
            return false;
        }

        var normalizedTarget = targetDir.TrimEnd('/');
        if (normalizedTarget.Length == 0)
        {
            return false;
        }

        var searchStart = 0;
        while (searchStart < cmdline.Length)
        {
            var idx = cmdline.IndexOf(normalizedTarget, searchStart, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            var beforeOk = idx == 0 || cmdline[idx - 1] is ' ' or '\t' or '\0' or '"' or '\'' or '=';
            var afterIndex = idx + normalizedTarget.Length;
            var afterOk = afterIndex >= cmdline.Length || cmdline[afterIndex] is '/' or ' ' or '\t' or '\0' or '"' or '\'';
            if (beforeOk && afterOk)
            {
                return true;
            }

            searchStart = idx + 1;
        }

        return false;
    }

    private static string? TryConvertWslUncToLinuxPath(string path)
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
        else if (path.StartsWith('/'))
        {
            return path.Trim();
        }

        if (string.IsNullOrWhiteSpace(remainder))
        {
            return null;
        }

        var slashIndex = remainder.IndexOf('\\');
        return slashIndex >= 0 ? remainder[slashIndex..].Replace('\\', '/') : "/";
    }

    private static bool HasActiveWslGitProcessForRepo(
        string distro,
        string linuxRepo,
        string linuxGitDir,
        string lockFile,
        ILogger logger)
    {
        var wslOverride = IsWslGitProcessActiveOverride;
        if (wslOverride != null)
        {
            return wslOverride(distro, linuxRepo, linuxGitDir);
        }

        var wslExe = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        if (!File.Exists(wslExe))
        {
            return false;
        }

        // Probe Linux git processes inside the target WSL distro using exact path-boundary checks.
        const string probeScript =
            "repo=\"$1\"; gitdir=\"$2\"; " +
            "for p in /proc/[0-9]*; do " +
            "  comm=$(cat \"$p/comm\" 2>/dev/null) || continue; " +
            "  [ \"$comm\" = \"git\" ] || continue; " +
            "  cwd=$(readlink -f \"$p/cwd\" 2>/dev/null) || cwd=\"\"; " +
            "  case \"$cwd\" in \"$repo\"|\"$repo\"/*|\"$gitdir\"|\"$gitdir\"/*) echo ACTIVE; exit 0;; esac; " +
            "  for fd in \"$p\"/fd/*; do " +
            "    tgt=$(readlink -f \"$fd\" 2>/dev/null) || continue; " +
            "    case \"$tgt\" in \"$gitdir\"|\"$gitdir\"/*) echo ACTIVE; exit 0;; esac; " +
            "  done; " +
            "  cmd=$(tr '\\0' ' ' < \"$p/cmdline\" 2>/dev/null) || cmd=\"\"; " +
            "  case \" $cmd \" in *\" $repo \"*|*\" $repo/\"*|*\"=$repo \"*|*\"=$repo/\"*|*\" $gitdir \"*|*\" $gitdir/\"*|*\"=$gitdir \"*|*\"=$gitdir/\"*) echo ACTIVE; exit 0;; esac; " +
            "done; echo IDLE";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = wslExe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(distro);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(probeScript);
            psi.ArgumentList.Add("--");
            var trimmedRepo = linuxRepo.TrimEnd('/');
            var trimmedGitDir = linuxGitDir.TrimEnd('/');
            psi.ArgumentList.Add(trimmedRepo.Length == 0 ? "/" : trimmedRepo);
            psi.ArgumentList.Add(trimmedGitDir.Length == 0 ? "/" : trimmedGitDir);

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                logger.LogWarning("Could not start wsl.exe to verify active git locks for '{LockFile}'; skipping deletion for safety.", lockFile);
                return true;
            }

            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception ex) { logger.LogDebug(ex, "Failed to terminate timed-out wsl.exe lock probe."); }
                logger.LogWarning("Timed out probing WSL distro '{Distro}' for active git processes on '{LockFile}'; skipping deletion for safety.", distro, lockFile);
                return true;
            }

            var output = proc.StandardOutput.ReadToEnd();
            if (proc.ExitCode != 0)
            {
                logger.LogWarning("WSL git lock probe exited with code {ExitCode} for '{LockFile}'; skipping deletion for safety.", proc.ExitCode, lockFile);
                return true;
            }

            return output.Contains("ACTIVE", StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed probing WSL distro '{Distro}' for active git processes on '{LockFile}'; skipping deletion for safety.", distro, lockFile);
            return true;
        }
    }

    private static bool HasActiveUnixGitProcessForRepo(string repoPath, string gitDir, string lockFile, ILogger logger)
    {
        Process[] gitProcesses;
        try
        {
            gitProcesses = Process.GetProcessesByName("git");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to enumerate running git processes while probing '{LockFile}'.", lockFile);
            return false;
        }

        try
        {
            var normalizedRepo = Path.GetFullPath(repoPath).TrimEnd('/');
            var normalizedGitDir = Path.GetFullPath(gitDir).TrimEnd('/');
            var normalizedLock = Path.GetFullPath(lockFile);

            foreach (var proc in gitProcesses)
            {
                var pidDir = $"/proc/{proc.Id}";
                if (!Directory.Exists(pidDir))
                {
                    continue;
                }

                try
                {
                    var cwdPath = Path.Combine(pidDir, "cwd");
                    var cwdTarget = File.ResolveLinkTarget(cwdPath, returnFinalTarget: true)?.FullName;
                    if (!string.IsNullOrWhiteSpace(cwdTarget) &&
                        (IsPathWithinOrEqual(cwdTarget, normalizedRepo) ||
                         IsPathWithinOrEqual(cwdTarget, normalizedGitDir)))
                    {
                        return true;
                    }

                    var fdDir = Path.Combine(pidDir, "fd");
                    if (Directory.Exists(fdDir))
                    {
                        foreach (var fd in Directory.EnumerateFileSystemEntries(fdDir))
                        {
                            try
                            {
                                var target = File.ResolveLinkTarget(fd, returnFinalTarget: true)?.FullName;
                                if (!string.IsNullOrWhiteSpace(target) &&
                                    (string.Equals(target, normalizedLock, StringComparison.Ordinal) ||
                                     IsPathWithinOrEqual(target, normalizedGitDir)))
                                {
                                    return true;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Transient fd disappeared or is inaccessible while scanning /proc.
                            }
                        }
                    }

                    var cmdlinePath = Path.Combine(pidDir, "cmdline");
                    if (File.Exists(cmdlinePath))
                    {
                        var cmdline = File.ReadAllText(cmdlinePath).Replace('\0', ' ');
                        if (CommandLineReferencesPath(cmdline, normalizedRepo) ||
                            CommandLineReferencesPath(cmdline, normalizedGitDir))
                        {
                            return true;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Process exited or /proc entry is inaccessible during scan.
                }
            }
        }
        finally
        {
            foreach (var proc in gitProcesses)
            {
                proc.Dispose();
            }
        }

        return false;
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
