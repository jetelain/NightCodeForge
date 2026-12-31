using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum OpsSubcommand
{
    Pause,
    Resume
}

public sealed class OpsCommandOptions
{
    public OpsSubcommand Subcommand { get; set; }
    public string? Reason { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf ops pause|resume</c> strictly over HTTP.
/// </summary>
public sealed class OpsCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public OpsCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal OpsCommand(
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

    public static OpsCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing ops subcommand (expected: pause or resume).";
            return null;
        }

        var subRaw = args[0].Trim();
        OpsSubcommand subcommand;
        switch (subRaw.ToLowerInvariant())
        {
            case "pause":
                subcommand = OpsSubcommand.Pause;
                break;
            case "resume":
                subcommand = OpsSubcommand.Resume;
                break;
            default:
                error = $"Unknown ops subcommand '{subRaw}'. Expected: pause or resume.";
                return null;
        }

        var options = new OpsCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            var arg = args[i].Trim();
            if (subcommand == OpsSubcommand.Pause &&
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--reason", out var reasonVal, out error))
            {
                if (error != null) return null;
                options.Reason = reasonVal;
                continue;
            }

            error = $"Unrecognized argument '{arg}' for 'ncf ops {subRaw}'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        OpsCommandOptions options,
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

        using var client = _clientFactory(target, options.Connection);

        var result = options.Subcommand == OpsSubcommand.Pause
            ? await client.PauseOperationsAsync(new OperationsRequestDto(options.Reason), cancellationToken).ConfigureAwait(false)
            : await client.ResumeOperationsAsync(cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatOperations(result.Value));
        return ControlPlaneExitCodes.Success;
    }
}
