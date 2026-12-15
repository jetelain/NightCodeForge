using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Resolves execution working directories, host-accessible paths, and active worktree configuration roots
/// consistently across deterministic workflow stages.
/// </summary>
internal static class DeterministicStagePathHelper
{
    public static string ResolveExecutionWorkDir(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to resolve execution working directory.");

        return !string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? context.WorkingDirectory
            : (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)
                ? workspace.Ext4MirrorPath
                : workspace.RepositoryPath);
    }

    public static string? ResolveHostPath(string? path, Workspace workspace, IWorkspacePathResolver pathResolver)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(pathResolver);

        return !string.IsNullOrWhiteSpace(path)
            ? pathResolver.ToHostPath(path, workspace.WslDistribution)
            : path;
    }

    public static string? ResolveConfigRoot(string? hostWorkDir, string? hostRepoPath)
    {
        if (HasConfigFile(hostWorkDir))
        {
            return hostWorkDir;
        }

        if (HasConfigFile(hostRepoPath))
        {
            return hostRepoPath;
        }

        if (!string.IsNullOrWhiteSpace(hostWorkDir) && Directory.Exists(hostWorkDir))
        {
            return hostWorkDir;
        }

        return hostRepoPath;
    }

    private static bool HasConfigFile(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        return File.Exists(Path.Combine(directoryPath, ".nightcodeforge", "config.json")) ||
               File.Exists(Path.Combine(directoryPath, "nightcodeforge.json"));
    }
}
