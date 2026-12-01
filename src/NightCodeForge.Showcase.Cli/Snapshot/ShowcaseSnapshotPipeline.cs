using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Summary emitted after creating a portable showcase bundle.
/// </summary>
public sealed record ShowcaseSnapshotResult(
    string BundleDirectory,
    string MainDbPath,
    string HangfireDbPath,
    string OverlayPath,
    int RetainedWorkspacesCount,
    int RetainedTasksCount,
    ShowcaseCuratedRoles CuratedRoles,
    DateTime ReferenceNowUtc);

/// <summary>
/// End-to-end orchestrator for the <c>snapshot</c> subcommand: non-destructive SQLite online backup,
/// workspace/task pruning, live git diff freezing, attachment materialization, global timeline re-anchoring,
/// lifecycle curation, secret scrubbing &amp; anonymization, Hangfire seeding, and overlay generation.
/// </summary>
public static class ShowcaseSnapshotPipeline
{
    public static async Task<ShowcaseSnapshotResult> ExecuteAsync(
        SnapshotCommandOptions options,
        TimeProvider timeProvider,
        Action<string> logInfo,
        Action<string> logWarning,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logInfo);
        ArgumentNullException.ThrowIfNull(logWarning);

        if (!File.Exists(options.SourceDbPath))
        {
            throw new ShowcaseCliException($"Source SQLite database was not found: '{options.SourceDbPath}'.");
        }

        var recipe = ShowcaseRecipeLoader.Load(options.RecipePath);
        var bundleDir = Path.GetFullPath(options.OutputDirectory);
        Directory.CreateDirectory(bundleDir);

        var referenceNowUtc = ShowcaseTimestampReanchorService.ResolveReferenceNowUtc(
            recipe,
            options.ReferenceNowUtc,
            timeProvider);

        var destMainDbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultMainDbFileName);
        var destHangfireDbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultHangfireDbFileName);
        var destOverlayPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultOverlayFileName);

        logInfo($"Backing up live database read-only via SQLite Online Backup API -> '{destMainDbPath}'");
        SqliteOnlineBackupService.BackupReadOnly(options.SourceDbPath, destMainDbPath);

        var probedGateway = await ShowcaseLiveGatewayProbe.TryCaptureAsync(
            options.GatewayUrl,
            logWarning,
            cancellationToken).ConfigureAwait(false);

        var dbConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = destMainDbPath,
            Pooling = false,
            DefaultTimeout = AppDbContext.SqliteBusyTimeoutSeconds
        }.ToString();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(
                dbConnStr,
                sqliteOptions =>
                {
                    sqliteOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                    sqliteOptions.CommandTimeout(AppDbContext.SqliteBusyTimeoutSeconds);
                })
            .Options;

        ShowcaseCuratedRoles curatedRoles;
        int retainedWorkspaceCount;
        int retainedTaskCount;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync(cancellationToken).ConfigureAwait(false);

            // 1. Prune unselected workspaces/tasks/attachments/profiles/workflows
            var selection = await ShowcaseDatabasePruner.PruneAsync(db, recipe, cancellationToken).ConfigureAwait(false);
            logInfo($"Pruned database to {selection.RetainedWorkspaceIds.Count} workspace(s) and {selection.RetainedTaskIds.Count} initial task(s) (primary workspace #{selection.PrimaryWorkspaceId}).");

            // 2. Freeze real git diffs before workspace paths are anonymized
            logInfo("Freezing git diffs into ReviewFiles...");
            await ShowcaseGitDiffFreezer.FreezeDiffsAsync(db, recipe, logWarning, cancellationToken).ConfigureAwait(false);

            // 3. Copy & materialize attachment files into <bundle>/attachments/wks/{wsId}/... before SourceRef scrubbing
            logInfo("Materializing and bundling workspace attachments...");
            await ShowcaseAttachmentBundler.BundleAttachmentFilesAsync(
                db,
                bundleDir,
                options.AttachmentsDirectory,
                logWarning,
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // 4. Uniformly shift authentic live timestamps forward BEFORE curation creates supplementary entities
            logInfo($"Re-anchoring authentic timeline to {referenceNowUtc:O}...");
            await ShowcaseTimestampReanchorService.ReanchorGlobalTimelineAsync(
                db,
                referenceNowUtc,
                cancellationToken).ConfigureAwait(false);

            // 5. Curate all 8 representative lifecycle states, DAG edges, and active ideation session
            logInfo("Curating representative lifecycle states, DAG edges, and ideation session...");
            curatedRoles = await ShowcaseLifecycleCurator.CurateAsync(
                db,
                selection.PrimaryWorkspaceId,
                recipe,
                referenceNowUtc,
                cancellationToken).ConfigureAwait(false);

            // 6. Enforce 7-day retention window on Closed tasks and recency windows on Running/Ready/HITL tasks
            logInfo("Enforcing post-curation retention and recency windows...");
            await ShowcaseTimestampReanchorService.EnforcePostCurationWindowsAsync(
                db,
                curatedRoles,
                referenceNowUtc,
                cancellationToken).ConfigureAwait(false);

            // 7. Scrub secrets, reset pause/deferral flags, and apply optional anonymization
            logInfo("Scrubbing secrets, resetting pause flags, and applying anonymization...");
            await ShowcaseScrubber.ScrubDatabaseAsync(db, recipe, cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // 8. Scrub plaintext attachment files and emit post-scrub/post-reanchor manifest.json
            await ShowcaseAttachmentBundler.ScrubBundledFilesAndWriteManifestsAsync(
                db,
                bundleDir,
                recipe,
                referenceNowUtc,
                cancellationToken).ConfigureAwait(false);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // 9. Seed fresh nightcodeforge_hangfire.db and align LastHangfireJobId on curated tasks
            logInfo("Seeding synchronized nightcodeforge_hangfire.db...");
            var allTasks = await db.Tasks.ToListAsync(cancellationToken).ConfigureAwait(false);
            var allDependencies = await db.TaskDependencies.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var hangfireSeed = ShowcaseHangfireSeeder.Seed(bundleDir, allTasks, allDependencies, curatedRoles, referenceNowUtc);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // 10. Generate and scrub showcase-overlay.json
            logInfo("Generating showcase-overlay.json...");
            await ShowcaseOverlayGenerator.GenerateAndWriteAsync(
                db,
                bundleDir,
                recipe,
                curatedRoles,
                hangfireSeed,
                probedGateway,
                referenceNowUtc,
                cancellationToken).ConfigureAwait(false);

            retainedWorkspaceCount = await db.Workspaces.CountAsync(cancellationToken).ConfigureAwait(false);
            retainedTaskCount = allTasks.Count;
        }

        SqliteConnection.ClearAllPools();
        await SqliteOnlineBackupService.CheckpointAndCompactBundleAsync(destMainDbPath, cancellationToken).ConfigureAwait(false);
        await SqliteOnlineBackupService.CheckpointAndCompactBundleAsync(destHangfireDbPath, cancellationToken).ConfigureAwait(false);

        return new ShowcaseSnapshotResult(
            BundleDirectory: bundleDir,
            MainDbPath: destMainDbPath,
            HangfireDbPath: destHangfireDbPath,
            OverlayPath: destOverlayPath,
            RetainedWorkspacesCount: retainedWorkspaceCount,
            RetainedTasksCount: retainedTaskCount,
            CuratedRoles: curatedRoles,
            ReferenceNowUtc: referenceNowUtc);
    }
}
