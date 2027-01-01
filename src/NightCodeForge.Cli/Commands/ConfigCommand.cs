using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Commands;

public enum ConfigSubcommand
{
    Show,
    Set,
    Export,
    Apply,
    ProfileSet,
    SandboxEnvSet,
    SandboxEnvUnset,
    SandboxRefAdd,
    SandboxRefRemove
}

public sealed class ConfigCommandOptions
{
    public ConfigSubcommand Subcommand { get; set; }
    public string? Section { get; set; }
    public string? WorkspaceSelector { get; set; }
    public string? FilePath { get; set; }
    public bool DryRun { get; set; }
    public List<string> Assignments { get; } = [];
    // Profile set options
    public string? Role { get; set; }
    public string? Difficulty { get; set; }
    public string? Model { get; set; }
    public string? Thinking { get; set; }
    public bool SkipCatalogCheck { get; set; }
    // Sandbox env/ref options
    public string? SandboxKey { get; set; }
    public string? SandboxValue { get; set; }
    public bool IsSecret { get; set; }
    public string? ValueEnvVar { get; set; }
    public bool ValueStdin { get; set; }
    public string? Scope { get; set; }
    public string? RefAlias { get; set; }
    public string? RefHostPath { get; set; }
    public ControlPlaneConnectionOptions Connection { get; } = new();
}

/// <summary>
/// Implements <c>ncf config show|set|export|apply|profile set|sandbox env-set|env-unset|ref-add|ref-remove</c> strictly over HTTP.
/// </summary>
public sealed partial class ConfigCommand
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly string[] ExportGlobalSections =
    [
        "llm", "profiles", "security", "web-search", "optimization", "sandbox", "egress", "mdfetch-safety"
    ];

    private static readonly string[] ExportWorkspaceSections =
    [
        "profiles", "security", "sandbox", "github"
    ];

    private readonly Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> _clientFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string?> _readStdin;
    private readonly Func<string, string?>? _readDefaultKey;
    private readonly string? _currentDirectory;

    public ConfigCommand()
        : this(
            (target, connection) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, connection.ActorHeader),
            Environment.GetEnvironmentVariable,
            () => Console.In.ReadToEnd(),
            null,
            null)
    {
    }

    internal ConfigCommand(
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

    internal ConfigCommand(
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

    public static ConfigCommandOptions? ParseOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0)
        {
            error = "Missing config subcommand (expected: show, set, export, apply).";
            return null;
        }

        var subRaw = args[0].Trim().ToLowerInvariant();
        if (subRaw == "profile")
        {
            return ParseProfileSetOptions(args, out error);
        }
        if (subRaw == "sandbox")
        {
            return ParseSandboxOptions(args, out error);
        }

        var subcommand = subRaw switch
        {
            "show" => ConfigSubcommand.Show,
            "set" => ConfigSubcommand.Set,
            "export" => ConfigSubcommand.Export,
            "apply" => ConfigSubcommand.Apply,
            _ => (ConfigSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown config subcommand '{args[0]}'. Expected: show, set, export, apply.";
            return null;
        }

        var options = new ConfigCommandOptions { Subcommand = subcommand };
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

            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "-o", out var outVal, out error) ||
                ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--output", out outVal, out error))
            {
                if (error != null) return null;
                options.FilePath = outVal;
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
            if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                options.DryRun = true;
                continue;
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unrecognized option '{arg}' for 'ncf config {subRaw}'.";
                return null;
            }

            if (subcommand is ConfigSubcommand.Show or ConfigSubcommand.Set && string.IsNullOrWhiteSpace(options.Section))
            {
                options.Section = arg;
                continue;
            }

            if (subcommand == ConfigSubcommand.Set)
            {
                if (!arg.Contains('=', StringComparison.Ordinal))
                {
                    error = $"Invalid assignment '{arg}'. Expected 'key=value'.";
                    return null;
                }
                options.Assignments.Add(arg);
                continue;
            }

            error = $"Unexpected argument '{arg}' for 'ncf config {subRaw}'.";
            return null;
        }

        if (subcommand == ConfigSubcommand.Set)
        {
            if (string.IsNullOrWhiteSpace(options.Section))
            {
                error = "Missing settings section for 'ncf config set <section> <key=value...>'.";
                return null;
            }
            if (options.Assignments.Count == 0)
            {
                error = "At least one 'key=value' assignment is required for 'ncf config set'.";
                return null;
            }
        }

        if (subcommand == ConfigSubcommand.Export && string.IsNullOrWhiteSpace(options.FilePath))
        {
            error = "Missing output path '-o <file.yaml>' for 'ncf config export'.";
            return null;
        }

        if (subcommand == ConfigSubcommand.Apply && string.IsNullOrWhiteSpace(options.FilePath))
        {
            error = "Missing manifest path '-f|--file <file.yaml>' for 'ncf config apply'.";
            return null;
        }

        return options;
    }

    public async Task<int> ExecuteAsync(
        ConfigCommandOptions options,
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
            ConfigSubcommand.Show => await ShowAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.Set => await SetAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.Export => await ExportAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.Apply => await ApplyAsync(client, target.BaseUrl!, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.ProfileSet => await ProfileSetAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.SandboxEnvSet => await SandboxEnvSetAsync(client, target.BaseUrl!, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.SandboxEnvUnset => await SandboxEnvUnsetAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.SandboxRefAdd => await SandboxRefAddAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            ConfigSubcommand.SandboxRefRemove => await SandboxRefRemoveAsync(client, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
            _ => ControlPlaneExitCodes.UsageError
        };
    }

    private async Task<int> ShowAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        int? workspaceId = null;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceSelector))
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
            if (!resolved.Success || !resolved.WorkspaceId.HasValue)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }
            workspaceId = resolved.WorkspaceId.Value;
        }

        if (!string.IsNullOrWhiteSpace(options.Section))
        {
            var result = await client.GetSettingsAsync(options.Section, workspaceId, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null)
            {
                writeError($"[ncf] Error: {result.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            writeLine(options.Connection.Json
                ? ControlPlaneOutputFormatter.FormatJson(result.Value)
                : ControlPlaneOutputFormatter.FormatSettingsResponse(result.Value));
            return ControlPlaneExitCodes.Success;
        }

        var sections = workspaceId.HasValue ? ExportWorkspaceSections : ExportGlobalSections;
        var aggregated = new JsonObject();
        foreach (var section in sections)
        {
            var res = await client.GetSettingsAsync(section, workspaceId, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null)
            {
                writeError($"[ncf] Error: {res.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }
            aggregated[section] = JsonNode.Parse(res.Value.Settings.GetRawText());
        }

        writeLine(aggregated.ToJsonString(IndentedJsonOptions));
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> SetAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        int? workspaceId = null;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceSelector))
        {
            var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
                client, options.WorkspaceSelector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
            if (!resolved.Success || !resolved.WorkspaceId.HasValue)
            {
                writeError($"[ncf] Error: {resolved.ErrorMessage}");
                return resolved.ExitCode;
            }
            workspaceId = resolved.WorkspaceId.Value;
        }

        var patch = BuildPatchObjectFromAssignments(options.Assignments);
        var result = await client.PatchSettingsRawAsync(options.Section!, workspaceId, patch.ToJsonString(), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null)
        {
            writeError($"[ncf] Error: {result.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(result.Value)
            : ControlPlaneOutputFormatter.FormatSettingsResponse(result.Value));
        return ControlPlaneExitCodes.Success;
    }

    private static async Task<int> ExportAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var manifest = new ConfigManifest();

        foreach (var section in ExportGlobalSections)
        {
            var res = await client.GetSettingsAsync(section, workspaceId: null, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null)
            {
                writeError($"[ncf] Error: Failed to export global section '{section}': {res.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }

            manifest.Settings[section] = ConfigManifestProcessor.ToSanitizedYamlDictionary(res.Value.Settings);
        }

        var workspacesResult = await client.GetWorkspacesAsync(cancellationToken).ConfigureAwait(false);
        if (!workspacesResult.IsSuccess || workspacesResult.Value is null)
        {
            writeError($"[ncf] Error: Failed to export workspaces: {workspacesResult.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        foreach (var ws in workspacesResult.Value.Workspaces.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            var wsEntry = new ConfigManifestWorkspace
            {
                Name = ws.Name,
                Path = ws.RepositoryPath,
                DefaultBaseBranch = ws.DefaultBaseBranch,
                ExecutionMode = ws.ExecutionMode,
                Emoji = ws.Emoji,
                ColorCode = ws.ColorCode
            };

            foreach (var section in ExportWorkspaceSections)
            {
                var res = await client.GetSettingsAsync(section, ws.Id, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    writeError($"[ncf] Error: Failed to export workspace '{ws.Name}' section '{section}': {res.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }

                // Export explicit overrides only for profiles/security.
                if (section == "security" &&
                    res.Value.Settings.ValueKind == JsonValueKind.Object &&
                    res.Value.Settings.TryGetProperty("hasOverride", out var ov) && ov.ValueKind == JsonValueKind.False)
                {
                    continue;
                }
                if (section == "profiles" &&
                    res.Value.Settings.ValueKind == JsonValueKind.Object &&
                    res.Value.Settings.TryGetProperty("hasWorkspaceOverrides", out var wov) && wov.ValueKind == JsonValueKind.False)
                {
                    continue;
                }

                if (section == "github")
                {
                    if (IsUnconfiguredDefaultGitHubSettings(res.Value.Settings))
                    {
                        continue;
                    }

                    var sanitizedGitHub = ConfigManifestProcessor.ToSanitizedYamlDictionary(res.Value.Settings);
                    sanitizedGitHub.Remove("triagedIssueNumbers");
                    wsEntry.Settings[section] = sanitizedGitHub;
                }
                else if (section == "sandbox")
                {
                    var sanitized = ConfigManifestProcessor.ToSanitizedYamlDictionary(res.Value.Settings);
                    // Normalize exported workspace env vars to 'envVars' while keeping server-side support for both.
                    if (sanitized.Remove("workspaceEnvVars", out var wsEnvVars))
                    {
                        sanitized["envVars"] = wsEnvVars;
                    }
                    sanitized.Remove("globalEnvVars");
                    wsEntry.Settings[section] = sanitized;
                }
                else
                {
                    wsEntry.Settings[section] = ConfigManifestProcessor.ToSanitizedYamlDictionary(res.Value.Settings);
                }
            }

            manifest.Workspaces.Add(wsEntry);
        }

        var yaml = ConfigManifestProcessor.SerializeToYaml(manifest);
        var fullOutputPath = Path.GetFullPath(options.FilePath!);
        var dir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(fullOutputPath, yaml, cancellationToken).ConfigureAwait(false);
        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(new ConfigExportResultDto(Exported: true, Path: fullOutputPath))
            : $"Exported non-secret configuration manifest to '{fullOutputPath}'.");
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> ApplyAsync(
        ControlPlaneApiClient client,
        string baseUrl,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.GetFullPath(options.FilePath!);
        if (!File.Exists(manifestPath))
        {
            writeError($"[ncf] Error: Manifest file '{manifestPath}' was not found.");
            return ControlPlaneExitCodes.UsageError;
        }

        ConfigManifest manifest;
        Dictionary<string, JsonObject> globalPatches;
        Dictionary<string, Dictionary<string, JsonObject>> workspacePatches;
        bool hasResolvedSecrets;
        try
        {
            var yaml = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            manifest = ConfigManifestProcessor.DeserializeFromYaml(yaml);
            (globalPatches, workspacePatches, hasResolvedSecrets) =
                ConfigManifestProcessor.ResolveManifestPatches(manifest, _getEnvironmentVariable);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or YamlDotNet.Core.YamlException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return ControlPlaneExitCodes.UsageError;
        }

        // Security invariant: refuse transmitting resolved secrets over non-loopback plaintext HTTP
        // regardless of --allow-insecure-http!
        if (!ConfigManifestProcessor.IsSecretTransportAllowed(baseUrl, hasResolvedSecrets))
        {
            writeError(
                $"[ncf] Error: Refusing to transmit resolved secret values from environment variables over non-loopback plaintext HTTP ('{baseUrl}'). " +
                "Use HTTPS or an explicit loopback address (localhost, 127.0.0.1, [::1]).");
            return ControlPlaneExitCodes.UsageError;
        }

        var currentGlobal = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in manifest.Settings.Keys)
        {
            var res = await client.GetSettingsAsync(section, workspaceId: null, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null)
            {
                writeError($"[ncf] Error: Failed to read current global section '{section}': {res.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }
            currentGlobal[section] = res.Value.Settings;
        }

        var wsListRes = await client.GetWorkspacesAsync(cancellationToken).ConfigureAwait(false);
        if (!wsListRes.IsSuccess || wsListRes.Value is null)
        {
            writeError($"[ncf] Error: {wsListRes.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        var diff = ConfigManifestProcessor.ComputeDiff(manifest, currentGlobal, wsListRes.Value.Workspaces, hasResolvedSecrets);

        if (options.DryRun)
        {
            if (options.Connection.Json)
            {
                var arr = new JsonArray();
                foreach (var change in diff)
                {
                    arr.Add(new JsonObject
                    {
                        ["kind"] = change.Kind,
                        ["scope"] = change.Scope,
                        ["target"] = change.Target,
                        ["detail"] = change.Detail
                    });
                }
                writeLine(new JsonObject
                {
                    ["dryRun"] = true,
                    ["changeCount"] = diff.Count,
                    ["containsResolvedSecrets"] = hasResolvedSecrets,
                    ["changes"] = arr
                }.ToJsonString(IndentedJsonOptions));
            }
            else if (diff.Count == 0)
            {
                writeLine("Dry-run plan: no changes detected.");
            }
            else
            {
                writeLine($"Dry-run plan ({diff.Count} change(s)):");
                foreach (var c in diff)
                {
                    writeLine($"  [{c.Kind}] ({c.Scope}) {c.Target}: {c.Detail}");
                }
            }

            return ControlPlaneExitCodes.Success;
        }

        var restartRequired = false;
        foreach (var (section, patchObj) in globalPatches)
        {
            var res = await client.PatchSettingsRawAsync(section, null, patchObj.ToJsonString(), cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null)
            {
                writeError($"[ncf] Error: Failed to apply global section '{section}': {res.ErrorMessage}");
                return ControlPlaneExitCodes.RuntimeError;
            }
            if (res.Value.RestartRequired == true)
            {
                restartRequired = true;
            }
        }

        var existingByName = wsListRes.Value.Workspaces.ToDictionary(w => w.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var ws in manifest.Workspaces)
        {
            int wsId;
            if (!existingByName.TryGetValue(ws.Name.Trim(), out var existing))
            {
                var created = await client.CreateWorkspaceAsync(
                    new CreateWorkspaceRequestDto(
                        Path: ws.Path,
                        Name: ws.Name,
                        DefaultBaseBranch: ws.DefaultBaseBranch,
                        ExecutionMode: ws.ExecutionMode,
                        Emoji: ws.Emoji,
                        ColorCode: ws.ColorCode,
                        ContainerImage: ws.ContainerImage,
                        WslDistribution: ws.WslDistribution,
                        BuildTimeoutSeconds: ws.BuildTimeoutSeconds,
                        TestTimeoutSeconds: ws.TestTimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
                if (!created.IsSuccess || created.Value is null)
                {
                    writeError($"[ncf] Error: Failed to create workspace '{ws.Name}': {created.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }
                wsId = created.Value.Id;
            }
            else
            {
                var updated = await client.UpdateWorkspaceAsync(
                    existing.Id,
                    new UpdateWorkspaceRequestDto(
                        Name: ws.Name,
                        Path: string.IsNullOrWhiteSpace(ws.Path) ? null : ws.Path,
                        DefaultBaseBranch: ws.DefaultBaseBranch,
                        ExecutionMode: ws.ExecutionMode,
                        Emoji: ws.Emoji,
                        ColorCode: ws.ColorCode,
                        ContainerImage: ws.ContainerImage,
                        WslDistribution: ws.WslDistribution,
                        BuildTimeoutSeconds: ws.BuildTimeoutSeconds,
                        TestTimeoutSeconds: ws.TestTimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);
                if (!updated.IsSuccess || updated.Value is null)
                {
                    writeError($"[ncf] Error: Failed to update workspace '{ws.Name}': {updated.ErrorMessage}");
                    return ControlPlaneExitCodes.RuntimeError;
                }
                wsId = updated.Value.Id;
            }

            if (workspacePatches.TryGetValue(ws.Name.Trim(), out var wsSections))
            {
                foreach (var (section, patchObj) in wsSections)
                {
                    var res = await client.PatchSettingsRawAsync(section, wsId, patchObj.ToJsonString(), cancellationToken).ConfigureAwait(false);
                    if (!res.IsSuccess || res.Value is null)
                    {
                        writeError($"[ncf] Error: Failed to apply workspace '{ws.Name}' section '{section}': {res.ErrorMessage}");
                        return ControlPlaneExitCodes.RuntimeError;
                    }
                    if (res.Value.RestartRequired == true)
                    {
                        restartRequired = true;
                    }
                }
            }
        }

        if (options.Connection.Json)
        {
            writeLine(new JsonObject
            {
                ["applied"] = true,
                ["changeCount"] = diff.Count,
                ["restartRequired"] = restartRequired
            }.ToJsonString(IndentedJsonOptions));
        }
        else
        {
            writeLine($"Applied {diff.Count} configuration change(s).");
            if (restartRequired)
            {
                writeLine("NOTE: restartRequired=true — restart the NightCodeForge host to apply startup-fixed settings.");
            }
        }

        return ControlPlaneExitCodes.Success;
    }

    private static bool IsUnconfiguredDefaultGitHubSettings(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool IsTrue(string name) =>
            element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

        bool HasText(string name) =>
            element.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(prop.GetString());

        return !IsTrue("enabled") &&
               !HasText("repositoryOwner") &&
               !HasText("repositoryName") &&
               !IsTrue("issueTriageEnabled") &&
               !IsTrue("pullRequestDeliveryEnabled") &&
               !IsTrue("taskMirroringEnabled");
    }

    private static JsonObject BuildPatchObjectFromAssignments(IReadOnlyList<string> assignments)
    {
        var root = new JsonObject();
        foreach (var assignment in assignments)
        {
            var idx = assignment.IndexOf('=', StringComparison.Ordinal);
            var keyPath = assignment[..idx].Trim();
            var rawVal = assignment[(idx + 1)..];
            var segments = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            var cursor = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (cursor[segments[i]] is not JsonObject nextObj)
                {
                    nextObj = new JsonObject();
                    cursor[segments[i]] = nextObj;
                }
                cursor = nextObj;
            }

            cursor[segments[^1]] = ParseScalarValue(rawVal);
        }

        return root;
    }

    private static JsonNode? ParseScalarValue(string raw)
    {
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase)) return null;
        if (bool.TryParse(trimmed, out var b)) return JsonValue.Create(b);
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return JsonValue.Create(i);
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
        return JsonValue.Create(raw);
    }
}
