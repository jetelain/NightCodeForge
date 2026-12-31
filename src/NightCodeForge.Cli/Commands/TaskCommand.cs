using System.Text.Json;
using NightCodeForge.Cli.ControlPlane;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.Commands;

public enum TaskSubcommand
{
    List,
    Show,
    Friction,
    Logs,
    Diff,
    Conversations,
    Sync,
    Promote,
    Reject,
    Cancel,
    Demote,
    Answer,
    Approve,
    RequestChanges,
    RetryStage,
    Restart
}

public sealed class TaskCommandOptions
{
    public TaskSubcommand Subcommand { get; set; }
    public int? TaskId { get; set; }
    public List<int> TaskIds { get; } = [];
    public string? WorkspaceSelector { get; set; }
    public bool AllWorkspaces { get; set; }
    public bool AllSuggested { get; set; }
    public List<string> Statuses { get; } = [];
    public string? StageId { get; set; }
    public bool WaitingOnly { get; set; }
    public string? Search { get; set; }
    public string? Kind { get; set; }
    public int? Limit { get; set; }
    public string? Level { get; set; }
    public int? Tail { get; set; }
    public bool IncludeStageOutput { get; set; }
    public bool IncludeFriction { get; set; }
    public bool StatOnly { get; set; }
    public int? Priority { get; set; }
    public string? MergeMode { get; set; }
    public string? BaseBranch { get; set; }
    public string? Difficulty { get; set; }
    public bool DryRun { get; set; }
    public bool Confirm { get; set; }
    public string? Reason { get; set; }
    public string? Notes { get; set; }
    public string? CommitMessage { get; set; }
    public string? Hint { get; set; }
    public bool PurgeLocks { get; set; }
    public bool RecreateContainer { get; set; }
    public bool ReleaseSessionAffinity { get; set; } = true;
    public string? RestartMode { get; set; }
    public int? QuestionId { get; set; }
    public string? AnswerText { get; set; }
    public string? AnswerFilePath { get; set; }
    public bool AnswerStdin { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf task list|show|logs|diff|conversations|sync|promote|reject|cancel|demote|suspend|answer|approve|request-changes|retry-stage|restart</c>
/// strictly over HTTP.
/// </summary>
public sealed class TaskCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public TaskCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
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
        : this(
            (target, _) => clientFactory(target),
            getEnvironmentVariable,
            readStdin,
            readDefaultKey,
            currentDirectory)
    {
    }

    internal TaskCommand(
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

    public static TaskCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing task subcommand (expected: list, show, logs, diff, conversations, sync, promote, reject, cancel, demote, suspend, answer, approve, request-changes, retry-stage, or restart).";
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
            case "friction":
                subcommand = TaskSubcommand.Friction;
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
            case "sync":
                subcommand = TaskSubcommand.Sync;
                break;
            case "promote":
                subcommand = TaskSubcommand.Promote;
                break;
            case "reject":
                subcommand = TaskSubcommand.Reject;
                break;
            case "cancel":
                subcommand = TaskSubcommand.Cancel;
                break;
            case "demote":
            case "suspend":
                subcommand = TaskSubcommand.Demote;
                break;
            case "answer":
                subcommand = TaskSubcommand.Answer;
                break;
            case "approve":
                subcommand = TaskSubcommand.Approve;
                break;
            case "request-changes":
                subcommand = TaskSubcommand.RequestChanges;
                break;
            case "retry-stage":
                subcommand = TaskSubcommand.RetryStage;
                break;
            case "restart":
                subcommand = TaskSubcommand.Restart;
                break;
            default:
                error = $"Unknown task subcommand '{subRaw}'. Expected: list, show, logs, diff, conversations, sync, promote, reject, cancel, demote, suspend, answer, approve, request-changes, retry-stage, or restart.";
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
            if (TryParseSubcommandFlag(subcommand, args, ref i, arg, options, out var handled, out error))
            {
                if (error != null) return null;
                if (handled) continue;
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf task {subRaw}'.";
                return null;
            }

            if (subcommand == TaskSubcommand.Promote)
            {
                if (!int.TryParse(arg, out var parsedPromoteId) || parsedPromoteId <= 0)
                {
                    error = $"Invalid task ID '{arg}'. Expected a positive integer.";
                    return null;
                }
                options.TaskIds.Add(parsedPromoteId);
                continue;
            }

            if (subcommand is not (TaskSubcommand.List or TaskSubcommand.Sync) && !options.TaskId.HasValue)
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

        return ValidateParsedOptions(subRaw, options, out error) ? options : null;
    }

    private static bool TryParseSubcommandFlag(
        TaskSubcommand subcommand,
        string[] args,
        ref int i,
        string arg,
        TaskCommandOptions options,
        out bool handled,
        out string? error)
    {
        handled = false;
        error = null;

        switch (subcommand)
        {
            case TaskSubcommand.List:
                if (arg.Equals("--all", StringComparison.OrdinalIgnoreCase)) { options.AllWorkspaces = true; handled = true; return true; }
                if (arg.Equals("--waiting", StringComparison.OrdinalIgnoreCase)) { options.WaitingOnly = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var wsVal, out error)) { options.WorkspaceSelector = wsVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--status", out var statusVal, out error)) { if (error == null) options.Statuses.Add(statusVal!); handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var stageVal, out error)) { options.StageId = stageVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--search", out var searchVal, out error, allowLeadingDashValue: true)) { options.Search = searchVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--kind", out var kindVal, out error)) { options.Kind = kindVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--limit", out var limitVal, out error))
                {
                    handled = true;
                    if (error == null && (!int.TryParse(limitVal, out var parsedLimit) || parsedLimit <= 0))
                    {
                        error = $"Invalid --limit value '{limitVal}'. Expected a positive integer.";
                    }
                    else if (error == null)
                    {
                        options.Limit = int.Parse(limitVal!);
                    }
                    return true;
                }
                return false;

            case TaskSubcommand.Show:
                if (arg.Equals("--include-friction", StringComparison.OrdinalIgnoreCase)) { options.IncludeFriction = true; handled = true; return true; }
                return false;

            case TaskSubcommand.Logs:
                if (arg.Equals("--include-stage-output", StringComparison.OrdinalIgnoreCase)) { options.IncludeStageOutput = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var logStage, out error)) { options.StageId = logStage; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--level", out var logLevel, out error)) { options.Level = logLevel; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--tail", out var logTail, out error))
                {
                    handled = true;
                    if (error == null && (!int.TryParse(logTail, out var parsedTail) || parsedTail <= 0))
                    {
                        error = $"Invalid --tail value '{logTail}'. Expected a positive integer.";
                    }
                    else if (error == null)
                    {
                        options.Tail = int.Parse(logTail!);
                    }
                    return true;
                }
                return false;

            case TaskSubcommand.Diff:
                if (arg.Equals("--stat", StringComparison.OrdinalIgnoreCase)) { options.StatOnly = true; handled = true; return true; }
                return false;

            case TaskSubcommand.Conversations:
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var convStage, out error)) { options.StageId = convStage; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--tail", out var convTail, out error))
                {
                    handled = true;
                    if (error == null && (!int.TryParse(convTail, out var parsedConvTail) || parsedConvTail <= 0))
                    {
                        error = $"Invalid --tail value '{convTail}'. Expected a positive integer.";
                    }
                    else if (error == null)
                    {
                        options.Tail = int.Parse(convTail!);
                    }
                    return true;
                }
                return false;

            case TaskSubcommand.Sync:
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var syncWs, out error)) { options.WorkspaceSelector = syncWs; handled = true; return true; }
                return false;

            case TaskSubcommand.Promote:
                if (arg.Equals("--all-suggested", StringComparison.OrdinalIgnoreCase)) { options.AllSuggested = true; handled = true; return true; }
                if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) { options.DryRun = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var promWs, out error)) { options.WorkspaceSelector = promWs; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--merge-mode", out var mergeVal, out error)) { options.MergeMode = mergeVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--base-branch", out var branchVal, out error)) { options.BaseBranch = branchVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--difficulty", out var diffVal, out error)) { options.Difficulty = diffVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--priority", out var prioVal, out error))
                {
                    handled = true;
                    if (error == null && (!int.TryParse(prioVal, out var parsedPrio) || parsedPrio < 1 || parsedPrio > 5))
                    {
                        error = $"Invalid --priority value '{prioVal}'. Expected an integer between 1 and 5.";
                    }
                    else if (error == null)
                    {
                        options.Priority = int.Parse(prioVal!);
                    }
                    return true;
                }
                return false;

            case TaskSubcommand.Reject:
            case TaskSubcommand.Cancel:
            case TaskSubcommand.Demote:
                if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase)) { options.Confirm = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--reason", out var reasonVal, out error, allowLeadingDashValue: true)) { options.Reason = reasonVal; handled = true; return true; }
                return false;

            case TaskSubcommand.Approve:
                if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase)) { options.Confirm = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--commit-message", out var commitMsg, out error, allowLeadingDashValue: true)) { options.CommitMessage = commitMsg; handled = true; return true; }
                return false;

            case TaskSubcommand.Answer:
                if (arg.Equals("--stdin", StringComparison.OrdinalIgnoreCase)) { options.AnswerStdin = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--question", out var qVal, out error))
                {
                    handled = true;
                    if (error == null && (!int.TryParse(qVal, out var parsedQ) || parsedQ <= 0))
                    {
                        error = $"Invalid --question value '{qVal}'. Expected a positive integer.";
                    }
                    else if (error == null)
                    {
                        options.QuestionId = int.Parse(qVal!);
                    }
                    return true;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--answer", out var ansVal, out error, allowLeadingDashValue: true)) { options.AnswerText = ansVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--file", out var fileVal, out error) ||
                    ControlPlaneConnectionOptions.TryReadValue(args, ref i, "-f", out fileVal, out error))
                {
                    options.AnswerFilePath = fileVal;
                    handled = true;
                    return true;
                }
                return false;

            case TaskSubcommand.RequestChanges:
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--notes", out var notesVal, out error, allowLeadingDashValue: true)) { options.Notes = notesVal; handled = true; return true; }
                return false;

            case TaskSubcommand.RetryStage:
                if (arg.Equals("--purge-locks", StringComparison.OrdinalIgnoreCase)) { options.PurgeLocks = true; handled = true; return true; }
                if (arg.Equals("--recreate-container", StringComparison.OrdinalIgnoreCase)) { options.RecreateContainer = true; handled = true; return true; }
                if (arg.Equals("--no-release-affinity", StringComparison.OrdinalIgnoreCase)) { options.ReleaseSessionAffinity = false; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--hint", out var retryHint, out error, allowLeadingDashValue: true)) { options.Hint = retryHint; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--reason", out var retryReason, out error, allowLeadingDashValue: true)) { options.Reason = retryReason; handled = true; return true; }
                return false;

            case TaskSubcommand.Restart:
                if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase)) { options.Confirm = true; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--mode", out var modeVal, out error)) { options.RestartMode = modeVal; handled = true; return true; }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--hint", out var restartHint, out error, allowLeadingDashValue: true)) { options.Hint = restartHint; handled = true; return true; }
                return false;

            default:
                return false;
        }
    }

    private static bool ValidateParsedOptions(string subRaw, TaskCommandOptions options, out string? error)
    {
        error = null;

        switch (options.Subcommand)
        {
            case TaskSubcommand.List:
                if (options.AllWorkspaces && !string.IsNullOrWhiteSpace(options.WorkspaceSelector))
                {
                    error = "Cannot combine '--all' with '--workspace'.";
                    return false;
                }
                return true;

            case TaskSubcommand.Sync:
                return true;

            case TaskSubcommand.Promote:
                if (!options.AllSuggested && options.TaskIds.Count == 0)
                {
                    error = "Specify one or more task IDs or '--all-suggested' for 'ncf task promote'.";
                    return false;
                }
                if (options.AllSuggested && options.TaskIds.Count > 0)
                {
                    error = "Cannot combine explicit task IDs with '--all-suggested'.";
                    return false;
                }
                return true;

            case TaskSubcommand.Reject:
            case TaskSubcommand.Cancel:
            case TaskSubcommand.Approve:
                if (!options.TaskId.HasValue)
                {
                    error = $"Missing task ID for 'ncf task {subRaw} <id>'.";
                    return false;
                }
                if (!options.Confirm)
                {
                    error = $"Refusing to run destructive command 'ncf task {subRaw}' without explicit '--confirm' flag.";
                    return false;
                }
                return true;

            case TaskSubcommand.Answer:
                if (!options.TaskId.HasValue)
                {
                    error = "Missing task ID for 'ncf task answer <id>'.";
                    return false;
                }
                var inlineProvided = options.QuestionId.HasValue || !string.IsNullOrWhiteSpace(options.AnswerText);
                var fileProvided = !string.IsNullOrWhiteSpace(options.AnswerFilePath);
                var sourceCount = (inlineProvided ? 1 : 0) + (fileProvided ? 1 : 0) + (options.AnswerStdin ? 1 : 0);
                if (sourceCount != 1)
                {
                    error = "Specify exactly one answer input source: (--question <qid> --answer \"...\"), (-f|--file <json>), or --stdin.";
                    return false;
                }
                if (options.AnswerStdin && options.Connection.ApiKeyStdin)
                {
                    error = ControlPlaneConnectionOptions.ApiKeyStdinConflictMessage;
                    return false;
                }
                if (inlineProvided && (!options.QuestionId.HasValue || string.IsNullOrWhiteSpace(options.AnswerText)))
                {
                    error = "Both '--question <qid>' and '--answer \"...\"' are required for inline answers.";
                    return false;
                }
                return true;

            case TaskSubcommand.RequestChanges:
                if (!options.TaskId.HasValue)
                {
                    error = "Missing task ID for 'ncf task request-changes <id>'.";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(options.Notes))
                {
                    error = "Missing required '--notes' option for 'ncf task request-changes'.";
                    return false;
                }
                return true;

            case TaskSubcommand.Restart:
                if (!options.TaskId.HasValue)
                {
                    error = "Missing task ID for 'ncf task restart <id>'.";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(options.RestartMode))
                {
                    error = "Missing required '--mode preserve-work|hard-reset' option for 'ncf task restart'.";
                    return false;
                }
                var mode = options.RestartMode.Trim().ToLowerInvariant();
                if (mode is not ("preserve-work" or "hard-reset"))
                {
                    error = $"Invalid --mode value '{options.RestartMode}'. Expected 'preserve-work' or 'hard-reset'.";
                    return false;
                }
                if (mode == "hard-reset" && !options.Confirm)
                {
                    error = "Refusing to run destructive 'ncf task restart --mode hard-reset' without explicit '--confirm' flag.";
                    return false;
                }
                options.RestartMode = mode;
                return true;

            default:
                if (!options.TaskId.HasValue)
                {
                    error = $"Missing task ID for 'ncf task {subRaw} <id>'.";
                    return false;
                }
                return true;
        }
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

        using var client = _clientFactory(target, options.Connection);

        return options.Subcommand switch
        {
            TaskSubcommand.List => await ExecuteListAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Show => await ExecuteShowAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Friction => await ExecuteFrictionAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Logs => await ExecuteLogsAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Diff => await ExecuteDiffAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Conversations => await ExecuteConversationsAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Sync => await ExecuteSyncAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Promote => await ExecutePromoteAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Reject => await ExecuteRejectAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Cancel => await ExecuteCancelAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Demote => await ExecuteDemoteAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Answer => await ExecuteAnswerAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Approve => await ExecuteApproveAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.RequestChanges => await ExecuteRequestChangesAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.RetryStage => await ExecuteRetryStageAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            TaskSubcommand.Restart => await ExecuteRestartAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            _ => UnsupportedSubcommand(options.Subcommand, writeError)
        };
    }

    private static int UnsupportedSubcommand(TaskSubcommand subcommand, Action<string> writeError)
    {
        writeError($"[ncf] Error: Unsupported task subcommand '{subcommand}'.");
        return ControlPlaneExitCodes.UsageError;
    }

    private async Task<int> ExecuteListAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        int? workspaceId = null;
        if (!options.AllWorkspaces)
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
            if (!resolved.Success)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }
            workspaceId = resolved.WorkspaceId;
        }

        var result = await client.GetTasksAsync(workspaceId, options.Statuses, options.StageId, options.WaitingOnly ? true : null, options.Search, options.Kind, options.Limit, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTasks(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteShowAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.GetTaskByIdAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }

        if (options.IncludeFriction)
        {
            var frictionResult = await client.GetTaskFrictionAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
            if (!frictionResult.IsSuccess || frictionResult.Value is null) { writeError($"[ncf] Error: {frictionResult.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }

            if (options.Connection.Json)
            {
                writeLine(ControlPlaneOutputFormatter.FormatJson(new TaskShowWithFrictionDto(result.Value, frictionResult.Value)));
            }
            else
            {
                writeLine(ControlPlaneOutputFormatter.FormatTaskDetail(result.Value));
                writeLine(string.Empty);
                writeLine(OverwatchOutputFormatter.FormatTaskFriction(frictionResult.Value));
            }
            return ControlPlaneExitCodes.Success;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskDetail(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteFrictionAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.GetTaskFrictionAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : OverwatchOutputFormatter.FormatTaskFriction(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteLogsAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.GetTaskLogsAsync(options.TaskId!.Value, options.StageId, options.Level, options.Tail, options.IncludeStageOutput, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskLogs(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteDiffAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.GetTaskDiffAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskDiff(result.Value, options.StatOnly));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteConversationsAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.GetTaskConversationsAsync(options.TaskId!.Value, options.StageId, options.Tail, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskConversations(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> ExecuteSyncAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
        if (!resolved.Success || !resolved.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {resolved.ErrorMessage}");
            return resolved.ExitCode;
        }

        var result = await client.SyncTasksAsync(resolved.WorkspaceId.Value, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatSyncTasks(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> ExecutePromoteAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        ControlPlaneApiResult<PromoteResponseDto> result;
        if (!options.AllSuggested && !options.DryRun && options.TaskIds.Count == 1)
        {
            result = await client.PromoteTaskAsync(
                options.TaskIds[0],
                new PromoteTaskRequestDto(options.Priority, options.MergeMode, options.BaseBranch, options.Difficulty),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            int? workspaceId = null;
            if (options.AllSuggested)
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
                if (!resolved.Success || !resolved.WorkspaceId.HasValue)
                {
                    writeError($"[ncf] Error: {resolved.ErrorMessage}");
                    return resolved.ExitCode;
                }
                workspaceId = resolved.WorkspaceId.Value;
            }

            result = await client.PromoteBatchAsync(
                new PromoteBatchRequestDto(options.TaskIds, options.AllSuggested, workspaceId, options.Priority, options.MergeMode, options.BaseBranch, options.Difficulty, options.DryRun),
                cancellationToken).ConfigureAwait(false);
        }

        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatPromote(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteRejectAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.RejectTaskAsync(options.TaskId!.Value, new ReasonRequestDto(options.Reason), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteCancelAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.CancelTaskAsync(options.TaskId!.Value, new ReasonRequestDto(options.Reason), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteDemoteAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.DemoteTaskAsync(
            options.TaskId!.Value,
            new DemoteTaskRequestDto(options.Reason, options.Confirm),
            cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess || result.Value is null)
        {
            if (string.Equals(result.ErrorCode, ControlPlaneErrorCodes.ConfirmationRequired, StringComparison.OrdinalIgnoreCase))
            {
                writeError($"[ncf] Confirmation required: {result.ErrorMessage}");
                if (result.ErrorDetails != null)
                {
                    if (result.ErrorDetails.HasExecutionRun == true)
                    {
                        writeError("  - Started execution state, unmerged worktree changes, and local feature branch will be discarded.");
                    }
                    if (result.ErrorDetails.HasOpenPullRequest == true)
                    {
                        writeError("  - Open GitHub Pull Request will be unlinked (close or supersede it manually on GitHub).");
                    }
                    if (result.ErrorDetails.DependentTaskIds is { Count: > 0 } deps)
                    {
                        writeError($"  - Dependent task(s) remain blocked until completion: {string.Join(", ", deps.Select(id => $"#{id}"))}");
                    }
                }
                writeError("  Re-run with '--confirm' to proceed.");
                return ControlPlaneExitCodes.UsageError;
            }

            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatDemote(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> ExecuteAnswerAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        IReadOnlyList<AnswerEntryDto> answers;
        if (options.QuestionId.HasValue && !string.IsNullOrWhiteSpace(options.AnswerText))
        {
            answers = [new AnswerEntryDto(options.QuestionId.Value, options.AnswerText.Trim())];
        }
        else
        {
            string? rawJson;
            if (!string.IsNullOrWhiteSpace(options.AnswerFilePath))
            {
                if (!File.Exists(options.AnswerFilePath))
                {
                    writeError($"[ncf] Error: Answer file not found: '{options.AnswerFilePath}'.");
                    return ControlPlaneExitCodes.UsageError;
                }
                rawJson = await File.ReadAllTextAsync(options.AnswerFilePath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                rawJson = _readStdin();
            }

            if (!TryParseAnswersJson(rawJson, out answers, out var parseError))
            {
                writeError($"[ncf] Error: {parseError}");
                return ControlPlaneExitCodes.UsageError;
            }
        }

        var result = await client.AnswerTaskAsync(options.TaskId!.Value, new AnswerTaskRequestDto(answers), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static bool TryParseAnswersJson(string? rawJson, out IReadOnlyList<AnswerEntryDto> answers, out string? error)
    {
        answers = Array.Empty<AnswerEntryDto>();
        error = null;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            error = "Answer JSON payload is empty.";
            return false;
        }

        var trimmed = rawJson.Trim();
        try
        {
            if (trimmed.StartsWith('['))
            {
                var list = JsonSerializer.Deserialize(trimmed, ControlPlaneJsonContext.Default.ListAnswerEntryDto);
                if (list is { Count: > 0 })
                {
                    answers = list;
                    return true;
                }
            }
            else
            {
                var obj = JsonSerializer.Deserialize(trimmed, ControlPlaneJsonContext.Default.AnswerTaskRequestDto);
                if (obj?.Answers is { Count: > 0 })
                {
                    answers = obj.Answers;
                    return true;
                }
            }

            error = "Answer JSON must contain at least one { \"questionId\": N, \"answer\": \"...\" } entry (either as an array or inside { \"answers\": [...] }).";
            return false;
        }
        catch (JsonException ex)
        {
            error = $"Invalid answer JSON: {ex.Message}";
            return false;
        }
    }

    private static async Task<int> ExecuteApproveAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.ApproveTaskAsync(options.TaskId!.Value, new ApproveTaskRequestDto(options.CommitMessage), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatApprove(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteRequestChangesAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var result = await client.RequestChangesAsync(options.TaskId!.Value, new RequestChangesRequestDto(options.Notes!), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteRetryStageAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var request = new RetryStageRequestDto(
            Hint: options.Hint,
            Reason: options.Reason,
            PurgeGitLocks: options.PurgeLocks,
            RecreateContainer: options.RecreateContainer,
            ReleaseSessionAffinity: options.ReleaseSessionAffinity,
            ResetRetryCounters: true);
        var result = await client.RetryStageAsync(options.TaskId!.Value, request, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteRestartAsync(ControlPlaneApiClient client, TaskCommandOptions options, Action<string> writeLine, Action<string> writeError, CancellationToken cancellationToken)
    {
        var hardReset = string.Equals(options.RestartMode, "hard-reset", StringComparison.OrdinalIgnoreCase);
        var result = await client.RestartTaskAsync(options.TaskId!.Value, hardReset, new RestartTaskRequestDto(options.Hint), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) { writeError($"[ncf] Error: {result.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(result.Value) : ControlPlaneOutputFormatter.FormatTaskMutation(result.Value));
        return ControlPlaneExitCodes.Success;
    }
}
