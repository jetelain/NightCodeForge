using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public sealed class MetricsCommandOptions
{
    public string? WorkspaceSelector { get; set; }
    public int? Days { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf metrics [--workspace &lt;id|name&gt;] [--days &lt;N&gt;] [--json]</c> strictly over HTTP.
/// </summary>
public sealed class MetricsCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public MetricsCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal MetricsCommand(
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

    public static MetricsCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new MetricsCommandOptions();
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--days", out var daysVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(daysVal, out var parsedDays) || parsedDays <= 0)
                {
                    error = $"Invalid '--days' value '{daysVal}'. Expected a positive integer.";
                    return null;
                }
                options.Days = parsedDays;
                continue;
            }

            error = $"Unrecognized argument '{args[i]}' for 'ncf metrics'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        MetricsCommandOptions options,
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

        var res = await client.GetMetricsSummaryAsync(workspaceId, options.Days, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : OverwatchOutputFormatter.FormatMetricsSummary(res.Value));
        return ControlPlaneExitCodes.Success;
    }
}
