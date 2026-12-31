using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum WorkflowSubcommand
{
    List,
    Show
}

public sealed class WorkflowCommandOptions
{
    public WorkflowSubcommand Subcommand { get; set; }
    public string? Code { get; set; }
    public string? WorkspaceSelector { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf workflow list|show</c> strictly over HTTP.
/// </summary>
public sealed class WorkflowCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public WorkflowCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal WorkflowCommand(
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

    public static WorkflowCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing workflow subcommand (expected: list or show).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "list" or "ls" => WorkflowSubcommand.List,
            "show" => WorkflowSubcommand.Show,
            _ => (WorkflowSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown workflow subcommand '{args[0]}'. Expected: list or show.";
            return null;
        }

        var options = new WorkflowCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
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

            var arg = args[i].Trim();
            if (subcommand == WorkflowSubcommand.Show && !arg.StartsWith('-') && string.IsNullOrWhiteSpace(options.Code))
            {
                options.Code = arg;
                continue;
            }

            error = $"Unrecognized argument '{arg}' for 'ncf workflow {subRaw}'.";
            return null;
        }

        if (subcommand == WorkflowSubcommand.Show && string.IsNullOrWhiteSpace(options.Code))
        {
            error = "Missing <code> argument for 'ncf workflow show <code>'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        WorkflowCommandOptions options,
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

        if (options.Subcommand == WorkflowSubcommand.List)
        {
            var listRes = await client.GetWorkflowsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            if (!listRes.IsSuccess || listRes.Value is null) { writeError($"[ncf] Error: {listRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
            writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(listRes.Value) : OverwatchOutputFormatter.FormatWorkflows(listRes.Value));
            return ControlPlaneExitCodes.Success;
        }

        var showRes = await client.GetWorkflowByCodeAsync(options.Code!, workspaceId, cancellationToken).ConfigureAwait(false);
        if (!showRes.IsSuccess || showRes.Value is null) { writeError($"[ncf] Error: {showRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(showRes.Value) : OverwatchOutputFormatter.FormatWorkflow(showRes.Value));
        return ControlPlaneExitCodes.Success;
    }
}
