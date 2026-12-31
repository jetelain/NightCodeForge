using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum LlmSubcommand
{
    Status,
    Models,
    Preload
}

public sealed class LlmCommandOptions
{
    public LlmSubcommand Subcommand { get; set; }
    public string? Search { get; set; }
    public string? ModelId { get; set; }
    public int? ContextTokens { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf llm status|models|preload</c> strictly over HTTP.
/// </summary>
public sealed class LlmCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public LlmCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal LlmCommand(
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

    public static LlmCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing llm subcommand (expected: status, models, or preload).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "status" => LlmSubcommand.Status,
            "models" => LlmSubcommand.Models,
            "preload" => LlmSubcommand.Preload,
            _ => (LlmSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown llm subcommand '{args[0]}'. Expected: status, models, or preload.";
            return null;
        }

        var options = new LlmCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            if (subcommand == LlmSubcommand.Models &&
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--search", out var searchVal, out error))
            {
                if (error != null) return null;
                options.Search = searchVal;
                continue;
            }

            if (subcommand == LlmSubcommand.Preload &&
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--context-tokens", out var ctxVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(ctxVal, out var parsedCtx) || parsedCtx <= 0)
                {
                    error = $"Invalid '--context-tokens' value '{ctxVal}'. Expected a positive integer.";
                    return null;
                }
                options.ContextTokens = parsedCtx;
                continue;
            }

            var arg = args[i].Trim();
            if (subcommand == LlmSubcommand.Preload && !arg.StartsWith('-') && string.IsNullOrWhiteSpace(options.ModelId))
            {
                options.ModelId = arg;
                continue;
            }

            error = $"Unrecognized argument '{arg}' for 'ncf llm {subRaw}'.";
            return null;
        }

        if (subcommand == LlmSubcommand.Preload && string.IsNullOrWhiteSpace(options.ModelId))
        {
            error = "Missing <model> argument for 'ncf llm preload <model>'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        LlmCommandOptions options,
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
            case LlmSubcommand.Status:
                var statusRes = await client.GetLlmStatusAsync(cancellationToken).ConfigureAwait(false);
                if (!statusRes.IsSuccess || statusRes.Value is null) { writeError($"[ncf] Error: {statusRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(statusRes.Value) : OverwatchOutputFormatter.FormatLlmStatus(statusRes.Value));
                return ControlPlaneExitCodes.Success;

            case LlmSubcommand.Models:
                var modelsRes = await client.GetLlmModelsAsync(options.Search, cancellationToken).ConfigureAwait(false);
                if (!modelsRes.IsSuccess || modelsRes.Value is null) { writeError($"[ncf] Error: {modelsRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(modelsRes.Value) : OverwatchOutputFormatter.FormatLlmModels(modelsRes.Value));
                return ControlPlaneExitCodes.Success;

            case LlmSubcommand.Preload:
                var preloadRes = await client.PreloadLlmModelAsync(new LlmPreloadRequestDto(options.ModelId!, options.ContextTokens), cancellationToken).ConfigureAwait(false);
                if (!preloadRes.IsSuccess || preloadRes.Value is null) { writeError($"[ncf] Error: {preloadRes.ErrorMessage}"); return ControlPlaneExitCodes.RuntimeError; }
                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(preloadRes.Value)
                    : $"Preload {preloadRes.Value.ModelId}: success={preloadRes.Value.Success} durationMs={preloadRes.Value.DurationMs?.ToString() ?? "-"} {preloadRes.Value.Reason ?? string.Empty}".Trim());
                if (!preloadRes.Value.Success)
                {
                    if (!options.Connection.Json)
                    {
                        writeError($"[ncf] Error: Preload failed for '{preloadRes.Value.ModelId}': {preloadRes.Value.Reason ?? "unknown error"}");
                    }
                    return ControlPlaneExitCodes.RuntimeError;
                }
                return ControlPlaneExitCodes.Success;

            default:
                writeError($"[ncf] Error: Unsupported llm subcommand '{options.Subcommand}'.");
                return ControlPlaneExitCodes.UsageError;
        }
    }
}
