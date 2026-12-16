using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Shared git base-branch resolution, host working directory mapping, and workspace root prefix builders
/// used by deterministic security scanner runners (<see cref="DevSkimSastRunner"/> and <see cref="DiffGuardCliRunner"/>).
/// </summary>
internal static class SecurityScannerExecutionHelper
{
    internal static async Task<string> ResolveEffectiveBaseBranchAsync(
        Workspace workspace,
        ForgeTask task,
        string gitWorkingDirectory,
        IGitWorkspaceManager gitWorkspaceManager,
        IGitCliRunner gitCliRunner,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var candidate = !string.IsNullOrWhiteSpace(task.BaseBranch)
            ? task.BaseBranch.Trim()
            : (!string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch)
                ? workspace.DefaultBaseBranch.Trim()
                : WorkflowDefaults.DefaultBaseBranch);

        if (workspace.Id > 0)
        {
            try
            {
                return await gitWorkspaceManager
                    .ResolveEffectiveBaseBranchAsync(workspace, task.Id, candidate, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DirectoryNotFoundException ex)
            {
                logger.LogDebug(
                    ex,
                    "Canonical clone path unavailable when resolving base branch for task #{TaskId}; checking working directory '{WorkDir}' directly.",
                    task.Id,
                    gitWorkingDirectory);
            }
        }

        if (await RefExistsAsync(gitCliRunner, gitWorkingDirectory, candidate, cancellationToken).ConfigureAwait(false))
        {
            return candidate;
        }

        var originCandidate = $"origin/{candidate}";
        if (await RefExistsAsync(gitCliRunner, gitWorkingDirectory, originCandidate, cancellationToken).ConfigureAwait(false))
        {
            return originCandidate;
        }

        var fallback = !string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch)
            ? workspace.DefaultBaseBranch.Trim()
            : WorkflowDefaults.DefaultBaseBranch;

        if (!string.Equals(fallback, candidate, StringComparison.Ordinal))
        {
            if (await RefExistsAsync(gitCliRunner, gitWorkingDirectory, fallback, cancellationToken).ConfigureAwait(false))
            {
                return fallback;
            }

            var originFallback = $"origin/{fallback}";
            if (await RefExistsAsync(gitCliRunner, gitWorkingDirectory, originFallback, cancellationToken).ConfigureAwait(false))
            {
                return originFallback;
            }
        }

        return candidate;
    }

    internal static string ResolveHostWorkingDirectory(
        string workingDirectory,
        bool useWsl,
        string? wslDistro,
        IWorkspacePathResolver pathResolver)
    {
        if (useWsl && WslPathConverter.IsWslMountPath(workingDirectory))
        {
            return WslPathConverter.ToWindowsPath(workingDirectory);
        }

        if (useWsl &&
            (workingDirectory.StartsWith('/') || workingDirectory.StartsWith('~')) &&
            !workingDirectory.StartsWith("//", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(wslDistro))
        {
            var user = pathResolver.GetWslUserName(wslDistro);
            if (!string.IsNullOrWhiteSpace(user))
            {
                return WslPathConverter.ToWslUncPath(workingDirectory, wslDistro, user);
            }
        }

        if (!useWsl &&
            (workingDirectory == "~" ||
             workingDirectory.StartsWith("~/", StringComparison.Ordinal) ||
             workingDirectory.StartsWith("~\\", StringComparison.Ordinal)))
        {
            var expanded = WindowsDotnetToolLauncher.ExpandTildePath(workingDirectory);
            if (!string.IsNullOrWhiteSpace(expanded))
            {
                return expanded;
            }
        }

        return pathResolver.ToHostPath(workingDirectory, wslDistro);
    }

    internal static IReadOnlyList<string> BuildWorkspaceRootPrefixes(string workingDirectory, string hostWorkingDirectory)
    {
        var prefixes = new List<string> { workingDirectory };

        if (!string.IsNullOrWhiteSpace(hostWorkingDirectory))
        {
            prefixes.Add(hostWorkingDirectory);
            if (Directory.Exists(hostWorkingDirectory))
            {
                try
                {
                    var resolvedTarget = new DirectoryInfo(hostWorkingDirectory).ResolveLinkTarget(returnFinalTarget: true);
                    if (resolvedTarget != null && !string.IsNullOrWhiteSpace(resolvedTarget.FullName))
                    {
                        prefixes.Add(resolvedTarget.FullName);
                        var resolvedWsl = WslPathConverter.ToWslPath(resolvedTarget.FullName);
                        if (!string.IsNullOrWhiteSpace(resolvedWsl))
                        {
                            prefixes.Add(resolvedWsl);
                        }
                    }
                }
                catch (IOException)
                {
                    // Ignore symlink resolution errors on inaccessible targets
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore symlink resolution errors on inaccessible targets
                }
            }
        }

        var wslPath = WslPathConverter.ToWslPath(workingDirectory);
        if (!string.IsNullOrWhiteSpace(wslPath))
        {
            prefixes.Add(wslPath);
        }

        var winPath = WslPathConverter.ToWindowsPath(workingDirectory);
        if (!string.IsNullOrWhiteSpace(winPath))
        {
            prefixes.Add(winPath);
        }

        return prefixes
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<bool> RefExistsAsync(
        IGitCliRunner gitCliRunner,
        string workingDirectory,
        string branchName,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await gitCliRunner.ExecuteAsync(
                workingDirectory,
                ["rev-parse", "--verify", "--quiet", $"{branchName}^{{commit}}"],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }
}
