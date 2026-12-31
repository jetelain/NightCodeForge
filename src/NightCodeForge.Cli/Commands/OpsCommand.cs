using System.Globalization;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum OpsSubcommand
{
    Pause,
    Resume,
    Concurrency
}

public sealed class OpsCommandOptions
{
    public OpsSubcommand Subcommand { get; set; }
    public string? Reason { get; set; }
    public int? WorkerCount { get; set; }
    public bool WhenIdle { get; set; }
    public bool CancelPending { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf ops pause|resume|concurrency</c> strictly over HTTP.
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
            error = "Missing ops subcommand (expected: pause, resume, or concurrency).";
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
            case "concurrency":
                subcommand = OpsSubcommand.Concurrency;
                break;
            default:
                error = $"Unknown ops subcommand '{subRaw}'. Expected: pause, resume, or concurrency.";
                return null;
        }

        var options = new OpsCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i].Trim();

            // Recognize signed integers (e.g. -1) as positional worker count so they produce an explicit validation error (exit 2).
            if (subcommand == OpsSubcommand.Concurrency &&
                int.TryParse(arg, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedWorkerCount))
            {
                if (options.WorkerCount.HasValue)
                {
                    error = $"Unexpected extra worker count argument '{arg}'.";
                    return null;
                }

                options.WorkerCount = parsedWorkerCount;
                continue;
            }

            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            if (subcommand == OpsSubcommand.Pause &&
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--reason", out var reasonVal, out error))
            {
                if (error != null) return null;
                options.Reason = reasonVal;
                continue;
            }

            if (subcommand == OpsSubcommand.Concurrency)
            {
                if (arg.Equals("--when-idle", StringComparison.OrdinalIgnoreCase))
                {
                    options.WhenIdle = true;
                    continue;
                }

                if (arg.Equals("--cancel-pending", StringComparison.OrdinalIgnoreCase))
                {
                    options.CancelPending = true;
                    continue;
                }

                if (!arg.StartsWith('-'))
                {
                    error = $"Invalid worker count '{arg}'. Expected an integer between {LlmProviderOptions.MinConcurrentInferenceTasks} and {LlmProviderOptions.MaxConcurrentInferenceTasksLimit}.";
                    return null;
                }
            }

            error = $"Unrecognized argument '{arg}' for 'ncf ops {subRaw}'.";
            return null;
        }

        if (subcommand == OpsSubcommand.Concurrency)
        {
            if (options.CancelPending && options.WorkerCount.HasValue)
            {
                error = "Cannot combine '--cancel-pending' with a target worker count.";
                return null;
            }

            if (options.CancelPending && options.WhenIdle)
            {
                error = "Cannot combine '--cancel-pending' with '--when-idle'.";
                return null;
            }

            if (options.WhenIdle && !options.WorkerCount.HasValue)
            {
                error = "Option '--when-idle' requires a target worker count <N>.";
                return null;
            }

            if (options.WorkerCount.HasValue &&
                (options.WorkerCount.Value < LlmProviderOptions.MinConcurrentInferenceTasks ||
                 options.WorkerCount.Value > LlmProviderOptions.MaxConcurrentInferenceTasksLimit))
            {
                error = $"Invalid worker count '{options.WorkerCount.Value}'. Expected an integer between {LlmProviderOptions.MinConcurrentInferenceTasks} and {LlmProviderOptions.MaxConcurrentInferenceTasksLimit}.";
                return null;
            }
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

        if (options.Subcommand == OpsSubcommand.Concurrency)
        {
            return await ExecuteConcurrencyAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false);
        }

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

    private static async Task<int> ExecuteConcurrencyAsync(
        ControlPlaneApiClient client,
        OpsCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (options.CancelPending)
        {
            var cancelResult = await client.CancelPendingConcurrencyAsync(cancellationToken).ConfigureAwait(false);
            if (!cancelResult.IsSuccess || cancelResult.Value is null)
            {
                writeError($"[ncf] Error: {cancelResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(cancelResult.Value)
                : ControlPlaneOutputFormatter.FormatCancelConcurrency(cancelResult.Value));
            return ControlPlaneExitCodes.Success;
        }

        if (options.WorkerCount.HasValue)
        {
            var setResult = await client.SetConcurrencyAsync(
                new SetConcurrencyRequestDto(options.WorkerCount.Value, options.WhenIdle),
                cancellationToken).ConfigureAwait(false);
            if (!setResult.IsSuccess || setResult.Value is null)
            {
                writeError($"[ncf] Error: {setResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(setResult.Value)
                : ControlPlaneOutputFormatter.FormatSetConcurrency(setResult.Value));
            return ControlPlaneExitCodes.Success;
        }

        var snapshotResult = await client.GetConcurrencyAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshotResult.IsSuccess || snapshotResult.Value is null)
        {
            writeError($"[ncf] Error: {snapshotResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(snapshotResult.Value)
            : ControlPlaneOutputFormatter.FormatConcurrencySnapshot(snapshotResult.Value));
        return ControlPlaneExitCodes.Success;
    }
}
