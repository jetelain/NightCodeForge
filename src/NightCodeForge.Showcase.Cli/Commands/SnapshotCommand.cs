using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Commands;

/// <summary>
/// Executes the <c>snapshot</c> subcommand to clone and curate a live NightCodeForge database.
/// </summary>
public static class SnapshotCommand
{
    public static async Task<int> ExecuteAsync(
        SnapshotCommandOptions options,
        TimeProvider timeProvider,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        var result = await ShowcaseSnapshotPipeline.ExecuteAsync(
            options,
            timeProvider,
            msg => stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] {msg}"),
            msg => stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] WARNING: {msg}"),
            cancellationToken).ConfigureAwait(false);

        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Snapshot bundle ready: {result.BundleDirectory}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}]   Main DB:     {result.MainDbPath}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}]   Hangfire DB: {result.HangfireDbPath}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}]   Overlay:     {result.OverlayPath}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}]   Workspaces:  {result.RetainedWorkspacesCount} (primary #{result.CuratedRoles.PrimaryWorkspaceId})");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}]   Tasks:       {result.RetainedTasksCount} (Ready #{result.CuratedRoles.ReadyTaskId}, Running #{result.CuratedRoles.RunningTaskId}, HITL #{result.CuratedRoles.WaitingForHumanTaskId}, Failed #{result.CuratedRoles.FailedTaskId})");

        return ShowcaseCliConstants.ExitSuccess;
    }
}
