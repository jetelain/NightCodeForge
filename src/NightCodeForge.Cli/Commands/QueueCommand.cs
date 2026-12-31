using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum QueueSubcommand
{
    List,
    PromoteUrgent,
    Reorder
}

public sealed class QueueCommandOptions
{
    public QueueSubcommand Subcommand { get; set; }
    public int? TaskId { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf queue list|promote-urgent|reorder</c> strictly over HTTP.
/// </summary>
public sealed class QueueCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public QueueCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal QueueCommand(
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

    public static QueueCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing queue subcommand (expected: list, promote-urgent, or reorder).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "list" or "ls" => QueueSubcommand.List,
            "promote-urgent" => QueueSubcommand.PromoteUrgent,
            "reorder" => QueueSubcommand.Reorder,
            _ => (QueueSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown queue subcommand '{args[0]}'. Expected: list, promote-urgent, or reorder.";
            return null;
        }

        var options = new QueueCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            var arg = args[i].Trim();
            if (subcommand == QueueSubcommand.PromoteUrgent && !options.TaskId.HasValue && int.TryParse(arg, out var parsedId) && parsedId > 0)
            {
                options.TaskId = parsedId;
                continue;
            }

            error = $"Unrecognized argument '{arg}' for 'ncf queue {subRaw}'.";
            return null;
        }

        if (subcommand == QueueSubcommand.PromoteUrgent && !options.TaskId.HasValue)
        {
            error = "Missing positive integer <taskId> for 'ncf queue promote-urgent <taskId>'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        QueueCommandOptions options,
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

        switch (options.Subcommand)
        {
            case QueueSubcommand.List:
                var listRes = await client.GetQueueAsync(cancellationToken).ConfigureAwait(false);
                if (!listRes.IsSuccess || listRes.Value is null) { writeError($"[ncf] Error: {listRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(listRes.Value) : OverwatchOutputFormatter.FormatQueueSnapshot(listRes.Value));
                return ControlPlaneExitCodes.Success;

            case QueueSubcommand.PromoteUrgent:
                var promoteRes = await client.PromoteQueueUrgentAsync(options.TaskId!.Value, cancellationToken).ConfigureAwait(false);
                if (!promoteRes.IsSuccess || promoteRes.Value is null) { writeError($"[ncf] Error: {promoteRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(promoteRes.Value) : promoteRes.Value.Message);
                return ControlPlaneExitCodes.Success;

            case QueueSubcommand.Reorder:
                var reorderRes = await client.ReorderQueueAsync(cancellationToken).ConfigureAwait(false);
                if (!reorderRes.IsSuccess || reorderRes.Value is null) { writeError($"[ncf] Error: {reorderRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(reorderRes.Value) : reorderRes.Value.Message);
                return ControlPlaneExitCodes.Success;

            default:
                writeError($"[ncf] Error: Unsupported queue subcommand '{options.Subcommand}'.");
                return ControlPlaneExitCodes.UsageError;
        }
    }
}
