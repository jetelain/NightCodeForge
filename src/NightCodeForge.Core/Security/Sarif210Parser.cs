using System.Text.Json;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Security;

public sealed record SarifRuleMetadata(
    string Id,
    string? Name,
    string? ShortDescription,
    string? FullDescription,
    string? HelpText,
    string? HelpMarkdown,
    string? HelpUri,
    string? DefaultLevel,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> Properties);

public sealed record SarifResult(
    string RuleId,
    string? Level,
    string Message,
    string? FilePath,
    int? StartLine,
    int? EndLine,
    int? StartColumn,
    string? Snippet,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> Properties);

public sealed record SarifRun(
    string? ToolName,
    string? ToolVersion,
    IReadOnlyDictionary<string, SarifRuleMetadata> Rules,
    IReadOnlyList<SarifResult> Results,
    IReadOnlyDictionary<string, string>? Properties = null);

public sealed record SarifDocument(IReadOnlyList<SarifRun> Runs);

/// <summary>
/// Shared SARIF 2.1.0 parser used by DevSkim SAST and DiffGuard Guardrail scanners.
/// Handles rule metadata extraction, inline suppressions, URI decoding, and Windows/WSL path relativization.
/// </summary>
public static partial class Sarif210Parser
{
    private const string RejectedSuppressionStatus = "rejected";
    private const string UnderReviewSuppressionStatus = "underReview";

    [GeneratedRegex(@"^([a-zA-Z]):/(.*)$")]
    private static partial Regex WindowsDrivePathRegex();

    [GeneratedRegex(@"^/mnt/([a-zA-Z])/(.*)$")]
    private static partial Regex WslMountPathRegex();

    [GeneratedRegex(@"^//wsl(?:\.localhost|\$)/[^/]+(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex WslUncPathRegex();

    [GeneratedRegex(@"```[^\r\n`]*\r?\n([\s\S]*?)\r?\n```")]
    private static partial Regex MarkdownFencedCodeRegex();

    /// <summary>
    /// Reads and parses a SARIF 2.1.0 file from disk. Throws <see cref="SarifParseException"/> if missing or malformed.
    /// </summary>
    public static SarifDocument ParseFile(string sarifFilePath, IEnumerable<string>? workspaceRootPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(sarifFilePath) || !File.Exists(sarifFilePath))
        {
            throw new SarifParseException($"Expected SARIF output file '{sarifFilePath}' was not found.");
        }

        string content;
        try
        {
            content = File.ReadAllText(sarifFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SarifParseException($"Failed to read SARIF output file '{sarifFilePath}': {ex.Message}", ex);
        }

        return Parse(content, workspaceRootPrefixes);
    }

    /// <summary>
    /// Parses SARIF 2.1.0 JSON content. Throws <see cref="SarifParseException"/> when empty or malformed.
    /// </summary>
    public static SarifDocument Parse(string sarifJson, IEnumerable<string>? workspaceRootPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(sarifJson))
        {
            throw new SarifParseException("SARIF output payload is empty.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(sarifJson);
        }
        catch (JsonException ex)
        {
            throw new SarifParseException($"Invalid SARIF JSON payload: {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new SarifParseException("SARIF root JSON element must be an object.");
            }

            if (!doc.RootElement.TryGetProperty("runs", out var runsEl) || runsEl.ValueKind == JsonValueKind.Null)
            {
                return new SarifDocument(Array.Empty<SarifRun>());
            }

            if (runsEl.ValueKind != JsonValueKind.Array)
            {
                throw new SarifParseException("SARIF 'runs' property must be a JSON array.");
            }

            var expandedPrefixes = ExpandRootPrefixes(workspaceRootPrefixes);
            var runs = new List<SarifRun>();

            foreach (var runEl in runsEl.EnumerateArray())
            {
                if (runEl.ValueKind != JsonValueKind.Object)
                {
                    throw new SarifParseException("Each entry in SARIF 'runs' must be a JSON object.");
                }

                runs.Add(ParseRun(runEl, expandedPrefixes));
            }

            return new SarifDocument(runs);
        }
    }

    private static SarifRun ParseRun(JsonElement runEl, IReadOnlyList<string> expandedPrefixes)
    {
        string? toolName = null;
        string? toolVersion = null;
        var rules = new Dictionary<string, SarifRuleMetadata>(StringComparer.OrdinalIgnoreCase);
        var driverRulesList = new List<SarifRuleMetadata?>();

        if (runEl.TryGetProperty("tool", out var toolEl) && toolEl.ValueKind == JsonValueKind.Object)
        {
            if (toolEl.TryGetProperty("driver", out var driverEl) && driverEl.ValueKind == JsonValueKind.Object)
            {
                toolName = GetStringProperty(driverEl, "name");
                toolVersion = GetStringProperty(driverEl, "version") ?? GetStringProperty(driverEl, "semanticVersion");
                CollectRules(driverEl, rules, driverRulesList);
            }

            if (toolEl.TryGetProperty("extensions", out var extensionsEl) && extensionsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var extEl in extensionsEl.EnumerateArray())
                {
                    if (extEl.ValueKind == JsonValueKind.Object)
                    {
                        CollectRules(extEl, rules, indexedRulesList: null);
                    }
                }
            }
        }

        var originalUriBaseIds = ExtractOriginalUriBaseIds(runEl);

        var results = new List<SarifResult>();
        if (runEl.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind != JsonValueKind.Null)
        {
            if (resultsEl.ValueKind != JsonValueKind.Array)
            {
                throw new SarifParseException("SARIF run 'results' property must be a JSON array.");
            }

            foreach (var resultEl in resultsEl.EnumerateArray())
            {
                if (resultEl.ValueKind != JsonValueKind.Object)
                {
                    throw new SarifParseException("Each entry in SARIF 'results' must be a JSON object.");
                }

                if (IsSuppressed(resultEl))
                {
                    continue;
                }

                results.Add(ParseResult(resultEl, rules, driverRulesList, originalUriBaseIds, expandedPrefixes));
            }
        }

        var (_, runProperties) = ExtractPropertiesAndTags(runEl);
        return new SarifRun(toolName, toolVersion, rules, results, runProperties);
    }

    private static void CollectRules(
        JsonElement componentEl,
        IDictionary<string, SarifRuleMetadata> rules,
        IList<SarifRuleMetadata?>? indexedRulesList)
    {
        if (!componentEl.TryGetProperty("rules", out var rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var ruleEl in rulesEl.EnumerateArray())
        {
            if (ruleEl.ValueKind != JsonValueKind.Object)
            {
                indexedRulesList?.Add(null);
                continue;
            }

            var id = GetStringProperty(ruleEl, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                indexedRulesList?.Add(null);
                continue;
            }

            var name = GetStringProperty(ruleEl, "name");
            var shortDesc = GetMultiformatMessageText(ruleEl, "shortDescription");
            var fullDesc = GetMultiformatMessageText(ruleEl, "fullDescription");
            var (helpText, helpMarkdown) = GetHelpTexts(ruleEl);
            var helpUri = GetStringProperty(ruleEl, "helpUri");

            string? defaultLevel = null;
            if (ruleEl.TryGetProperty("defaultConfiguration", out var defaultCfgEl) && defaultCfgEl.ValueKind == JsonValueKind.Object)
            {
                defaultLevel = GetStringProperty(defaultCfgEl, "level");
            }

            var (tags, props) = ExtractPropertiesAndTags(ruleEl);
            var metadata = new SarifRuleMetadata(
                id,
                name,
                shortDesc,
                fullDesc,
                helpText,
                helpMarkdown,
                helpUri,
                defaultLevel,
                tags,
                props);

            rules[id] = metadata;
            indexedRulesList?.Add(metadata);
        }
    }

    private static IReadOnlyDictionary<string, string> ExtractOriginalUriBaseIds(JsonElement runEl)
    {
        var raw = new Dictionary<string, (string? Uri, string? UriBaseId)>(StringComparer.OrdinalIgnoreCase);
        if (!runEl.TryGetProperty("originalUriBaseIds", out var baseIdsEl) || baseIdsEl.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var prop in baseIdsEl.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            raw[prop.Name] = (GetStringProperty(prop.Value, "uri"), GetStringProperty(prop.Value, "uriBaseId"));
        }

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in raw.Keys)
        {
            var chain = ResolveUriBaseIdChain(key, raw, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(chain))
            {
                resolved[key] = chain;
            }
        }

        return resolved;
    }

    private static string? ResolveUriBaseIdChain(
        string key,
        IReadOnlyDictionary<string, (string? Uri, string? UriBaseId)> raw,
        ISet<string> visiting)
    {
        if (!visiting.Add(key) || !raw.TryGetValue(key, out var entry))
        {
            return null;
        }

        var currentUri = entry.Uri?.Trim();
        if (!string.IsNullOrWhiteSpace(entry.UriBaseId) &&
            (string.IsNullOrWhiteSpace(currentUri) || !IsAbsoluteArtifactUri(currentUri)))
        {
            var parent = ResolveUriBaseIdChain(entry.UriBaseId.Trim(), raw, visiting);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                currentUri = string.IsNullOrWhiteSpace(currentUri)
                    ? parent
                    : $"{parent.TrimEnd('/')}/{currentUri.TrimStart('/')}";
            }
        }

        visiting.Remove(key);
        return currentUri;
    }

    private static bool IsSuppressed(JsonElement resultEl)
    {
        if (!resultEl.TryGetProperty("suppressions", out var suppressionsEl) || suppressionsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var suppressionEl in suppressionsEl.EnumerateArray())
        {
            if (suppressionEl.ValueKind != JsonValueKind.Object)
            {
                throw new SarifParseException("Each entry in SARIF 'suppressions' must be a JSON object.");
            }

            var status = GetStringProperty(suppressionEl, "status");
            if (!string.Equals(status, RejectedSuppressionStatus, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(status, UnderReviewSuppressionStatus, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static SarifResult ParseResult(
        JsonElement resultEl,
        IReadOnlyDictionary<string, SarifRuleMetadata> rules,
        IReadOnlyList<SarifRuleMetadata?> driverRulesList,
        IReadOnlyDictionary<string, string> originalUriBaseIds,
        IReadOnlyList<string> expandedPrefixes)
    {
        var ruleId = GetStringProperty(resultEl, "ruleId") ?? string.Empty;
        int? ruleIndex = GetIntProperty(resultEl, "ruleIndex");

        if (resultEl.TryGetProperty("rule", out var ruleRefEl) &&
            ruleRefEl.ValueKind == JsonValueKind.Object)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                ruleId = GetStringProperty(ruleRefEl, "id") ?? string.Empty;
            }

            ruleIndex ??= GetIntProperty(ruleRefEl, "index");
        }

        SarifRuleMetadata? ruleMeta = null;
        if (!string.IsNullOrWhiteSpace(ruleId))
        {
            rules.TryGetValue(ruleId, out ruleMeta);
        }

        if (ruleMeta == null &&
            ruleIndex is >= 0 &&
            ruleIndex.Value < driverRulesList.Count &&
            driverRulesList[ruleIndex.Value] is { } indexedRule)
        {
            ruleMeta = indexedRule;
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                ruleId = ruleMeta.Id;
            }
        }

        var level = GetStringProperty(resultEl, "level") ?? ruleMeta?.DefaultLevel;
        var message = GetMultiformatMessageText(resultEl, "message") ?? string.Empty;

        string? filePath = null;
        int? startLine = null;
        int? endLine = null;
        int? startColumn = null;
        string? snippet = null;

        if (resultEl.TryGetProperty("locations", out var locationsEl) &&
            locationsEl.ValueKind == JsonValueKind.Array &&
            locationsEl.GetArrayLength() > 0)
        {
            var firstLoc = locationsEl[0];
            if (firstLoc.ValueKind == JsonValueKind.Object &&
                firstLoc.TryGetProperty("physicalLocation", out var physEl) &&
                physEl.ValueKind == JsonValueKind.Object)
            {
                if (physEl.TryGetProperty("artifactLocation", out var artifactEl) &&
                    artifactEl.ValueKind == JsonValueKind.Object)
                {
                    var rawUri = GetStringProperty(artifactEl, "uri");
                    var uriBaseId = GetStringProperty(artifactEl, "uriBaseId");
                    if (!string.IsNullOrWhiteSpace(uriBaseId) &&
                        (string.IsNullOrWhiteSpace(rawUri) || !IsAbsoluteArtifactUri(rawUri)) &&
                        originalUriBaseIds.TryGetValue(uriBaseId.Trim(), out var baseUri) &&
                        !string.IsNullOrWhiteSpace(baseUri))
                    {
                        rawUri = string.IsNullOrWhiteSpace(rawUri)
                            ? baseUri
                            : $"{baseUri.TrimEnd('/')}/{rawUri.TrimStart('/')}";
                    }

                    filePath = NormalizePathWithExpandedPrefixes(rawUri, expandedPrefixes);
                }

                if (physEl.TryGetProperty("region", out var regionEl) && regionEl.ValueKind == JsonValueKind.Object)
                {
                    startLine = GetIntProperty(regionEl, "startLine");
                    endLine = GetIntProperty(regionEl, "endLine");
                    startColumn = GetIntProperty(regionEl, "startColumn");
                    snippet = GetRegionSnippet(regionEl);
                }

                if (string.IsNullOrWhiteSpace(snippet) &&
                    physEl.TryGetProperty("contextRegion", out var contextRegionEl) &&
                    contextRegionEl.ValueKind == JsonValueKind.Object)
                {
                    snippet = GetRegionSnippet(contextRegionEl);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(snippet))
        {
            snippet = GetFencedMarkdownSnippet(resultEl);
        }

        var (tags, props) = ExtractPropertiesAndTags(resultEl);

        return new SarifResult(
            ruleId,
            level,
            message,
            filePath,
            startLine,
            endLine,
            startColumn,
            snippet,
            tags,
            props);
    }

    private static string? GetFencedMarkdownSnippet(JsonElement resultEl)
    {
        if (!resultEl.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var markdown = GetStringProperty(msgEl, "markdown");
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }

        var match = MarkdownFencedCodeRegex().Match(markdown);
        if (!match.Success)
        {
            return null;
        }

        var body = match.Groups[1].Value.TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    private static string? GetRegionSnippet(JsonElement regionEl)
    {
        if (regionEl.TryGetProperty("snippet", out var snippetEl) && snippetEl.ValueKind == JsonValueKind.Object)
        {
            return GetStringProperty(snippetEl, "text");
        }

        return null;
    }

    private static (IReadOnlyList<string> Tags, IReadOnlyDictionary<string, string> Properties) ExtractPropertiesAndTags(JsonElement element)
    {
        var tags = new List<string>();
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!element.TryGetProperty("properties", out var propsEl) || propsEl.ValueKind != JsonValueKind.Object)
        {
            return (tags, props);
        }

        foreach (var prop in propsEl.EnumerateObject())
        {
            if (string.Equals(prop.Name, "tags", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var tagEl in prop.Value.EnumerateArray())
                {
                    if (tagEl.ValueKind == JsonValueKind.String)
                    {
                        var val = tagEl.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            tags.Add(val.Trim());
                        }
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString();
                if (val != null)
                {
                    props[prop.Name] = val;
                }
            }
            else if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                props[prop.Name] = prop.Value.ToString();
            }
        }

        return (tags, props);
    }

    private static (string? Text, string? Markdown) GetHelpTexts(JsonElement element)
    {
        if (!element.TryGetProperty("help", out var helpEl) || helpEl.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        return (GetStringProperty(helpEl, "text"), GetStringProperty(helpEl, "markdown"));
    }

    private static string? GetMultiformatMessageText(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var msgEl) || msgEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetStringProperty(msgEl, "text") ?? GetStringProperty(msgEl, "markdown");
    }

    private static string? GetStringProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static int? GetIntProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out var val))
        {
            return val;
        }

        return null;
    }

    /// <summary>
    /// Normalizes a SARIF artifact URI or file path to a clean workspace-relative path using <c>/</c> separators.
    /// </summary>
    public static string? NormalizePath(string? rawUri, IEnumerable<string>? workspaceRootPrefixes = null)
    {
        var expanded = ExpandRootPrefixes(workspaceRootPrefixes);
        return NormalizePathWithExpandedPrefixes(rawUri, expanded);
    }

    private static string? NormalizePathWithExpandedPrefixes(string? rawUri, IReadOnlyList<string> expandedPrefixes)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return null;
        }

        var path = UnwrapFileUri(rawUri.Trim());
        path = CollapseSlashes(path.Replace('\\', '/'));

        var matchedPrefix = false;
        if (expandedPrefixes.Count > 0)
        {
            (path, matchedPrefix) = StripMatchingPrefix(path, expandedPrefixes);
        }

        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        if (expandedPrefixes.Count == 0 || matchedPrefix)
        {
            path = path.TrimStart('/');
        }

        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private static string UnwrapFileUri(string rawUri, bool unescapeNonFileUri = true)
    {
        if (!rawUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!unescapeNonFileUri || rawUri.Contains('\\', StringComparison.Ordinal) || WindowsDrivePathRegex().IsMatch(rawUri))
            {
                return rawUri;
            }

            return Uri.UnescapeDataString(rawUri);
        }

        var safeUri = rawUri
            .Replace("#", "%23", StringComparison.Ordinal)
            .Replace("?", "%3F", StringComparison.Ordinal);

        if (Uri.TryCreate(safeUri, UriKind.Absolute, out var parsedUri) && parsedUri.IsFile)
        {
            var local = parsedUri.LocalPath;
            if (parsedUri.IsUnc &&
                !string.IsNullOrEmpty(parsedUri.Host) &&
                !local.StartsWith("//", StringComparison.Ordinal) &&
                !local.StartsWith(@"\\", StringComparison.Ordinal))
            {
                local = $"//{parsedUri.Host}{Uri.UnescapeDataString(parsedUri.AbsolutePath)}";
            }
            else if (local.Length >= 3 && local[0] == '/' && char.IsLetter(local[1]) && local[2] == ':')
            {
                local = local[1..];
            }

            return local;
        }

        var stripped = rawUri["file://".Length..];
        stripped = Uri.UnescapeDataString(stripped);
        if (stripped.Length >= 3 && stripped[0] == '/' && char.IsLetter(stripped[1]) && stripped[2] == ':')
        {
            stripped = stripped[1..];
        }

        return stripped;
    }

    private static IReadOnlyList<string> ExpandRootPrefixes(IEnumerable<string>? rawPrefixes)
    {
        if (rawPrefixes == null)
        {
            return Array.Empty<string>();
        }

        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawPrefixes)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normalized = CollapseSlashes(UnwrapFileUri(raw.Trim(), unescapeNonFileUri: false).Replace('\\', '/')).TrimEnd('/');
            if (normalized.Length == 0)
            {
                continue;
            }

            variants.Add(normalized);

            var driveMatch = WindowsDrivePathRegex().Match(normalized);
            if (driveMatch.Success)
            {
                var drive = driveMatch.Groups[1].Value.ToLowerInvariant();
                var rest = driveMatch.Groups[2].Value;
                variants.Add($"/mnt/{drive}/{rest}".TrimEnd('/'));
            }

            var wslMountMatch = WslMountPathRegex().Match(normalized);
            if (wslMountMatch.Success)
            {
                var drive = char.ToUpperInvariant(wslMountMatch.Groups[1].Value[0]);
                var rest = wslMountMatch.Groups[2].Value;
                variants.Add($"{drive}:/{rest}".TrimEnd('/'));
            }

            var wslUncMatch = WslUncPathRegex().Match(normalized);
            if (wslUncMatch.Success)
            {
                var innerLinux = wslUncMatch.Groups[1].Value.TrimEnd('/');
                if (innerLinux.Length > 0)
                {
                    variants.Add(innerLinux);
                }
            }
        }

        return variants
            .OrderByDescending(p => p.Length)
            .ToList();
    }

    private static (string Path, bool Matched) StripMatchingPrefix(string normalizedPath, IReadOnlyList<string> expandedPrefixes)
    {
        var candidates = new List<string> { normalizedPath };
        var uncMatch = WslUncPathRegex().Match(normalizedPath);
        if (uncMatch.Success && uncMatch.Groups[1].Value.Length > 0)
        {
            candidates.Add(uncMatch.Groups[1].Value);
        }

        foreach (var prefix in expandedPrefixes)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return (string.Empty, true);
                }

                if (candidate.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return (candidate[(prefix.Length + 1)..], true);
                }
            }
        }

        return (normalizedPath, false);
    }

    private static string CollapseSlashes(string path)
    {
        if (!path.Contains("//", StringComparison.Ordinal))
        {
            return path;
        }

        var preserveUnc = path.StartsWith("//", StringComparison.Ordinal);
        var collapsed = string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        if (preserveUnc)
        {
            return "//" + collapsed;
        }

        return path.StartsWith('/') ? "/" + collapsed : collapsed;
    }

    private static bool IsAbsoluteArtifactUri(string uri)
    {
        var trimmed = uri.Trim();
        return trimmed.Contains("://", StringComparison.Ordinal) ||
               trimmed.StartsWith('/') ||
               trimmed.StartsWith('\\') ||
               WindowsDrivePathRegex().IsMatch(trimmed.Replace('\\', '/'));
    }
}
