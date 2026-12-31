using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public sealed class LogsCommandOptions
{
    public string Source { get; set; } = "app";
    public string? Level { get; set; }
    public int? Tail { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf logs [--source app|hangfire] [--level &lt;lvl&gt;] [--tail &lt;N&gt;] [--json]</c> strictly over HTTP.
/// </summary>
public sealed class LogsCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public LogsCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal LogsCommand(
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

    public static LogsCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new LogsCommandOptions();
        for (var i = 0; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--source", out var srcVal, out error))
            {
                if (error != null) return null;
                var normalized = srcVal!.Trim().ToLowerInvariant();
                if (normalized is not ("app" or "hangfire"))
                {
                    error = $"Invalid '--source' value '{srcVal}'. Allowed values: app, hangfire.";
                    return null;
                }
                options.Source = normalized;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--level", out var lvlVal, out error))
            {
                if (error != null) return null;
                options.Level = lvlVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--tail", out var tailVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(tailVal, out var parsedTail) || parsedTail <= 0)
                {
                    error = $"Invalid '--tail' value '{tailVal}'. Expected a positive integer.";
                    return null;
                }
                options.Tail = parsedTail;
                continue;
            }

            error = $"Unrecognized argument '{args[i]}' for 'ncf logs'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        LogsCommandOptions options,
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
        var res = await client.GetLogsAsync(options.Source, options.Level, options.Tail, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : OverwatchOutputFormatter.FormatLogs(res.Value));
        return ControlPlaneExitCodes.Success;
    }
}
