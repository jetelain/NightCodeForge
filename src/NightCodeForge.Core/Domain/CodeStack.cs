using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Domain;

/// <summary>
/// Predefined command and toolset presets for standard technology stacks.
/// </summary>
public record CodeStackPreset(
    string Name,
    string BuildCommand,
    string TestCommand,
    string? FormatCommand = null,
    string? SastCommand = null,
    string? CoverageCommand = null,
    string? DisplayName = null,
    IReadOnlyList<string>? DefaultSkills = null)
{
    public IReadOnlyList<string> DefaultSkills { get; init; } = DefaultSkills ?? Array.Empty<string>();
}

/// <summary>
/// Discovered .NET solution and project files relative to a repository root.
/// </summary>
public sealed record DotNetSolutionDiscoveryResult(
    IReadOnlyList<string> RootSolutions,
    IReadOnlyList<string> NestedSolutions,
    IReadOnlyList<string> RootProjects,
    IReadOnlyList<string> NestedProjects);

/// <summary>
/// Project-level configuration discovered from .nightcodeforge/config.json or nightcodeforge.json.
/// </summary>
public class WorkspaceProjectConfig
{
    public string? CodeStack { get; set; }
    public string? BuildCommand { get; set; }
    public string? TestCommand { get; set; }
    public string? FormatCommand { get; set; }
    public string? SastCommand { get; set; }
    public bool? SastEnabled { get; set; }
    public string? SastFailSeverity { get; set; }
    public List<string>? SastIgnoreRules { get; set; }
    public List<string>? SastIgnoreGlobs { get; set; }
    public bool? SastAllowMissingTool { get; set; }
    public int? SastTimeoutSeconds { get; set; }
    public string? CoverageCommand { get; set; }
    public int? BuildTimeoutSeconds { get; set; }
    public int? TestTimeoutSeconds { get; set; }
    public bool? AllowNoTests { get; set; }
    public bool? IgnoreFormatFailures { get; set; }
    public string? NcfVersion { get; set; }
    public string? BaseBranch { get; set; }
    public string? ParseWarning { get; set; }
    public WorkspaceSkillsConfig? Skills { get; set; }
    public WorkspaceContainerConfig? Container { get; set; }
}

/// <summary>
/// Optional container toolchain and image composition settings in <c>.nightcodeforge/config.json</c>.
/// </summary>
public class WorkspaceContainerConfig
{
    /// <summary>Explicit stack layers to compose (e.g. ["dotnet", "node"]).</summary>
    public List<string>? Stacks { get; set; }

    /// <summary>Optional SDK version overrides per stack (e.g. {"dotnet": "9.0", "node": "20"}).</summary>
    public Dictionary<string, string>? SdkVersions { get; set; }

    /// <summary>Optional .NET workloads installed into the container image at build time (e.g. ["maui-android"]).</summary>
    public List<string>? DotnetWorkloads { get; set; }

    /// <summary>Explicitly include Playwright OS shared library dependencies in the image.</summary>
    public bool? IncludePlaywrightDeps { get; set; }

    /// <summary>Explicitly mount the architecture-qualified Android SDK named volume.</summary>
    public bool? IncludeAndroidSdk { get; set; }

    /// <summary>Optional Android SDK API platform levels to install (e.g. ["android-36"] or ["35", "36"]).</summary>
    public List<string>? AndroidApiLevels { get; set; }

    /// <summary>Optional OCI platform override (e.g. "linux/amd64") for build and run.</summary>
    public string? Platform { get; set; }

    /// <summary>Optional relative path to a custom Dockerfile (defaults to probing .nightcodeforge/Dockerfile).</summary>
    public string? CustomDockerfile { get; set; }
}

public class WorkspaceSkillsConfig
{
    /// <summary>Master switch for global skills injection. Default: true when omitted.</summary>
    public bool? Enabled { get; set; }

    /// <summary>List of skill identifiers explicitly disabled for this repository.</summary>
    public List<string>? DisabledSkills { get; set; }
}

/// <summary>
/// Constants and normalization helper for supported technology stacks.
/// </summary>
public static class CodeStack
{
    public const string DotNet = "dotnet";
    public const string Node = "node";
    public const string Python = "python";
    public const string Rust = "rust";
    public const string Go = "go";
    public const string Jvm = "jvm";
    public const string Universal = "universal";

    public static readonly IReadOnlyList<string> All = new[]
    {
        DotNet,
        Node,
        Python,
        Rust,
        Go,
        Jvm,
        Universal
    };

    /// <summary>
    /// Normalizes a tech stack identifier or common alias (e.g. "csharp", "ts", "py", "java")
    /// to standard stack constants. Defaults to Universal if null or unrecognized.
    /// </summary>
    public static string NormalizeStack(string? stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return Universal;
        return stack.Trim().ToLowerInvariant() switch
        {
            "dotnet" or "csharp" or "c#" or "cs" or "fsharp" or "fs" or ".net" => DotNet,
            "node" or "npm" or "typescript" or "javascript" or "ts" or "js" => Node,
            "python" or "py" => Python,
            "rust" or "cargo" or "rs" => Rust,
            "go" or "golang" => Go,
            "java" or "jvm" or "kotlin" or "maven" or "gradle" => Jvm,
            "universal" => Universal,
            var other => other
        };
    }
}

public static class CodeStackPresets
{
    public static readonly CodeStackPreset DotNet = new(
        Name: CodeStack.DotNet,
        BuildCommand: DeterministicStageConstants.DefaultBuildCommand,
        TestCommand: DeterministicStageConstants.DefaultTestCommand,
        FormatCommand: "dotnet format",
        SastCommand: null,
        CoverageCommand: WorkflowDefaults.DefaultCoverageTestCommand,
        DisplayName: ".NET / C#",
        DefaultSkills: new[] { "csharp-nav", "codecondenser", "mdfetch" });

    public static readonly CodeStackPreset Node = new(
        Name: CodeStack.Node,
        BuildCommand: "npm run build",
        TestCommand: "npm test",
        FormatCommand: null,
        SastCommand: null,
        CoverageCommand: "npm test -- --coverage",
        DisplayName: "Node.js / TypeScript",
        DefaultSkills: new[] { "mdfetch" });

    public static readonly CodeStackPreset Python = new(
        Name: CodeStack.Python,
        BuildCommand: "python -m py_compile",
        TestCommand: "pytest",
        FormatCommand: "ruff format .",
        SastCommand: null,
        CoverageCommand: "pytest --cov",
        DisplayName: "Python",
        DefaultSkills: new[] { "mdfetch" });

    public static readonly CodeStackPreset Rust = new(
        Name: CodeStack.Rust,
        BuildCommand: "cargo build",
        TestCommand: "cargo test",
        FormatCommand: "cargo fmt",
        SastCommand: null,
        CoverageCommand: "cargo tarpaulin",
        DisplayName: "Rust",
        DefaultSkills: new[] { "mdfetch" });

    public static readonly CodeStackPreset Go = new(
        Name: CodeStack.Go,
        BuildCommand: "go build ./...",
        TestCommand: "go test ./...",
        FormatCommand: "gofmt -w .",
        SastCommand: null,
        CoverageCommand: "go test -coverprofile=coverage.out ./...",
        DisplayName: "Go",
        DefaultSkills: new[] { "mdfetch" });

    public static readonly CodeStackPreset Jvm = new(
        Name: CodeStack.Jvm,
        BuildCommand: "mvn -B compile",
        TestCommand: "mvn -B test",
        FormatCommand: null,
        SastCommand: null,
        CoverageCommand: "mvn -B test",
        DisplayName: "Java / JVM",
        DefaultSkills: new[] { "mdfetch" });

    /// <summary>
    /// Attempts to resolve a CodeStackPreset by name or alias without silent fallback.
    /// </summary>
    public static bool TryResolve(string? stackName, out CodeStackPreset? preset)
    {
        var normalized = CodeStack.NormalizeStack(stackName);
        switch (normalized)
        {
            case CodeStack.DotNet:
                preset = DotNet;
                return true;
            case CodeStack.Node:
                preset = Node;
                return true;
            case CodeStack.Python:
                preset = Python;
                return true;
            case CodeStack.Rust:
                preset = Rust;
                return true;
            case CodeStack.Go:
                preset = Go;
                return true;
            case CodeStack.Jvm:
                preset = Jvm;
                return true;
            default:
                preset = null;
                return false;
        }
    }

    /// <summary>
    /// Resolves active preset from a stack name or alias. Defaults to DotNet if unresolved.
    /// </summary>
    public static CodeStackPreset Resolve(string? stackName)
    {
        if (TryResolve(stackName, out var preset) && preset != null)
        {
            return preset;
        }

        return DotNet;
    }

    private const int StackDetectMaxDepth = 4;

    /// <summary>
    /// Deterministically detects the technology stack preset of a repository by inspecting
    /// marker files at the root level and subdirectories (up to 4 levels deep, breadth-first).
    /// Returns null if undetectable (fail-fast, no silent fallback).
    /// </summary>
    public static CodeStackPreset? Detect(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return null;
        }

        // Breadth-first scan up to StackDetectMaxDepth so shallower markers take priority.
        try
        {
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((directoryPath, 0));

            while (queue.Count > 0)
            {
                var (currentDir, depth) = queue.Dequeue();
                var match = CheckDirectoryMarkers(currentDir);
                if (match != null)
                {
                    return FinalizeDetectedPreset(match, directoryPath);
                }

                if (depth < StackDetectMaxDepth)
                {
                    foreach (var subDir in EnumerateEligibleDirectories(currentDir))
                    {
                        queue.Enqueue((subDir, depth + 1));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Directory permission or path access errors treated as undetectable
        }

        return null;
    }

    private static CodeStackPreset FinalizeDetectedPreset(CodeStackPreset preset, string directoryPath) =>
        preset.Name == CodeStack.DotNet
            ? ApplyDotNetSolutionTarget(preset, directoryPath)
            : preset;

    /// <summary>
    /// Discovers root and nested (up to 2 levels deep) <c>.slnx</c>/<c>.sln</c> solutions and <c>.csproj</c>/<c>.fsproj</c> project files.
    /// </summary>
    public static DotNetSolutionDiscoveryResult DiscoverDotNetSolutions(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return new DotNetSolutionDiscoveryResult([], [], [], []);
        }

        var rootSolutions = EnumerateSolutionFiles(directoryPath, directoryPath);
        var rootProjects = EnumerateProjectFiles(directoryPath, directoryPath);
        var nestedSolutions = new List<string>();
        var nestedProjects = new List<string>();

        try
        {
            var firstLevelDirs = EnumerateEligibleDirectories(directoryPath).ToList();
            foreach (var subDir in firstLevelDirs)
            {
                nestedSolutions.AddRange(EnumerateSolutionFiles(directoryPath, subDir));
                nestedProjects.AddRange(EnumerateProjectFiles(directoryPath, subDir));
            }

            foreach (var subDir in firstLevelDirs)
            {
                foreach (var secondLevelDir in EnumerateEligibleDirectories(subDir))
                {
                    nestedSolutions.AddRange(EnumerateSolutionFiles(directoryPath, secondLevelDir));
                    nestedProjects.AddRange(EnumerateProjectFiles(directoryPath, secondLevelDir));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Directory permission or path access errors treated as empty nested discovery
        }

        nestedSolutions = nestedSolutions
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        nestedProjects = nestedProjects
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DotNetSolutionDiscoveryResult(rootSolutions, nestedSolutions, rootProjects, nestedProjects);
    }

    /// <summary>
    /// When a repository has no root solution/project and exactly one nested <c>.slnx</c>/<c>.sln</c>
    /// (or no nested solutions and exactly one nested <c>.csproj</c>/<c>.fsproj</c>),
    /// targets all .NET commands directly at that path to avoid <c>MSB1003</c>.
    /// </summary>
    public static CodeStackPreset ApplyDotNetSolutionTarget(CodeStackPreset preset, string directoryPath)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (preset.Name != CodeStack.DotNet)
        {
            return preset;
        }

        var discovery = DiscoverDotNetSolutions(directoryPath);
        string? singleTarget = null;
        if (discovery.RootSolutions.Count == 0 && discovery.RootProjects.Count == 0)
        {
            if (discovery.NestedSolutions.Count == 1)
            {
                singleTarget = discovery.NestedSolutions[0];
            }
            else if (discovery.NestedSolutions.Count == 0 && discovery.NestedProjects.Count == 1)
            {
                singleTarget = discovery.NestedProjects[0];
            }
        }

        if (!string.IsNullOrWhiteSpace(singleTarget))
        {
            return ApplyExplicitDotNetTarget(preset, singleTarget);
        }

        return preset;
    }

    /// <summary>
    /// Targets all .NET build, test, format, and coverage commands explicitly at <paramref name="relativeTargetPath"/>.
    /// </summary>
    public static CodeStackPreset ApplyExplicitDotNetTarget(CodeStackPreset preset, string relativeTargetPath)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(relativeTargetPath))
        {
            throw new ArgumentException("Target path cannot be empty.", nameof(relativeTargetPath));
        }

        var normalizedRelative = relativeTargetPath.Trim().Replace('\\', '/');
        var target = DotNetCliCommandHelper.FormatPathArgument(normalizedRelative);
        return preset with
        {
            BuildCommand = $"dotnet build {target} --no-incremental",
            TestCommand = $"dotnet test {target} --no-build",
            FormatCommand = $"dotnet format {target}",
            CoverageCommand = $"dotnet test {target} --no-build --collect:\"XPlat Code Coverage\" --logger trx"
        };
    }

    private static IReadOnlyList<string> EnumerateSolutionFiles(string rootDir, string searchDir) =>
        EnumerateRelativeFiles(rootDir, searchDir, "*.slnx", "*.sln");

    private static IReadOnlyList<string> EnumerateProjectFiles(string rootDir, string searchDir) =>
        EnumerateRelativeFiles(rootDir, searchDir, "*.csproj", "*.fsproj");

    private static IReadOnlyList<string> EnumerateRelativeFiles(
        string rootDir,
        string searchDir,
        string primaryPattern,
        string secondaryPattern)
    {
        try
        {
            return Directory.EnumerateFiles(searchDir, primaryPattern)
                .Concat(Directory.EnumerateFiles(searchDir, secondaryPattern))
                .Select(p => Path.GetRelativePath(rootDir, p).Replace('\\', '/'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> EnumerateEligibleDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).Where(subDir =>
            {
                var name = Path.GetFileName(subDir);
                return !name.StartsWith('.') &&
                       !name.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("obj", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("TestResults", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("target", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("dist", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("build", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("venv", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Empty<string>();
        }
    }

    private static CodeStackPreset? CheckDirectoryMarkers(string dir)
    {
        try
        {
            if (HasDotNetFiles(dir)) return DotNet;
            if (File.Exists(Path.Combine(dir, "Cargo.toml"))) return Rust;
            if (File.Exists(Path.Combine(dir, "go.mod"))) return Go;
            if (File.Exists(Path.Combine(dir, "pom.xml")) ||
                File.Exists(Path.Combine(dir, "build.gradle")) ||
                File.Exists(Path.Combine(dir, "build.gradle.kts"))) return Jvm;
            if (File.Exists(Path.Combine(dir, "package.json"))) return Node;
            if (File.Exists(Path.Combine(dir, "pyproject.toml")) ||
                File.Exists(Path.Combine(dir, "setup.py")) ||
                File.Exists(Path.Combine(dir, "requirements.txt"))) return Python;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore access errors
        }

        return null;
    }

    private static bool HasDotNetFiles(string path)
    {
        try
        {
            return Directory.EnumerateFiles(path, "*.sln").Any() ||
                   Directory.EnumerateFiles(path, "*.slnx").Any() ||
                   Directory.EnumerateFiles(path, "*.csproj").Any() ||
                   Directory.EnumerateFiles(path, "*.fsproj").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves active build, test, and SAST commands considering PipelineDataBag overrides,
    /// workspace configuration files (.nightcodeforge/config.json, nightcodeforge.json), and defaults.
    /// </summary>
    public static WorkspaceProjectConfig ResolveConfig(string? workspacePath, PipelineDataBag? dataBag = null, ILogger? logger = null)
    {
        var config = new WorkspaceProjectConfig();

        // 1. Try reading workspace config file
        if (!string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath))
        {
            var candidatePaths = new[]
            {
                Path.Combine(workspacePath, ".nightcodeforge", "config.json"),
                Path.Combine(workspacePath, "nightcodeforge.json")
            };

            foreach (var path in candidatePaths)
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var json = File.ReadAllText(path);
                        var parsed = JsonSerializer.Deserialize<WorkspaceProjectConfig>(json, new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });
                        if (parsed != null)
                        {
                            config = parsed;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        var warningMsg = $"Failed to read or parse workspace configuration '{path}': {ex.Message}";
                        config.ParseWarning = warningMsg;
                        logger?.LogWarning(ex, "Failed to read or parse workspace configuration '{Path}'", path);
                        dataBag?.Set("config.parse_warning", warningMsg);
                    }
                }
            }
        }

        // 2. Preset resolution
        var preset = Resolve(config.CodeStack);
        if (preset.Name == CodeStack.DotNet && !string.IsNullOrWhiteSpace(workspacePath))
        {
            preset = ApplyDotNetSolutionTarget(preset, workspacePath);
        }

        var explicitConfigTestCommand = config.TestCommand;
        var hasExplicitCoverageCommand = !string.IsNullOrWhiteSpace(config.CoverageCommand);

        if (!hasExplicitCoverageCommand && !string.IsNullOrWhiteSpace(explicitConfigTestCommand))
        {
            if (DotNetCliCommandHelper.TryDeriveDotNetCoverageCommand(explicitConfigTestCommand, out var derivedCoverage))
            {
                config.CoverageCommand = derivedCoverage;
            }
            else if (preset.Name == CodeStack.DotNet)
            {
                config.CoverageCommand = explicitConfigTestCommand;
            }
        }

        config.BuildCommand ??= preset.BuildCommand;
        config.TestCommand ??= preset.TestCommand;
        config.FormatCommand ??= preset.FormatCommand;
        config.SastCommand ??= preset.SastCommand;
        config.CoverageCommand ??= preset.CoverageCommand;

        // 3. Pipeline DataBag dynamic overrides
        if (dataBag != null)
        {
            if (dataBag.TryGet<string>(PipelineDataBagKeys.BuildCommand, out var bCmd) || dataBag.TryGet<string>("BuildCommand", out bCmd))
                config.BuildCommand = bCmd;

            bool hasBagTest = dataBag.TryGet<string>(PipelineDataBagKeys.TestCommand, out var tCmd) || dataBag.TryGet<string>("TestCommand", out tCmd);
            if (hasBagTest)
                config.TestCommand = tCmd;

            if (dataBag.TryGet<string>(PipelineDataBagKeys.FormatCommand, out var fCmd) || dataBag.TryGet<string>("FormatCommand", out fCmd))
                config.FormatCommand = fCmd;
            if (dataBag.TryGet<string>(PipelineDataBagKeys.SastCommand, out var sCmd) || dataBag.TryGet<string>("SastCommand", out sCmd))
                config.SastCommand = sCmd;

            bool hasBagCoverage = dataBag.TryGet<string>(PipelineDataBagKeys.CoverageCommand, out var cCmd) || dataBag.TryGet<string>("CoverageCommand", out cCmd);
            if (hasBagCoverage)
            {
                config.CoverageCommand = cCmd;
            }
            else if (hasBagTest &&
                     !hasExplicitCoverageCommand &&
                     !string.IsNullOrWhiteSpace(tCmd))
            {
                if (DotNetCliCommandHelper.TryDeriveDotNetCoverageCommand(tCmd, out var bagDerivedCoverage))
                {
                    config.CoverageCommand = bagDerivedCoverage;
                }
                else if (preset.Name == CodeStack.DotNet)
                {
                    config.CoverageCommand = tCmd;
                }
            }
            if ((dataBag.TryGet<int>(PipelineDataBagKeys.BuildTimeoutSeconds, out var bSec) || dataBag.TryGet<int>("BuildTimeoutSeconds", out bSec)) && bSec > 0)
                config.BuildTimeoutSeconds = bSec;
            if ((dataBag.TryGet<int>(PipelineDataBagKeys.TestTimeoutSeconds, out var tSec) || dataBag.TryGet<int>("TestTimeoutSeconds", out tSec)) && tSec > 0)
                config.TestTimeoutSeconds = tSec;
            if (dataBag.TryGet<bool>(PipelineDataBagKeys.AllowNoTests, out var aTests) || dataBag.TryGet<bool>("AllowNoTests", out aTests))
                config.AllowNoTests = aTests;
            if (dataBag.TryGet<bool>(PipelineDataBagKeys.IgnoreFormatFailures, out var iFail) || dataBag.TryGet<bool>("IgnoreFormatFailures", out iFail))
                config.IgnoreFormatFailures = iFail;
        }

        config.BuildTimeoutSeconds ??= WorkflowDefaults.DefaultBuildTimeoutSeconds;
        config.TestTimeoutSeconds ??= WorkflowDefaults.DefaultTestTimeoutSeconds;
        config.IgnoreFormatFailures ??= true;

        return config;
    }
}
