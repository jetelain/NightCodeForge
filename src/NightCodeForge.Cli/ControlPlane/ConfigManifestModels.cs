using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Security;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Declarative YAML manifest representing non-secret global settings, workspaces, and workspace overrides.
/// Write-only secret fields accept <c>${ENV_VAR}</c> placeholders resolved strictly client-side at apply time.
/// </summary>
public sealed class ConfigManifest
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public Dictionary<string, Dictionary<string, object?>> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ConfigManifestWorkspace> Workspaces { get; set; } = [];
}

public sealed class ConfigManifestWorkspace
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? DefaultBaseBranch { get; set; }
    public string? ExecutionMode { get; set; }
    public string? Emoji { get; set; }
    public string? ColorCode { get; set; }
    public string? ContainerImage { get; set; }
    public string? WslDistribution { get; set; }
    public int? BuildTimeoutSeconds { get; set; }
    public int? TestTimeoutSeconds { get; set; }
    public Dictionary<string, Dictionary<string, object?>> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ConfigDiffEntry(
    string Kind,
    string Scope,
    string Target,
    string Detail);

public sealed record ConfigApplyPlan(
    IReadOnlyList<ConfigDiffEntry> Changes,
    bool ContainsResolvedSecrets);

public static partial class ConfigManifestProcessor
{
    private const string RedactedSecretValue = "[REDACTED]";

    private static readonly HashSet<string> GlobalSecretFieldPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "llm.apiKey",
        "llm.openAiCompatible.apiKey",
        "web-search.apiKey"
    };

    [GeneratedRegex(@"^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarPlaceholderRegex();

    public static string SerializeToYaml(ConfigManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var serializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();
        return serializer.Serialize(manifest);
    }

    public static ConfigManifest DeserializeFromYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            throw new FormatException("Config manifest YAML is empty.");
        }

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithAttemptingUnquotedStringTypeDeserialization()
            .IgnoreUnmatchedProperties()
            .Build();

        return deserializer.Deserialize<ConfigManifest>(yaml)
            ?? throw new FormatException("Config manifest YAML did not deserialize to an object.");
    }

    /// <summary>
    /// Converts a <see cref="JsonElement"/> settings payload to a plain YAML-friendly dictionary,
    /// stripping any write-only secret keys (leaving metadata flags like <c>hasApiKey</c>).
    /// </summary>
    public static Dictionary<string, object?> ToSanitizedYamlDictionary(JsonElement element)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (IsWriteOnlySecretPropertyName(prop.Name))
            {
                continue;
            }

            dict[prop.Name] = ConvertJsonElement(prop.Value);
        }

        return dict;
    }

    /// <summary>
    /// Resolves <c>${ENV_VAR}</c> placeholders strictly inside write-only secret fields.
    /// Fails fast with <see cref="InvalidOperationException"/> if any referenced env var is missing or empty,
    /// or if a placeholder appears in a non-secret field.
    /// </summary>
    public static (Dictionary<string, JsonObject> GlobalPatches, Dictionary<string, Dictionary<string, JsonObject>> WorkspacePatches, bool HasResolvedSecrets)
        ResolveManifestPatches(
            ConfigManifest manifest,
            Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var hasResolvedSecrets = false;
        var globalPatches = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        foreach (var (section, values) in manifest.Settings.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var node = ConvertDictionaryToJsonObject(
                values,
                sectionPrefix: section,
                isWorkspaceSandbox: false,
                getEnvironmentVariable,
                ref hasResolvedSecrets);
            globalPatches[section] = node;
        }

        var workspacePatches = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ws in manifest.Workspaces)
        {
            if (string.IsNullOrWhiteSpace(ws.Name))
            {
                throw new InvalidOperationException("Every workspace entry in the manifest must specify a non-empty 'name'.");
            }

            var wsSectionPatches = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var (section, values) in ws.Settings.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var node = ConvertDictionaryToJsonObject(
                    values,
                    sectionPrefix: section,
                    isWorkspaceSandbox: string.Equals(section, "sandbox", StringComparison.OrdinalIgnoreCase),
                    getEnvironmentVariable,
                    ref hasResolvedSecrets);
                wsSectionPatches[section] = node;
            }

            workspacePatches[ws.Name.Trim()] = wsSectionPatches;
        }

        return (globalPatches, workspacePatches, hasResolvedSecrets);
    }

    /// <summary>
    /// Refuses transmitting resolved secrets over non-loopback plaintext <c>http://</c>, regardless of <c>--allow-insecure-http</c>.
    /// </summary>
    public static bool IsSecretTransportAllowed(string baseUrl, bool containsResolvedSecrets)
    {
        if (!containsResolvedSecrets)
        {
            return true;
        }

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SecurityOptions.IsExplicitLoopbackHttpUri(uri);
    }

    public static IReadOnlyList<ConfigDiffEntry> ComputeDiff(
        ConfigManifest manifest,
        IReadOnlyDictionary<string, JsonElement> currentGlobalSettings,
        IReadOnlyList<WorkspaceSummaryDto> currentWorkspaces,
        bool containsResolvedSecrets)
    {
        var changes = new List<ConfigDiffEntry>();

        foreach (var (section, desiredValues) in manifest.Settings.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!currentGlobalSettings.TryGetValue(section, out var currentElement))
            {
                changes.Add(new ConfigDiffEntry("update-settings", "global", section, "replace section"));
                continue;
            }

            foreach (var (key, desiredVal) in desiredValues.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var fieldPath = $"{section}.{key}";
                if ((IsWriteOnlySecretPropertyName(key) || GlobalSecretFieldPaths.Contains(fieldPath)) && desiredVal is not null)
                {
                    changes.Add(new ConfigDiffEntry("set-secret", "global", fieldPath, RedactedSecretValue));
                    continue;
                }

                if (!TryGetJsonPropertyIgnoreCase(currentElement, key, out var currentVal))
                {
                    changes.Add(new ConfigDiffEntry("update-settings", "global", fieldPath, $"set -> {FormatValue(desiredVal)}"));
                    continue;
                }

                var desiredNode = ConvertPlainValueToJsonNode(desiredVal);
                var currentNode = JsonNode.Parse(currentVal.GetRawText());
                if (!JsonNode.DeepEquals(desiredNode, currentNode))
                {
                    changes.Add(new ConfigDiffEntry(
                        "update-settings",
                        "global",
                        fieldPath,
                        $"{FormatJsonNode(currentNode)} -> {FormatJsonNode(desiredNode)}"));
                }
            }
        }

        var existingByName = currentWorkspaces.ToDictionary(w => w.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var ws in manifest.Workspaces.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!existingByName.TryGetValue(ws.Name.Trim(), out var existing))
            {
                changes.Add(new ConfigDiffEntry("add-workspace", "workspace", ws.Name, $"path={ws.Path}"));
            }
            else
            {
                var diffs = new List<string>();
                if (!string.IsNullOrWhiteSpace(ws.DefaultBaseBranch) &&
                    !string.Equals(ws.DefaultBaseBranch.Trim(), existing.DefaultBaseBranch, StringComparison.Ordinal))
                {
                    diffs.Add($"branch {existing.DefaultBaseBranch} -> {ws.DefaultBaseBranch}");
                }
                if (!string.IsNullOrWhiteSpace(ws.ExecutionMode) &&
                    !string.Equals(NormalizeMode(ws.ExecutionMode), NormalizeMode(existing.ExecutionMode), StringComparison.OrdinalIgnoreCase))
                {
                    diffs.Add($"mode {existing.ExecutionMode} -> {ws.ExecutionMode}");
                }
                if (!string.IsNullOrWhiteSpace(ws.Emoji) &&
                    !string.Equals(ws.Emoji.Trim(), existing.Emoji, StringComparison.Ordinal))
                {
                    diffs.Add($"emoji {existing.Emoji} -> {ws.Emoji}");
                }
                if (!string.IsNullOrWhiteSpace(ws.ColorCode) &&
                    !string.Equals(ws.ColorCode.Trim(), existing.ColorCode, StringComparison.OrdinalIgnoreCase))
                {
                    diffs.Add($"color {existing.ColorCode} -> {ws.ColorCode}");
                }
                if (diffs.Count > 0)
                {
                    changes.Add(new ConfigDiffEntry("update-workspace", "workspace", ws.Name, string.Join(", ", diffs)));
                }
            }

            foreach (var section in ws.Settings.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                changes.Add(new ConfigDiffEntry("update-settings", $"workspace:{ws.Name}", section, "apply override"));
            }
        }

        _ = containsResolvedSecrets;
        return changes;
    }

    private static JsonObject ConvertDictionaryToJsonObject(
        Dictionary<string, object?> dict,
        string sectionPrefix,
        bool isWorkspaceSandbox,
        Func<string, string?> getEnvironmentVariable,
        ref bool hasResolvedSecrets)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in dict)
        {
            var fieldPath = $"{sectionPrefix}.{key}";
            var isSecretField = GlobalSecretFieldPaths.Contains(fieldPath) ||
                                (string.Equals(key, "value", StringComparison.OrdinalIgnoreCase) &&
                                 (string.Equals(sectionPrefix, "sandbox.envVars", StringComparison.OrdinalIgnoreCase) || isWorkspaceSandbox));

            obj[key] = ConvertYamlValueToJsonNode(value, fieldPath, isSecretField, isWorkspaceSandbox, getEnvironmentVariable, ref hasResolvedSecrets);
        }

        return obj;
    }

    private static JsonNode? ConvertYamlValueToJsonNode(
        object? value,
        string fieldPath,
        bool isSecretField,
        bool isWorkspaceSandbox,
        Func<string, string?> getEnvironmentVariable,
        ref bool hasResolvedSecrets)
    {
        switch (value)
        {
            case null:
                return null;
            case bool b:
                return JsonValue.Create(b);
            case int i:
                return JsonValue.Create(i);
            case long l:
                return JsonValue.Create(l);
            case double d:
                return JsonValue.Create(d);
            case float f:
                return JsonValue.Create(f);
            case decimal m:
                return JsonValue.Create(m);
            case byte ub:
                return JsonValue.Create((long)ub);
            case sbyte sb:
                return JsonValue.Create((long)sb);
            case short sh:
                return JsonValue.Create((long)sh);
            case ushort ush:
                return JsonValue.Create((long)ush);
            case uint ui:
                return JsonValue.Create((long)ui);
            case ulong ul:
                return JsonValue.Create(ul);
            case string s:
                var match = EnvVarPlaceholderRegex().Match(s.Trim());
                if (match.Success)
                {
                    if (!isSecretField)
                    {
                        throw new InvalidOperationException(
                            $"Environment variable placeholder '{s}' is only permitted in write-only secret fields, not '{fieldPath}'.");
                    }

                    var envName = match.Groups[1].Value;
                    var resolved = getEnvironmentVariable(envName);
                    if (string.IsNullOrEmpty(resolved))
                    {
                        throw new InvalidOperationException(
                            $"Required environment variable '{envName}' referenced by '{fieldPath}' is unset or empty.");
                    }

                    hasResolvedSecrets = true;
                    return JsonValue.Create(resolved);
                }

                return JsonValue.Create(s);
            case IDictionary<object, object> rawDict:
            {
                var nested = new JsonObject();
                var itemIsSecret = rawDict.TryGetValue("isSecret", out var secFlag) &&
                                   (secFlag is true || string.Equals(secFlag?.ToString(), "true", StringComparison.OrdinalIgnoreCase));
                foreach (var (k, v) in rawDict)
                {
                    var keyName = k?.ToString() ?? string.Empty;
                    var nestedPath = $"{fieldPath}.{keyName}";
                    var nestedIsSecret = GlobalSecretFieldPaths.Contains(nestedPath) ||
                                         (itemIsSecret && string.Equals(keyName, "value", StringComparison.OrdinalIgnoreCase));
                    nested[keyName] = ConvertYamlValueToJsonNode(v, nestedPath, nestedIsSecret, isWorkspaceSandbox, getEnvironmentVariable, ref hasResolvedSecrets);
                }
                return nested;
            }
            case IEnumerable<object> rawList:
            {
                var arr = new JsonArray();
                foreach (var item in rawList)
                {
                    arr.Add(ConvertYamlValueToJsonNode(item, fieldPath, isSecretField: false, isWorkspaceSandbox, getEnvironmentVariable, ref hasResolvedSecrets));
                }
                return arr;
            }
            default:
                return JsonValue.Create(value.ToString());
        }
    }

    private static object? ConvertJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Array => el.EnumerateArray().Select(ConvertJsonElement).ToList(),
        JsonValueKind.Object => ToSanitizedYamlDictionary(el),
        _ => el.GetRawText()
    };

    private static bool IsWriteOnlySecretPropertyName(string name) =>
        string.Equals(name, "apiKey", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static JsonNode? ConvertPlainValueToJsonNode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case bool b:
                return JsonValue.Create(b);
            case int i:
                return JsonValue.Create(i);
            case long l:
                return JsonValue.Create(l);
            case double d:
                return JsonValue.Create(d);
            case float f:
                return JsonValue.Create(f);
            case decimal m:
                return JsonValue.Create(m);
            case byte ub:
                return JsonValue.Create((long)ub);
            case sbyte sb:
                return JsonValue.Create((long)sb);
            case short sh:
                return JsonValue.Create((long)sh);
            case ushort ush:
                return JsonValue.Create((long)ush);
            case uint ui:
                return JsonValue.Create((long)ui);
            case ulong ul:
                return JsonValue.Create(ul);
            case string s:
                return JsonValue.Create(s);
            case IDictionary<object, object> rawDict:
            {
                var obj = new JsonObject();
                foreach (var (k, v) in rawDict)
                {
                    obj[k?.ToString() ?? string.Empty] = ConvertPlainValueToJsonNode(v);
                }
                return obj;
            }
            case IDictionary<string, object?> strDict:
            {
                var obj = new JsonObject();
                foreach (var (k, v) in strDict)
                {
                    obj[k] = ConvertPlainValueToJsonNode(v);
                }
                return obj;
            }
            case IEnumerable<object> rawList:
            {
                var arr = new JsonArray();
                foreach (var item in rawList)
                {
                    arr.Add(ConvertPlainValueToJsonNode(item));
                }
                return arr;
            }
            default:
                return JsonValue.Create(value.ToString());
        }
    }

    private static JsonNode? RedactSecretsForDisplay(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonObject obj)
        {
            var redacted = new JsonObject();
            var itemIsSecret = IsSecretFlagTrue(obj);

            foreach (var (key, val) in obj)
            {
                if (val is not null &&
                    (IsWriteOnlySecretPropertyName(key) ||
                     (itemIsSecret && string.Equals(key, "value", StringComparison.OrdinalIgnoreCase))))
                {
                    redacted[key] = JsonValue.Create(RedactedSecretValue);
                }
                else
                {
                    redacted[key] = RedactSecretsForDisplay(val);
                }
            }

            return redacted;
        }

        if (node is JsonArray arr)
        {
            var redactedArr = new JsonArray();
            foreach (var item in arr)
            {
                redactedArr.Add(RedactSecretsForDisplay(item));
            }
            return redactedArr;
        }

        return node.DeepClone();
    }

    private static bool IsSecretFlagTrue(JsonObject obj)
    {
        foreach (var (key, val) in obj)
        {
            if (!string.Equals(key, "isSecret", StringComparison.OrdinalIgnoreCase) || val is null)
            {
                continue;
            }

            if (val is JsonValue jsonVal)
            {
                if (jsonVal.TryGetValue<bool>(out var boolVal))
                {
                    return boolVal;
                }

                if (string.Equals(jsonVal.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string FormatJsonNode(JsonNode? node)
    {
        var redacted = RedactSecretsForDisplay(node);
        return redacted is null ? "null" : redacted.ToJsonString();
    }

    private static string FormatValue(object? val) =>
        FormatJsonNode(ConvertPlainValueToJsonNode(val));

    private static string NormalizeMode(string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "container" or "containersandbox" => "containersandbox",
        "wsl" or "wsldirect" => "wsldirect",
        "host" or "barehost" => "barehost",
        var other => other
    };
}
