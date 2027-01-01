namespace NightCodeForge.Cli.Commands;

using System.Text.Json;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

public class InitOptions
{
    public string TargetPath { get; set; } = Directory.GetCurrentDirectory();
    public bool DryRun { get; set; }
    public bool SkipFormat { get; set; }
    public string? Stack { get; set; }
    public string? Solution { get; set; }
    public bool AllowNoTests { get; set; }
}

public class InitCommand
{
    private const string DotNetRestoreCommand = "dotnet restore";
    private const string DotNetFormatNoRestoreCommand = "dotnet format --no-restore";
    private static readonly HashSet<string> AllowedSolutionExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".slnx", ".sln", ".csproj", ".fsproj"
    };

    private readonly IProcessRunner _processRunner;

    public InitCommand(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<int> ExecuteAsync(InitOptions options, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        log ??= Console.WriteLine;
        var rawPath = string.IsNullOrWhiteSpace(options.TargetPath) ? Directory.GetCurrentDirectory() : options.TargetPath;
        var targetDir = Path.GetFullPath(rawPath);

        if (!Directory.Exists(targetDir))
        {
            log($"[ncf] Error: Directory not found: {targetDir}");
            return 2;
        }

        // 1. Git repository check
        var isGitRepo = Directory.Exists(Path.Combine(targetDir, ".git"));
        if (!isGitRepo)
        {
            var gitCheck = await CliProcessHelper.RunCommandAsync(_processRunner, "git rev-parse --is-inside-work-tree", targetDir, 10, cancellationToken);
            if (gitCheck.ExitCode == 0 && gitCheck.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                isGitRepo = true;
            }
        }

        if (!isGitRepo)
        {
            log("[ncf] Error: Target directory is not a Git repository. Run 'git init' before initializing NightCodeForge.");
            return 2;
        }

        // 2. Explicit --solution/--target validation (before stack detection/mutation)
        string? explicitRelativeTarget = null;
        if (!string.IsNullOrWhiteSpace(options.Solution))
        {
            if (!TryValidateExplicitSolutionTarget(targetDir, options.Solution, out explicitRelativeTarget, out var targetError))
            {
                log($"[ncf] Error: {targetError}");
                return 2;
            }
        }

        // 3. Stack detection
        CodeStackPreset? preset = null;
        if (!string.IsNullOrWhiteSpace(options.Stack))
        {
            if (!CodeStackPresets.TryResolve(options.Stack, out preset) || preset == null)
            {
                log($"[ncf] Error: Unknown tech stack '{options.Stack}'. Supported stacks: dotnet, node, python, rust, go.");
                return 2;
            }

            if (explicitRelativeTarget != null && preset.Name != CodeStack.DotNet)
            {
                log($"[ncf] Error: '--solution'/'--target' is only supported for the 'dotnet' stack (got '{preset.Name}').");
                return 2;
            }

            if (preset.Name == CodeStack.DotNet && explicitRelativeTarget == null)
            {
                preset = CodeStackPresets.ApplyDotNetSolutionTarget(preset, targetDir);
            }
        }
        else if (explicitRelativeTarget != null)
        {
            preset = CodeStackPresets.DotNet;
        }
        else
        {
            preset = CodeStackPresets.Detect(targetDir);
            if (preset == null)
            {
                log("[ncf] Error: Could not automatically detect project technology stack.\nPlease specify --stack <dotnet|node|python|rust|go>.");
                return 2;
            }
        }

        if (explicitRelativeTarget != null)
        {
            preset = CodeStackPresets.ApplyExplicitDotNetTarget(preset, explicitRelativeTarget);
            log($"[ncf] Targeting explicit .NET solution/project: {explicitRelativeTarget}");
        }

        log($"[ncf] Detected technology stack: {preset.Name}");

        if (preset.Name == CodeStack.DotNet && explicitRelativeTarget == null)
        {
            var discovery = CodeStackPresets.DiscoverDotNetSolutions(targetDir);
            if (discovery.RootSolutions.Count > 1)
            {
                log($"[ncf] Warning: Multiple root .NET solutions found ({string.Join(", ", discovery.RootSolutions)}). Configure explicit buildCommand/testCommand/formatCommand targets in .nightcodeforge/config.json.");
            }
            else if (discovery.RootSolutions.Count == 0 && discovery.RootProjects.Count == 0 && discovery.NestedSolutions.Count > 1)
            {
                log($"[ncf] Warning: Multiple nested .NET solutions found ({string.Join(", ", discovery.NestedSolutions)}). Configure explicit buildCommand/testCommand/formatCommand targets in .nightcodeforge/config.json.");
            }
            else if (discovery.RootSolutions.Count == 0 && discovery.RootProjects.Count == 0 && discovery.NestedSolutions.Count == 0 && discovery.NestedProjects.Count > 1)
            {
                log($"[ncf] Warning: Multiple nested .NET projects found ({string.Join(", ", discovery.NestedProjects)}). Configure explicit buildCommand/testCommand/formatCommand targets in .nightcodeforge/config.json.");
            }
        }

        // 3. Resolve Git base branch
        var branchResult = await CliProcessHelper.RunCommandAsync(_processRunner, "git branch --show-current", targetDir, 10, cancellationToken);
        var baseBranch = branchResult.StandardOutput.Trim();
        if (string.IsNullOrWhiteSpace(baseBranch) || baseBranch.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            // Check if master exists, otherwise default to main
            var masterCheck = await CliProcessHelper.RunCommandAsync(_processRunner, "git rev-parse --verify master", targetDir, 10, cancellationToken);
            baseBranch = masterCheck.ExitCode == 0 ? "master" : "main";
        }
        log($"[ncf] Resolved base branch: {baseBranch}");

        // 4. Update .gitignore
        var gitignorePath = Path.Combine(targetDir, ".gitignore");
        var existingGitignore = File.Exists(gitignorePath) ? await File.ReadAllTextAsync(gitignorePath, cancellationToken) : null;
        var updatedGitignore = GitignorePreparer.Prepare(existingGitignore);

        if (options.DryRun)
        {
            log("[dry-run] Would update .gitignore with managed block");
        }
        else
        {
            await File.WriteAllTextAsync(gitignorePath, updatedGitignore, cancellationToken);
            if (existingGitignore != null && string.Equals(existingGitignore.Replace("\r\n", "\n"), updatedGitignore, StringComparison.Ordinal))
            {
                log("[ncf] .gitignore is already up to date.");
            }
            else
            {
                log("[ncf] .gitignore updated with managed block.");
            }
        }

        // 5. Update .editorconfig
        var editorconfigPath = Path.Combine(targetDir, ".editorconfig");
        var existingEditorconfig = File.Exists(editorconfigPath) ? await File.ReadAllTextAsync(editorconfigPath, cancellationToken) : null;
        var updatedEditorconfig = EditorConfigPreparer.Prepare(existingEditorconfig);

        if (options.DryRun)
        {
            log("[dry-run] Would update .editorconfig with managed block");
        }
        else
        {
            await File.WriteAllTextAsync(editorconfigPath, updatedEditorconfig, cancellationToken);
            if (existingEditorconfig != null && string.Equals(existingEditorconfig.Replace("\r\n", "\n"), updatedEditorconfig, StringComparison.Ordinal))
            {
                log("[ncf] .editorconfig is already up to date.");
            }
            else
            {
                log("[ncf] .editorconfig updated with managed block (LF, utf-8, indent).");
            }
        }

        // 6. Install packaged skills
        SkillsInstaller.InstallSkills(targetDir, options.DryRun, log);

        // 7. Bootstrap .nightcodeforge/config.json
        var hasExplicitTarget = explicitRelativeTarget != null;
        bool? allowNoTestsOverride = options.AllowNoTests ? true : null;
        ConfigBootstrapper.BootstrapConfig(
            targetDir,
            preset,
            baseBranch,
            options.DryRun,
            log,
            overwriteCommands: hasExplicitTarget,
            allowNoTests: allowNoTestsOverride);

        // 8. Initial format pass
        var effectiveFormatCommand = ResolveEffectiveFormatCommand(targetDir, preset);
        var isSingleDotNetFormat = DotNetCliCommandHelper.IsSingleDotNetSubcommand(effectiveFormatCommand, "format");
        var dotnetRestoreCmd = isSingleDotNetFormat ? ResolveDotNetRestoreCommand(effectiveFormatCommand) : null;
        var dotnetFormatCmd = isSingleDotNetFormat ? ResolveDotNetFormatNoRestoreCommand(effectiveFormatCommand) : null;
        var hygieneEnv = (preset.Name == CodeStack.DotNet || isSingleDotNetFormat)
            ? DotNetCliEnvironmentConstants.CreateHygieneEnvironment()
            : null;

        if (options.DryRun)
        {
            if (options.SkipFormat)
            {
                log("[dry-run] Would skip initial format pass (--skip-format specified).");
            }
            else if (string.IsNullOrWhiteSpace(effectiveFormatCommand))
            {
                log("[dry-run] Would skip initial format pass (no format command configured).");
            }
            else if (isSingleDotNetFormat)
            {
                log($"[dry-run] Would run initial restore command: {dotnetRestoreCmd}");
                log($"[dry-run] Would run initial format command: {dotnetFormatCmd}");
            }
            else
            {
                log($"[dry-run] Would run initial format command: {effectiveFormatCommand}");
            }
        }
        else if (options.SkipFormat)
        {
            log("[ncf] Skipping initial format pass (--skip-format specified).");
        }
        else if (string.IsNullOrWhiteSpace(effectiveFormatCommand))
        {
            log("[ncf] Skipping initial format pass (no format command configured).");
        }
        else if (isSingleDotNetFormat)
        {
            log($"[ncf] Restoring .NET dependencies ({dotnetRestoreCmd})...");
            var restoreResult = await CliProcessHelper.RunCommandAsync(_processRunner, dotnetRestoreCmd!, targetDir, Constants.DefaultCliCommandTimeoutSeconds, cancellationToken, hygieneEnv);
            if (restoreResult.ExitCode != 0)
            {
                log($"[ncf] Warning: Initial dotnet restore exited with code {restoreResult.ExitCode}. Skipping initial format pass.");
            }
            else
            {
                log($"[ncf] Running initial format pass ({dotnetFormatCmd})...");
                var formatResult = await CliProcessHelper.RunCommandAsync(_processRunner, dotnetFormatCmd!, targetDir, Constants.DefaultCliCommandTimeoutSeconds, cancellationToken, hygieneEnv);
                if (formatResult.ExitCode == 0)
                {
                    log("[ncf] Initial format pass succeeded.");
                }
                else
                {
                    log($"[ncf] Warning: Initial format command exited with code {formatResult.ExitCode}.");
                }
            }
        }
        else
        {
            log($"[ncf] Running initial format pass ({effectiveFormatCommand})...");
            var formatResult = await CliProcessHelper.RunCommandAsync(_processRunner, effectiveFormatCommand, targetDir, Constants.DefaultCliCommandTimeoutSeconds, cancellationToken, hygieneEnv);
            if (formatResult.ExitCode == 0)
            {
                log("[ncf] Initial format pass succeeded.");
            }
            else
            {
                log($"[ncf] Warning: Initial format command exited with code {formatResult.ExitCode}.");
            }
        }

        log("[ncf] Initialization complete! Run 'ncf audit' to verify repository readiness.");
        return 0;
    }

    internal static bool TryValidateExplicitSolutionTarget(
        string targetDir,
        string rawTarget,
        out string normalizedRelativePath,
        out string error)
    {
        normalizedRelativePath = string.Empty;
        error = string.Empty;

        var trimmed = rawTarget.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "Explicit '--solution'/'--target' path cannot be empty.";
            return false;
        }

        if (Path.IsPathRooted(trimmed))
        {
            error = $"Explicit '--solution'/'--target' path '{trimmed}' must be relative to the repository root.";
            return false;
        }

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            error = $"Explicit '--solution'/'--target' path '{trimmed}' must not contain path traversal ('..').";
            return false;
        }

        var ext = Path.GetExtension(trimmed);
        if (!AllowedSolutionExtensions.Contains(ext))
        {
            error = $"Unsupported target extension '{ext}' for '{trimmed}'. Expected one of: .slnx, .sln, .csproj, .fsproj.";
            return false;
        }

        var canonicalRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(Path.Combine(targetDir, trimmed));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(canonicalRoot, comparison))
        {
            error = $"Explicit '--solution'/'--target' path '{trimmed}' resolves outside the repository root.";
            return false;
        }

        if (!File.Exists(fullCandidate))
        {
            error = $"Target file '{trimmed}' was not found inside '{targetDir}'.";
            return false;
        }

        normalizedRelativePath = Path.GetRelativePath(targetDir, fullCandidate).Replace('\\', '/');
        return true;
    }

    internal static string? ResolveEffectiveFormatCommand(string targetDir, CodeStackPreset preset)
    {
        var configPath = Path.Combine(targetDir, ".nightcodeforge", "config.json");
        if (File.Exists(configPath))
        {
            try
            {
                var json = File.ReadAllText(configPath);
                var existingConfig = JsonSerializer.Deserialize<WorkspaceProjectConfig>(
                    json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (existingConfig?.FormatCommand != null)
                {
                    return existingConfig.FormatCommand;
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Existing .nightcodeforge/config.json is corrupted or invalid JSON: {ex.Message}", ex);
            }
        }

        return preset.FormatCommand;
    }

    internal static string ResolveDotNetRestoreCommand(CodeStackPreset preset) =>
        ResolveDotNetRestoreCommand(preset.FormatCommand);

    internal static string ResolveDotNetRestoreCommand(string? formatCommand)
    {
        var target = ExtractFormatTarget(formatCommand);
        return string.IsNullOrWhiteSpace(target)
            ? DotNetRestoreCommand
            : $"{DotNetRestoreCommand} {target}";
    }

    private static string ResolveDotNetFormatNoRestoreCommand(string? formatCommand)
    {
        if (string.IsNullOrWhiteSpace(formatCommand) ||
            !DotNetCliCommandHelper.IsSingleDotNetSubcommand(formatCommand, "format"))
        {
            return DotNetFormatNoRestoreCommand;
        }

        return DotNetCliCommandHelper.ContainsOptionBeforeSeparator(formatCommand, "--no-restore")
            ? formatCommand.Trim()
            : DotNetCliCommandHelper.InsertOptionsBeforeSeparator(formatCommand, ["--no-restore"]);
    }

    internal static string? ExtractFormatTarget(string? formatCommand)
    {
        if (string.IsNullOrWhiteSpace(formatCommand) ||
            !DotNetCliCommandHelper.IsSingleDotNetSubcommand(formatCommand, "format"))
        {
            return null;
        }

        const string prefix = "dotnet format";
        var remainder = formatCommand.Trim()[prefix.Length..].TrimStart();
        if (string.IsNullOrEmpty(remainder))
        {
            return null;
        }

        int i = 0;
        bool inDoubleQuote = false;
        bool inSingleQuote = false;
        while (i < remainder.Length)
        {
            var ch = remainder[i];
            if (inDoubleQuote)
            {
                if (ch == '\\' && i + 1 < remainder.Length && remainder[i + 1] is '"' or '\\')
                {
                    i += 2;
                    continue;
                }

                if (ch == '"')
                {
                    inDoubleQuote = false;
                }

                i++;
                continue;
            }

            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    inSingleQuote = false;
                }

                i++;
                continue;
            }

            if (ch == '"')
            {
                inDoubleQuote = true;
                i++;
                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                break;
            }

            i++;
        }

        var token = remainder[..i];
        return string.IsNullOrWhiteSpace(token) || token.StartsWith('-')
            ? null
            : token;
    }
}
