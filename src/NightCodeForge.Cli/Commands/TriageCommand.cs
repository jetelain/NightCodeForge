using System.Text.Json;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum TriageSubcommand
{
    Run,
    Cancel
}

public sealed class TriageCommandOptions
{
    public TriageSubcommand Subcommand { get; set; } = TriageSubcommand.Run;
    public string? WorkspaceSelector { get; set; }
    public string? FilePath { get; set; }
    public bool ReadFromStdin { get; set; }
    public string? Title { get; set; }
    public string? BaseBranch { get; set; }
    public bool Wait { get; set; }
    public bool Stream { get; set; }
    public bool CancelOnInterrupt { get; set; }
    public int? RunId { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf triage</c> and <c>ncf triage cancel &lt;runId&gt;</c> strictly over HTTP
/// with buffered SSE replay, passive Ctrl+C detach by default, and opt-in <c>--cancel-on-interrupt</c>.
/// </summary>
public sealed class TriageCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public TriageCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal TriageCommand(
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

    public static TriageCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        var options = new TriageCommandOptions();
        var startIndex = 0;

        if (args.Length > 0 && args[0].Trim().Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            options.Subcommand = TriageSubcommand.Cancel;
            startIndex = 1;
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--file", out var fileVal, out error) ||
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "-f", out fileVal, out error))
            {
                if (error != null) return null;
                options.FilePath = fileVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--title", out var titleVal, out error, allowLeadingDashValue: true))
            {
                if (error != null) return null;
                options.Title = titleVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--base-branch", out var branchVal, out error))
            {
                if (error != null) return null;
                options.BaseBranch = branchVal;
                continue;
            }

            var arg = args[i].Trim();
            if (arg.Equals("--stdin", StringComparison.OrdinalIgnoreCase))
            {
                options.ReadFromStdin = true;
                continue;
            }

            if (arg.Equals("--wait", StringComparison.OrdinalIgnoreCase))
            {
                options.Wait = true;
                continue;
            }

            if (arg.Equals("--stream", StringComparison.OrdinalIgnoreCase))
            {
                options.Stream = true;
                continue;
            }

            if (arg.Equals("--cancel-on-interrupt", StringComparison.OrdinalIgnoreCase))
            {
                options.CancelOnInterrupt = true;
                continue;
            }

            if (options.Subcommand == TriageSubcommand.Cancel && !options.RunId.HasValue && int.TryParse(arg, out var runId) && runId > 0)
            {
                options.RunId = runId;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf triage'.";
            return null;
        }

        if (options.Subcommand == TriageSubcommand.Cancel)
        {
            if (!options.RunId.HasValue)
            {
                error = "Missing <runId> for 'ncf triage cancel <runId>'.";
                return null;
            }
            return options;
        }

        var sources = (!string.IsNullOrWhiteSpace(options.FilePath) ? 1 : 0) + (options.ReadFromStdin ? 1 : 0);
        if (sources != 1)
        {
            error = "Specify exactly one report source for 'ncf triage': -f|--file <report.md> or --stdin.";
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
        TriageCommandOptions options,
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

        if (options.Subcommand == TriageSubcommand.Cancel)
        {
            return await ExecuteCancelAsync(client, options.RunId!.Value, options.Connection.Json, writeLine, writeError, cancellationToken)
                .ConfigureAwait(false);
        }

        string? reportMarkdown;
        if (!string.IsNullOrWhiteSpace(options.FilePath))
        {
            if (!File.Exists(options.FilePath))
            {
                writeError($"[ncf] Error: Report file '{options.FilePath}' was not found.");
                return ControlPlaneExitCodes.UsageError;
            }
            reportMarkdown = await File.ReadAllTextAsync(options.FilePath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            reportMarkdown = _readStdin();
        }

        if (string.IsNullOrWhiteSpace(reportMarkdown))
        {
            writeError("[ncf] Error: Triage report markdown cannot be blank.");
            return ControlPlaneExitCodes.UsageError;
        }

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

        var startResult = await client.StartTriageAsync(
            ws.WorkspaceId.Value,
            new StartTriageRequestDto(
                ReportMarkdown: reportMarkdown,
                Title: options.Title,
                BaseBranch: options.BaseBranch,
                Origin: null,
                ExternalSource: null,
                ExternalReferenceId: null),
            cancellationToken).ConfigureAwait(false);

        if (!startResult.IsSuccess || startResult.Value is null)
        {
            writeError($"[ncf] Error: {startResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        var started = startResult.Value;
        if (!options.Stream && !options.Wait)
        {
            if (options.Connection.Json)
            {
                writeLine(JsonSerializer.Serialize(started, ControlPlaneJsonContext.Default.StartTriageResponseDto));
            }
            else
            {
                writeLine($"Started triage run #{started.RunId} ({started.Title})");
                writeLine($"Status URL: {started.StatusUrl}");
            }
            return ControlPlaneExitCodes.Success;
        }

        return await FollowRunAsync(client, started.RunId, options, writeLine, writeError, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<int> ExecuteCancelAsync(
        ControlPlaneApiClient client,
        int runId,
        bool json,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var result = await client.CancelTriageRunAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        if (json)
        {
            writeLine(JsonSerializer.Serialize(result.Value, ControlPlaneJsonContext.Default.TriageRunStatusDto));
        }
        else
        {
            writeLine($"Triage run #{result.Value.RunId}: {result.Value.Status}");
        }
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> FollowRunAsync(
        ControlPlaneApiClient client,
        int runId,
        TriageCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        using var streamResult = await client.StreamTriageRunAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!streamResult.IsSuccess)
        {
            writeError($"[ncf] Error: {streamResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        var exitCode = ControlPlaneExitCodes.Success;
        var sawTerminal = false;

        try
        {
            await foreach (var evt in ControlPlaneSseReader.ReadEventsAsync(streamResult.Stream, cancellationToken).ConfigureAwait(false))
            {
                switch (evt.EventType)
                {
                    case "started":
                        if (!options.Connection.Json && options.Stream)
                        {
                            writeLine($"[triage #{runId}] started");
                        }
                        break;

                    case "delta":
                        if (!options.Connection.Json && options.Stream)
                        {
                            var delta = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseDeltaPayloadDto);
                            if (!string.IsNullOrEmpty(delta?.Text))
                            {
                                writeLine(delta.Text);
                            }
                        }
                        break;

                    case "tool_start":
                        if (!options.Connection.Json && options.Stream)
                        {
                            var tool = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseToolPayloadDto);
                            writeLine($"[tool] {tool?.ToolName ?? "unknown"}");
                        }
                        break;

                    case "tool_result":
                        if (!options.Connection.Json && options.Stream)
                        {
                            var tool = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseToolPayloadDto);
                            var dur = tool?.DurationMs is > 0 ? $" ({tool.DurationMs}ms)" : string.Empty;
                            writeLine($"[tool ok] {tool?.ToolName ?? "unknown"}{dur}");
                        }
                        break;

                    case "completed":
                        sawTerminal = true;
                        if (options.Connection.Json)
                        {
                            var statusRes = await client.GetTriageRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
                            if (statusRes.IsSuccess && statusRes.Value != null)
                            {
                                writeLine(JsonSerializer.Serialize(statusRes.Value, ControlPlaneJsonContext.Default.TriageRunStatusDto));
                            }
                            else
                            {
                                writeLine(evt.Data);
                            }
                        }
                        else
                        {
                            var completed = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseCompletedPayloadDto);
                            var created = completed?.CreatedTaskIds ?? [];
                            var modified = completed?.ModifiedTaskIds ?? [];
                            var removed = completed?.RemovedTaskIds ?? [];
                            writeLine($"Triage run #{runId} completed: created=[{string.Join(',', created)}] modified=[{string.Join(',', modified)}] removed=[{string.Join(',', removed)}]");
                        }
                        return ControlPlaneExitCodes.Success;

                    case "error":
                        sawTerminal = true;
                        exitCode = ControlPlaneExitCodes.RuntimeError;
                        var err = TryParse(evt.Data, ControlPlaneJsonContext.Default.SseErrorPayloadDto);
                        if (options.Connection.Json)
                        {
                            writeLine(evt.Data);
                        }
                        else
                        {
                            writeError($"[ncf] Triage run #{runId} {err?.Status ?? "failed"}: {err?.Error ?? evt.Data}");
                        }
                        return exitCode;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (options.CancelOnInterrupt)
            {
                var cancelRes = await client.CancelTriageRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
                if (!cancelRes.IsSuccess)
                {
                    writeError($"[ncf] Failed to cancel triage run #{runId}: {cancelRes.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }
                writeLine($"Cancelled triage run #{runId}.");
            }
            else
            {
                writeLine($"Detached from triage run #{runId} (still running in background; use 'ncf triage cancel {runId}' to stop).");
            }
            return ControlPlaneExitCodes.Success;
        }

        if (!sawTerminal)
        {
            writeError($"[ncf] Error: Triage stream for run #{runId} ended before a terminal event.");
            return ControlPlaneExitCodes.RuntimeError;
        }

        return exitCode;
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
