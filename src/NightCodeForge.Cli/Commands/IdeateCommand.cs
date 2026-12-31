using System.Text.Json;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum IdeateSubcommand
{
    Run,
    List,
    Delete
}

public sealed class IdeateCommandOptions
{
    public IdeateSubcommand Subcommand { get; set; } = IdeateSubcommand.Run;
    public string? WorkspaceSelector { get; set; }
    public int? SessionId { get; set; }
    public int? TaskId { get; set; }
    public string? Title { get; set; }
    public string? ModelOverride { get; set; }
    public string? Prompt { get; set; }
    public string? FilePath { get; set; }
    public bool ReadFromStdin { get; set; }
    public bool Confirm { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf ideate</c> (headless single-turn JSON/SSE and interactive TTY REPL),
/// <c>ncf ideate list</c>, and <c>ncf ideate delete &lt;sessionId&gt; --confirm</c> strictly over HTTP.
/// </summary>
public sealed class IdeateCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string?> _readLine;
    private readonly Func<bool> _isInputRedirected;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public IdeateCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            () => Console.ReadLine(),
            () => Console.IsInputRedirected,
            null,
            null)
    {
    }

    internal IdeateCommand(
        Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> clientFactory,
        Func<string, string?> getEnvironmentVariable,
        Func<string?> readStdin,
        Func<string?> readLine,
        Func<bool> isInputRedirected,
        Func<string, string?>? readDefaultKey,
        string? currentDirectory)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
        _readStdin = readStdin ?? throw new ArgumentNullException(nameof(readStdin));
        _readLine = readLine ?? throw new ArgumentNullException(nameof(readLine));
        _isInputRedirected = isInputRedirected ?? throw new ArgumentNullException(nameof(isInputRedirected));
        _readDefaultKey = readDefaultKey;
        _currentDirectory = currentDirectory;
    }

    public static IdeateCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new IdeateCommandOptions();
        var startIndex = 0;

        if (args.Length > 0)
        {
            var first = args[0].Trim().ToLowerInvariant();
            if (first is "list" or "ls")
            {
                options.Subcommand = IdeateSubcommand.List;
                startIndex = 1;
            }
            else if (first is "delete" or "rm")
            {
                options.Subcommand = IdeateSubcommand.Delete;
                startIndex = 1;
            }
        }

        for (var i = startIndex; i < args.Length; i++)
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--session", out var sessionVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(sessionVal, out var parsedSessionId) || parsedSessionId <= 0)
                {
                    error = $"Invalid '--session' value '{sessionVal}'. Expected a positive integer.";
                    return null;
                }
                options.SessionId = parsedSessionId;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--task", out var taskVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(taskVal, out var parsedTaskId) || parsedTaskId <= 0)
                {
                    error = $"Invalid '--task' value '{taskVal}'. Expected a positive integer.";
                    return null;
                }
                options.TaskId = parsedTaskId;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--title", out var titleVal, out error, allowLeadingDashValue: true))
            {
                if (error != null) return null;
                options.Title = titleVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--model", out var modelVal, out error))
            {
                if (error != null) return null;
                options.ModelOverride = modelVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--prompt", out var promptVal, out error, allowLeadingDashValue: true))
            {
                if (error != null) return null;
                options.Prompt = promptVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--file", out var fileVal, out error) ||
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "-f", out fileVal, out error))
            {
                if (error != null) return null;
                options.FilePath = fileVal;
                continue;
            }

            var arg = args[i].Trim();
            if (arg.Equals("--stdin", StringComparison.OrdinalIgnoreCase))
            {
                options.ReadFromStdin = true;
                continue;
            }

            if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase))
            {
                options.Confirm = true;
                continue;
            }

            if (options.Subcommand == IdeateSubcommand.Delete && !options.SessionId.HasValue && int.TryParse(arg, out var delId) && delId > 0)
            {
                options.SessionId = delId;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf ideate'.";
            return null;
        }

        if (options.Subcommand == IdeateSubcommand.Delete)
        {
            if (!options.SessionId.HasValue)
            {
                error = "Missing <sessionId> for 'ncf ideate delete <sessionId> --confirm'.";
                return null;
            }
            if (!options.Confirm)
            {
                error = "Refusing to delete ideation session without '--confirm'.";
                return null;
            }
            return options;
        }

        var promptSources = (options.Prompt is not null ? 1 : 0) +
                            (!string.IsNullOrWhiteSpace(options.FilePath) ? 1 : 0) +
                            (options.ReadFromStdin ? 1 : 0);
        if (promptSources > 1)
        {
            error = "Specify at most one prompt source: --prompt \"...\", -f|--file <path>, or --stdin.";
            return null;
        }

        if (options.ReadFromStdin && options.Connection.ApiKeyStdin)
        {
            error = ControlPlaneConnectionOptions.ApiKeyStdinConflictMessage;
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        IdeateCommandOptions options,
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

        if (options.Subcommand == IdeateSubcommand.List)
        {
            return await ExecuteListAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
        }

        if (options.Subcommand == IdeateSubcommand.Delete)
        {
            return await ExecuteDeleteAsync(client, options.SessionId!.Value, options.Connection.Json, writeLine, writeError, cancellationToken)
                .ConfigureAwait(false);
        }

        var hasPromptSource = options.Prompt is not null ||
                              !string.IsNullOrWhiteSpace(options.FilePath) ||
                              options.ReadFromStdin;

        if (!hasPromptSource)
        {
            if (_isInputRedirected())
            {
                writeError("[ncf] Error: No prompt provided in non-interactive mode. Pass --prompt \"...\", -f|--file <path>, or --stdin.");
                return ControlPlaneExitCodes.UsageError;
            }

            return await ExecuteReplAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
        }

        string? prompt;
        if (options.Prompt is not null)
        {
            prompt = options.Prompt;
        }
        else if (!string.IsNullOrWhiteSpace(options.FilePath))
        {
            if (!File.Exists(options.FilePath))
            {
                writeError($"[ncf] Error: Prompt file '{options.FilePath}' was not found.");
                return ControlPlaneExitCodes.UsageError;
            }
            prompt = await File.ReadAllTextAsync(options.FilePath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            prompt = _readStdin();
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            writeError("[ncf] Error: Prompt cannot be blank.");
            return ControlPlaneExitCodes.UsageError;
        }

        var (sessionId, _, initExit) = await EnsureSessionAsync(client, options, writeError, cancellationToken).ConfigureAwait(false);
        if (initExit != ControlPlaneExitCodes.Success || !sessionId.HasValue)
        {
            return initExit;
        }

        if (options.Connection.Json)
        {
            var turnResult = await client.SendIdeationMessageJsonAsync(
                sessionId.Value,
                new SendIdeationMessageRequestDto(prompt, options.ModelOverride),
                cancellationToken).ConfigureAwait(false);

            if (!turnResult.IsSuccess || turnResult.Value is null)
            {
                writeError($"[ncf] Error: {turnResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(JsonSerializer.Serialize(turnResult.Value, ControlPlaneJsonContext.Default.IdeationTurnResponseDto));
            return ControlPlaneExitCodes.Success;
        }

        return await StreamSingleTurnAsync(
            client,
            sessionId.Value,
            prompt,
            options.ModelOverride,
            interactiveQuestions: false,
            writeLine,
            writeError,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteListAsync(
        ControlPlaneApiClient client,
        IdeateCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var ws = await ControlPlaneWorkspaceResolver.ResolveAsync(
            client,
            options.WorkspaceSelector,
            _currentDirectory,
            cancellationToken).ConfigureAwait(false);
        if (!ws.Success || !ws.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {ws.ErrorMessage}");
            return ws.ExitCode;
        }

        var result = await client.ListIdeationSessionsAsync(ws.WorkspaceId.Value, options.TaskId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        if (options.Connection.Json)
        {
            writeLine(JsonSerializer.Serialize(result.Value, ControlPlaneJsonContext.Default.IdeationSessionsResponseDto));
            return ControlPlaneExitCodes.Success;
        }

        if (result.Value.Sessions.Count == 0)
        {
            writeLine($"No ideation sessions found for workspace #{ws.WorkspaceId.Value}.");
            return ControlPlaneExitCodes.Success;
        }

        foreach (var s in result.Value.Sessions)
        {
            var taskTag = s.TaskId.HasValue ? $" task=#{s.TaskId.Value}" : string.Empty;
            var modelTag = !string.IsNullOrWhiteSpace(s.ModelOverride) ? $" model={s.ModelOverride}" : string.Empty;
            var activeTag = s.HasActiveTurn ? " [ACTIVE]" : string.Empty;
            writeLine($"#{s.SessionId}  {s.Title}{taskTag}{modelTag}  proposals={s.ProposalCount}{activeTag}");
        }
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExecuteDeleteAsync(
        ControlPlaneApiClient client,
        int sessionId,
        bool json,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.DeleteIdeationSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        if (json)
        {
            writeLine(JsonSerializer.Serialize(result.Value, ControlPlaneJsonContext.Default.DeleteIdeationSessionResponseDto));
        }
        else
        {
            writeLine($"Deleted ideation session #{result.Value.SessionId}.");
        }
        return ControlPlaneExitCodes.Success;
    }

    private async Task<(int? SessionId, int? WorkspaceId, int ExitCode)> EnsureSessionAsync(
        ControlPlaneApiClient client,
        IdeateCommandOptions options,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (options.SessionId.HasValue)
        {
            var detail = await client.GetIdeationSessionAsync(options.SessionId.Value, cancellationToken).ConfigureAwait(false);
            if (!detail.IsSuccess || detail.Value is null)
            {
                writeError($"[ncf] Error: {detail.ErrorMessage}");
                return (null, null, ControlPlaneExitCodes.RuntimeError);
            }
            return (detail.Value.SessionId, detail.Value.WorkspaceId, ControlPlaneExitCodes.Success);
        }

        var ws = await ControlPlaneWorkspaceResolver.ResolveAsync(
            client,
            options.WorkspaceSelector,
            _currentDirectory,
            cancellationToken).ConfigureAwait(false);
        if (!ws.Success || !ws.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {ws.ErrorMessage}");
            return (null, null, ws.ExitCode);
        }

        var created = await client.CreateIdeationSessionAsync(
            ws.WorkspaceId.Value,
            new CreateIdeationSessionRequestDto(options.Title, options.TaskId, options.ModelOverride),
            cancellationToken).ConfigureAwait(false);
        if (!created.IsSuccess || created.Value is null)
        {
            writeError($"[ncf] Error: {created.ErrorMessage}");
            return (null, null, ControlPlaneExitCodes.RuntimeError);
        }

        return (created.Value.SessionId, ws.WorkspaceId.Value, ControlPlaneExitCodes.Success);
    }

    private async Task<int> ExecuteReplAsync(
        ControlPlaneApiClient client,
        IdeateCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var (sessionIdNullable, workspaceIdNullable, initExit) = await EnsureSessionAsync(client, options, writeError, cancellationToken).ConfigureAwait(false);
        if (initExit != ControlPlaneExitCodes.Success || !sessionIdNullable.HasValue || !workspaceIdNullable.HasValue)
        {
            return initExit;
        }

        var sessionId = sessionIdNullable.Value;
        var workspaceId = workspaceIdNullable.Value;
        writeLine($"Ideation session #{sessionId} (workspace #{workspaceId}). Type /exit to quit, /proposals, /accept <n> [--promote], /reject <n>, /sessions, /answer, /cancel.");

        while (!cancellationToken.IsCancellationRequested)
        {
            var input = _readLine();
            if (input == null)
            {
                break;
            }

            var trimmed = input.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed[0] == '/')
            {
                var (handled, shouldExit, switchedSessionId) = await HandleReplSlashCommandAsync(
                    client,
                    workspaceId,
                    sessionId,
                    trimmed,
                    writeLine,
                    writeError,
                    cancellationToken).ConfigureAwait(false);
                if (switchedSessionId.HasValue)
                {
                    sessionId = switchedSessionId.Value;
                }
                if (shouldExit)
                {
                    return ControlPlaneExitCodes.Success;
                }
                if (handled)
                {
                    continue;
                }
            }

            await StreamSingleTurnAsync(
                client,
                sessionId,
                trimmed,
                options.ModelOverride,
                interactiveQuestions: true,
                writeLine,
                writeError,
                cancellationToken).ConfigureAwait(false);
        }

        return ControlPlaneExitCodes.Success;
    }

    internal async Task<(bool Handled, bool ShouldExit, int? SwitchedSessionId)> HandleReplSlashCommandAsync(
        ControlPlaneApiClient client,
        int workspaceId,
        int sessionId,
        string commandLine,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var parts = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "/exit" or "/quit":
                writeLine($"Leaving ideation session #{sessionId} (persisted in SQLite).");
                return (true, true, null);

            case "/sessions":
                var list = await client.ListIdeationSessionsAsync(workspaceId, taskId: null, cancellationToken).ConfigureAwait(false);
                if (!list.IsSuccess || list.Value == null)
                {
                    writeError($"[ncf] Error: {list.ErrorMessage}");
                    return (true, false, null);
                }
                if (parts.Length >= 2 && int.TryParse(parts[1], out var targetId) && targetId > 0)
                {
                    var match = list.Value.Sessions.FirstOrDefault(s => s.SessionId == targetId);
                    if (match == null)
                    {
                        writeError($"[ncf] Error: Session #{targetId} not found in workspace #{workspaceId}.");
                        return (true, false, null);
                    }
                    writeLine($"Switched to ideation session #{match.SessionId}: {match.Title}");
                    return (true, false, match.SessionId);
                }
                foreach (var s in list.Value.Sessions)
                {
                    var marker = s.SessionId == sessionId ? "*" : " ";
                    writeLine($"{marker} #{s.SessionId}  {s.Title}  proposals={s.ProposalCount}");
                }
                return (true, false, null);

            case "/proposals":
                var detail = await client.GetIdeationSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (!detail.IsSuccess || detail.Value == null)
                {
                    writeError($"[ncf] Error: {detail.ErrorMessage}");
                    return (true, false, null);
                }
                if (detail.Value.Proposals.Count == 0)
                {
                    writeLine("No proposals in this session.");
                    return (true, false, null);
                }
                for (var i = 0; i < detail.Value.Proposals.Count; i++)
                {
                    var p = detail.Value.Proposals[i];
                    var idText = p.ProposalId.HasValue ? $"task=#{p.ProposalId.Value}" : "unpersisted";
                    writeLine($"[{i + 1}] {p.Title} ({p.Status}, {idText})");
                }
                return (true, false, null);

            case "/accept":
                if (parts.Length < 2 || !int.TryParse(parts[1], out var acceptIndex) || acceptIndex <= 0)
                {
                    writeError("[ncf] Usage: /accept <n> [--promote]");
                    return (true, false, null);
                }
                var promote = parts.Any(p => p.Equals("--promote", StringComparison.OrdinalIgnoreCase));
                var acceptDetail = await client.GetIdeationSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (!acceptDetail.IsSuccess || acceptDetail.Value == null)
                {
                    writeError($"[ncf] Error: {acceptDetail.ErrorMessage}");
                    return (true, false, null);
                }
                if (acceptIndex > acceptDetail.Value.Proposals.Count || !acceptDetail.Value.Proposals[acceptIndex - 1].ProposalId.HasValue)
                {
                    writeError($"[ncf] Error: Proposal index {acceptIndex} does not map to a persisted Draft proposal.");
                    return (true, false, null);
                }
                var acceptProposalId = acceptDetail.Value.Proposals[acceptIndex - 1].ProposalId!.Value;
                var acceptRes = await client.AcceptIdeationProposalAsync(
                    sessionId,
                    acceptProposalId,
                    new AcceptProposalRequestDto(promote, null, null, null, null, null),
                    cancellationToken).ConfigureAwait(false);
                if (!acceptRes.IsSuccess || acceptRes.Value == null)
                {
                    writeError($"[ncf] Error: {acceptRes.ErrorMessage}");
                }
                else
                {
                    writeLine($"Accepted proposal #{acceptProposalId} -> task #{acceptRes.Value.TaskId} ({acceptRes.Value.Status}).");
                }
                return (true, false, null);

            case "/reject":
                if (parts.Length < 2 || !int.TryParse(parts[1], out var rejectIndex) || rejectIndex <= 0)
                {
                    writeError("[ncf] Usage: /reject <n>");
                    return (true, false, null);
                }
                var rejectDetail = await client.GetIdeationSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (!rejectDetail.IsSuccess || rejectDetail.Value == null)
                {
                    writeError($"[ncf] Error: {rejectDetail.ErrorMessage}");
                    return (true, false, null);
                }
                if (rejectIndex > rejectDetail.Value.Proposals.Count || !rejectDetail.Value.Proposals[rejectIndex - 1].ProposalId.HasValue)
                {
                    writeError($"[ncf] Error: Proposal index {rejectIndex} does not map to a persisted Draft proposal.");
                    return (true, false, null);
                }
                var rejectProposalId = rejectDetail.Value.Proposals[rejectIndex - 1].ProposalId!.Value;
                var rejectRes = await client.RejectIdeationProposalAsync(sessionId, rejectProposalId, cancellationToken).ConfigureAwait(false);
                if (!rejectRes.IsSuccess || rejectRes.Value == null)
                {
                    writeError($"[ncf] Error: {rejectRes.ErrorMessage}");
                }
                else
                {
                    writeLine($"Rejected and purged Draft proposal #{rejectProposalId}.");
                }
                return (true, false, null);

            case "/answer":
                var qDetail = await client.GetIdeationSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (!qDetail.IsSuccess || qDetail.Value == null)
                {
                    writeError($"[ncf] Error: {qDetail.ErrorMessage}");
                    return (true, false, null);
                }
                var pending = qDetail.Value.PendingQuestions.FirstOrDefault();
                if (pending == null)
                {
                    writeLine("No pending questions in this session.");
                    return (true, false, null);
                }
                await PromptAndSubmitAnswersAsync(client, sessionId, pending.QuestionGroupId, pending.Questions, writeLine, writeError, cancellationToken)
                    .ConfigureAwait(false);
                return (true, false, null);

            case "/cancel":
                var cancelRes = await client.CancelIdeationTurnAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (!cancelRes.IsSuccess)
                {
                    writeError($"[ncf] Error: {cancelRes.ErrorMessage}");
                }
                else
                {
                    writeLine($"Cancelled active turn in session #{sessionId}.");
                }
                return (true, false, null);

            default:
                writeError($"[ncf] Unknown REPL command '{cmd}'. Available: /sessions, /proposals, /accept, /reject, /answer, /cancel, /exit.");
                return (true, false, null);
        }
    }

    private async Task<int> StreamSingleTurnAsync(
        ControlPlaneApiClient client,
        int sessionId,
        string prompt,
        string? modelOverride,
        bool interactiveQuestions,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        using var streamResult = await client.StreamIdeationMessageAsync(
            sessionId,
            new SendIdeationMessageRequestDto(prompt, modelOverride),
            cancellationToken).ConfigureAwait(false);

        if (!streamResult.IsSuccess)
        {
            writeError($"[ncf] Error: {streamResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        await foreach (var evt in ControlPlaneSseReader.ReadEventsAsync(streamResult.Stream, cancellationToken).ConfigureAwait(false))
        {
            switch (evt.EventType)
            {
                case "delta":
                    var delta = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseDeltaPayloadDto);
                    if (!string.IsNullOrEmpty(delta?.Text))
                    {
                        writeLine(delta.Text);
                    }
                    break;

                case "reasoning":
                    var reasoning = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseDeltaPayloadDto);
                    if (!string.IsNullOrEmpty(reasoning?.Text))
                    {
                        writeLine($"[thinking] {reasoning.Text}");
                    }
                    break;

                case "tool_start":
                    var ts = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseToolPayloadDto);
                    writeLine($"[tool] {ts?.ToolName ?? "unknown"}");
                    break;

                case "tool_result":
                    var tr = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseToolPayloadDto);
                    writeLine($"[tool {(tr?.IsError == true ? "err" : "ok")}] {tr?.ToolName ?? "unknown"}");
                    break;

                case "proposal_created":
                    var prop = TryParse(evt.Data, ControlPlaneJsonContext.Default.IdeationProposalDto);
                    if (prop != null)
                    {
                        var idText = prop.ProposalId.HasValue ? $" #{prop.ProposalId.Value}" : string.Empty;
                        writeLine($"[proposal{idText}] {prop.Title}");
                    }
                    break;

                case "question":
                    var qPayload = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseQuestionPayloadDto);
                    if (qPayload?.Questions is { Count: > 0 })
                    {
                        if (interactiveQuestions)
                        {
                            await PromptAndSubmitAnswersAsync(
                                client,
                                sessionId,
                                qPayload.QuestionGroupId,
                                qPayload.Questions,
                                writeLine,
                                writeError,
                                cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            writeLine($"[question group={qPayload.QuestionGroupId}]");
                            foreach (var q in qPayload.Questions)
                            {
                                writeLine($"  Q{q.Index + 1}: {q.Prompt}");
                            }
                            return ControlPlaneExitCodes.Success;
                        }
                    }
                    break;

                case "completed":
                    return ControlPlaneExitCodes.Success;

                case "error":
                    var err = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseErrorPayloadDto);
                    writeError($"[ncf] Error: {err?.Error ?? evt.Data}");
                    return ControlPlaneExitCodes.RuntimeError;
            }
        }

        return ControlPlaneExitCodes.Success;
    }

    private async Task PromptAndSubmitAnswersAsync(
        ControlPlaneApiClient client,
        int sessionId,
        Guid questionGroupId,
        IReadOnlyList<IdeationQuestionItemDto> questions,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var answers = new Dictionary<int, string>();
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            writeLine($"Q{i + 1}: {q.Prompt}");
            if (!string.IsNullOrWhiteSpace(q.Rationale))
            {
                writeLine($"  ({q.Rationale})");
            }
            if (q.Options.Count > 0)
            {
                writeLine($"  Options: {string.Join(" | ", q.Options)}");
            }
            var answer = _readLine() ?? string.Empty;
            answers[q.Index] = answer.Trim();
        }

        var submitRes = await client.AnswerIdeationQuestionAsync(
            sessionId,
            questionGroupId,
            new AnswerQuestionRequestDto(answers, null),
            cancellationToken).ConfigureAwait(false);

        if (!submitRes.IsSuccess)
        {
            writeError($"[ncf] Failed submitting answers: {submitRes.ErrorMessage}");
        }
    }

    private static T? TryParse<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            // Justification: Malformed SSE payload falls back to raw string logging by caller.
            return default;
        }
    }
}
