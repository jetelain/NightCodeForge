using NightCodeForge.Showcase.Cli.Capture;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Hosting;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Commands;

/// <summary>
/// Executes the <c>capture</c> subcommand against a curated showcase bundle.
/// </summary>
public static class CaptureCommand
{
    public static async Task<int> ExecuteAsync(
        CaptureCommandOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stdout);

        var manifest = string.IsNullOrWhiteSpace(options.ShotsManifestPath)
            ? DefaultShowcaseShotCatalog.CreateDefaultManifest()
            : ShowcaseShotManifestLoader.Load(options.ShotsManifestPath);

        var tokens = await ShowcaseBundleTokenResolver.ResolveFromBundleAsync(options.BundleDirectory, cancellationToken)
            .ConfigureAwait(false);

        var target = ShowcaseWebHostLocator.Resolve(options.WebDllPath, options.WebProjectPath);
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Booting isolated showcase host from '{target.WebDllPath}'...");

        await using var host = await ShowcaseWebHostProcess.StartAsync(
            options.BundleDirectory,
            target,
            options.Port,
            ShowcaseCliConstants.DefaultHostStartupTimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Showcase host ready at {host.BaseUrl}");

        var report = await PlaywrightCaptureRunner.CaptureAsync(
            host.BaseUrl,
            options.BundleDirectory,
            options.OutputDirectory,
            manifest,
            tokens,
            options.Headed,
            options.TimeoutSeconds,
            msg => stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] {msg}"),
            cancellationToken).ConfigureAwait(false);

        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Captured {report.Shots.Count} screenshot(s) into '{report.OutputDirectory}'.");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Report: {Path.Combine(report.OutputDirectory, ShowcaseCliConstants.DefaultCaptureReportFileName)}");

        return ShowcaseCliConstants.ExitSuccess;
    }
}
