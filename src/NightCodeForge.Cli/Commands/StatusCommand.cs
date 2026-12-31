using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public sealed class StatusOptions
{
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf status [--json]</c> strictly over HTTP via <c>GET /api/v1/status</c>.
/// </summary>
public sealed class StatusCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public StatusCommand()
        : this(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal StatusCommand(
        Func<ResolvedControlPlaneTarget, ControlPlaneApiClient> clientFactory,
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

    public static StatusOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new StatusOptions();

        for (var i = 0; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            error = $"Unrecognized option '{args[i].Trim()}' for 'ncf status'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        StatusOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        var target = ControlPlaneCredentialResolver.Resolve(
            options.Connection,
            _getEnvironmentVariable,
            _readStdin,
            _readDefaultKey,
            _currentDirectory);

        if (!target.Success)
        {
            writeError($"[ncf] Error: {target.ErrorMessage}");
            return target.ExitCode;
        }

        using var client = _clientFactory(target);
        var result = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatStatus(result.Value));
        return ControlPlaneExitCodes.Success;
    }
}
