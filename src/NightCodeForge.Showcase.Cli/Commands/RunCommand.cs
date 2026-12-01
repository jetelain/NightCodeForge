using NightCodeForge.Showcase.Cli.Cli;

namespace NightCodeForge.Showcase.Cli.Commands;

/// <summary>
/// Executes <c>snapshot</c> followed by <c>capture</c> in a single end-to-end invocation.
/// </summary>
public static class RunCommand
{
    public static async Task<int> ExecuteAsync(
        RunCommandOptions options,
        TimeProvider timeProvider,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        var isEphemeralBundle = string.IsNullOrWhiteSpace(options.BundleDirectory);
        var bundleDir = isEphemeralBundle
            ? Path.Combine(Path.GetTempPath(), $"ncf-showcase-bundle-{Guid.NewGuid():N}")
            : options.BundleDirectory!;

        try
        {
            var snapshotOptions = new SnapshotCommandOptions(
                SourceDbPath: options.SourceDbPath,
                OutputDirectory: bundleDir,
                RecipePath: options.RecipePath,
                AttachmentsDirectory: options.AttachmentsDirectory,
                GatewayUrl: options.GatewayUrl,
                ReferenceNowUtc: options.ReferenceNowUtc);

            var snapshotExit = await SnapshotCommand.ExecuteAsync(snapshotOptions, timeProvider, stdout, stderr, cancellationToken)
                .ConfigureAwait(false);
            if (snapshotExit != ShowcaseCliConstants.ExitSuccess)
            {
                return snapshotExit;
            }

            var captureOptions = new CaptureCommandOptions(
                BundleDirectory: bundleDir,
                OutputDirectory: options.OutputDirectory,
                ShotsManifestPath: options.ShotsManifestPath,
                WebDllPath: options.WebDllPath,
                WebProjectPath: options.WebProjectPath,
                Port: options.Port,
                Headed: options.Headed,
                TimeoutSeconds: options.TimeoutSeconds);

            return await CaptureCommand.ExecuteAsync(captureOptions, stdout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (isEphemeralBundle && !options.KeepBundle && Directory.Exists(bundleDir))
            {
                try
                {
                    Directory.Delete(bundleDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] WARNING: Could not clean up temporary bundle '{bundleDir}': {ex.Message}");
                }
            }
        }
    }
}
