using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum TaskSubcommand
{
    List,
    Show,
    Logs,
    Diff,
    Conversations
}

public sealed class TaskCommandOptions
{
    public TaskSubcommand Subcommand { get; set; }
    public int? TaskId { get; set; }
    public string? WorkspaceSelector { get; set; }
    public bool AllWorkspaces { get; set; }
    public List<string> Statuses { get; } = [];
    public string? StageId { get; set; }
    public bool WaitingOnly { get; set; }
    public string? Search { get; set; }
    public string? Kind { get; set; }
    public int? Limit { get; set; }
    public string? Level { get; set; }
    public int? Tail { get; set; }
    public bool IncludeStageOutput { get; set; }
    public bool StatOnly { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf task list|show|logs|diff|conversations</c> (with <c>conversation</c> alias) strictly over HTTP.
/// </summary>
public sealed class TaskCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public TaskCommand()
        : this(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal TaskCommand(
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

    public static TaskCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing task subcommand (expected: list, show, logs, diff, or conversations).";
            return null;
        }

        var subRaw = args[0].Trim();
        TaskSubcommand subcommand;
        switch (subRaw.ToLowerInvariant())
        {
            case "list":
            case "ls":
                subcommand = TaskSubcommand.List;
                break;
            case "show":
                subcommand = TaskSubcommand.Show;
                break;
            case "logs":
            case "log":
                subcommand = TaskSubcommand.Logs;
                break;
            case "diff":
                subcommand = TaskSubcommand.Diff;
                break;
            case "conversations":
            case "conversation":
                subcommand = TaskSubcommand.Conversations;
                break;
            default:
                error = $"Unknown task subcommand '{subRaw}'. Expected: list, show, logs, diff, or conversations.";
                return null;
        }

        var options = new TaskCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            var arg = args[i].Trim();
            if (subcommand == TaskSubcommand.List)
            {
                if (arg.Equals("--all", StringComparison.OrdinalIgnoreCase))
                {
                    options.AllWorkspaces = true;
                    continue;
                }
                if (arg.Equals("--waiting", StringComparison.OrdinalIgnoreCase))
                {
                    options.WaitingOnly = true;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var wsVal, out error))
                {
                    if (error != null) return null;
                    options.WorkspaceSelector = wsVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--status", out var statusVal, out error))
                {
                    if (error != null) return null;
                    options.Statuses.Add(statusVal!);
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var stageVal, out error))
                {
                    if (error != null) return null;
                    options.StageId = stageVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--search", out var searchVal, out error))
                {
                    if (error != null) return null;
                    options.Search = searchVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--kind", out var kindVal, out error))
                {
                    if (error != null) return null;
                    options.Kind = kindVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--limit", out var limitVal, out error))
                {
                    if (error != null) return null;
                    if (!int.TryParse(limitVal, out var parsedLimit) || parsedLimit <= 0)
                    {
                        error = $"Invalid --limit value '{limitVal}'. Expected a positive integer.";
                        return null;
                    }
                    options.Limit = parsedLimit;
                    continue;
                }
            }
            else if (subcommand == TaskSubcommand.Logs)
            {
                if (arg.Equals("--include-stage-output", StringComparison.OrdinalIgnoreCase))
                {
                    options.IncludeStageOutput = true;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var stageVal, out error))
                {
                    if (error != null) return null;
                    options.StageId = stageVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--level", out var levelVal, out error))
                {
                    if (error != null) return null;
                    options.Level = levelVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--tail", out var tailVal, out error))
                {
                    if (error != null) return null;
                    if (!int.TryParse(tailVal, out var parsedTail) || parsedTail <= 0)
                    {
                        error = $"Invalid --tail value '{tailVal}'. Expected a positive integer.";
                        return null;
                    }
                    options.Tail = parsedTail;
                    continue;
                }
            }
            else if (subcommand == TaskSubcommand.Diff)
            {
                if (arg.Equals("--stat", StringComparison.OrdinalIgnoreCase))
                {
                    options.StatOnly = true;
                    continue;
                }
            }
            else if (subcommand == TaskSubcommand.Conversations)
            {
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var stageVal, out error))
                {
                    if (error != null) return null;
                    options.StageId = stageVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--tail", out var tailVal, out error))
                {
                    if (error != null) return null;
                    if (!int.TryParse(tailVal, out var parsedTail) || parsedTail <= 0)
                    {
                        error = $"Invalid --tail value '{tailVal}'. Expected a positive integer.";
                        return null;
                    }
                    options.Tail = parsedTail;
                    continue;
                }
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf task {subRaw}'.";
                return null;
            }

            if (subcommand != TaskSubcommand.List && !options.TaskId.HasValue)
            {
                if (!int.TryParse(arg, out var parsedId) || parsedId <= 0)
                {
                    error = $"Invalid task ID '{arg}'. Expected a positive integer.";
                    return null;
                }

                options.TaskId = parsedId;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf task {subRaw}'.";
            return null;
        }

        if (subcommand == TaskSubcommand.List && options.AllWorkspaces && !string.IsNullOrWhiteSpace(options.WorkspaceSelector))
        {
            error = "Cannot combine '--all' with '--workspace'.";
            return null;
        }

        if (subcommand != TaskSubcommand.List && !options.TaskId.HasValue)
        {
            error = $"Missing task ID for 'ncf task {subRaw} <id>'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        TaskCommandOptions options,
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

        switch (options.Subcommand)
        {
            case TaskSubcommand.List:
                return await ExecuteListAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
            case TaskSubcommand.Show:
                return await ExecuteShowAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
            case TaskSubcommand.Logs:
                return await ExecuteLogsAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
            case TaskSubcommand.Diff:
                return await ExecuteDiffAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
            case TaskSubcommand.Conversations:
                return await ExecuteConversationsAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
            default:
                writeError($"[ncf] Error: Unsupported task subcommand '{options.Subcommand}'.");
                return ControlPlaneExitCodes.UsageError;
        }
    }

    private async Task<int> ExecuteListAsync(
        ControlPlaneApiClient client,
        TaskCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        int? workspaceId = null;
        if (!options.AllWorkspaces)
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

        var result = await client.GetTasksAsync(
            workspaceId,
            options.Statuses,
            options.StageId,
            options.WaitingOnly ? true : null,
            options.Search,
            options.Kind,
            options.Limit,
            cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatTasks(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteShowAsync(
        ControlPlaneApiClient client,
        TaskCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.GetTaskByIdAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatTaskDetail(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteLogsAsync(
        ControlPlaneApiClient client,
        TaskCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.GetTaskLogsAsync(
            options.TaskId!.Value,
            options.StageId,
            options.Level,
            options.Tail,
            options.IncludeStageOutput,
            cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatTaskLogs(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteDiffAsync(
        ControlPlaneApiClient client,
        TaskCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.GetTaskDiffAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatTaskDiff(result.Value, options.StatOnly));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteConversationsAsync(
        ControlPlaneApiClient client,
        TaskCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.GetTaskConversationsAsync(
            options.TaskId!.Value,
            options.StageId,
            options.Tail,
            cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatTaskConversations(result.Value));
        return ControlPlaneExitCodes.Success;
    }
}
