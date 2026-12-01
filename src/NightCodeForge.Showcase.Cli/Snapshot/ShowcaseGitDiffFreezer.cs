using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Captures real git diffs from live workspace repositories/worktrees/commits into
/// <see cref="PipelineDataBagKeys.ReviewFiles"/> before path anonymization runs,
/// so <c>/review</c> renders syntax-highlighted diffs offline without local git repos.
/// </summary>
public static class ShowcaseGitDiffFreezer
{
    private const string DefaultBaseBranch = "main";
    private const int GitCommandTimeoutSeconds = 30;

    public static async Task FreezeDiffsAsync(
        AppDbContext db,
        ShowcaseRecipe recipe,
        Action<string> logWarning,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(logWarning);

        if (!recipe.CaptureGitDiffs)
        {
            return;
        }

        var workspaces = await db.Workspaces
            .AsNoTracking()
            .ToDictionaryAsync(w => w.Id, cancellationToken)
            .ConfigureAwait(false);

        var candidateTasks = await db.Tasks
            .Where(t => t.Status == TaskOverallStatus.Ready ||
                        t.Status == TaskOverallStatus.Implemented ||
                        t.Status == TaskOverallStatus.Reviewed ||
                        !string.IsNullOrWhiteSpace(t.SquashCommitSha) ||
                        (!string.IsNullOrWhiteSpace(t.PipelineDataJson) &&
                         t.PipelineDataJson.Contains(PipelineDataBagKeys.ReviewDiff)))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var task in candidateTasks)
        {
            var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
            if (bag.TryGet<List<FileDiffSummary>>(PipelineDataBagKeys.ReviewFiles, out var existing) &&
                existing != null &&
                existing.Count > 0)
            {
                continue;
            }

            // Prefer raw ReviewDiff already stored in the pipeline bag if present
            if (bag.TryGet<string>(PipelineDataBagKeys.ReviewDiff, out var rawBagDiff) &&
                !string.IsNullOrWhiteSpace(rawBagDiff))
            {
                var parsedFromBag = UnifiedDiffParser.Parse(rawBagDiff);
                if (parsedFromBag.Count > 0)
                {
                    bag.Set(PipelineDataBagKeys.ReviewFiles, parsedFromBag);
                    task.PipelineDataJson = bag.ToJson();
                    continue;
                }
            }

            if (!workspaces.TryGetValue(task.WorkspaceId, out var workspace))
            {
                continue;
            }

            var repoDir = ResolveAccessibleGitDirectory(workspace);
            if (repoDir == null)
            {
                continue;
            }

            var rawDiff = await TryCaptureGitDiffAsync(repoDir, task, logWarning, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rawDiff))
            {
                continue;
            }

            var parsedFiles = UnifiedDiffParser.Parse(rawDiff);
            if (parsedFiles.Count > 0)
            {
                bag.Set(PipelineDataBagKeys.ReviewFiles, parsedFiles);
                task.PipelineDataJson = bag.ToJson();
            }
        }
    }

    internal static bool IsSafeGitRef(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith('-'))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ResolveAccessibleGitDirectory(Workspace workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
        {
            return workspace.RepositoryPath;
        }

        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath) && Directory.Exists(workspace.Ext4MirrorPath))
        {
            return workspace.Ext4MirrorPath;
        }

        return null;
    }

    private static async Task<string?> TryCaptureGitDiffAsync(
        string repoDir,
        ForgeTask task,
        Action<string> logWarning,
        CancellationToken cancellationToken)
    {
        var baseBranch = string.IsNullOrWhiteSpace(task.BaseBranch) ? DefaultBaseBranch : task.BaseBranch.Trim();
        var featureBranch = string.IsNullOrWhiteSpace(task.FeatureBranch) ? $"feature/task-{task.Id}" : task.FeatureBranch.Trim();
        var failures = new List<string>();

        if (!string.IsNullOrWhiteSpace(task.SquashCommitSha))
        {
            var sha = task.SquashCommitSha.Trim();
            if (!IsSafeGitRef(sha))
            {
                logWarning($"Rejected unsafe SquashCommitSha '{sha}' on task #{task.Id}.");
            }
            else
            {
                var commitArgs = BuildGitArgs(repoDir, "show", "-m", "--first-parent", "--format=", "--no-ext-diff", "--no-textconv", "-U2", sha);
                var (commitDiff, error) = await RunGitReadOnlyAsync(commitArgs, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(commitDiff))
                {
                    return commitDiff;
                }
                if (error != null)
                {
                    failures.Add(error);
                }
            }
        }

        if (!IsSafeGitRef(baseBranch) || !IsSafeGitRef(featureBranch))
        {
            logWarning($"Rejected unsafe branch ref ('{baseBranch}' / '{featureBranch}') on task #{task.Id}.");
            return null;
        }

        // Try triple-dot branch diff first (base...feature), then two-dot, origin remote, and direct ref diff
        foreach (var candidateRef in new[]
        {
            $"{baseBranch}...{featureBranch}",
            $"{baseBranch}..{featureBranch}",
            $"{baseBranch}...origin/{featureBranch}"
        })
        {
            var branchArgs = BuildGitArgs(repoDir, "diff", "--no-ext-diff", "--no-textconv", "-U2", candidateRef);
            var (branchDiff, error) = await RunGitReadOnlyAsync(branchArgs, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(branchDiff))
            {
                return branchDiff;
            }
            if (error != null)
            {
                failures.Add(error);
            }
        }

        var directArgs = BuildGitArgs(repoDir, "diff", "--no-ext-diff", "--no-textconv", "-U2", baseBranch, featureBranch);
        var (directDiff, directError) = await RunGitReadOnlyAsync(directArgs, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(directDiff))
        {
            return directDiff;
        }

        if (directError != null)
        {
            failures.Add(directError);
        }

        if (failures.Count > 0)
        {
            logWarning($"Git diff capture for task #{task.Id} found no usable diff: {failures[^1]}");
        }

        return null;
    }

    private static IReadOnlyList<string> BuildGitArgs(string repoDir, params string[] gitSubArgs)
    {
        var args = new List<string> { "-C", repoDir };
        args.AddRange(gitSubArgs);
        args.Add("--");
        args.Add(".");
        args.AddRange(GitDiffConstants.ExclusionPathspecs);
        return args;
    }

    private static async Task<(string? Stdout, string? Error)> RunGitReadOnlyAsync(
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);
        if (process == null)
        {
            return (null, "Failed to start git process.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(GitCommandTimeoutSeconds));

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                return (null, $"git exited with code {process.ExitCode}: {stderr.Trim()}");
            }

            return (stdout, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillProcessTreeBestEffort(process);
            return (null, $"git timed out after {GitCommandTimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            KillProcessTreeBestEffort(process);
            throw;
        }
        catch (Exception ex)
        {
            KillProcessTreeBestEffort(process);
            return (null, ex.Message);
        }
    }

    private static void KillProcessTreeBestEffort(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited concurrently.
        }
    }
}
