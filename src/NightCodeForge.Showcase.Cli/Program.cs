using System.Reflection;
using System.Text;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Commands;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        using var cts = new CancellationTokenSource();
        var disposed = 0;
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            if (Volatile.Read(ref disposed) == 0 && !cts.IsCancellationRequested)
            {
                e.Cancel = true;
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Main already exited and disposed cts.
                }
            }
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            return await ExecuteAsync(args, Console.Out, Console.Error, TimeProvider.System, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref disposed, 1);
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    internal static Task<int> ExecuteAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(args, stdout, stderr, TimeProvider.System, cancellationToken);

    internal static async Task<int> ExecuteAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (args.Length == 0)
        {
            PrintUsage(stdout);
            return ShowcaseCliConstants.ExitSuccess;
        }

        var firstArg = args[0].Trim();

        if (IsTopLevelHelpToken(firstArg))
        {
            PrintUsage(stdout);
            return ShowcaseCliConstants.ExitSuccess;
        }

        if (IsTopLevelVersionToken(firstArg))
        {
            var version = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? ShowcaseCliConstants.DefaultVersion;
            stdout.WriteLine($"{ShowcaseCliConstants.ToolName} version {version} ({ShowcaseCliConstants.ToolDisplayName})");
            return ShowcaseCliConstants.ExitSuccess;
        }

        if (!IsKnownCommand(firstArg))
        {
            stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] Unknown command: '{firstArg}'");
            stderr.WriteLine();
            PrintUsage(stderr);
            return ShowcaseCliConstants.ExitUsageError;
        }

        var remainingArgs = args.Skip(1).ToArray();
        if (remainingArgs.Any(IsHelpFlag))
        {
            PrintUsage(stdout);
            return ShowcaseCliConstants.ExitSuccess;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (firstArg.Equals(ShowcaseCliConstants.CommandSnapshot, StringComparison.OrdinalIgnoreCase))
            {
                var options = ShowcaseCliArgumentParser.ParseSnapshotOptions(remainingArgs, out var parseError);
                if (options == null)
                {
                    return PrintUsageError(stderr, parseError!);
                }

                return await SnapshotCommand.ExecuteAsync(options, timeProvider, stdout, stderr, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (firstArg.Equals(ShowcaseCliConstants.CommandCapture, StringComparison.OrdinalIgnoreCase))
            {
                var options = ShowcaseCliArgumentParser.ParseCaptureOptions(remainingArgs, out var parseError);
                if (options == null)
                {
                    return PrintUsageError(stderr, parseError!);
                }

                return await CaptureCommand.ExecuteAsync(options, stdout, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (firstArg.Equals(ShowcaseCliConstants.CommandServe, StringComparison.OrdinalIgnoreCase))
            {
                var options = ShowcaseCliArgumentParser.ParseServeOptions(remainingArgs, out var parseError);
                if (options == null)
                {
                    return PrintUsageError(stderr, parseError!);
                }

                return await ServeCommand.ExecuteAsync(options, stdout, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (firstArg.Equals(ShowcaseCliConstants.CommandRun, StringComparison.OrdinalIgnoreCase))
            {
                var options = ShowcaseCliArgumentParser.ParseRunOptions(remainingArgs, out var parseError);
                if (options == null)
                {
                    return PrintUsageError(stderr, parseError!);
                }

                return await RunCommand.ExecuteAsync(options, timeProvider, stdout, stderr, cancellationToken)
                    .ConfigureAwait(false);
            }

            return ShowcaseCliConstants.ExitUsageError;
        }
        catch (ShowcaseCliException ex)
        {
            stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] Showcase error: {ex.Message}");
            return ShowcaseCliConstants.ExitFailure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] Cancelled.");
            return ShowcaseCliConstants.ExitFailure;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] Fatal error: {ex.Message}");
            stderr.WriteLine(ex.StackTrace);
            return ShowcaseCliConstants.ExitFailure;
        }
    }

    private static bool IsKnownCommand(string token) =>
        token.Equals(ShowcaseCliConstants.CommandSnapshot, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.CommandCapture, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.CommandServe, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.CommandRun, StringComparison.OrdinalIgnoreCase);

    private static int PrintUsageError(TextWriter stderr, string parseError)
    {
        stderr.WriteLine($"[{ShowcaseCliConstants.ToolName}] Error: {parseError}");
        stderr.WriteLine();
        PrintUsage(stderr);
        return ShowcaseCliConstants.ExitUsageError;
    }

    private static bool IsTopLevelHelpToken(string token) =>
        token.Equals(ShowcaseCliConstants.FlagHelp, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.FlagHelpShort, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.CommandHelp, StringComparison.OrdinalIgnoreCase);

    private static bool IsTopLevelVersionToken(string token) =>
        token.Equals(ShowcaseCliConstants.FlagVersion, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.FlagVersionShort, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(ShowcaseCliConstants.CommandVersion, StringComparison.OrdinalIgnoreCase);

    private static bool IsHelpFlag(string rawArg)
    {
        var trimmed = rawArg.Trim();
        return trimmed.Equals(ShowcaseCliConstants.FlagHelp, StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals(ShowcaseCliConstants.FlagHelpShort, StringComparison.OrdinalIgnoreCase);
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine(@"NightCodeForge Standalone Showcase CLI (ncf-showcase)

USAGE:
  ncf-showcase snapshot --source-db <nightcodeforge.db> --out-dir <bundleDir> [--recipe <showcase-recipe.json>] [--attachments-dir <dir>] [--gateway-url <url>] [--reference-now <isoUtc>]
  ncf-showcase capture --bundle <bundleDir> --out <assetsDir> [--shots <showcase-shots.json>] [--web-dll <NightCodeForge.Web.dll>] [--web-project <dir>] [--port <port>] [--headed] [--timeout <seconds>]
  ncf-showcase serve --bundle <bundleDir> [--web-dll <NightCodeForge.Web.dll>] [--web-project <dir>] [--port <port>]
  ncf-showcase run --source-db <nightcodeforge.db> --out <assetsDir> [--recipe <showcase-recipe.json>] [--attachments-dir <dir>] [--gateway-url <url>] [--reference-now <isoUtc>] [--shots <showcase-shots.json>] [--bundle <bundleDir>] [--keep-bundle] [--web-dll <path>] [--web-project <dir>] [--port <port>] [--headed] [--timeout <seconds>]
  ncf-showcase --version
  ncf-showcase --help

SNAPSHOT OPTIONS:
  --source-db <path>            Path to live NightCodeForge SQLite database (opened strictly read-only)
  --out-dir <dir>               Destination showcase bundle directory
  --recipe <path>               Optional declarative curation/anonymization recipe JSON
  --attachments-dir <dir>       Optional source attachments root directory
  --gateway-url <url>           Optional live Ollama/OllamaRouter URL (http/https) to snapshot cluster/VRAM topology
  --reference-now <isoUtc>      Override UTC reference anchor timestamp (default: UtcNow - 2m)

SERVE OPTIONS:
  --bundle <dir>                Curated showcase bundle directory
  --web-dll <path>              Path to compiled/published NightCodeForge.Web.dll
  --web-project <dir>           Path to src/NightCodeForge.Web project directory
  --port <N>                    Explicit loopback port (default: ephemeral free port)

CAPTURE OPTIONS (also accepts SERVE OPTIONS):
  --out <dir>                   Destination directory for exported PNG/WebP/JPEG screenshots & capture-report.json
  --shots <path>                Optional showcase-shots.json manifest (defaults to built-in 9-shot catalog)
  --headed                      Run Chromium in headed mode
  --timeout <seconds>           Per-shot readiness timeout in seconds (1..3600, default: 30)

RUN OPTIONS (combines SNAPSHOT + CAPTURE OPTIONS):
  --bundle <dir>                Optional persistent intermediate bundle directory
  --keep-bundle                 Retain temporary snapshot bundle directory when running 'run'");
    }
}
