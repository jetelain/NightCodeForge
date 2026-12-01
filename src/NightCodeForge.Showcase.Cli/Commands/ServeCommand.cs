using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Hosting;

namespace NightCodeForge.Showcase.Cli.Commands;

/// <summary>
/// Executes the <c>serve</c> subcommand, launching <c>NightCodeForge.Web --showcase</c>
/// for interactive browsing or manual video/GIF capture until cancelled.
/// </summary>
public static class ServeCommand
{
    public static async Task<int> ExecuteAsync(
        ServeCommandOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stdout);

        var target = ShowcaseWebHostLocator.Resolve(options.WebDllPath, options.WebProjectPath);
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Starting showcase host from '{target.WebDllPath}'...");

        await using var host = await ShowcaseWebHostProcess.StartAsync(
            options.BundleDirectory,
            target,
            options.Port,
            ShowcaseCliConstants.DefaultHostStartupTimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Showcase UI listening at {host.BaseUrl}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Bundle: {options.BundleDirectory}");
        stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Press Ctrl+C to stop...");

        try
        {
            var exitCode = await host.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            throw new ShowcaseCliException(
                $"NightCodeForge.Web showcase host terminated unexpectedly with exit code {exitCode}.\n{host.GetCapturedLogs()}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stdout.WriteLine($"[{ShowcaseCliConstants.ToolName}] Shutting down showcase host...");
        }

        return ShowcaseCliConstants.ExitSuccess;
    }
}
