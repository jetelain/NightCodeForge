using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum EnvSubcommand
{
    PurgeLocks,
    RecreateContainer,
    ResetAffinity,
    PruneImages
}

public sealed class EnvCommandOptions
{
    public EnvSubcommand Subcommand { get; set; }
    public string? WorkspaceSelector { get; set; }
    public int? TaskId { get; set; }
    public bool ReadOnly { get; set; }
    public bool DryRun { get; set; }
    public string? SessionId { get; set; }
    public string? StageId { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf env purge-locks|recreate-container|reset-affinity|prune-images</c> strictly over HTTP.
/// </summary>
public sealed class EnvCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public EnvCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal EnvCommand(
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

    public static EnvCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing env subcommand (expected: purge-locks, recreate-container, reset-affinity, or prune-images).";
            return null;
        }

        var subRaw = args[0].Trim();
        EnvSubcommand subcommand;
        switch (subRaw.ToLowerInvariant())
        {
            case "purge-locks":
                subcommand = EnvSubcommand.PurgeLocks;
                break;
            case "recreate-container":
                subcommand = EnvSubcommand.RecreateContainer;
                break;
            case "reset-affinity":
                subcommand = EnvSubcommand.ResetAffinity;
                break;
            case "prune-images":
                subcommand = EnvSubcommand.PruneImages;
                break;
            default:
                error = $"Unknown env subcommand '{subRaw}'. Expected: purge-locks, recreate-container, reset-affinity, or prune-images.";
                return null;
        }

        var options = new EnvCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            var arg = args[i].Trim();
            if (subcommand is EnvSubcommand.PurgeLocks or EnvSubcommand.RecreateContainer)
            {
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--workspace", out var wsVal, out error))
                {
                    if (error != null) return null;
                    options.WorkspaceSelector = wsVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--task", out var taskVal, out error))
                {
                    if (error != null) return null;
                    if (!int.TryParse(taskVal, out var parsedTask) || parsedTask <= 0)
                    {
                        error = $"Invalid --task value '{taskVal}'. Expected a positive integer.";
                        return null;
                    }
                    options.TaskId = parsedTask;
                    continue;
                }
                if (subcommand == EnvSubcommand.RecreateContainer && arg.Equals("--readonly", StringComparison.OrdinalIgnoreCase))
                {
                    options.ReadOnly = true;
                    continue;
                }
            }
            else if (subcommand == EnvSubcommand.ResetAffinity)
            {
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--session-id", out var sessionVal, out error))
                {
                    if (error != null) return null;
                    options.SessionId = sessionVal;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--task", out var taskVal, out error))
                {
                    if (error != null) return null;
                    if (!int.TryParse(taskVal, out var parsedTask) || parsedTask <= 0)
                    {
                        error = $"Invalid --task value '{taskVal}'. Expected a positive integer.";
                        return null;
                    }
                    options.TaskId = parsedTask;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--stage", out var stageVal, out error))
                {
                    if (error != null) return null;
                    options.StageId = stageVal;
                    continue;
                }
            }
            else if (subcommand == EnvSubcommand.PruneImages)
            {
                if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                {
                    options.DryRun = true;
                    continue;
                }
            }

            error = $"Unrecognized argument '{arg}' for 'ncf env {subRaw}'.";
            return null;
        }

        if (subcommand == EnvSubcommand.ResetAffinity)
        {
            var hasSession = !string.IsNullOrWhiteSpace(options.SessionId);
            var hasTaskAndStage = options.TaskId.HasValue && !string.IsNullOrWhiteSpace(options.StageId);
            if (hasSession && (options.TaskId.HasValue || !string.IsNullOrWhiteSpace(options.StageId)))
            {
                error = "Cannot combine '--session-id' with '--task'/'--stage'.";
                return null;
            }
            if (!hasSession && !hasTaskAndStage)
            {
                error = "Specify either '--session-id <id>' or both '--task <id>' and '--stage <stageId>'.";
                return null;
            }
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        EnvCommandOptions options,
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

        if (options.Subcommand == EnvSubcommand.PruneImages)
        {
            var pruneResult = await client.PruneStackImagesAsync(
                new PruneStackImagesRequestDto(DryRun: options.DryRun),
                cancellationToken).ConfigureAwait(false);
            if (!pruneResult.IsSuccess || pruneResult.Value is null)
            {
                writeError($"[ncf] Error: {pruneResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(pruneResult.Value)
                : ControlPlaneOutputFormatter.FormatPruneStackImages(pruneResult.Value));
            return ControlPlaneExitCodes.Success;
        }

        if (options.Subcommand == EnvSubcommand.ResetAffinity)
        {
            var affinityResult = await client.ResetRouterAffinityAsync(
                new ResetRouterAffinityRequestDto(options.SessionId, options.TaskId, options.StageId),
                cancellationToken).ConfigureAwait(false);
            if (!affinityResult.IsSuccess || affinityResult.Value is null)
            {
                writeError($"[ncf] Error: {affinityResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(affinityResult.Value)
                : ControlPlaneOutputFormatter.FormatResetRouterAffinity(affinityResult.Value));
            return ControlPlaneExitCodes.Success;
        }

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
        else if (!options.TaskId.HasValue)
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                client,
                workspaceSelector: null,
                _currentDirectory,
                cancellationToken,
                allowMissing: options.Subcommand == EnvSubcommand.RecreateContainer).ConfigureAwait(false);
            if (!resolved.Success)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }
            workspaceId = resolved.WorkspaceId;
        }

        if (options.Subcommand == EnvSubcommand.PurgeLocks)
        {
            var result = await client.PurgeGitLocksAsync(
                new PurgeGitLocksRequestDto(workspaceId, options.TaskId),
                cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null)
            {
                writeError($"[ncf] Error: {result.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(result.Value)
                : ControlPlaneOutputFormatter.FormatPurgeGitLocks(result.Value));
            return ControlPlaneExitCodes.Success;
        }

        var recreateResult = await client.RecreateContainerAsync(
            new RecreateContainerRequestDto(workspaceId, options.TaskId, options.ReadOnly),
            cancellationToken).ConfigureAwait(false);
        if (!recreateResult.IsSuccess || recreateResult.Value is null)
        {
            writeError($"[ncf] Error: {recreateResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(recreateResult.Value)
            : ControlPlaneOutputFormatter.FormatRecreateContainer(recreateResult.Value));
        return ControlPlaneExitCodes.Success;
    }
}
