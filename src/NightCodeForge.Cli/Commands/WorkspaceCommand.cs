using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum WorkspaceSubcommand
{
    List,
    Show,
    Probe,
    Add,
    Update,
    Remove,
    Verify,
    GitHubTest
}

public sealed class WorkspaceCommandOptions
{
    public const int MinVerifyTimeoutSeconds = 10;
    public const int MaxVerifyTimeoutSeconds = 3600;
    public const string GitHubAutoToken = "auto";
    public const string DefaultIssueScopeEnum = "AssignedToMeOrUnassigned";

    public WorkspaceSubcommand Subcommand { get; set; }
    public string? Selector { get; set; }
    public string? Path { get; set; }
    public string? Name { get; set; }
    public string? Branch { get; set; }
    public string? Mode { get; set; }
    public string? Emoji { get; set; }
    public string? Color { get; set; }
    public string? ContainerImage { get; set; }
    public string? WslDistribution { get; set; }
    public int? BuildTimeoutSeconds { get; set; }
    public int? TestTimeoutSeconds { get; set; }
    public int? TimeoutSeconds { get; set; }
    public bool SkipTests { get; set; }
    public bool InitGit { get; set; }
    public bool ConfigureCrossPlatformHygiene { get; set; }
    public bool IncludePlaywrightDeps { get; set; }
    public string? GitHub { get; set; }
    public bool PullRequestDelivery { get; set; }
    public bool PullRequestDraft { get; set; }
    public bool IssueTriage { get; set; }
    public string? IssueScope { get; set; }
    public string? IssueLabel { get; set; }
    public bool TaskMirroring { get; set; }
    public bool Confirm { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf workspace list|show|probe|add|update|remove</c> strictly over HTTP.
/// </summary>
public sealed class WorkspaceCommand
{
    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public WorkspaceCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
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
        : this(
            (target, _) => clientFactory(target),
            getEnvironmentVariable,
            readStdin,
            readDefaultKey,
            currentDirectory)
    {
    }

    internal WorkspaceCommand(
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

    public static WorkspaceCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing workspace subcommand (expected: list, show, probe, add, update, remove, verify, github-test).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "list" or "ls" => WorkspaceSubcommand.List,
            "show" => WorkspaceSubcommand.Show,
            "probe" => WorkspaceSubcommand.Probe,
            "add" => WorkspaceSubcommand.Add,
            "update" => WorkspaceSubcommand.Update,
            "remove" or "rm" => WorkspaceSubcommand.Remove,
            "verify" => WorkspaceSubcommand.Verify,
            "github-test" => WorkspaceSubcommand.GitHubTest,
            _ => (WorkspaceSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown workspace subcommand '{args[0]}'. Expected: list, show, probe, add, update, remove, verify, github-test.";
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--name", out var nameVal, out error))
            {
                if (error != null) return null;
                options.Name = nameVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--branch", out var branchVal, out error))
            {
                if (error != null) return null;
                options.Branch = branchVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--mode", out var modeVal, out error))
            {
                if (error != null) return null;
                options.Mode = modeVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--emoji", out var emojiVal, out error))
            {
                if (error != null) return null;
                options.Emoji = emojiVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--color", out var colorVal, out error))
            {
                if (error != null) return null;
                options.Color = colorVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--container-image", out var imageVal, out error))
            {
                if (error != null) return null;
                options.ContainerImage = imageVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--wsl-distro", out var wslVal, out error))
            {
                if (error != null) return null;
                options.WslDistribution = wslVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--path", out var pathVal, out error))
            {
                if (error != null) return null;
                options.Path = pathVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--build-timeout", out var btVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(btVal, out var bt) || bt <= 0)
                {
                    error = $"Invalid '--build-timeout' value '{btVal}'.";
                    return null;
                }
                options.BuildTimeoutSeconds = bt;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--test-timeout", out var ttVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(ttVal, out var tt) || tt <= 0)
                {
                    error = $"Invalid '--test-timeout' value '{ttVal}'.";
                    return null;
                }
                options.TestTimeoutSeconds = tt;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--timeout", out var timeoutVal, out error))
            {
                if (error != null) return null;
                if (!int.TryParse(timeoutVal, out var timeoutSec) ||
                    timeoutSec < WorkspaceCommandOptions.MinVerifyTimeoutSeconds ||
                    timeoutSec > WorkspaceCommandOptions.MaxVerifyTimeoutSeconds)
                {
                    error = $"Invalid '--timeout' value '{timeoutVal}'. Expected integer between {WorkspaceCommandOptions.MinVerifyTimeoutSeconds} and {WorkspaceCommandOptions.MaxVerifyTimeoutSeconds}.";
                    return null;
                }
                options.TimeoutSeconds = timeoutSec;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--github", out var githubVal, out error))
            {
                if (error != null) return null;
                options.GitHub = githubVal;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--issue-scope", out var scopeVal, out error))
            {
                if (error != null) return null;
                if (!TryMapIssueScope(scopeVal, out var mappedScope))
                {
                    error = $"Invalid '--issue-scope' value '{scopeVal}'. Expected: assigned-or-unassigned, assigned-only, or all.";
                    return null;
                }
                options.IssueScope = mappedScope;
                continue;
            }

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--issue-label", out var labelVal, out error))
            {
                if (error != null) return null;
                options.IssueLabel = labelVal;
                continue;
            }

            var arg = args[i].Trim();
            if (arg.Equals("--skip-tests", StringComparison.OrdinalIgnoreCase))
            {
                options.SkipTests = true;
                continue;
            }

            if (arg.Equals("--init-git", StringComparison.OrdinalIgnoreCase))
            {
                options.InitGit = true;
                continue;
            }

            if (arg.Equals("--pr-delivery", StringComparison.OrdinalIgnoreCase))
            {
                options.PullRequestDelivery = true;
                continue;
            }

            if (arg.Equals("--pr-draft", StringComparison.OrdinalIgnoreCase))
            {
                options.PullRequestDraft = true;
                continue;
            }

            if (arg.Equals("--issue-triage", StringComparison.OrdinalIgnoreCase))
            {
                options.IssueTriage = true;
                continue;
            }

            if (arg.Equals("--task-mirroring", StringComparison.OrdinalIgnoreCase))
            {
                options.TaskMirroring = true;
                continue;
            }

            if (arg.Equals("--configure-hygiene", StringComparison.OrdinalIgnoreCase))
            {
                options.ConfigureCrossPlatformHygiene = true;
                continue;
            }

            if (arg.Equals("--playwright-deps", StringComparison.OrdinalIgnoreCase))
            {
                options.IncludePlaywrightDeps = true;
                continue;
            }

            if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase))
            {
                options.Confirm = true;
                continue;
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf workspace {subRaw}'.";
                return null;
            }

            if (subcommand is WorkspaceSubcommand.Probe or WorkspaceSubcommand.Add && string.IsNullOrWhiteSpace(options.Path))
            {
                options.Path = arg;
                continue;
            }

            if (subcommand is WorkspaceSubcommand.Show or WorkspaceSubcommand.Update or WorkspaceSubcommand.Remove or WorkspaceSubcommand.Verify or WorkspaceSubcommand.GitHubTest &&
                string.IsNullOrWhiteSpace(options.Selector))
            {
                options.Selector = arg;
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf workspace {subRaw}'.";
            return null;
        }

        if (subcommand is WorkspaceSubcommand.Probe or WorkspaceSubcommand.Add && string.IsNullOrWhiteSpace(options.Path))
        {
            error = $"Missing repository path for 'ncf workspace {subRaw} <path>'.";
            return null;
        }

        if (subcommand is WorkspaceSubcommand.Update or WorkspaceSubcommand.Remove && string.IsNullOrWhiteSpace(options.Selector))
        {
            error = $"Missing workspace <id|name> for 'ncf workspace {subRaw}'.";
            return null;
        }

        if (subcommand == WorkspaceSubcommand.Remove && !options.Confirm)
        {
            error = "Refusing to remove workspace without '--confirm'.";
            return null;
        }

        if (subcommand == WorkspaceSubcommand.Add && string.IsNullOrWhiteSpace(options.GitHub))
        {
            var hasGitHubFlags =
                options.PullRequestDelivery ||
                options.PullRequestDraft ||
                options.IssueTriage ||
                !string.IsNullOrWhiteSpace(options.IssueScope) ||
                !string.IsNullOrWhiteSpace(options.IssueLabel) ||
                options.TaskMirroring;

            if (hasGitHubFlags)
            {
                error = "GitHub flags (--pr-delivery, --pr-draft, --issue-triage, --issue-scope, --issue-label, --task-mirroring) require '--github <owner/repo|auto>'.";
                return null;
            }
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

        using var client = _clientFactory(target, options.Connection);

        switch (options.Subcommand)
        {
            case WorkspaceSubcommand.List:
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
            case WorkspaceSubcommand.Show:
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                    client, options.Selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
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
            case WorkspaceSubcommand.Probe:
            {
                var probeResult = await client.ProbeWorkspaceAsync(new WorkspaceProbeRequestDto(options.Path!), cancellationToken).ConfigureAwait(false);
                if (!probeResult.IsSuccess || probeResult.Value is null)
                {
                    writeError($"[ncf] Error: {probeResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(probeResult.Value)
                    : ControlPlaneOutputFormatter.FormatWorkspaceProbe(probeResult.Value));
                return ControlPlaneExitCodes.Success;
            }
            case WorkspaceSubcommand.Add:
            {
                CreateWorkspaceGitHubSettingsDto? gitHubDto = null;
                if (!string.IsNullOrWhiteSpace(options.GitHub))
                {
                    string owner;
                    string repo;
                    var rawGitHub = options.GitHub.Trim();
                    if (string.Equals(rawGitHub, WorkspaceCommandOptions.GitHubAutoToken, StringComparison.OrdinalIgnoreCase))
                    {
                        var probeRes = await client.ProbeWorkspaceAsync(new WorkspaceProbeRequestDto(options.Path!), cancellationToken).ConfigureAwait(false);
                        if (!probeRes.IsSuccess || probeRes.Value is null)
                        {
                            writeError($"[ncf] Error: Failed to probe repository for '--github auto': {probeRes.ErrorMessage}");
                            return ControlPlaneExitCodes.RuntimeError;
                        }

                        var originUrl = probeRes.Value.OriginRemoteUrl;
                        if (string.IsNullOrWhiteSpace(originUrl) || !TryParseGitHubRemote(originUrl, out owner, out repo))
                        {
                            writeError($"[ncf] Error: Could not parse a GitHub owner/repo from the 'origin' remote URL ('{originUrl ?? "none"}'). Pass '--github <owner/repo>' explicitly.");
                            return ControlPlaneExitCodes.UsageError;
                        }
                    }
                    else if (!TryParseExplicitOwnerRepo(rawGitHub, out owner, out repo))
                    {
                        writeError($"[ncf] Error: Invalid '--github' value '{rawGitHub}'. Expected '<owner/repo>' or 'auto'.");
                        return ControlPlaneExitCodes.UsageError;
                    }

                    gitHubDto = new CreateWorkspaceGitHubSettingsDto(
                        Enabled: true,
                        RepositoryOwner: owner,
                        RepositoryName: repo,
                        PullRequestDeliveryEnabled: options.PullRequestDelivery,
                        CreateAsDraft: options.PullRequestDraft,
                        IssueTriageEnabled: options.IssueTriage,
                        IssueTriageScope: options.IssueScope ?? WorkspaceCommandOptions.DefaultIssueScopeEnum,
                        IssueFilterLabel: string.IsNullOrWhiteSpace(options.IssueLabel) ? null : options.IssueLabel.Trim(),
                        TaskMirroringEnabled: options.TaskMirroring);
                }

                var createResult = await client.CreateWorkspaceAsync(
                    new CreateWorkspaceRequestDto(
                        Path: options.Path!,
                        Name: options.Name,
                        DefaultBaseBranch: options.Branch,
                        ExecutionMode: options.Mode,
                        Emoji: options.Emoji,
                        ColorCode: options.Color,
                        ContainerImage: options.ContainerImage,
                        WslDistribution: options.WslDistribution,
                        BuildTimeoutSeconds: options.BuildTimeoutSeconds,
                        TestTimeoutSeconds: options.TestTimeoutSeconds,
                        InitGit: options.InitGit,
                        ConfigureCrossPlatformHygiene: options.ConfigureCrossPlatformHygiene,
                        IncludePlaywrightDeps: options.IncludePlaywrightDeps ? true : null,
                        GitHub: gitHubDto),
                    cancellationToken).ConfigureAwait(false);
                if (!createResult.IsSuccess || createResult.Value is null)
                {
                    writeError($"[ncf] Error: {createResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(createResult.Value)
                    : ControlPlaneOutputFormatter.FormatWorkspaceDetail(createResult.Value));
                return ControlPlaneExitCodes.Success;
            }
            case WorkspaceSubcommand.Update:
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                    client, options.Selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
                if (!resolved.Success || !resolved.WorkspaceId.HasValue)
                {
                    writeError($"[ncf] Error: {resolved.ErrorMessage}");
                    return resolved.ExitCode;
                }

                var updateResult = await client.UpdateWorkspaceAsync(
                    resolved.WorkspaceId.Value,
                    new UpdateWorkspaceRequestDto(
                        Name: options.Name,
                        Path: options.Path,
                        DefaultBaseBranch: options.Branch,
                        ExecutionMode: options.Mode,
                        Emoji: options.Emoji,
                        ColorCode: options.Color,
                        ContainerImage: options.ContainerImage,
                        WslDistribution: options.WslDistribution,
                        BuildTimeoutSeconds: options.BuildTimeoutSeconds,
                        TestTimeoutSeconds: options.TestTimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
                if (!updateResult.IsSuccess || updateResult.Value is null)
                {
                    writeError($"[ncf] Error: {updateResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(updateResult.Value)
                    : ControlPlaneOutputFormatter.FormatWorkspaceDetail(updateResult.Value));
                return ControlPlaneExitCodes.Success;
            }
            case WorkspaceSubcommand.Remove:
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                    client, options.Selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
                if (!resolved.Success || !resolved.WorkspaceId.HasValue)
                {
                    writeError($"[ncf] Error: {resolved.ErrorMessage}");
                    return resolved.ExitCode;
                }

                var removeResult = await client.RemoveWorkspaceAsync(resolved.WorkspaceId.Value, cancellationToken).ConfigureAwait(false);
                if (!removeResult.IsSuccess || removeResult.Value is null)
                {
                    writeError($"[ncf] Error: {removeResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(removeResult.Value)
                    : removeResult.Value.Message);
                return ControlPlaneExitCodes.Success;
            }
            case WorkspaceSubcommand.Verify:
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                    client, options.Selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
                if (!resolved.Success || !resolved.WorkspaceId.HasValue)
                {
                    writeError($"[ncf] Error: {resolved.ErrorMessage}");
                    return resolved.ExitCode;
                }

                var verifyResult = await client.VerifyWorkspaceAsync(
                    resolved.WorkspaceId.Value,
                    new VerifyWorkspaceRequestDto(options.SkipTests, options.TimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
                if (!verifyResult.IsSuccess || verifyResult.Value is null)
                {
                    writeError($"[ncf] Error: {verifyResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(verifyResult.Value)
                    : ControlPlaneOutputFormatter.FormatWorkspaceVerification(verifyResult.Value));

                return string.Equals(verifyResult.Value.Status, "Failed", StringComparison.OrdinalIgnoreCase)
                    ? ControlPlaneExitCodes.UnhealthyDoctor
                    : ControlPlaneExitCodes.Success;
            }
            case WorkspaceSubcommand.GitHubTest:
            {
                var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                    client, options.Selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
                if (!resolved.Success || !resolved.WorkspaceId.HasValue)
                {
                    writeError($"[ncf] Error: {resolved.ErrorMessage}");
                    return resolved.ExitCode;
                }

                var testResult = await client.TestWorkspaceGitHubAsync(resolved.WorkspaceId.Value, cancellationToken).ConfigureAwait(false);
                if (!testResult.IsSuccess || testResult.Value is null)
                {
                    writeError($"[ncf] Error: {testResult.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                writeLine(options.Connection.Json
                    ? ControlPlaneOutputFormatter.FormatJson(testResult.Value)
                    : ControlPlaneOutputFormatter.FormatGitHubTest(testResult.Value));

                return testResult.Value.Success && testResult.Value.HasPushAccess
                    ? ControlPlaneExitCodes.Success
                    : ControlPlaneExitCodes.UnhealthyDoctor;
            }
            default:
                return ControlPlaneExitCodes.UsageError;
        }
    }

    internal static bool TryMapIssueScope(string? raw, out string enumName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            enumName = string.Empty;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "assigned-or-unassigned":
                enumName = "AssignedToMeOrUnassigned";
                return true;
            case "assigned-only":
                enumName = "AssignedToMeOnly";
                return true;
            case "all":
                enumName = "AllOpenIssues";
                return true;
            default:
                enumName = string.Empty;
                return false;
        }
    }

    internal static bool TryParseExplicitOwnerRepo(string raw, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var parts = trimmed.Split('/');
        if (parts.Length != 2)
        {
            return false;
        }

        var candidateOwner = parts[0].Trim();
        var candidateRepo = StripGitSuffix(parts[1].Trim());
        if (!IsValidGitHubSegment(candidateOwner) || !IsValidGitHubSegment(candidateRepo))
        {
            return false;
        }

        owner = candidateOwner;
        repo = candidateRepo;
        return true;
    }

    internal static bool TryParseGitHubRemote(string rawUrl, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var trimmed = rawUrl.Trim();
        const string scpPrefix = "git@github.com:";
        if (trimmed.StartsWith(scpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return TryParseExplicitOwnerRepo(trimmed[scpPrefix.Length..].TrimEnd('/'), out owner, out repo);
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, "ssh", StringComparison.OrdinalIgnoreCase)))
        {
            var path = uri.AbsolutePath.Trim('/');
            return TryParseExplicitOwnerRepo(path, out owner, out repo);
        }

        return false;
    }

    private static string StripGitSuffix(string repo) =>
        repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? repo[..^4]
            : repo;

    private static bool IsValidGitHubSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment) &&
        segment is not "." and not ".." &&
        !segment.Any(ch => char.IsWhiteSpace(ch) || ch == '\\' || ch == ':');
}
