using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum WorkspaceSubcommand
{
    List,
    Show
}

public sealed class WorkspaceCommandOptions
{
    public WorkspaceSubcommand Subcommand { get; set; }
    public string? Selector { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf workspace list|show [&lt;id|name&gt;] [--json]</c> strictly over HTTP.
/// </summary>
public sealed class WorkspaceCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public WorkspaceCommand()
        : this(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal WorkspaceCommand(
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

    public static WorkspaceCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing workspace subcommand (expected: list or show).";
            return null;
        }

        var subRaw = args[0].Trim();
        WorkspaceSubcommand subcommand;
        if (subRaw.Equals("list", StringComparison.OrdinalIgnoreCase) ||
            subRaw.Equals("ls", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = WorkspaceSubcommand.List;
        }
        else if (subRaw.Equals("show", StringComparison.OrdinalIgnoreCase))
        {
            subcommand = WorkspaceSubcommand.Show;
        }
        else
        {
            error = $"Unknown workspace subcommand '{subRaw}'. Expected: list or show.";
            return null;
        }

        var options = new WorkspaceCommandOptions { Subcommand = subcommand };
        for (var i = 1; i < args.Length; i++)
        {
            if (options.Connection.TryParseSharedOption(args, ref i, out error))
            {
                if (error != null) return null;
                continue;
            }

            var arg = args[i].Trim();
            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf workspace {subRaw}'.";
                return null;
            }

            if (subcommand == WorkspaceSubcommand.Show && string.IsNullOrWhiteSpace(options.Selector))
            {
                options.Selector = arg;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf workspace {subRaw}'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        WorkspaceCommandOptions options,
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

        if (options.Subcommand == WorkspaceSubcommand.List)
        {
            var listResult = await client.GetWorkspacesAsync(cancellationToken).ConfigureAwait(false);
            if (!listResult.IsSuccess || listResult.Value is null)
            {
                writeError($"[ncf] Error: {listResult.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(listResult.Value)
                : ControlPlaneOutputFormatter.FormatWorkspaces(listResult.Value));
            return ControlPlaneExitCodes.Success;
        }

        var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
            client,
            options.Selector,
            _currentDirectory,
            cancellationToken,
            allowMissing: false).ConfigureAwait(false);

        if (!resolved.Success || !resolved.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {resolved.ErrorMessage}");
            return resolved.ExitCode;
        }

        var detailResult = await client.GetWorkspaceByIdAsync(resolved.WorkspaceId.Value, cancellationToken).ConfigureAwait(false);
        if (!detailResult.IsSuccess || detailResult.Value is null)
        {
            writeError($"[ncf] Error: {detailResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(detailResult.Value)
            : ControlPlaneOutputFormatter.FormatWorkspaceDetail(detailResult.Value));
        return ControlPlaneExitCodes.Success;
    }
}
