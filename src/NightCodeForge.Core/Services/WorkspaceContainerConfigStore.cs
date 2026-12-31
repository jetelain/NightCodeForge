using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Resolved preview describing the container image that will be used for a workspace.
/// </summary>
public sealed record ContainerImagePreview(
    string ImageTag,
    bool IsAutoResolved,
    bool IsCustomDockerfile,
    string Summary,
    IReadOnlyList<string> Stacks);

/// <summary>
/// Warning returned when a workspace's persisted <c>ContainerImage</c> is pinned to a stock managed image
/// while <c>.nightcodeforge/config.json</c> or repository auto-detection resolves to a different managed image.
/// </summary>
public sealed record PinnedStockImageOverrideWarning(
    string PinnedImage,
    string AutoResolvedImage,
    string AutoResolvedSummary);

/// <summary>
/// Reads, merges, persists, and previews <see cref="WorkspaceContainerConfig"/> entries in
/// <c>&lt;repo&gt;/.nightcodeforge/config.json</c> without clobbering unrelated keys.
/// </summary>
public static partial class WorkspaceContainerConfigStore
{
    public const string ConfigDirectoryName = ".nightcodeforge";
    public const string ConfigFileName = "config.json";
    public const string CustomDockerfileFileName = "Dockerfile";
    public const string ContainerJsonPropertyName = "container";
    public const string BaseImageTagV7 = "ncf-agent-base:v7";
    public const string AlternateBaseImageTagV7 = "nightcodeforge-agent:v7";
    public const string StackImageVersionTag = "v7";
    public const string DefaultAndroidApiLevel = "android-36";
    public const int MarkerScanMaxDepth = 4;

    private const string AndroidApiPrefix = "android-";

    [GeneratedRegex(@"\A(?:android-)?([0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndroidApiLevelRegex();

    [GeneratedRegex(@"<UseMaui(?:\s+[^>]*)?>\s*true\s*</UseMaui>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UseMauiRegex();

    [GeneratedRegex(@"net\d+\.\d+-android", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndroidTfmRegex();

    [GeneratedRegex(@"\A(?:amd64|arm64)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BaseArchSuffixRegex();

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public const string ManagedAlternateBaseImagePrefix = "nightcodeforge-agent";

    private static readonly HashSet<string> LegacyManagedAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ncf-agent-base",
        "ncf-agent-base:latest",
        "ncf-agent-base:v1",
        "ncf-agent-base:v2",
        "ncf-agent-base:v3",
        "ncf-agent-base:v4",
        "ncf-agent-base:v5",
        "ncf-agent-base:v6",
        ManagedAlternateBaseImagePrefix,
        "nightcodeforge-agent:latest",
        "nightcodeforge-agent:v1",
        "nightcodeforge-agent:v2",
        "nightcodeforge-agent:v3",
        "nightcodeforge-agent:v4",
        "nightcodeforge-agent:v5",
        "nightcodeforge-agent:v6"
    };

    /// <summary>
    /// Returns the full path to <c>.nightcodeforge/config.json</c> for <paramref name="repositoryPath"/>.
    /// </summary>
    public static string GetConfigPath(string repositoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        return Path.Combine(repositoryPath, ConfigDirectoryName, ConfigFileName);
    }

    /// <summary>
    /// Reads the <c>container</c> section from <c>.nightcodeforge/config.json</c> if present.
    /// Throws <see cref="InvalidOperationException"/> if the existing config file contains malformed JSON.
    /// </summary>
    public static WorkspaceContainerConfig? Read(string repositoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        var configPath = GetConfigPath(repositoryPath);
        if (!File.Exists(configPath))
        {
            return null;
        }

        var root = ParseConfigObject(configPath);
        var containerNode = TryGetPropertyIgnoreCase(root, ContainerJsonPropertyName);
        if (containerNode is null || containerNode is JsonValue val && val.GetValueKind() == JsonValueKind.Null)
        {
            return null;
        }

        try
        {
            return containerNode.Deserialize<WorkspaceContainerConfig>(ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Malformed '{ContainerJsonPropertyName}' section in '{configPath}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Merges <paramref name="containerConfig"/> into <c>.nightcodeforge/config.json</c>, preserving all
    /// unrelated top-level JSON keys. Throws <see cref="InvalidOperationException"/> if an existing file
    /// contains malformed JSON so it is never silently overwritten.
    /// </summary>
    public static void Save(string repositoryPath, WorkspaceContainerConfig containerConfig)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(containerConfig);

        var configPath = GetConfigPath(repositoryPath);
        JsonObject root;
        string? existingKey = null;

        if (File.Exists(configPath))
        {
            root = ParseConfigObject(configPath);
            existingKey = FindPropertyKeyIgnoreCase(root, ContainerJsonPropertyName);
        }
        else
        {
            root = new JsonObject();
        }

        var targetKey = existingKey ?? ContainerJsonPropertyName;
        var containerJson = JsonSerializer.SerializeToNode(BuildCleanPayload(containerConfig), WriteOptions);
        root[targetKey] = containerJson;

        var configDir = Path.GetDirectoryName(configPath)!;
        if (!Directory.Exists(configDir))
        {
            Directory.CreateDirectory(configDir);
        }

        var formatted = root.ToJsonString(WriteOptions) + Environment.NewLine;
        File.WriteAllText(configPath, formatted, Utf8NoBom);
    }

    /// <summary>
    /// Validates and normalizes Android API level tokens (e.g. <c>"36"</c> or <c>"android-36"</c>) to
    /// deduplicated, sorted <c>android-{N}</c> identifiers. Returns <c>["android-36"]</c> when null or empty.
    /// Throws <see cref="ArgumentException"/> on invalid entries.
    /// </summary>
    public static IReadOnlyList<string> NormalizeAndValidateAndroidApiLevels(IEnumerable<string>? apiLevels)
    {
        if (apiLevels is null)
        {
            return [DefaultAndroidApiLevel];
        }

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in apiLevels)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("Android API level entries must not be null or whitespace.", nameof(apiLevels));
            }

            var trimmed = raw.Trim();
            var match = AndroidApiLevelRegex().Match(trimmed);
            if (!match.Success)
            {
                throw new ArgumentException(
                    $"Invalid Android API level '{trimmed}'. Expected pattern '^[0-9]+$' or '^android-[0-9]+$'.",
                    nameof(apiLevels));
            }

            normalized.Add($"{AndroidApiPrefix}{match.Groups[1].Value}");
        }

        if (normalized.Count == 0)
        {
            return [DefaultAndroidApiLevel];
        }

        return normalized
            .OrderBy(static level => int.Parse(level[AndroidApiPrefix.Length..], System.Globalization.CultureInfo.InvariantCulture))
            .ThenBy(static level => level, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="config"/> specifies any explicit container override.
    /// </summary>
    public static bool HasExplicitOverrides(WorkspaceContainerConfig? config)
    {
        if (config is null)
        {
            return false;
        }

        return (config.Stacks is { Count: > 0 }) ||
               (config.SdkVersions is { Count: > 0 }) ||
               (config.DotnetWorkloads is { Count: > 0 }) ||
               config.IncludePlaywrightDeps.HasValue ||
               config.IncludeAndroidSdk.HasValue ||
               (config.AndroidApiLevels is { Count: > 0 }) ||
               !string.IsNullOrWhiteSpace(config.Platform) ||
               !string.IsNullOrWhiteSpace(config.CustomDockerfile);
    }

    /// <summary>
    /// Parses a comma- or whitespace-separated list of .NET workload names into a normalized sorted list.
    /// </summary>
    public static List<string> ParseDotnetWorkloads(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return [];
        }

        return rawText
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(w => w, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Formats a list of .NET workloads for display/editing in a text input.
    /// </summary>
    public static string FormatDotnetWorkloads(IReadOnlyList<string>? workloads)
    {
        if (workloads is null || workloads.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(", ", workloads.Where(w => !string.IsNullOrWhiteSpace(w)));
    }

    /// <summary>
    /// Builds a <see cref="WorkspaceContainerConfig"/> from UI fields, preserving unrelated existing fields
    /// such as <c>Stacks</c>, <c>SdkVersions</c>, or <c>CustomDockerfile</c>.
    /// </summary>
    public static WorkspaceContainerConfig MergeCapabilityFields(
        WorkspaceContainerConfig? existing,
        bool includePlaywrightDeps,
        bool includeAndroidSdk,
        string? dotnetWorkloadsText,
        string? platform)
    {
        var workloads = ParseDotnetWorkloads(dotnetWorkloadsText);
        var trimmedPlatform = string.IsNullOrWhiteSpace(platform) ? null : platform.Trim();

        return new WorkspaceContainerConfig
        {
            Stacks = existing?.Stacks is { Count: > 0 } ? [.. existing.Stacks] : null,
            SdkVersions = existing?.SdkVersions is { Count: > 0 } ? new Dictionary<string, string>(existing.SdkVersions, StringComparer.OrdinalIgnoreCase) : null,
            DotnetWorkloads = workloads.Count > 0 ? workloads : null,
            IncludePlaywrightDeps = includePlaywrightDeps ? true : existing?.IncludePlaywrightDeps == false ? false : null,
            IncludeAndroidSdk = includeAndroidSdk ? true : existing?.IncludeAndroidSdk == false ? false : null,
            AndroidApiLevels = existing?.AndroidApiLevels is { Count: > 0 } ? [.. existing.AndroidApiLevels] : null,
            Platform = trimmedPlatform,
            CustomDockerfile = existing?.CustomDockerfile
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="configuredContainerImage"/> names a stock managed v7 image
    /// (<c>ncf-agent-base:v7</c>, <c>nightcodeforge-agent:v7</c>, <c>ncf-agent-base-{arch}:v7</c>, or <c>ncf-agent-{stack}:v7</c>)
    /// rather than a composed <c>ncf-stack-*</c> image, legacy alias, or custom external image.
    /// </summary>
    public static bool IsPinnedStockManagedImage(string? configuredContainerImage)
    {
        if (string.IsNullOrWhiteSpace(configuredContainerImage))
        {
            return false;
        }

        var trimmed = configuredContainerImage.Trim();
        if (LegacyManagedAliases.Contains(trimmed) ||
            trimmed.StartsWith("ncf-stack-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(trimmed, BaseImageTagV7, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, AlternateBaseImageTagV7, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var versionSuffix = $":{StackImageVersionTag}";
        if (!trimmed.EndsWith(versionSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.StartsWith("ncf-agent-base-", StringComparison.OrdinalIgnoreCase))
        {
            var archToken = trimmed["ncf-agent-base-".Length..^versionSuffix.Length];
            return BaseArchSuffixRegex().IsMatch(archToken);
        }

        if (trimmed.StartsWith("ncf-agent-", StringComparison.OrdinalIgnoreCase))
        {
            var stackToken = trimmed["ncf-agent-".Length..^versionSuffix.Length];
            var normalizedStack = CodeStack.NormalizeStack(stackToken);
            return !string.Equals(normalizedStack, CodeStack.Universal, StringComparison.OrdinalIgnoreCase) &&
                   CodeStack.All.Contains(normalizedStack, StringComparer.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Returns a warning when <paramref name="configuredContainerImage"/> is pinned to a stock managed image
    /// while auto-resolution (from <c>.nightcodeforge/config.json</c> or repo markers) resolves to a different managed image.
    /// </summary>
    public static PinnedStockImageOverrideWarning? EvaluatePinnedStockImageOverride(
        string? repositoryPath,
        string? configuredContainerImage,
        WorkspaceContainerConfig? containerConfig)
    {
        if (!IsPinnedStockManagedImage(configuredContainerImage))
        {
            return null;
        }

        var trimmed = configuredContainerImage!.Trim();
        var autoPreview = ResolvePreview(repositoryPath, configuredContainerImage: null, containerConfig);
        if (!autoPreview.IsAutoResolved ||
            string.Equals(autoPreview.ImageTag, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(autoPreview.ImageTag, BaseImageTagV7, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new PinnedStockImageOverrideWarning(
            PinnedImage: trimmed,
            AutoResolvedImage: autoPreview.ImageTag,
            AutoResolvedSummary: autoPreview.Summary);
    }

    /// <summary>
    /// Computes the previewed container image tag for a workspace based on explicit image override,
    /// custom Dockerfile presence, detected stack preset, and capability overrides.
    /// </summary>
    public static ContainerImagePreview ResolvePreview(
        string? repositoryPath,
        string? configuredContainerImage,
        WorkspaceContainerConfig? containerConfig)
    {
        var trimmedImage = configuredContainerImage?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedImage) && !LegacyManagedAliases.Contains(trimmedImage))
        {
            return new ContainerImagePreview(
                ImageTag: trimmedImage,
                IsAutoResolved: false,
                IsCustomDockerfile: false,
                Summary: "Explicit container image override",
                Stacks: []);
        }

        var hasCustomDockerfile = false;
        var hasDotnetMauiOrAndroid = false;
        var requiresMauiWorkload = false;
        var hasJvmAndroid = false;
        if (!string.IsNullOrWhiteSpace(repositoryPath) && Directory.Exists(repositoryPath))
        {
            var customRel = !string.IsNullOrWhiteSpace(containerConfig?.CustomDockerfile)
                ? containerConfig!.CustomDockerfile!.Trim()
                : Path.Combine(ConfigDirectoryName, CustomDockerfileFileName);
            hasCustomDockerfile = HasContainedCustomDockerfile(repositoryPath, customRel);
            DetectAndroidMarkersForPreview(repositoryPath, out hasDotnetMauiOrAndroid, out requiresMauiWorkload, out hasJvmAndroid);
        }

        var stacks = ResolvePreviewStacks(repositoryPath, containerConfig, hasJvmAndroid);
        var workloads = (containerConfig?.DotnetWorkloads ?? [])
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(w => w, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var explicitAndroidWorkload = workloads.Any(w => w.Contains("android", StringComparison.OrdinalIgnoreCase));
        if (hasDotnetMauiOrAndroid && !explicitAndroidWorkload)
        {
            var autoWorkload = requiresMauiWorkload ? "maui-android" : "android";
            if (!workloads.Contains(autoWorkload, StringComparer.OrdinalIgnoreCase))
            {
                workloads.Add(autoWorkload);
                workloads.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }

        var hasPlaywright = containerConfig?.IncludePlaywrightDeps == true;
        var hasAndroid = containerConfig?.IncludeAndroidSdk == true ||
                         explicitAndroidWorkload ||
                         hasDotnetMauiOrAndroid ||
                         hasJvmAndroid;
        var includeJdk = hasAndroid && !stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase);
        var hasPlatform = !string.IsNullOrWhiteSpace(containerConfig?.Platform);

        if (workloads.Count > 0 && !stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase))
        {
            stacks.Add(CodeStack.DotNet);
            stacks = stacks
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (hasCustomDockerfile)
        {
            return new ContainerImagePreview(
                ImageTag: $"ncf-stack-custom:{StackImageVersionTag}",
                IsAutoResolved: true,
                IsCustomDockerfile: true,
                Summary: "Layered on custom repository Dockerfile",
                Stacks: stacks);
        }

        var hasCompositionExtras = workloads.Count > 0 || hasPlaywright || hasAndroid || includeJdk || hasPlatform || stacks.Count > 1;
        if (stacks.Count == 0 && !hasCompositionExtras)
        {
            return new ContainerImagePreview(
                ImageTag: BaseImageTagV7,
                IsAutoResolved: true,
                IsCustomDockerfile: false,
                Summary: "Managed base image (auto-resolved)",
                Stacks: []);
        }

        if (stacks.Count == 1 && !hasCompositionExtras)
        {
            return new ContainerImagePreview(
                ImageTag: $"ncf-agent-{stacks[0]}:{StackImageVersionTag}",
                IsAutoResolved: true,
                IsCustomDockerfile: false,
                Summary: $"Managed {stacks[0]} stack image (auto-resolved)",
                Stacks: stacks);
        }

        var extras = new List<string>();
        if (stacks.Count > 0) extras.Add(string.Join("+", stacks));
        if (workloads.Count > 0) extras.Add($"workloads: {string.Join(", ", workloads)}");
        if (hasPlaywright) extras.Add("Playwright deps");
        if (includeJdk) extras.Add("JDK");
        if (hasAndroid) extras.Add("Android SDK");
        if (hasPlatform) extras.Add($"platform: {containerConfig!.Platform!.Trim()}");

        return new ContainerImagePreview(
            ImageTag: $"ncf-stack-<composed>:{StackImageVersionTag}",
            IsAutoResolved: true,
            IsCustomDockerfile: false,
            Summary: $"Composed stack image ({string.Join(" · ", extras)})",
            Stacks: stacks);
    }

    private static bool HasContainedCustomDockerfile(string repositoryPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        var fullRepoRoot = Path.GetFullPath(repositoryPath);
        if (!fullRepoRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRepoRoot += Path.DirectorySeparatorChar;
        }

        var candidate = Path.GetFullPath(Path.Combine(fullRepoRoot, relativePath));
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidate.StartsWith(fullRepoRoot, pathComparison) || !File.Exists(candidate))
        {
            return false;
        }

        try
        {
            var fileInfo = new FileInfo(candidate);
            if (!IsContainedFileSystemEntry(fileInfo, fullRepoRoot, pathComparison, requireDirectorySeparator: false))
            {
                return false;
            }

            var currentDir = fileInfo.Directory;
            while (currentDir != null)
            {
                var currentFull = Path.GetFullPath(currentDir.FullName);
                if (!currentFull.EndsWith(Path.DirectorySeparatorChar))
                {
                    currentFull += Path.DirectorySeparatorChar;
                }

                if (string.Equals(currentFull, fullRepoRoot, pathComparison) ||
                    !currentFull.StartsWith(fullRepoRoot, pathComparison))
                {
                    break;
                }

                if (!IsContainedFileSystemEntry(currentDir, fullRepoRoot, pathComparison, requireDirectorySeparator: true))
                {
                    return false;
                }

                currentDir = currentDir.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    private static bool IsContainedFileSystemEntry(
        FileSystemInfo entry,
        string fullRepoRoot,
        StringComparison pathComparison,
        bool requireDirectorySeparator)
    {
        var isLinkOrReparse = entry.LinkTarget != null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
        if (!isLinkOrReparse)
        {
            return true;
        }

        var resolvedTarget = entry.ResolveLinkTarget(returnFinalTarget: true);
        if (resolvedTarget == null)
        {
            return false;
        }

        var resolvedFull = Path.GetFullPath(resolvedTarget.FullName);
        if (requireDirectorySeparator && !resolvedFull.EndsWith(Path.DirectorySeparatorChar))
        {
            resolvedFull += Path.DirectorySeparatorChar;
        }

        return resolvedFull.StartsWith(fullRepoRoot, pathComparison);
    }

    private static List<string> ResolvePreviewStacks(string? repositoryPath, WorkspaceContainerConfig? containerConfig, bool hasJvmAndroid)
    {
        var stacks = new List<string>();
        if (containerConfig?.Stacks is { Count: > 0 })
        {
            foreach (var s in containerConfig.Stacks)
            {
                var normalized = CodeStack.NormalizeStack(s);
                if (!string.Equals(normalized, CodeStack.Universal, StringComparison.OrdinalIgnoreCase))
                {
                    stacks.Add(normalized);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(repositoryPath) && Directory.Exists(repositoryPath))
        {
            var detected = CodeStackPresets.Detect(repositoryPath);
            if (detected != null && !string.Equals(detected.Name, CodeStack.Universal, StringComparison.OrdinalIgnoreCase))
            {
                stacks.Add(detected.Name);
            }
        }

        if (hasJvmAndroid && !stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase))
        {
            stacks.Add(CodeStack.Jvm);
        }

        if (containerConfig?.DotnetWorkloads is { Count: > 0 } && !stacks.Contains(CodeStack.DotNet, StringComparer.OrdinalIgnoreCase))
        {
            stacks.Add(CodeStack.DotNet);
        }

        return stacks
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void DetectAndroidMarkersForPreview(
        string workspaceDir,
        out bool hasDotnetMauiOrAndroid,
        out bool requiresMauiWorkload,
        out bool hasJvmAndroid)
    {
        hasDotnetMauiOrAndroid = false;
        requiresMauiWorkload = false;
        hasJvmAndroid = false;

        try
        {
            var msbuildFiles = new List<string>();
            CollectPreviewFiles(workspaceDir, "*.csproj", 0, MarkerScanMaxDepth, msbuildFiles);
            CollectPreviewFiles(workspaceDir, "Directory.Build.props", 0, MarkerScanMaxDepth, msbuildFiles);
            CollectPreviewFiles(workspaceDir, "Directory.Packages.props", 0, MarkerScanMaxDepth, msbuildFiles);

            foreach (var file in msbuildFiles)
            {
                var content = File.ReadAllText(file);
                if (UseMauiRegex().IsMatch(content))
                {
                    requiresMauiWorkload = true;
                    hasDotnetMauiOrAndroid = true;
                }
                else if (AndroidTfmRegex().IsMatch(content))
                {
                    hasDotnetMauiOrAndroid = true;
                }
            }

            if (!hasDotnetMauiOrAndroid)
            {
                var manifests = new List<string>();
                CollectPreviewFiles(workspaceDir, "AndroidManifest.xml", 0, MarkerScanMaxDepth, manifests);
                if (manifests.Count > 0)
                {
                    hasJvmAndroid = true;
                }
            }

            var gradleFiles = new List<string>();
            CollectPreviewFiles(workspaceDir, "build.gradle*", 0, MarkerScanMaxDepth, gradleFiles);
            foreach (var gradle in gradleFiles)
            {
                var content = File.ReadAllText(gradle);
                if (content.Contains("com.android.application", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("com.android.library", StringComparison.OrdinalIgnoreCase))
                {
                    hasJvmAndroid = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable project files during preview detection
        }
    }

    private static void CollectPreviewFiles(string dir, string pattern, int depth, int maxDepth, List<string> results)
    {
        if (depth > maxDepth)
        {
            return;
        }

        try
        {
            results.AddRange(Directory.EnumerateFiles(dir, pattern));
            if (depth == maxDepth)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') ||
                    name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CollectPreviewFiles(sub, pattern, depth + 1, maxDepth, results);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Skip inaccessible subdirectories
        }
    }

    private static WorkspaceContainerConfig BuildCleanPayload(WorkspaceContainerConfig source)
    {
        List<string>? normalizedApiLevels = source.AndroidApiLevels is { Count: > 0 }
            ? NormalizeAndValidateAndroidApiLevels(source.AndroidApiLevels).ToList()
            : null;

        var clean = new WorkspaceContainerConfig
        {
            Stacks = source.Stacks is { Count: > 0 } ? [.. source.Stacks] : null,
            SdkVersions = source.SdkVersions is { Count: > 0 } ? new Dictionary<string, string>(source.SdkVersions, StringComparer.OrdinalIgnoreCase) : null,
            DotnetWorkloads = source.DotnetWorkloads is { Count: > 0 } ? [.. source.DotnetWorkloads] : null,
            IncludePlaywrightDeps = source.IncludePlaywrightDeps,
            IncludeAndroidSdk = source.IncludeAndroidSdk,
            AndroidApiLevels = normalizedApiLevels,
            Platform = string.IsNullOrWhiteSpace(source.Platform) ? null : source.Platform.Trim(),
            CustomDockerfile = string.IsNullOrWhiteSpace(source.CustomDockerfile) ? null : source.CustomDockerfile.Trim()
        };
        return clean;
    }

    private static JsonObject ParseConfigObject(string configPath)
    {
        string rawJson;
        try
        {
            rawJson = File.ReadAllText(configPath, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Failed to read '{configPath}': {ex.Message}", ex);
        }

        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is JsonObject obj)
            {
                return obj;
            }

            throw new InvalidOperationException(
                $"Configuration file '{configPath}' must contain a JSON object at the root.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Malformed JSON in workspace configuration '{configPath}': {ex.Message}", ex);
        }
    }

    private static JsonNode? TryGetPropertyIgnoreCase(JsonObject obj, string propertyName)
    {
        var key = FindPropertyKeyIgnoreCase(obj, propertyName);
        return key is not null ? obj[key] : null;
    }

    private static string? FindPropertyKeyIgnoreCase(JsonObject obj, string propertyName)
    {
        foreach (var kvp in obj)
        {
            if (string.Equals(kvp.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Key;
            }
        }

        return null;
    }
}
