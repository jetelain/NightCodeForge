using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// Reads, merges, persists, and previews <see cref="WorkspaceContainerConfig"/> entries in
/// <c>&lt;repo&gt;/.nightcodeforge/config.json</c> without clobbering unrelated keys.
/// </summary>
public static class WorkspaceContainerConfigStore
{
    public const string ConfigDirectoryName = ".nightcodeforge";
    public const string ConfigFileName = "config.json";
    public const string CustomDockerfileFileName = "Dockerfile";
    public const string ContainerJsonPropertyName = "container";
    public const string BaseImageTagV7 = "ncf-agent-base:v7";
    public const string StackImageVersionTag = "v7";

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
        "nightcodeforge-agent",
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
            Platform = trimmedPlatform,
            CustomDockerfile = existing?.CustomDockerfile
        };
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
        if (!string.IsNullOrWhiteSpace(repositoryPath) && Directory.Exists(repositoryPath))
        {
            var customRel = !string.IsNullOrWhiteSpace(containerConfig?.CustomDockerfile)
                ? containerConfig!.CustomDockerfile!.Trim()
                : Path.Combine(ConfigDirectoryName, CustomDockerfileFileName);
            var candidate = Path.Combine(repositoryPath, customRel);
            hasCustomDockerfile = File.Exists(candidate);
        }

        var stacks = ResolvePreviewStacks(repositoryPath, containerConfig);
        var workloads = containerConfig?.DotnetWorkloads?.Where(w => !string.IsNullOrWhiteSpace(w)).ToList() ?? [];
        var hasPlaywright = containerConfig?.IncludePlaywrightDeps == true;
        var hasAndroid = containerConfig?.IncludeAndroidSdk == true ||
                         workloads.Any(w => w.Contains("android", StringComparison.OrdinalIgnoreCase));
        var hasPlatform = !string.IsNullOrWhiteSpace(containerConfig?.Platform);

        if (hasCustomDockerfile)
        {
            return new ContainerImagePreview(
                ImageTag: $"ncf-stack-custom:{StackImageVersionTag}",
                IsAutoResolved: true,
                IsCustomDockerfile: true,
                Summary: "Layered on custom repository Dockerfile",
                Stacks: stacks);
        }

        var hasCompositionExtras = workloads.Count > 0 || hasPlaywright || hasAndroid || hasPlatform || stacks.Count > 1;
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
        if (hasAndroid) extras.Add("Android SDK");
        if (hasPlatform) extras.Add($"platform: {containerConfig!.Platform!.Trim()}");

        return new ContainerImagePreview(
            ImageTag: $"ncf-stack-<composed>:{StackImageVersionTag}",
            IsAutoResolved: true,
            IsCustomDockerfile: false,
            Summary: $"Composed stack image ({string.Join(" · ", extras)})",
            Stacks: stacks);
    }

    private static List<string> ResolvePreviewStacks(string? repositoryPath, WorkspaceContainerConfig? containerConfig)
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

        var hasAndroid = containerConfig?.IncludeAndroidSdk == true ||
                         (containerConfig?.DotnetWorkloads?.Any(w => w.Contains("android", StringComparison.OrdinalIgnoreCase)) == true);
        if (hasAndroid && !stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase))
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

    private static WorkspaceContainerConfig BuildCleanPayload(WorkspaceContainerConfig source)
    {
        var clean = new WorkspaceContainerConfig
        {
            Stacks = source.Stacks is { Count: > 0 } ? [.. source.Stacks] : null,
            SdkVersions = source.SdkVersions is { Count: > 0 } ? new Dictionary<string, string>(source.SdkVersions, StringComparer.OrdinalIgnoreCase) : null,
            DotnetWorkloads = source.DotnetWorkloads is { Count: > 0 } ? [.. source.DotnetWorkloads] : null,
            IncludePlaywrightDeps = source.IncludePlaywrightDeps,
            IncludeAndroidSdk = source.IncludeAndroidSdk,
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
