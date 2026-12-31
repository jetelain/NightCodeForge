using System.Text.Json;
using System.Text.Json.Nodes;
using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.ControlPlane;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Cli.Commands;

public sealed partial class ConfigCommand
{
    private static ConfigCommandOptions? ParseProfileSetOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length < 2 || !args[1].Trim().Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            error = "Expected 'ncf config profile set --role <role> [--difficulty <d>] --model <id> [--thinking <effort>] [--workspace <id|name>] [--skip-catalog-check]'.";
            return null;
        }

        var options = new ConfigCommandOptions { Subcommand = ConfigSubcommand.ProfileSet };
        for (var i = 2; i < args.Length; i++)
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
            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--role", out var roleVal, out error))
            {
                if (error != null) return null;
                options.Role = roleVal;
                continue;
            }
            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--difficulty", out var diffVal, out error))
            {
                if (error != null) return null;
                options.Difficulty = diffVal;
                continue;
            }
            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--model", out var modelVal, out error))
            {
                if (error != null) return null;
                options.Model = modelVal;
                continue;
            }
            if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--thinking", out var thinkVal, out error))
            {
                if (error != null) return null;
                options.Thinking = thinkVal;
                continue;
            }

            var arg = args[i].Trim();
            if (arg.Equals("--skip-catalog-check", StringComparison.OrdinalIgnoreCase))
            {
                options.SkipCatalogCheck = true;
                continue;
            }

            error = $"Unrecognized argument '{arg}' for 'ncf config profile set'.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(options.Role))
        {
            error = "Missing required '--role <role>' option.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(options.Model))
        {
            error = "Missing required '--model <id>' option.";
            return null;
        }

        var normalizedRole = options.Role.Trim();
        var validRoles = new[]
        {
            StandardStageIds.TaskReview,
            StandardStageIds.PreImplementationBaseline,
            StandardStageIds.Implementation,
            StandardStageIds.PostImplementationGates,
            StandardStageIds.CodeReviewAndFix,
            StandardStageIds.PostReviewVerification,
            StandardStageIds.Triage,
            StandardStageIds.Merge,
            StandardStageIds.Ideation,
            StandardStageIds.EpicIntegratedBaseline,
            StandardStageIds.EpicGoalAudit
        };
        if (!validRoles.Any(r => string.Equals(r, normalizedRole, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Invalid role '{options.Role}'. Expected one of: {string.Join(", ", validRoles)}.";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(options.Difficulty) &&
            (!Enum.TryParse<TaskDifficulty>(options.Difficulty.Trim(), ignoreCase: true, out var parsedDiff) || !Enum.IsDefined(parsedDiff)))
        {
            error = $"Invalid '--difficulty' value '{options.Difficulty}'. Expected a valid TaskDifficulty ({string.Join(", ", Enum.GetNames<TaskDifficulty>())}).";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(options.Thinking) &&
            (!Enum.TryParse<ThinkingEffort>(options.Thinking.Trim(), ignoreCase: true, out var parsedThink) || !Enum.IsDefined(parsedThink)))
        {
            error = $"Invalid '--thinking' value '{options.Thinking}'. Expected a valid ThinkingEffort ({string.Join(", ", Enum.GetNames<ThinkingEffort>())}).";
            return null;
        }

        return options;
    }

    private static ConfigCommandOptions? ParseSandboxOptions(string[] args, out string? error)
    {
        error = null;
        if (args.Length < 2)
        {
            error = "Missing sandbox subcommand (expected: env-set, env-unset, ref-add, or ref-remove).";
            return null;
        }

        var subRaw = args[1].Trim().ToLowerInvariant();
        var subcommand = subRaw switch
        {
            "env-set" => ConfigSubcommand.SandboxEnvSet,
            "env-unset" => ConfigSubcommand.SandboxEnvUnset,
            "ref-add" => ConfigSubcommand.SandboxRefAdd,
            "ref-remove" => ConfigSubcommand.SandboxRefRemove,
            _ => (ConfigSubcommand)(-1)
        };

        if (!Enum.IsDefined(subcommand))
        {
            error = $"Unknown sandbox subcommand '{args[1]}'. Expected: env-set, env-unset, ref-add, or ref-remove.";
            return null;
        }

        var options = new ConfigCommandOptions { Subcommand = subcommand };
        var positionals = new List<string>();
        for (var i = 2; i < args.Length; i++)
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

            if (subcommand == ConfigSubcommand.SandboxEnvSet)
            {
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--value-env", out var valEnv, out error))
                {
                    if (error != null) return null;
                    options.ValueEnvVar = valEnv;
                    continue;
                }
                if (ControlPlaneConnectionOptions.TryReadValue(args, ref i, "--scope", out var scopeVal, out error))
                {
                    if (error != null) return null;
                    options.Scope = scopeVal;
                    continue;
                }

                var arg = args[i].Trim();
                if (arg.Equals("--secret", StringComparison.OrdinalIgnoreCase))
                {
                    options.IsSecret = true;
                    continue;
                }
                if (arg.Equals("--stdin", StringComparison.OrdinalIgnoreCase))
                {
                    options.ValueStdin = true;
                    continue;
                }
                if (arg.StartsWith('-'))
                {
                    error = $"Unrecognized option '{arg}' for 'ncf config sandbox env-set'.";
                    return null;
                }

                positionals.Add(arg);
                continue;
            }

            var pos = args[i].Trim();
            if (pos.StartsWith('-'))
            {
                error = $"Unrecognized option '{pos}' for 'ncf config sandbox {subRaw}'.";
                return null;
            }
            positionals.Add(pos);
        }

        if (subcommand == ConfigSubcommand.SandboxEnvSet)
        {
            if (positionals.Count != 1)
            {
                error = "Expected exactly one target (<KEY=VALUE> or <KEY> --secret ...) for 'ncf config sandbox env-set'.";
                return null;
            }

            var target = positionals[0];
            var eqIdx = target.IndexOf('=');

            if (options.IsSecret)
            {
                if (eqIdx >= 0)
                {
                    error = "Refusing KEY=VALUE argument with '--secret' (exposes secret in process list/history). Use '<KEY> --secret --value-env <ENV_VAR>' or '<KEY> --secret --stdin'.";
                    return null;
                }

                if (options.ValueStdin == !string.IsNullOrWhiteSpace(options.ValueEnvVar))
                {
                    error = "With '--secret', specify exactly one value source: '--value-env <ENV_VAR>' or '--stdin'.";
                    return null;
                }

                if (options.ValueStdin && options.Connection.ApiKeyStdin)
                {
                    error = ControlPlaneConnectionOptions.ApiKeyStdinConflictMessage;
                    return null;
                }

                options.SandboxKey = target;
            }
            else
            {
                if (eqIdx <= 0)
                {
                    error = "Expected 'KEY=VALUE' for non-secret 'ncf config sandbox env-set' (or pass '--secret' with '--value-env'/'--stdin').";
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(options.ValueEnvVar) || options.ValueStdin)
                {
                    error = "'--value-env' and '--stdin' are only valid together with '--secret'.";
                    return null;
                }

                options.SandboxKey = target[..eqIdx].Trim();
                options.SandboxValue = target[(eqIdx + 1)..];
            }

            if (!string.IsNullOrWhiteSpace(options.Scope))
            {
                var normalizedScope = options.Scope.Trim().ToLowerInvariant();
                if (normalizedScope is not ("standard" or "ideation" or "both"))
                {
                    error = $"Invalid '--scope' value '{options.Scope}'. Expected: standard, ideation, or both.";
                    return null;
                }
                options.Scope = normalizedScope;
            }
        }
        else if (subcommand == ConfigSubcommand.SandboxEnvUnset)
        {
            if (positionals.Count != 1 || string.IsNullOrWhiteSpace(positionals[0]))
            {
                error = "Expected exactly one <KEY> argument for 'ncf config sandbox env-unset <KEY>'.";
                return null;
            }
            options.SandboxKey = positionals[0];
        }
        else if (subcommand == ConfigSubcommand.SandboxRefAdd)
        {
            if (positionals.Count != 2)
            {
                error = "Expected <alias> <hostPath> arguments for 'ncf config sandbox ref-add <alias> <hostPath>'.";
                return null;
            }
            options.RefAlias = positionals[0];
            options.RefHostPath = positionals[1];
        }
        else if (subcommand == ConfigSubcommand.SandboxRefRemove)
        {
            if (positionals.Count != 1)
            {
                error = "Expected exactly one <alias> argument for 'ncf config sandbox ref-remove <alias>'.";
                return null;
            }
            options.RefAlias = positionals[0];
        }

        return options;
    }

    private async Task<int> ProfileSetAsync(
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

        if (!options.SkipCatalogCheck)
        {
            var modelsRes = await client.GetLlmModelsAsync(null, cancellationToken).ConfigureAwait(false);
            if (!modelsRes.IsSuccess || modelsRes.Value is null)
            {
                writeError($"[ncf] Error: Failed to verify model '{options.Model}' against gateway catalog ({modelsRes.ErrorMessage}). Pass '--skip-catalog-check' if offline.");
                return ControlPlaneExitCodes.RuntimeError;
            }

            if (!modelsRes.Value.Models.Any(m => string.Equals(m.ModelId, options.Model!.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                writeError($"[ncf] Error: Model '{options.Model}' was not found in the active {modelsRes.Value.ProviderType} catalog. Run 'ncf llm models' or pass '--skip-catalog-check'.");
                return ControlPlaneExitCodes.UsageError;
            }
        }

        var currentRes = await client.GetSettingsAsync("profiles", workspaceId, cancellationToken).ConfigureAwait(false);
        if (!currentRes.IsSuccess || currentRes.Value is null)
        {
            writeError($"[ncf] Error: {currentRes.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        var currentNode = JsonNode.Parse(currentRes.Value.Settings.GetRawText()) as JsonObject
            ?? throw new InvalidOperationException("Unexpected profiles settings payload.");
        var profilesArr = currentNode["profiles"] as JsonArray ?? new JsonArray();

        var targetRole = options.Role!.Trim();
        var match = profilesArr
            .OfType<JsonObject>()
            .FirstOrDefault(p =>
                string.Equals(p["id"]?.GetValue<string>(), targetRole, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p["name"]?.GetValue<string>(), targetRole, StringComparison.OrdinalIgnoreCase));

        var isDifficultyOverride =
            !string.IsNullOrWhiteSpace(options.Difficulty) &&
            Enum.TryParse<TaskDifficulty>(options.Difficulty.Trim(), ignoreCase: true, out var parsedDifficulty) &&
            parsedDifficulty != TaskDifficulty.Standard;

        if (match is null)
        {
            match = new JsonObject
            {
                ["id"] = targetRole,
                ["name"] = targetRole,
                ["harnessId"] = StandardHarnessIds.Crucible,
                ["modelName"] = isDifficultyOverride ? string.Empty : options.Model!.Trim(),
                ["thinkingEffort"] = isDifficultyOverride
                    ? ThinkingEffort.Medium.ToString()
                    : (options.Thinking?.Trim() ?? ThinkingEffort.Medium.ToString()),
                ["mode"] = AgentMode.Full.ToString(),
                ["securityTier"] = SandboxSecurityTier.Standard.ToString(),
                ["allowNoTests"] = false,
                ["routingTarget"] = OllamaRoutingTarget.Auto.ToString()
            };
            profilesArr.Add(match);
        }
        else if (!isDifficultyOverride)
        {
            match["modelName"] = options.Model!.Trim();
            if (!string.IsNullOrWhiteSpace(options.Thinking))
            {
                match["thinkingEffort"] = options.Thinking.Trim();
            }
        }

        if (isDifficultyOverride)
        {
            var diffKey = Enum.Parse<TaskDifficulty>(options.Difficulty!.Trim(), ignoreCase: true).ToString();
            var overrides = match["difficultyOverrides"] as JsonObject ?? new JsonObject();
            var existingKey = overrides.Select(kvp => kvp.Key).FirstOrDefault(k => string.Equals(k, diffKey, StringComparison.OrdinalIgnoreCase));
            var entry = existingKey is not null ? overrides[existingKey] as JsonObject : null;
            if (entry is null)
            {
                entry = new JsonObject
                {
                    ["harnessId"] = match["harnessId"]?.GetValue<string>() ?? StandardHarnessIds.Crucible,
                    ["modelName"] = options.Model!.Trim(),
                    ["thinkingEffort"] = options.Thinking?.Trim() ?? ThinkingEffort.High.ToString(),
                    ["routingTarget"] = match["routingTarget"]?.GetValue<string>() ?? OllamaRoutingTarget.Auto.ToString()
                };
                overrides[diffKey] = entry;
            }
            else
            {
                entry["modelName"] = options.Model!.Trim();
                if (!string.IsNullOrWhiteSpace(options.Thinking))
                {
                    entry["thinkingEffort"] = options.Thinking.Trim();
                }
            }

            match["difficultyOverrides"] = overrides;
        }

        var patch = new JsonObject { ["profiles"] = profilesArr.DeepClone() };
        var patchRes = await client.PatchSettingsRawAsync("profiles", workspaceId, patch.ToJsonString(), cancellationToken).ConfigureAwait(false);
        if (!patchRes.IsSuccess || patchRes.Value is null)
        {
            writeError($"[ncf] Error: {patchRes.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json
            ? ControlPlaneOutputFormatter.FormatJson(patchRes.Value)
            : $"Updated profile '{targetRole}' -> model={options.Model!.Trim()}" + (string.IsNullOrWhiteSpace(options.Thinking) ? string.Empty : $" thinking={options.Thinking.Trim()}"));
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> SandboxEnvSetAsync(
        ControlPlaneApiClient client,
        string baseUrl,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        string? value = options.SandboxValue;
        if (options.IsSecret)
        {
            if (!ConfigManifestProcessor.IsSecretTransportAllowed(baseUrl, containsResolvedSecrets: true))
            {
                writeError("[ncf] Error: Refusing to send sandbox secret over non-loopback plaintext http:// even with --allow-insecure-http. Use https:// or a loopback URL.");
                return ControlPlaneExitCodes.UsageError;
            }

            if (options.ValueStdin)
            {
                value = _readStdin();
                if (value is not null)
                {
                    value = value.TrimEnd('\r', '\n');
                }
            }
            else if (!string.IsNullOrWhiteSpace(options.ValueEnvVar))
            {
                value = _getEnvironmentVariable(options.ValueEnvVar.Trim());
                if (value is null)
                {
                    writeError($"[ncf] Error: Environment variable '{options.ValueEnvVar}' is not set.");
                    return ControlPlaneExitCodes.UsageError;
                }
            }

            if (string.IsNullOrEmpty(value))
            {
                writeError("[ncf] Error: Secret value cannot be empty.");
                return ControlPlaneExitCodes.UsageError;
            }
        }

        var (workspaceId, resolveExit) = await ResolveOptionalWorkspaceIdAsync(client, options.WorkspaceSelector, writeError, cancellationToken).ConfigureAwait(false);
        if (resolveExit != ControlPlaneExitCodes.Success)
        {
            return resolveExit;
        }

        var res = await client.UpsertSandboxEnvAsync(
            workspaceId,
            new SandboxEnvUpsertRequestDto(options.SandboxKey!, value, options.IsSecret, options.Scope),
            cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : res.Value.Message);
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> SandboxEnvUnsetAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var (workspaceId, resolveExit) = await ResolveOptionalWorkspaceIdAsync(client, options.WorkspaceSelector, writeError, cancellationToken).ConfigureAwait(false);
        if (resolveExit != ControlPlaneExitCodes.Success)
        {
            return resolveExit;
        }

        var res = await client.DeleteSandboxEnvAsync(workspaceId, options.SandboxKey!, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : res.Value.Message);
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> SandboxRefAddAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var (workspaceId, resolveExit) = await ResolveOptionalWorkspaceIdAsync(client, options.WorkspaceSelector, writeError, cancellationToken).ConfigureAwait(false);
        if (resolveExit != ControlPlaneExitCodes.Success)
        {
            return resolveExit;
        }

        var res = await client.AddSandboxRefAsync(workspaceId, new SandboxRefAddRequestDto(options.RefAlias!, options.RefHostPath!), cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : res.Value.Message);
        return ControlPlaneExitCodes.Success;
    }

    private async Task<int> SandboxRefRemoveAsync(
        ControlPlaneApiClient client,
        ConfigCommandOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var (workspaceId, resolveExit) = await ResolveOptionalWorkspaceIdAsync(client, options.WorkspaceSelector, writeError, cancellationToken).ConfigureAwait(false);
        if (resolveExit != ControlPlaneExitCodes.Success)
        {
            return resolveExit;
        }

        var res = await client.RemoveSandboxRefAsync(workspaceId, options.RefAlias!, cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess || res.Value is null)
        {
            writeError($"[ncf] Error: {res.ErrorMessage}");
            return ControlPlaneExitCodes.RuntimeError;
        }

        writeLine(options.Connection.Json ? ControlPlaneOutputFormatter.FormatJson(res.Value) : res.Value.Message);
        return ControlPlaneExitCodes.Success;
    }

    private async Task<(int? WorkspaceId, int ExitCode)> ResolveOptionalWorkspaceIdAsync(
        ControlPlaneApiClient client,
        string? selector,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (selector is null)
        {
            return (null, ControlPlaneExitCodes.Success);
        }

        if (string.IsNullOrWhiteSpace(selector))
        {
            writeError("[ncf] Error: '--workspace' value cannot be empty.");
            return (null, ControlPlaneExitCodes.UsageError);
        }

        var resolved = await ControlPlaneWorkspaceResolver.ResolveAsync(
            client, selector, _currentDirectory, cancellationToken, allowMissing: false).ConfigureAwait(false);
        if (!resolved.Success || !resolved.WorkspaceId.HasValue)
        {
            writeError($"[ncf] Error: {resolved.ErrorMessage}");
            return (null, resolved.ExitCode);
        }

        return (resolved.WorkspaceId.Value, ControlPlaneExitCodes.Success);
    }
}
