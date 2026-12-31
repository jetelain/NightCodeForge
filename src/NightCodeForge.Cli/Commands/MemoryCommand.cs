using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum MemorySubcommand
{
    List,
    Show,
    Set,
    Delete
}

public sealed class MemoryCommandOptions
{
    public MemorySubcommand Subcommand { get; set; }
    public string? Scope { get; set; }
    public string? PathOrFileName { get; set; }
    public string? WorkspaceSelector { get; set; }
    public string? Body { get; set; }
    public string? FilePath { get; set; }
    public bool ReadFromStdin { get; set; }
    public bool Confirm { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf memory list|show|set|delete</c> strictly over HTTP with explicit Tier 1 (<c>shared</c>)
/// vs Tier 2 (<c>local</c>) scope disambiguation.
/// </summary>
public sealed class MemoryCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public MemoryCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal MemoryCommand(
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

    internal MemoryCommand(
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

    public static MemoryCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing memory subcommand (expected: list, show, set, delete).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "list" or "ls" => MemorySubcommand.List,
            "show" or "get" => MemorySubcommand.Show,
            "set" or "put" => MemorySubcommand.Set,
            "delete" or "rm" => MemorySubcommand.Delete,
            _ => (MemorySubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown memory subcommand '{args[0]}'. Expected: list, show, set, delete.";
            return null;
        }

        var options = new MemoryCommandOptions { Subcommand = subcommand };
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--scope", out var scopeVal, out error))
            {
                if (error != null) return null;
                var normalized = scopeVal!.Trim().ToLowerInvariant();
                if (normalized is not ("local" or "shared"))
                {
                    error = $"Invalid '--scope' value '{scopeVal}'. Expected 'local' or 'shared'.";
                    return null;
                }
                options.Scope = normalized;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--body", out var bodyVal, out error, allowLeadingDashValue: true))
            {
                if (error != null) return null;
                options.Body = bodyVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "-f", out var fileVal, out error) ||
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--file", out fileVal, out error))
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

            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf memory {subRaw}'.";
                return null;
            }

            if (subcommand != MemorySubcommand.List && string.IsNullOrWhiteSpace(options.PathOrFileName))
            {
                options.PathOrFileName = arg;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf memory {subRaw}'.";
            return null;
        }

        if (subcommand is MemorySubcommand.Show or MemorySubcommand.Set or MemorySubcommand.Delete &&
            string.IsNullOrWhiteSpace(options.PathOrFileName))
        {
            error = $"Missing file name/path for 'ncf memory {subRaw}'.";
            return null;
        }

        if (subcommand == MemorySubcommand.Set)
        {
            if (string.Equals(options.Scope, "shared", StringComparison.OrdinalIgnoreCase))
            {
                error = "Tier 1 'shared' repository memory is read-only. 'ncf memory set' only modifies Tier 2 'local' memory.";
                return null;
            }

            var sources = (options.Body is not null ? 1 : 0) +
                          (!string.IsNullOrWhiteSpace(options.FilePath) ? 1 : 0) +
                          (options.ReadFromStdin ? 1 : 0);
            if (sources != 1)
            {
                error = "Specify exactly one content source for 'ncf memory set': --body \"...\", -f|--file <path>, or --stdin.";
                return null;
            }
            if (options.ReadFromStdin && options.Connection.ApiKeyStdin)
            {
                error = ControlPlaneConnectionOptions.ApiKeyStdinConflictMessage;
                return null;
            }
        }

        if (subcommand == MemorySubcommand.Delete)
        {
            if (string.Equals(options.Scope, "shared", StringComparison.OrdinalIgnoreCase))
            {
                error = "Tier 1 'shared' repository memory is read-only. 'ncf memory delete' only removes Tier 2 'local' memory.";
                return null;
            }

            if (!options.Confirm)
            {
                error = "Refusing to delete local memory file without '--confirm'.";
                return null;
            }
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        MemoryCommandOptions options,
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

        var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
            client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
        if (!resolved.Success || !resolved.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {resolved.ErrorMessage}");
            return resolved.ExitCode;
        }

        var wsId = resolved.WorkspaceId.Value;

        switch (options.Subcommand)
        {
            case MemorySubcommand.List:
            {
                var res = await client.ListMemoryAsync(wsId, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    writeError($"[ncf] Error: {res.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(res.Value)
                    : ControlPlaneOutputFormatter.FormatMemoryList(res.Value));
                return ControlPlaneExitCodes.Success;
            }
            case MemorySubcommand.Show:
            {
                var isShared = string.Equals(options.Scope, "shared", StringComparison.OrdinalIgnoreCase);
                var res = isShared
                    ? await client.ReadSharedMemoryAsync(wsId, options.PathOrFileName!, cancellationToken).ConfigureAwait(false)
                    : await client.ReadLocalMemoryAsync(wsId, options.PathOrFileName!, cancellationToken).ConfigureAwait(false);

                if (!res.IsSuccess || res.Value is null)
                {
                    writeError($"[ncf] Error: {res.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(res.Value)
                    : ControlPlaneOutputFormatter.FormatMemoryFile(res.Value));
                return ControlPlaneExitCodes.Success;
            }
            case MemorySubcommand.Set:
            {
                string content;
                if (options.Body is not null)
                {
                    content = options.Body;
                }
                else if (!string.IsNullOrWhiteSpace(options.FilePath))
                {
                    var fullPath = Path.GetFullPath(options.FilePath);
                    if (!File.Exists(fullPath))
                    {
                        writeError($"[ncf] Error: Input file '{fullPath}' was not found.");
                        return ControlPlaneExitCodes.UsageError;
                    }
                    content = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    content = _readStdin() ?? string.Empty;
                }

                var res = await client.SetLocalMemoryAsync(wsId, options.PathOrFileName!, content, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    writeError($"[ncf] Error: {res.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(res.Value)
                    : $"Workspace #{wsId} local memory '{res.Value.FileName}' {res.Value.ChangeKind.ToLowerInvariant()} ({res.Value.SizeBytes} B).");
                return ControlPlaneExitCodes.Success;
            }
            case MemorySubcommand.Delete:
            {
                var res = await client.DeleteLocalMemoryAsync(wsId, options.PathOrFileName!, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    writeError($"[ncf] Error: {res.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(res.Value)
                    : $"Workspace #{wsId} local memory '{res.Value.FileName}' deleted.");
                return ControlPlaneExitCodes.Success;
            }
            default:
                return ControlPlaneExitCodes.UsageError;
        }
    }
}
