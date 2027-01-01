namespace NightCodeForge.Cli.Commands;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

public class AuditOptions
{
    public string TargetPath { get; set; } = Directory.GetCurrentDirectory();
}

public enum PillarStatus
{
    Healthy, // 🟢
    Warning, // 🟡
    Blocker  // 🔴
}

public record PillarResult(
    string Name,
    PillarStatus Status,
    string Summary,
    IReadOnlyList<string> Details);

public class AuditCommand
{
    private readonly IProcessRunner _processRunner;

    public AuditCommand(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<int> ExecuteAsync(AuditOptions options, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        log ??= Console.WriteLine;
        var rawPath = string.IsNullOrWhiteSpace(options.TargetPath) ? Directory.GetCurrentDirectory() : options.TargetPath;
        var targetDir = Path.GetFullPath(rawPath);

        if (!Directory.Exists(targetDir))
        {
            log($"[ncf] Error: Directory not found: {targetDir}");
            return 2;
        }

        log($"[ncf] Running readiness audit against: {targetDir}\n");

        var results = new List<PillarResult>();

        // Load config if available
        var configPath = Path.Combine(targetDir, ".nightcodeforge", "config.json");
        WorkspaceProjectConfig? config = null;
        string? configParseError = null;
        if (File.Exists(configPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(configPath, cancellationToken);
                config = JsonSerializer.Deserialize<WorkspaceProjectConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception ex)
            {
                configParseError = ex.Message;
            }
        }

        var detectedPreset = CodeStackPresets.Detect(targetDir);

        // Pillar 1: Git Health
        var gitHealth = await AuditGitHealthAsync(targetDir, config, cancellationToken);
        results.Add(gitHealth);

        // Pillar 2: Build Determinism
        var buildDeterminism = await AuditBuildDeterminismAsync(targetDir, config, detectedPreset, cancellationToken);
        results.Add(buildDeterminism);

        // Pillar 3: Test Fast Feedback
        var testFastFeedback = await AuditTestFastFeedbackAsync(targetDir, config, detectedPreset, cancellationToken);
        results.Add(testFastFeedback);

        // Pillar 4: Isolation Readiness
        var isolationReadiness = AuditIsolationReadiness(targetDir);
        results.Add(isolationReadiness);

        // Pillar 5: NCF Configuration
        var ncfConfiguration = AuditNcfConfiguration(targetDir, configPath, config, configParseError);
        results.Add(ncfConfiguration);

        // Determine Overall Status
        var overallStatus = PillarStatus.Healthy;
        if (results.Any(r => r.Status == PillarStatus.Blocker))
        {
            overallStatus = PillarStatus.Blocker;
        }
        else if (results.Any(r => r.Status == PillarStatus.Warning))
        {
            overallStatus = PillarStatus.Warning;
        }

        // Print Console Scorecard
        PrintScorecard(results, overallStatus, log);

        // Write .nightcodeforge/audit-report.md
        var reportDir = Path.Combine(targetDir, ".nightcodeforge");
        if (!Directory.Exists(reportDir))
        {
            Directory.CreateDirectory(reportDir);
        }
        var reportPath = Path.Combine(reportDir, "audit-report.md");
        var reportMarkdown = GenerateMarkdownReport(targetDir, results, overallStatus);
        await File.WriteAllTextAsync(reportPath, reportMarkdown, cancellationToken);
        log($"\n[ncf] Detailed audit scorecard written to: {reportPath}");

        return overallStatus switch
        {
            PillarStatus.Healthy => 0,
            PillarStatus.Warning => 1,
            _ => 2
        };
    }

    private async Task<PillarResult> AuditGitHealthAsync(string targetDir, WorkspaceProjectConfig? config, CancellationToken cancellationToken)
    {
        var details = new List<string>();

        // Check if git repo
        var isGitRepo = Directory.Exists(Path.Combine(targetDir, ".git"));
        if (!isGitRepo)
        {
            var probe = await CliProcessHelper.RunCommandAsync(_processRunner, "git rev-parse --is-inside-work-tree", targetDir, 10, cancellationToken);
            if (probe.ExitCode == 0 && probe.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                isGitRepo = true;
            }
        }

        if (!isGitRepo)
        {
            details.Add("Directory is not a Git repository. Run 'git init'.");
            return new PillarResult("Git Health", PillarStatus.Blocker, "Not a Git repository", details);
        }

        // Check committed HEAD
        var headCheck = await CliProcessHelper.RunCommandAsync(_processRunner, "git rev-parse --verify HEAD", targetDir, 10, cancellationToken);
        if (headCheck.ExitCode != 0)
        {
            details.Add("Repository has no commits (unborn HEAD). Commit your baseline files first.");
            return new PillarResult("Git Health", PillarStatus.Blocker, "Unborn HEAD (no commits)", details);
        }

        // Check current branch
        var branchCheck = await CliProcessHelper.RunCommandAsync(_processRunner, "git branch --show-current", targetDir, 10, cancellationToken);
        var currentBranch = branchCheck.StandardOutput.Trim();

        if (string.IsNullOrWhiteSpace(currentBranch) || currentBranch.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            details.Add("Repository is in a detached HEAD state. Switch to your default branch.");
            return new PillarResult("Git Health", PillarStatus.Blocker, "Detached HEAD", details);
        }

        bool isPrimaryBranch;
        string expectedBranchDesc;
        if (!string.IsNullOrWhiteSpace(config?.BaseBranch))
        {
            isPrimaryBranch = currentBranch.Equals(config.BaseBranch, StringComparison.OrdinalIgnoreCase);
            expectedBranchDesc = $"configured base branch '{config.BaseBranch}'";
        }
        else
        {
            isPrimaryBranch = currentBranch.Equals("main", StringComparison.OrdinalIgnoreCase) ||
                              currentBranch.Equals("master", StringComparison.OrdinalIgnoreCase);
            expectedBranchDesc = "default branch ('main' or 'master')";
        }

        if (!isPrimaryBranch)
        {
            details.Add($"Current branch is '{currentBranch}', expected {expectedBranchDesc}.");
            return new PillarResult("Git Health", PillarStatus.Blocker, $"Not on primary branch ({currentBranch})", details);
        }

        // Check submodules when .gitmodules exists and declares at least one submodule.*.path entry
        GitSubmoduleStatusSummary? submoduleStatus = null;
        var declaredSubmodules = GitSubmoduleHelper.ReadDeclaredSubmodules(targetDir);
        if (declaredSubmodules.Count > 0)
        {
            var submoduleCheck = await CliProcessHelper.RunCommandAsync(
                _processRunner,
                $"git {GitSubmoduleConstants.ConfigFlag} {GitSubmoduleConstants.NoFsMonitorConfigArg} {GitSubmoduleConstants.SubmoduleCommand} {GitSubmoduleConstants.SubmoduleStatusCommand} {GitSubmoduleConstants.RecursiveFlag}",
                targetDir,
                15,
                cancellationToken);

            if (submoduleCheck.ExitCode != 0)
            {
                var err = GitCredentialRedactor.Redact(
                    string.IsNullOrWhiteSpace(submoduleCheck.StandardError) ? submoduleCheck.StandardOutput : submoduleCheck.StandardError).Trim();
                details.Add($"Submodule status check failed (exit code {submoduleCheck.ExitCode}).");
                if (!string.IsNullOrWhiteSpace(err))
                {
                    details.Add($"  {Truncate(err, 300)}");
                }
                details.Add($"Remediation: Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}' to repair submodules.");
                return new PillarResult("Git Health", PillarStatus.Blocker, "Submodule check failed", details);
            }

            submoduleStatus = GitSubmoduleHelper.ParseSubmoduleStatusOutput(submoduleCheck.StandardOutput);

            if (submoduleStatus.ConflictPaths.Count > 0)
            {
                details.Add($"Conflicted submodule(s) detected ({submoduleStatus.ConflictPaths.Count}): {GitCredentialRedactor.Redact(string.Join(", ", submoduleStatus.ConflictPaths))}.");
                details.Add($"Remediation: Resolve submodule merge conflicts, commit the resolution, and run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}'.");
                return new PillarResult("Git Health", PillarStatus.Blocker, "Submodule merge conflicts", details);
            }

            if (submoduleStatus.UninitializedPaths.Count > 0)
            {
                details.Add($"Uninitialized submodule(s) detected ({submoduleStatus.UninitializedPaths.Count}): {GitCredentialRedactor.Redact(string.Join(", ", submoduleStatus.UninitializedPaths))}.");
                details.Add($"Remediation: Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}' before running automated workflows.");
                return new PillarResult("Git Health", PillarStatus.Blocker, "Uninitialized submodules", details);
            }
        }

        // Check clean working tree
        var statusCheck = await CliProcessHelper.RunCommandAsync(_processRunner, "git status --porcelain", targetDir, 10, cancellationToken);
        var modifiedSubmoduleSet = submoduleStatus?.ModifiedOrDirtyPaths.Count > 0
            ? new HashSet<string>(submoduleStatus.ModifiedOrDirtyPaths, StringComparer.OrdinalIgnoreCase)
            : null;

        var dirtyLines = statusCheck.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Where(l => !l.Trim().Replace('\\', '/').EndsWith(".nightcodeforge/audit-report.md", StringComparison.OrdinalIgnoreCase))
            .Where(l => !IsOnlyPointerMismatchedSubmoduleLine(l, declaredSubmodules, modifiedSubmoduleSet))
            .Select(l => l.Trim())
            .ToList();

        if (dirtyLines.Count > 0)
        {
            details.Add($"Working tree is dirty ({dirtyLines.Count} uncommitted or untracked changes).");
            foreach (var line in dirtyLines.Take(5))
            {
                details.Add($"  {line}");
            }
            if (dirtyLines.Count > 5)
            {
                details.Add($"  ... and {dirtyLines.Count - 5} more.");
            }
            if (submoduleStatus?.ModifiedOrDirtyPaths.Count > 0)
            {
                details.Add($"Also detected dirty or pointer-mismatched submodule(s): {GitCredentialRedactor.Redact(string.Join(", ", submoduleStatus.ModifiedOrDirtyPaths))}.");
                details.Add($"Submodule remediation: Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}' or commit the intended submodule pointer change.");
            }
            details.Add("Remediation: Commit or stash baseline changes before running automated workflows.");
            return new PillarResult("Git Health", PillarStatus.Blocker, "Dirty working tree", details);
        }

        if (submoduleStatus?.ModifiedOrDirtyPaths.Count > 0)
        {
            details.Add($"Dirty or pointer-mismatched submodule(s) detected ({submoduleStatus.ModifiedOrDirtyPaths.Count}): {GitCredentialRedactor.Redact(string.Join(", ", submoduleStatus.ModifiedOrDirtyPaths))}.");
            details.Add($"Remediation: Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}' to align with the committed gitlink, or commit the updated submodule pointer so baseline commits stay reproducible.");
            return new PillarResult("Git Health", PillarStatus.Warning, "Submodule pointer mismatch", details);
        }

        var submoduleNote = declaredSubmodules.Count > 0
            ? $" {Math.Max(declaredSubmodules.Count, submoduleStatus?.TotalCount ?? 0)} submodule(s) initialized and aligned."
            : string.Empty;
        details.Add($"Committed HEAD on branch '{currentBranch}'. Clean working tree.{submoduleNote}");
        return new PillarResult("Git Health", PillarStatus.Healthy, $"Clean HEAD on {currentBranch}", details);
    }

    private static bool IsOnlyPointerMismatchedSubmoduleLine(
        string rawPorcelainLine,
        IReadOnlyList<GitSubmoduleEntry> declaredSubmodules,
        HashSet<string>? modifiedSubmoduleSet)
    {
        if (modifiedSubmoduleSet is null || modifiedSubmoduleSet.Count == 0 || rawPorcelainLine.Length < 4)
        {
            return false;
        }

        // Porcelain v1 format: XY <path>; worktree-only submodule drift is " M <path>" (unstaged).
        var indexStatus = rawPorcelainLine[0];
        var worktreeStatus = rawPorcelainLine[1];
        if (indexStatus != ' ' || worktreeStatus != 'M')
        {
            return false;
        }

        var rawPath = rawPorcelainLine[3..].Trim();
        if (rawPath.Length >= 2 && rawPath[0] == '"' && rawPath[^1] == '"')
        {
            rawPath = rawPath[1..^1];
        }

        var path = GitSubmoduleHelper.NormalizeSubmodulePath(rawPath);
        if (modifiedSubmoduleSet.Contains(path))
        {
            return true;
        }

        // When a nested submodule drifts (+), Git reports the enclosing declared submodule as " M <outer>".
        var isDeclaredSubmodule = declaredSubmodules.Any(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
        if (!isDeclaredSubmodule)
        {
            return false;
        }

        var prefix = path + "/";
        return modifiedSubmoduleSet.Any(m => m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<PillarResult> AuditBuildDeterminismAsync(
        string targetDir,
        WorkspaceProjectConfig? config,
        CodeStackPreset? preset,
        CancellationToken cancellationToken)
    {
        var details = new List<string>();
        var buildCommand = config?.BuildCommand ?? preset?.BuildCommand;

        if (string.IsNullOrWhiteSpace(buildCommand))
        {
            details.Add("No build command configured and technology stack could not be determined.");
            return new PillarResult("Build Determinism", PillarStatus.Blocker, "No build command configured", details);
        }

        if (DotNetCliCommandHelper.IsSingleDotNetSubcommand(buildCommand, "build") &&
            !DotNetCliCommandHelper.ContainsOptionBeforeSeparator(buildCommand, "--nologo"))
        {
            buildCommand = DotNetCliCommandHelper.InsertOptionsBeforeSeparator(buildCommand, ["--nologo"]);
        }

        details.Add($"Executing build command: {buildCommand}");
        var timeout = config?.BuildTimeoutSeconds ?? Constants.DefaultCliCommandTimeoutSeconds;
        var dotnetEnv = DotNetCliEnvironmentConstants.CreateHygieneEnvironment();
        var result = await CliProcessHelper.RunCommandAsync(_processRunner, buildCommand, targetDir, timeout, cancellationToken, dotnetEnv);

        if (result.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            var snippet = Truncate(err.Trim(), 400);
            details.Add($"Build failed with exit code {result.ExitCode}.");
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                details.Add(snippet);
            }

            if (err.Contains("MSB1003", StringComparison.OrdinalIgnoreCase) ||
                err.Contains("MSB1011", StringComparison.OrdinalIgnoreCase))
            {
                var discovery = CodeStackPresets.DiscoverDotNetSolutions(targetDir);
                var candidates = discovery.RootSolutions
                    .Concat(discovery.NestedSolutions)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (candidates.Count == 0)
                {
                    candidates = discovery.RootProjects
                        .Concat(discovery.NestedProjects)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                if (candidates.Count > 0)
                {
                    details.Add($"Discovered .NET target(s): {string.Join(", ", candidates)}. Configure an explicit target in .nightcodeforge/config.json (buildCommand, testCommand, formatCommand).");
                }
                else
                {
                    details.Add("Specify the target .slnx/.sln/.csproj in .nightcodeforge/config.json (buildCommand, testCommand, formatCommand).");
                }
            }

            return new PillarResult("Build Determinism", PillarStatus.Blocker, $"Build failed (exit code {result.ExitCode})", details);
        }

        details.Add("CLI build succeeded with non-interactive execution.");
        return new PillarResult("Build Determinism", PillarStatus.Healthy, "Build succeeded", details);
    }

    private async Task<PillarResult> AuditTestFastFeedbackAsync(
        string targetDir,
        WorkspaceProjectConfig? config,
        CodeStackPreset? preset,
        CancellationToken cancellationToken)
    {
        var details = new List<string>();
        var testCommand = config?.TestCommand ?? preset?.TestCommand;

        if (string.IsNullOrWhiteSpace(testCommand))
        {
            details.Add("No test command configured. Fast feedback test suite cannot be verified.");
            return new PillarResult("Test Fast Feedback", PillarStatus.Warning, "No test command configured", details);
        }

        // Apply fast filter for VSTest dotnet test before any '--' RunSettings separator (skip for MTP)
        if (DotNetCliCommandHelper.IsSingleDotNetSubcommand(testCommand, "test") &&
            !DotNetCliCommandHelper.IsDotNetMtpTestCommand(testCommand))
        {
            var optionsToInsert = new List<string>(2);
            if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(testCommand, "--filter"))
            {
                optionsToInsert.Add($"--filter \"{WorkflowDefaults.FastTestCategoryFilter}\"");
            }
            if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(testCommand, "--nologo"))
            {
                optionsToInsert.Add("--nologo");
            }

            if (optionsToInsert.Count > 0)
            {
                testCommand = DotNetCliCommandHelper.InsertOptionsBeforeSeparator(testCommand, optionsToInsert);
            }
        }

        details.Add($"Executing fast test command: {testCommand}");
        var timeout = config?.TestTimeoutSeconds ?? Constants.DefaultCliCommandTimeoutSeconds;
        var dotnetEnv = DotNetCliEnvironmentConstants.CreateHygieneEnvironment();
        var result = await CliProcessHelper.RunCommandAsync(_processRunner, testCommand, targetDir, timeout, cancellationToken, dotnetEnv);

        if (result.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            var snippet = Truncate(err.Trim(), 400);
            details.Add($"Fast test run failed with exit code {result.ExitCode}.");
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                details.Add(snippet);
            }
            return new PillarResult("Test Fast Feedback", PillarStatus.Blocker, $"Test failure (exit code {result.ExitCode})", details);
        }

        // Check if 0 tests were executed across supported frameworks
        var output = result.StandardOutput;
        var isZeroTests = Regex.IsMatch(output, @"total\s*:\s*0\b", RegexOptions.IgnoreCase) ||
                          Regex.IsMatch(output, @"running\s+0\s+tests", RegexOptions.IgnoreCase) ||
                          Regex.IsMatch(output, @"collected\s+0\s+items", RegexOptions.IgnoreCase) ||
                          output.Contains("no tests ran", StringComparison.OrdinalIgnoreCase) ||
                          output.Contains("No test matches the given testcase filter", StringComparison.OrdinalIgnoreCase) ||
                          output.Contains("Aucun test ne correspond au filtre", StringComparison.OrdinalIgnoreCase) ||
                          output.Contains("[no test files]", StringComparison.OrdinalIgnoreCase) ||
                          output.Contains("No tests found", StringComparison.OrdinalIgnoreCase);

        if (isZeroTests)
        {
            details.Add("Test command succeeded, but 0 test cases were executed matching fast filter.");
            return new PillarResult("Test Fast Feedback", PillarStatus.Warning, "0 fast tests executed", details);
        }

        details.Add("Fast unit test suite passed on baseline branch without long-running E2E tests.");
        return new PillarResult("Test Fast Feedback", PillarStatus.Healthy, "Fast tests passing", details);
    }

    private PillarResult AuditIsolationReadiness(string targetDir)
    {
        var details = new List<string>();
        var sourceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".ts", ".js", ".py", ".rs", ".go"
        };

        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".vs", ".nightcodeforge", ".agents", "bin", "obj", "node_modules", "TestResults", "target", "dist", "build", "venv", ".venv", "__pycache__"
        };

        var machinePathRegex = new Regex(@"(?:[a-zA-Z]:[/\\]{1,2}(?:Users|home|root)\b|/(?:Users|home|root)/)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var unmockedNetworkRegex = new Regex(@"(?:new\s+HttpClient\s*\(\)|new\s+TcpClient\s*\(\)|https?://(?!localhost|127\.0\.0\.1|example\.com)[a-zA-Z0-9\-\.]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        var findings = new List<string>();
        var accessIssues = new List<string>();

        try
        {
            CheckGlobalJsonSdkPin(targetDir, findings, accessIssues);
            ScanDirectory(targetDir, targetDir, sourceExtensions, ignoredDirs, machinePathRegex, unmockedNetworkRegex, findings, accessIssues);
        }
        catch (Exception ex)
        {
            details.Add($"Heuristic scan encountered access issue: {ex.Message}");
        }

        if (accessIssues.Count > 0)
        {
            details.Add($"Skipped {accessIssues.Count} unreadable file(s) during isolation scan:");
            foreach (var issue in accessIssues.Take(5))
            {
                details.Add($"  - {issue}");
            }
        }

        if (findings.Count > 0)
        {
            details.Add($"Detected {findings.Count} potential isolation issues (hardcoded machine paths or unmocked network services):");
            foreach (var f in findings.Take(8))
            {
                details.Add($"  - {f}");
            }
            if (findings.Count > 8)
            {
                details.Add($"  ... and {findings.Count - 8} more.");
            }

            var hasWindowsOnlyFinding = findings.Any(f =>
                f.Contains("Targets Windows-only TFM", StringComparison.OrdinalIgnoreCase) ||
                f.Contains("<UseWPF>true</UseWPF>", StringComparison.OrdinalIgnoreCase) ||
                f.Contains("<UseWindowsForms>true</UseWindowsForms>", StringComparison.OrdinalIgnoreCase));

            if (hasWindowsOnlyFinding)
            {
                var discovery = CodeStackPresets.DiscoverDotNetSolutions(targetDir);
                var totalSolutions = discovery.RootSolutions.Count + discovery.NestedSolutions.Count;
                if (totalSolutions > 1)
                {
                    details.Add("Remediation: Multiple .NET solutions detected alongside Windows-only target(s). Run 'ncf init --solution <linux-solution>' to isolate Linux container builds.");
                }
            }

            return new PillarResult("Isolation Readiness", PillarStatus.Warning, $"{findings.Count} potential isolation warnings", details);
        }

        details.Add("No hardcoded machine paths or unmocked external network calls detected in source/test files.");
        return new PillarResult("Isolation Readiness", PillarStatus.Healthy, "No isolation issues detected", details);
    }

    private static void CheckGlobalJsonSdkPin(string targetDir, List<string> findings, List<string> accessIssues)
    {
        var globalJsonPath = Path.Combine(targetDir, "global.json");
        if (!File.Exists(globalJsonPath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(globalJsonPath);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("sdk", out var sdkElement) &&
                sdkElement.ValueKind == JsonValueKind.Object &&
                sdkElement.TryGetProperty("version", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.String)
            {
                var version = versionElement.GetString();
                if (!string.IsNullOrWhiteSpace(version))
                {
                    var rollForward = sdkElement.TryGetProperty("rollForward", out var rfEl) && rfEl.ValueKind == JsonValueKind.String
                        ? rfEl.GetString()
                        : null;
                    findings.Add($"global.json (SDK pin): Pinned .NET SDK version '{version}' (rollForward: '{rollForward ?? "default"}'). Ensure container and WSL host SDKs satisfy this pin.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            accessIssues.Add($"global.json: {ex.Message}");
        }
    }

    private static bool IsDotNetProjectOrPropsFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        if (string.Equals(fileName, "Directory.Build.props", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = Path.GetExtension(fileName);
        return string.Equals(ext, ".csproj", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".fsproj", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".vbproj", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanDotNetProjectCompatibility(
        string filePath,
        string relativePath,
        List<string> findings,
        List<string> accessIssues)
    {
        try
        {
            var content = File.ReadAllText(filePath);
            var stripped = Regex.Replace(content, @"<!--[\s\S]*?-->", string.Empty);

            var windowsTfm = Regex.Match(stripped, @"\bnet\d+(?:\.\d+)?-windows(?:\d+(?:\.\d+)*)?\b", RegexOptions.IgnoreCase);
            if (windowsTfm.Success)
            {
                findings.Add($"{relativePath} (Linux container incompatibility): Targets Windows-only TFM '{windowsTfm.Value}'.");
            }

            if (Regex.IsMatch(stripped, @"<UseWPF>\s*true\s*</UseWPF>", RegexOptions.IgnoreCase))
            {
                findings.Add($"{relativePath} (Linux container incompatibility): Enables <UseWPF>true</UseWPF>, which requires Windows.");
            }

            if (Regex.IsMatch(stripped, @"<UseWindowsForms>\s*true\s*</UseWindowsForms>", RegexOptions.IgnoreCase))
            {
                findings.Add($"{relativePath} (Linux container incompatibility): Enables <UseWindowsForms>true</UseWindowsForms>, which requires Windows.");
            }

            if (Regex.IsMatch(stripped, @"<UseMaui>\s*true\s*</UseMaui>", RegexOptions.IgnoreCase))
            {
                findings.Add($"{relativePath} (Linux container incompatibility): Enables <UseMaui>true</UseMaui>, which is incompatible with standard headless Linux containers.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            accessIssues.Add($"{relativePath}: {ex.Message}");
        }
    }

    private void ScanDirectory(
        string rootDir,
        string currentDir,
        HashSet<string> extensions,
        HashSet<string> ignoredDirs,
        Regex machinePathRegex,
        Regex unmockedNetworkRegex,
        List<string> findings,
        List<string> accessIssues)
    {
        foreach (var file in Directory.EnumerateFiles(currentDir))
        {
            var relativePath = Path.GetRelativePath(rootDir, file);
            if (IsDotNetProjectOrPropsFile(file))
            {
                ScanDotNetProjectCompatibility(file, relativePath, findings, accessIssues);
                continue;
            }

            var ext = Path.GetExtension(file);
            if (!extensions.Contains(ext)) continue;

            var isTestFile = relativePath.Contains("test", StringComparison.OrdinalIgnoreCase) ||
                             relativePath.Contains("spec", StringComparison.OrdinalIgnoreCase);

            try
            {
                var lines = File.ReadAllLines(file);
                bool inBlockComment = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    var trimmed = line.TrimStart();

                    if (inBlockComment)
                    {
                        if (line.Contains("*/"))
                        {
                            inBlockComment = false;
                        }
                        continue;
                    }

                    if (trimmed.StartsWith("/*"))
                    {
                        if (!line.Contains("*/"))
                        {
                            inBlockComment = true;
                        }
                        continue;
                    }

                    // Skip single-line comments in heuristic scan to avoid false positives
                    if (trimmed.StartsWith("//") || trimmed.StartsWith("#") || trimmed.StartsWith("*"))
                    {
                        continue;
                    }

                    // Check hardcoded machine paths in all code
                    if (machinePathRegex.IsMatch(line))
                    {
                        findings.Add($"{relativePath}:{i + 1} (Hardcoded path): {line.Trim()}");
                    }

                    // Check unmocked network in tests
                    if (isTestFile && unmockedNetworkRegex.IsMatch(line))
                    {
                        // Ignore schemas and standard namespace URLs
                        if (line.Contains("schemas.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("json.schemastore.org", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("www.w3.org", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // Check if file or line has Mock or HttpMessageHandler
                        if (!line.Contains("Mock", StringComparison.OrdinalIgnoreCase) &&
                            !line.Contains("HttpMessageHandler", StringComparison.OrdinalIgnoreCase) &&
                            !line.Contains("fake", StringComparison.OrdinalIgnoreCase) &&
                            !line.Contains("stub", StringComparison.OrdinalIgnoreCase))
                        {
                            findings.Add($"{relativePath}:{i + 1} (Unmocked external client/URL): {line.Trim()}");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                accessIssues.Add($"{relativePath}: {ex.Message}");
            }
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(currentDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            accessIssues.Add($"{Path.GetRelativePath(rootDir, currentDir)}: {ex.Message}");
            return;
        }

        foreach (var subDir in subDirs)
        {
            var dirName = Path.GetFileName(subDir);
            if (ignoredDirs.Contains(dirName) || dirName.StartsWith('.')) continue;

            ScanDirectory(rootDir, subDir, extensions, ignoredDirs, machinePathRegex, unmockedNetworkRegex, findings, accessIssues);
        }
    }

    private PillarResult AuditNcfConfiguration(string targetDir, string configPath, WorkspaceProjectConfig? config, string? configParseError = null)
    {
        var details = new List<string>();

        if (!File.Exists(configPath) || config == null)
        {
            if (!string.IsNullOrWhiteSpace(configParseError))
            {
                details.Add($".nightcodeforge/config.json is corrupted or invalid JSON: {configParseError}");
            }
            else
            {
                details.Add(".nightcodeforge/config.json is missing or unparseable. Run 'ncf init' to bootstrap configuration.");
            }
            return new PillarResult("NCF Configuration", PillarStatus.Blocker, "Missing or invalid config.json", details);
        }

        bool hasWarnings = false;

        // Check ncfVersion
        if (string.IsNullOrWhiteSpace(config.NcfVersion) || !config.NcfVersion.Equals(Constants.NcfVersion, StringComparison.OrdinalIgnoreCase))
        {
            details.Add($"Config ncfVersion '{config.NcfVersion ?? "none"}' does not match installed CLI version '{Constants.NcfVersion}'. Run 'ncf init' to re-sync.");
            hasWarnings = true;
        }

        // Check baseBranch
        if (string.IsNullOrWhiteSpace(config.BaseBranch))
        {
            details.Add("Config baseBranch is missing. Run 'ncf init' to configure base branch.");
            hasWarnings = true;
        }

        // Check .gitignore and .editorconfig managed blocks
        var gitignorePath = Path.Combine(targetDir, ".gitignore");
        if (!File.Exists(gitignorePath) || !File.ReadAllText(gitignorePath).Contains(ManagedBlockConstants.Header))
        {
            details.Add(".gitignore is missing or lacks the NightCodeForge managed block. Run 'ncf init' to synchronize.");
            hasWarnings = true;
        }

        var editorconfigPath = Path.Combine(targetDir, ".editorconfig");
        if (!File.Exists(editorconfigPath) || !File.ReadAllText(editorconfigPath).Contains(ManagedBlockConstants.Header))
        {
            details.Add(".editorconfig is missing or lacks the NightCodeForge managed block. Run 'ncf init' to synchronize.");
            hasWarnings = true;
        }

        // Check required skills
        var requiredSkills = SkillsInstaller.GetRequiredSkillNames();
        bool missingSkill = false;

        foreach (var skillName in requiredSkills)
        {
            var skillFile = Path.Combine(targetDir, ".agents", "skills", skillName, "SKILL.md");
            if (!File.Exists(skillFile))
            {
                details.Add($"Required skill '{skillName}' not found in .agents/skills/{skillName}/. Run 'ncf init' to install.");
                missingSkill = true;
            }
            else
            {
                var content = File.ReadAllText(skillFile);
                var match = Regex.Match(content, @"^version:\s*(\d+)", RegexOptions.Multiline);
                var embeddedVer = SkillsInstaller.GetEmbeddedSkillVersion(skillName);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var v))
                {
                    if (v != embeddedVer)
                    {
                        details.Add($"Skill '{skillName}' version {v} drifts from embedded version {embeddedVer}. Run 'ncf init' to re-sync.");
                        hasWarnings = true;
                    }
                }
            }
        }

        if (missingSkill)
        {
            return new PillarResult("NCF Configuration", PillarStatus.Blocker, "Missing packaged skills", details);
        }

        // Check companion tool readiness and skills config
        var stack = config.CodeStack ?? CodeStackPresets.Detect(targetDir)?.Name ?? CodeStack.DotNet;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var toolsDir = Path.Combine(userProfile, ".dotnet", "tools");
        var isDotNet = CodeStack.NormalizeStack(stack) == CodeStack.DotNet;

        var toolNames = isDotNet ? new[] { "csnav", "mdfetch", "codecondenser" } : new[] { "mdfetch" };
        var installedTools = new List<string>();
        var missingTools = new List<string>();

        foreach (var cmd in toolNames)
        {
            if (File.Exists(Path.Combine(toolsDir, cmd)) || File.Exists(Path.Combine(toolsDir, $"{cmd}.exe")))
            {
                installedTools.Add(cmd);
            }
            else
            {
                missingTools.Add(cmd);
            }
        }

        if (missingTools.Count > 0)
        {
            details.Add($"Companion tools missing on host: {string.Join(", ", missingTools)} (auto-installed in container mode or via Sandbox Toolchains).");
        }
        else
        {
            details.Add($"All companion tools installed on host ({string.Join(", ", installedTools)}).");
        }

        if (config.Skills != null)
        {
            if (config.Skills.Enabled == false)
            {
                details.Add("Global skills injection is explicitly disabled in .nightcodeforge/config.json.");
            }
            if (config.Skills.DisabledSkills != null && config.Skills.DisabledSkills.Count > 0)
            {
                details.Add($"Skills excluded in config.json: {string.Join(", ", config.Skills.DisabledSkills)}");
            }
        }

        if (hasWarnings)
        {
            return new PillarResult("NCF Configuration", PillarStatus.Warning, "Configuration or version drift detected", details);
        }

        details.Add($".nightcodeforge/config.json valid (stack: {config.CodeStack}, v{config.NcfVersion}, branch: {config.BaseBranch}). All packaged skills and managed blocks in sync.");
        return new PillarResult("NCF Configuration", PillarStatus.Healthy, "Configuration and skills in sync", details);
    }

    private static void PrintScorecard(List<PillarResult> results, PillarStatus overall, Action<string> log)
    {
        var overallIcon = StatusIcon(overall);
        var overallLabel = overall switch
        {
            PillarStatus.Healthy => "READY (All checks passed)",
            PillarStatus.Warning => "WARNINGS (Advisory issues present)",
            _ => "BLOCKED (Critical issues must be resolved)"
        };

        log("================================================================================");
        log($"  NIGHTCODEFORGE REPOSITORY READINESS SCORECARD — {overallIcon} {overallLabel}");
        log("================================================================================");
        log(string.Format("  {0,-25} {1,-8} {2}", "Pillar", "Status", "Summary"));
        log("  ------------------------------------------------------------------------------");

        foreach (var r in results)
        {
            log(string.Format("  {0,-25} {1,-8} {2}", r.Name, StatusIcon(r.Status), r.Summary));
        }

        log("================================================================================");

        var nonGreen = results.Where(r => r.Status != PillarStatus.Healthy).ToList();
        if (nonGreen.Count > 0)
        {
            log("\nRemediation Details:");
            foreach (var r in nonGreen)
            {
                log($"\n[{StatusIcon(r.Status)}] {r.Name}:");
                foreach (var d in r.Details)
                {
                    log($"  {d}");
                }
            }
            log("\nTip: Run 'ncf-project-readiness' skill in your AI assistant to guide remediation.");
        }
    }

    private static string GenerateMarkdownReport(string targetDir, List<PillarResult> results, PillarStatus overall)
    {
        var sb = new StringBuilder();
        var overallIcon = StatusIcon(overall);
        var overallText = overall switch
        {
            PillarStatus.Healthy => "🟢 Healthy (Ready for automated workflows)",
            PillarStatus.Warning => "🟡 Warnings (Advisory items detected)",
            _ => "🔴 Blockers (Must be resolved before running agents)"
        };

        sb.AppendLine("# 🌙 NightCodeForge Repository Readiness Audit Report");
        sb.AppendLine();
        sb.AppendLine($"> **Audit Date:** {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC  ");
        sb.AppendLine($"> **CLI Version:** v{Constants.NcfVersion}  ");
        sb.AppendLine($"> **Target Repository:** `{targetDir}`  ");
        sb.AppendLine($"> **Overall Status:** {overallText}");
        sb.AppendLine();
        sb.AppendLine("## Summary Scorecard");
        sb.AppendLine();
        sb.AppendLine("| Pillar | Status | Summary |");
        sb.AppendLine("| :--- | :---: | :--- |");

        foreach (var r in results)
        {
            sb.AppendLine($"| **{r.Name}** | {StatusIcon(r.Status)} | {r.Summary} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Detailed Pillar Findings & Remediation Guidance");
        sb.AppendLine();

        int index = 1;
        foreach (var r in results)
        {
            sb.AppendLine($"### {index++}. {r.Name} ({StatusIcon(r.Status)})");
            sb.AppendLine();
            sb.AppendLine($"- **Status Summary:** {r.Summary}");
            if (r.Details.Count > 0)
            {
                sb.AppendLine("- **Diagnostic Findings:**");
                foreach (var d in r.Details)
                {
                    sb.AppendLine($"  - {d}");
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("*This report was deterministically generated by `ncf audit`. For interactive step-by-step remediation of warnings or blockers, load the `ncf-project-readiness` skill in your AI assistant.*");

        return sb.ToString().Replace("\r\n", "\n");
    }

    private static string StatusIcon(PillarStatus status) => status switch
    {
        PillarStatus.Healthy => "🟢",
        PillarStatus.Warning => "🟡",
        _ => "🔴"
    };

    private static bool IsDotNetSubcommand(string commandLine, string subcommand)
    {
        var trimmed = commandLine.TrimStart();
        var prefix = $"dotnet {subcommand}";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               (trimmed.Length == prefix.Length || char.IsWhiteSpace(trimmed[prefix.Length]));
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;
        return text.Substring(0, maxLength) + "...";
    }
}
