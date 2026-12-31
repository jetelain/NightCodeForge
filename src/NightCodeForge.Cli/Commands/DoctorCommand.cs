using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public sealed class DoctorOptions
{
    public string? WorkspaceSelector { get; set; }
    public int? TaskId { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf doctor [--workspace &lt;id|name&gt;] [--task &lt;id&gt;] [--json]</c> strictly over HTTP.
/// Exits <c>0</c> when healthy, <c>3</c> when unhealthy, <c>2</c> on usage/ambiguity error, and <c>1</c> on API/transport error.
/// </summary>
public sealed class DoctorCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public DoctorCommand()
        : this(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal DoctorCommand(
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

    public static DoctorOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new DoctorOptions();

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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--task", out var taskVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(taskVal, out var parsedTaskId) || parsedTaskId <= 0)
                {
                    error = $"Invalid --task value '{taskVal}'. Expected a positive integer.";
                    return null;
                }
                options.TaskId = parsedTaskId;
                continue;
            }

            error = $"Unrecognized option '{args[i].Trim()}' for 'ncf doctor'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        DoctorOptions options,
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

        int? workspaceId = null;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceSelector))
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                client,
                options.WorkspaceSelector,
                _currentDirectory,
                cancellationToken,
                allowMissing: false).ConfigureAwait(false);

            if (!resolved.Success)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }

            workspaceId = resolved.WorkspaceId;
        }

        var result = await client.GetDoctorAsync(workspaceId, options.TaskId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatDoctor(result.Value));

        return result.Value.IsHealthy
            ? ControlPlaneExitCodes.Success
            : ControlPlaneExitCodes.UnhealthyDoctor;
    }
}
