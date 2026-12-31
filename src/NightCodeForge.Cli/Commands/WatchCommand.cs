using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public sealed class WatchCommandOptions
{
    public string? WorkspaceSelector { get; set; }
    public string? Events { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf watch [--workspace &lt;id|name&gt;] [--events &lt;types&gt;] [--json]</c>
/// using SSE (<see cref="ControlPlaneSseReader"/>) and emitting compact NDJSON under <c>--json</c>.
/// </summary>
public sealed class WatchCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public WatchCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal WatchCommand(
        Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> clientFactory,
        Func<string, string?> getEnvironmentVariable,
        Func<string?> readStdin,
        Func<string, string?>? readDefaultKey,
        string? currentDirectory)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
        _readStdin = readStdin ?? throw new ArgumentNullException(nameof(readStdin));
        _readDefaultKey = readDefaultKey;
        _currentDirectory = currentDirectory;
    }

    public static WatchCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new WatchCommandOptions();
        for (var i = 0; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var wsVal, out error))
            {
                if (error != null) return null;
                options.WorkspaceSelector = wsVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--events", out var evVal, out error))
            {
                if (error != null) return null;
                options.Events = evVal;
                continue;
            }

            error = $"Unrecognized argument '{args[i]}' for 'ncf watch'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        WatchCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        var target = ControlPlaneCredentialResolver.Resolve(options.Connection, _getEnvironmentVariable, _readStdin, _readDefaultKey, _currentDirectory);
        if (!target.Success)
        {
            writeError($"[ncf] Error: {target.ErrorMessage}");
            return target.ExitCode;
        }

        using var client = _clientFactory(target, options.Connection);

        int? workspaceId = null;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceSelector))
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
            if (!resolved.Success || !resolved.WorkspaceId.HasValue)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }
            workspaceId = resolved.WorkspaceId.Value;
        }

        using var streamResult = await client.StreamEventsAsync(workspaceId, options.Events, cancellationToken).ConfigureAwait(false);
        if (!streamResult.IsSuccess)
        {
            writeError($"[ncf] Error: {streamResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        try
        {
            await foreach (var ev in ControlPlaneSseReader.ReadEventsAsync(streamResult.Stream, cancellationToken).ConfigureAwait(false))
            {
                writeLine(options.Connection.Json
                    ? OverwatchOutputFormatter.FormatWatchEventJson(ev.EventType, ev.Data)
                    : OverwatchOutputFormatter.FormatWatchEventText(ev.EventType, ev.Data));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean exit on Ctrl+C / caller cancellation.
            return ControlPlaneExitCodes.Success;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            writeError("[ncf] Error: Event stream terminated unexpectedly.");
            return ControlPlaneExitCodes.RuntimeError;
        }

        return ControlPlaneExitCodes.Success;
    }
}
