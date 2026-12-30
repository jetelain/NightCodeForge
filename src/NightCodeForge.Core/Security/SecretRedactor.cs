using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Default <see cref="ISecretRedactor"/> combining active runtime secret snapshots from
/// <see cref="IApiKeySecretStore"/>, <see cref="IGitHubTokenStore"/>, and <see cref="ISandboxSecretStore"/>,
/// <see cref="GitCredentialRedactor"/>, and high-confidence credential pattern matching.
/// </summary>
public sealed partial class SecretRedactor : ISecretRedactor, IDisposable
{
    public const string RedactedPlaceholder = GitCredentialRedactor.RedactedPlaceholder;
    public const int MinimumKnownSecretLength = 6;
    private const string ProtectedDataPropertyName = "ProtectedData";
    private const string AuthorizationHeaderPropertyName = "Authorization";
    private const int MaxNestedJsonRedactionDepth = 4;
    private const int MaxMetadataRedactionDepth = 4;

    private static readonly JsonSerializerOptions CompactJsonOptions = new() { WriteIndented = false };

    private static readonly HashSet<string> StandardAuthSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Basic",
        "Bearer",
        "Token",
        "Digest",
        "ApiKey",
        "Api-Key",
        "OAuth",
        "Negotiate",
        "NTLM",
        "AWS4-HMAC-SHA256",
        "HOBA",
        "Mutual",
        "SCRAM-SHA-256"
    };

    private static readonly string[] SecretKeySuffixes =
    [
        "key",
        "secret",
        "token",
        "password",
        "passwd",
        "pwd",
        "credential",
        "credentials"
    ];

    private static readonly HashSet<string> NonSecretLiteralValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "true",
        "false",
        "null"
    };

    private sealed record ActiveSecretsCache(
        IReadOnlyCollection<string>? ApiSecretsRef,
        IReadOnlyCollection<string>? GitHubSecretsRef,
        IReadOnlyCollection<string>? SandboxSecretsRef,
        long Version,
        string[] SortedSecrets);

    private readonly IApiKeySecretStore? _apiKeySecretStore;
    private readonly IGitHubTokenStore? _gitHubTokenStore;
    private readonly ISandboxSecretStore? _sandboxSecretStore;
    private readonly object _snapshotGate = new();
    private volatile ActiveSecretsCache _activeSecretsCache = new(null, null, null, -1, Array.Empty<string>());
    private long _storeChangeVersion;
    private int _disposed;

    [ActivatorUtilitiesConstructor]
    public SecretRedactor(
        IApiKeySecretStore apiKeySecretStore,
        IGitHubTokenStore gitHubTokenStore,
        ISandboxSecretStore sandboxSecretStore)
    {
        _apiKeySecretStore = apiKeySecretStore ?? throw new ArgumentNullException(nameof(apiKeySecretStore));
        _gitHubTokenStore = gitHubTokenStore ?? throw new ArgumentNullException(nameof(gitHubTokenStore));
        _sandboxSecretStore = sandboxSecretStore ?? throw new ArgumentNullException(nameof(sandboxSecretStore));

        _apiKeySecretStore.SecretChanged += OnApiKeySecretChanged;
        _gitHubTokenStore.SecretChanged += OnGitHubSecretChanged;
        _sandboxSecretStore.SecretChanged += OnSandboxSecretChanged;
        _ = GetActiveSecretsSnapshot();
    }

    private SecretRedactor()
    {
    }

    /// <summary>
    /// Creates a pattern-only <see cref="SecretRedactor"/> for store-free execution contexts (e.g., unit tests or lightweight CLI hosts).
    /// </summary>
    public static SecretRedactor CreatePatternOnly() => new();

    // Standalone Bearer tokens requiring at least one digit or token punctuation so English prose like "Bearer authentication" is untouched.
    [GeneratedRegex(@"(?i)\b(Bearer[ \t]+)(?!\[REDACTED\])(?=[A-Za-z0-9._~+/=-]*[0-9._~+/=-])[A-Za-z0-9._~+/=-]{12,}", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    // JSON Web Tokens (header.payload.signature)
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    // OpenAI / OpenRouter / Anthropic keys (sk-proj-, sk-svcacct-, sk-admin-, sk-or-v1-, sk-or-, sk-ant-, or generic sk-<16+>)
    [GeneratedRegex(@"\b(?:sk-(?:proj-|svcacct-|admin-|or-v1-|or-|ant-(?:api\d{2}-)?)[A-Za-z0-9_-]{8,}|sk-[A-Za-z0-9_-]{16,})(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex SkApiKeyRegex();

    // Google API keys
    [GeneratedRegex(@"\bAIza[0-9A-Za-z_-]{30,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleApiKeyRegex();

    // Slack tokens
    [GeneratedRegex(@"\bxox[baprs]-[0-9A-Za-z-]{10,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenRegex();

    // AWS Access Key IDs
    [GeneratedRegex(@"\b(?:AKIA|ASIA|ABIA|ACCA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyIdRegex();

    // PEM Private Key blocks
    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----[\s\S]*?-----END (?:[A-Z0-9 ]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    // Database/broker URI connection strings with embedded password: scheme://user:pass@host
    [GeneratedRegex(@"(?i)((?:postgres(?:ql)?|mysql|mariadb|mongodb(?:\+srv)?|rediss?|amqps?|mssql|ftp|sftp)://[^/\s:@]*:)(?!\[REDACTED\])([^\s/]+)(@[^/\s@]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionUriPasswordRegex();

    // Semicolon-delimited connection-string Password/Pwd/SharedAccessKey/AccountKey/AccessKey preceded by ';'
    [GeneratedRegex(@"(?i)(;\s*(?:Password|Pwd|SharedAccessKey|AccountKey|AccessKey)\s*=\s*)(?:""(?!\[REDACTED\])([^""\r\n]+)""|'(?!\[REDACTED\])([^'\r\n]+)'|\\""(?!\[REDACTED\])((?:[^""\\\r\n]|\\[^""\r\n])+)\\""|(?!\[REDACTED\])((?:(?!\\"")[^;\r\n""'`])+))", RegexOptions.CultureInvariant)]
    private static partial Regex SemicolonConnectionSecretRegex();

    // Leading Password=...;OtherKey=... in a connection string literal or start-of-string
    [GeneratedRegex(@"(?i)((?:^|[""'])\s*(?:Password|Pwd|SharedAccessKey|AccountKey|AccessKey)\s*=\s*)(?:""(?!\[REDACTED\])([^""\r\n]+)""|'(?!\[REDACTED\])([^'\r\n]+)'|\\""(?!\[REDACTED\])((?:[^""\\\r\n]|\\[^""\r\n])+)\\""|(?!\[REDACTED\])((?:(?!\\"")[^;\r\n""'`])+))(?=;\s*[A-Za-z][A-Za-z0-9 _-]*=)", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingConnectionSecretRegex();

    // .env / `env` / `export` uppercase secret assignments
    [GeneratedRegex(@"(?m)^([ \t]*(?:export[ \t]+)?(?:[A-Z][A-Z0-9_]*_(?:KEY|APIKEY|SECRET|TOKEN|PASSWORD|PASSWD|PASS|CREDENTIAL|CREDENTIALS)|API_KEY|APIKEY|SECRET_KEY|ACCESS_TOKEN|REFRESH_TOKEN|AUTH_TOKEN|PRIVATE_KEY|CLIENT_SECRET)[ \t]*=[ \t]*)([""']?)(?!\[REDACTED\])([^\r\n]+?)\2(?=[ \t]*\r?$)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentSecretRegex();

    // Inline shell/JSON/tool-output uppercase secret assignments without spaces around '='
    [GeneratedRegex(@"(?:(?<=^)|(?<=[\s:;,""'`({\[]))((?:export[ \t]+)?(?:[A-Z][A-Z0-9_]*_(?:KEY|APIKEY|SECRET|TOKEN|PASSWORD|PASSWD|PASS|CREDENTIAL|CREDENTIALS)|API_KEY|APIKEY|SECRET_KEY|ACCESS_TOKEN|REFRESH_TOKEN|AUTH_TOKEN|PRIVATE_KEY|CLIENT_SECRET)=)(?:""(?!\[REDACTED\])([^""\r\n]+)""|'(?!\[REDACTED\])([^'\r\n]+)'|\\""(?!\[REDACTED\])((?:[^""\\\r\n]|\\[^""\r\n])+)\\""|(?!\[REDACTED\])([^\s""'`,;)}\]\\]+))", RegexOptions.CultureInvariant)]
    private static partial Regex InlineEnvAssignmentSecretRegex();

    // `dotnet user-secrets list` hierarchical colon keys (e.g. OpenAi:ApiKey = sk-...)
    [GeneratedRegex(@"(?m)^([ \t]*[A-Za-z0-9_.-]+(?::[A-Za-z0-9_.-]+)+[ \t]*=[ \t]*)([""']?)(?!\[REDACTED\])([^\r\n]+?)\2(?=[ \t]*\r?$)", RegexOptions.CultureInvariant)]
    private static partial Regex UserSecretsAssignmentRegex();

    [return: NotNullIfNotNull(nameof(input))]
    public string? Redact(string? input)
    {
        if (input is null)
        {
            return null;
        }

        if (input.Length == 0)
        {
            return string.Empty;
        }

        var result = input;

        // 1. Redact exact active runtime secrets (longest-first so prefixed secrets never leave fragments)
        var activeSecrets = GetActiveSecretsSnapshot();
        for (int i = 0; i < activeSecrets.Count; i++)
        {
            var secret = activeSecrets[i];
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
            }
        }

        // 2. Apply GitCredentialRedactor (http.extraHeader, Authorization headers, URL user:pass/token@host, GitHub PATs)
        result = GitCredentialRedactor.Redact(result);

        // 3. Apply high-confidence credential patterns
        result = PemPrivateKeyRegex().Replace(result, RedactedPlaceholder);
        result = JwtRegex().Replace(result, RedactedPlaceholder);
        result = BearerTokenRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = SkApiKeyRegex().Replace(result, RedactedPlaceholder);
        result = GoogleApiKeyRegex().Replace(result, RedactedPlaceholder);
        result = SlackTokenRegex().Replace(result, RedactedPlaceholder);
        result = AwsAccessKeyIdRegex().Replace(result, RedactedPlaceholder);
        result = ConnectionUriPasswordRegex().Replace(result, $"$1{RedactedPlaceholder}$3");
        result = SemicolonConnectionSecretRegex().Replace(result, ReplaceConnectionSecretMatch);
        result = LeadingConnectionSecretRegex().Replace(result, ReplaceConnectionSecretMatch);

        result = EnvAssignmentSecretRegex().Replace(result, match =>
        {
            var rawVal = match.Groups[3].Value.Trim();
            if (ShouldSkipAssignmentValue(rawVal) || NonSecretLiteralValues.Contains(rawVal))
            {
                return match.Value;
            }

            return $"{match.Groups[1].Value}{match.Groups[2].Value}{RedactedPlaceholder}{match.Groups[2].Value}";
        });

        result = InlineEnvAssignmentSecretRegex().Replace(result, match =>
        {
            if (match.Groups[2].Success)
            {
                var quotedVal = match.Groups[2].Value.Trim();
                if (ShouldSkipAssignmentValue(quotedVal) || NonSecretLiteralValues.Contains(quotedVal))
                {
                    return match.Value;
                }

                return $"{match.Groups[1].Value}\"{RedactedPlaceholder}\"";
            }

            if (match.Groups[3].Success)
            {
                var singleQuotedVal = match.Groups[3].Value.Trim();
                if (ShouldSkipAssignmentValue(singleQuotedVal) || NonSecretLiteralValues.Contains(singleQuotedVal))
                {
                    return match.Value;
                }

                return $"{match.Groups[1].Value}'{RedactedPlaceholder}'";
            }

            if (match.Groups[4].Success)
            {
                var jsonEscapedVal = match.Groups[4].Value.Trim();
                if (ShouldSkipAssignmentValue(jsonEscapedVal) || NonSecretLiteralValues.Contains(jsonEscapedVal))
                {
                    return match.Value;
                }

                return $"{match.Groups[1].Value}\\\"{RedactedPlaceholder}\\\"";
            }

            var unquotedVal = match.Groups[5].Value.Trim();
            if (ShouldSkipAssignmentValue(unquotedVal) || NonSecretLiteralValues.Contains(unquotedVal))
            {
                return match.Value;
            }

            return $"{match.Groups[1].Value}{RedactedPlaceholder}";
        });

        result = UserSecretsAssignmentRegex().Replace(result, match =>
        {
            var prefix = match.Groups[1].Value;
            var rawVal = match.Groups[3].Value.Trim();
            if (!IsSensitiveColonKeyPrefix(prefix) || ShouldSkipAssignmentValue(rawVal) || NonSecretLiteralValues.Contains(rawVal))
            {
                return match.Value;
            }

            return $"{prefix}{match.Groups[2].Value}{RedactedPlaceholder}{match.Groups[2].Value}";
        });

        return result;
    }

    public bool ContainsSecret(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        return !string.Equals(Redact(input), input, StringComparison.Ordinal);
    }

    public IReadOnlyList<string> GetActiveSecretsSnapshot()
    {
        if (_apiKeySecretStore == null && _gitHubTokenStore == null && _sandboxSecretStore == null)
        {
            return Array.Empty<string>();
        }

        var version = Interlocked.Read(ref _storeChangeVersion);
        var apiSecrets = _apiKeySecretStore?.GetKnownActiveSecrets();
        var gitHubSecrets = _gitHubTokenStore?.GetKnownActiveSecrets();
        var sandboxSecrets = _sandboxSecretStore?.GetKnownActiveSecrets();
        var cached = _activeSecretsCache;

        if (cached.Version == version &&
            ReferenceEquals(cached.ApiSecretsRef, apiSecrets) &&
            ReferenceEquals(cached.GitHubSecretsRef, gitHubSecrets) &&
            ReferenceEquals(cached.SandboxSecretsRef, sandboxSecrets))
        {
            return cached.SortedSecrets;
        }

        lock (_snapshotGate)
        {
            version = Interlocked.Read(ref _storeChangeVersion);
            apiSecrets = _apiKeySecretStore?.GetKnownActiveSecrets();
            gitHubSecrets = _gitHubTokenStore?.GetKnownActiveSecrets();
            sandboxSecrets = _sandboxSecretStore?.GetKnownActiveSecrets();
            cached = _activeSecretsCache;

            if (cached.Version == version &&
                ReferenceEquals(cached.ApiSecretsRef, apiSecrets) &&
                ReferenceEquals(cached.GitHubSecretsRef, gitHubSecrets) &&
                ReferenceEquals(cached.SandboxSecretsRef, sandboxSecrets))
            {
                return cached.SortedSecrets;
            }

            var collected = new HashSet<string>(StringComparer.Ordinal);
            CollectSecrets(apiSecrets, collected);
            CollectSecrets(gitHubSecrets, collected);
            CollectSecrets(sandboxSecrets, collected);

            var sorted = collected.Count == 0
                ? Array.Empty<string>()
                : collected.OrderByDescending(s => s.Length).ThenBy(s => s, StringComparer.Ordinal).ToArray();

            _activeSecretsCache = new ActiveSecretsCache(apiSecrets, gitHubSecrets, sandboxSecrets, version, sorted);
            return sorted;
        }
    }

    public static IReadOnlyDictionary<string, object?>? RedactMetadata(
        ISecretRedactor secretRedactor,
        IReadOnlyDictionary<string, object?>? metadata)
    {
        ArgumentNullException.ThrowIfNull(secretRedactor);
        if (metadata == null || metadata.Count == 0)
        {
            return metadata;
        }

        return RedactMetadataDictionary(secretRedactor, metadata, depth: 0, out var changed)
            ? changed
            : metadata;
    }

    private static bool RedactMetadataDictionary(
        ISecretRedactor secretRedactor,
        IEnumerable<KeyValuePair<string, object?>> entries,
        int depth,
        out Dictionary<string, object?>? copy)
    {
        copy = null;
        if (depth > MaxMetadataRedactionDepth)
        {
            return false;
        }

        foreach (var (key, value) in entries)
        {
            if (TryRedactMetadataValue(secretRedactor, value, depth, out var redactedValue))
            {
                if (copy == null)
                {
                    copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (existingKey, existingVal) in entries)
                    {
                        copy[existingKey] = existingVal;
                    }
                }

                copy[key] = redactedValue;
            }
        }

        return copy != null;
    }

    private static bool TryRedactMetadataValue(
        ISecretRedactor secretRedactor,
        object? value,
        int depth,
        out object? redactedValue)
    {
        switch (value)
        {
            case string strVal:
            {
                var redacted = RedactJson(secretRedactor, strVal);
                if (!string.Equals(redacted, strVal, StringComparison.Ordinal))
                {
                    redactedValue = redacted;
                    return true;
                }
                break;
            }
            case IReadOnlyDictionary<string, object?> roDict when depth < MaxMetadataRedactionDepth:
            {
                if (RedactMetadataDictionary(secretRedactor, roDict, depth + 1, out var copy))
                {
                    redactedValue = copy;
                    return true;
                }
                break;
            }
            case IDictionary<string, object?> rwDict when depth < MaxMetadataRedactionDepth:
            {
                if (RedactMetadataDictionary(secretRedactor, rwDict, depth + 1, out var copy))
                {
                    redactedValue = copy;
                    return true;
                }
                break;
            }
            case string[] strArray:
            {
                string[]? arrayCopy = null;
                for (int i = 0; i < strArray.Length; i++)
                {
                    var item = strArray[i];
                    var redacted = RedactJson(secretRedactor, item);
                    if (!string.Equals(redacted, item, StringComparison.Ordinal))
                    {
                        arrayCopy ??= (string[])strArray.Clone();
                        arrayCopy[i] = redacted ?? string.Empty;
                    }
                }

                if (arrayCopy != null)
                {
                    redactedValue = arrayCopy;
                    return true;
                }
                break;
            }
            case IReadOnlyList<string> strList:
            {
                List<string>? listCopy = null;
                for (int i = 0; i < strList.Count; i++)
                {
                    var item = strList[i];
                    var redacted = RedactJson(secretRedactor, item);
                    if (!string.Equals(redacted, item, StringComparison.Ordinal))
                    {
                        listCopy ??= new List<string>(strList);
                        listCopy[i] = redacted ?? string.Empty;
                    }
                }

                if (listCopy != null)
                {
                    redactedValue = listCopy;
                    return true;
                }
                break;
            }
            case JsonElement jsonElement:
            {
                if (jsonElement.ValueKind == JsonValueKind.String)
                {
                    var rawStr = jsonElement.GetString();
                    var redacted = RedactJson(secretRedactor, rawStr);
                    if (!string.Equals(redacted, rawStr, StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(redacted));
                        redactedValue = doc.RootElement.Clone();
                        return true;
                    }
                }
                else if (jsonElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var rawJson = jsonElement.GetRawText();
                    var redactedJson = RedactJson(secretRedactor, rawJson);
                    if (!string.Equals(redactedJson, rawJson, StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(redactedJson);
                        redactedValue = doc.RootElement.Clone();
                        return true;
                    }
                }
                break;
            }
        }

        redactedValue = value;
        return false;
    }

    /// <summary>
    /// Structurally redacts string leaf values inside JSON objects/arrays (including nested JSON-encoded strings
    /// up to <see cref="MaxNestedJsonRedactionDepth"/> levels deep) while preserving JSON syntax and skipping
    /// <c>ProtectedData</c> reasoning signature fields. Falls back to <see cref="ISecretRedactor.Redact"/>
    /// when <paramref name="input"/> is not a valid JSON object or array.
    /// </summary>
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RedactJson(ISecretRedactor secretRedactor, string? input)
    {
        ArgumentNullException.ThrowIfNull(secretRedactor);
        if (input is null)
        {
            return null;
        }

        if (input.Length == 0)
        {
            return string.Empty;
        }

        if (!LooksLikeJsonContainer(input))
        {
            return secretRedactor.Redact(input);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(input);
        }
        catch (JsonException)
        {
            return secretRedactor.Redact(input);
        }

        if (root is not (JsonObject or JsonArray))
        {
            return secretRedactor.Redact(input);
        }

        return RedactJsonNode(root, secretRedactor, depth: 0)
            ? root.ToJsonString(CompactJsonOptions)
            : input;
    }

    private static bool RedactJsonNode(JsonNode node, ISecretRedactor secretRedactor, int depth)
    {
        bool modified = false;

        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kvp => kvp.Key).ToList())
            {
                if (string.Equals(key, ProtectedDataPropertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var child = obj[key];
                if (string.Equals(key, AuthorizationHeaderPropertyName, StringComparison.OrdinalIgnoreCase) &&
                    child is JsonValue authJv &&
                    authJv.TryGetValue<string>(out var authStrVal))
                {
                    var leafRedacted = RedactJsonStringLeaf(authStrVal, secretRedactor, depth);
                    var effectiveRedacted = string.Equals(leafRedacted, authStrVal, StringComparison.Ordinal)
                        ? RedactAuthorizationHeaderValue(authStrVal)
                        : leafRedacted;

                    if (!string.Equals(effectiveRedacted, authStrVal, StringComparison.Ordinal))
                    {
                        obj[key] = JsonValue.Create(effectiveRedacted);
                        modified = true;
                    }
                    continue;
                }

                if (TryRedactJsonChild(child, secretRedactor, depth, out var replacement))
                {
                    if (replacement is not null)
                    {
                        obj[key] = replacement;
                    }
                    modified = true;
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (TryRedactJsonChild(arr[i], secretRedactor, depth, out var replacement))
                {
                    if (replacement is not null)
                    {
                        arr[i] = replacement;
                    }
                    modified = true;
                }
            }
        }

        return modified;
    }

    private static bool TryRedactJsonChild(
        JsonNode? child,
        ISecretRedactor secretRedactor,
        int depth,
        out JsonNode? replacementNode)
    {
        replacementNode = null;
        if (child is JsonValue jv && jv.TryGetValue<string>(out var strVal))
        {
            var redacted = RedactJsonStringLeaf(strVal, secretRedactor, depth);
            if (!string.Equals(redacted, strVal, StringComparison.Ordinal))
            {
                replacementNode = JsonValue.Create(redacted);
                return true;
            }

            return false;
        }

        if (child is JsonObject or JsonArray)
        {
            return RedactJsonNode(child, secretRedactor, depth);
        }

        return false;
    }

    private static string RedactJsonStringLeaf(string value, ISecretRedactor secretRedactor, int depth)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (depth < MaxNestedJsonRedactionDepth && LooksLikeJsonContainer(value))
        {
            try
            {
                var nested = JsonNode.Parse(value);
                if (nested is JsonObject or JsonArray)
                {
                    return RedactJsonNode(nested, secretRedactor, depth + 1)
                        ? nested.ToJsonString(CompactJsonOptions)
                        : value;
                }
            }
            catch (JsonException)
            {
                // Not valid JSON (e.g., bracketed prose); fall through to plain text redaction.
            }
        }

        return secretRedactor.Redact(value);
    }

    private static string RedactAuthorizationHeaderValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var parts = value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !StandardAuthSchemes.Contains(parts[0]))
        {
            return value;
        }

        var credential = parts[1];
        if (ShouldSkipAssignmentValue(credential) || NonSecretLiteralValues.Contains(credential))
        {
            return value;
        }

        return $"{parts[0]} {RedactedPlaceholder}";
    }

    private static bool LooksLikeJsonContainer(string value)
    {
        var span = value.AsSpan().Trim();
        if (span.Length < 2)
        {
            return false;
        }

        return (span[0] == '{' && span[^1] == '}') ||
               (span[0] == '[' && span[^1] == ']');
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_apiKeySecretStore != null)
        {
            _apiKeySecretStore.SecretChanged -= OnApiKeySecretChanged;
        }

        if (_gitHubTokenStore != null)
        {
            _gitHubTokenStore.SecretChanged -= OnGitHubSecretChanged;
        }

        if (_sandboxSecretStore != null)
        {
            _sandboxSecretStore.SecretChanged -= OnSandboxSecretChanged;
        }
    }

    private void OnApiKeySecretChanged(object? sender, ApiKeySecretChangedEventArgs e)
    {
        Interlocked.Increment(ref _storeChangeVersion);
        _ = GetActiveSecretsSnapshot();
    }

    private void OnGitHubSecretChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _storeChangeVersion);
        _ = GetActiveSecretsSnapshot();
    }

    private void OnSandboxSecretChanged(object? sender, SandboxSecretChangedEventArgs e)
    {
        Interlocked.Increment(ref _storeChangeVersion);
        _ = GetActiveSecretsSnapshot();
    }

    private static string ReplaceConnectionSecretMatch(Match match)
    {
        var prefix = match.Groups[1].Value;
        if (match.Groups[2].Success)
        {
            var val = match.Groups[2].Value.Trim();
            return string.IsNullOrEmpty(val) || val.Contains(RedactedPlaceholder, StringComparison.Ordinal)
                ? match.Value
                : $"{prefix}\"{RedactedPlaceholder}\"";
        }

        if (match.Groups[3].Success)
        {
            var val = match.Groups[3].Value.Trim();
            return string.IsNullOrEmpty(val) || val.Contains(RedactedPlaceholder, StringComparison.Ordinal)
                ? match.Value
                : $"{prefix}'{RedactedPlaceholder}'";
        }

        if (match.Groups[4].Success)
        {
            var val = match.Groups[4].Value.Trim();
            return string.IsNullOrEmpty(val) || val.Contains(RedactedPlaceholder, StringComparison.Ordinal)
                ? match.Value
                : $"{prefix}\\\"{RedactedPlaceholder}\\\"";
        }

        var unquoted = match.Groups[5].Value.Trim();
        return string.IsNullOrEmpty(unquoted) || unquoted.Contains(RedactedPlaceholder, StringComparison.Ordinal)
            ? match.Value
            : $"{prefix}{RedactedPlaceholder}";
    }

    private static void CollectSecrets(IReadOnlyCollection<string>? source, HashSet<string> target)
    {
        if (source == null || source.Count == 0)
        {
            return;
        }

        foreach (var item in source)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            var trimmed = item.Trim();
            if (trimmed.Length >= MinimumKnownSecretLength &&
                !string.Equals(trimmed, RedactedPlaceholder, StringComparison.Ordinal))
            {
                target.Add(trimmed);
            }
        }
    }

    private static bool ShouldSkipAssignmentValue(string trimmedValue)
    {
        if (string.IsNullOrEmpty(trimmedValue) ||
            trimmedValue.Contains(RedactedPlaceholder, StringComparison.Ordinal))
        {
            return true;
        }

        // Preserve obvious documentation/env template placeholders like <your-key> or ${MY_SECRET}
        if ((trimmedValue.StartsWith('<') && trimmedValue.EndsWith('>')) ||
            (trimmedValue.StartsWith("${", StringComparison.Ordinal) && trimmedValue.EndsWith('}')))
        {
            return true;
        }

        return false;
    }

    private static bool IsSensitiveColonKeyPrefix(string assignmentPrefix)
    {
        var eqIdx = assignmentPrefix.IndexOf('=', StringComparison.Ordinal);
        var keyPart = (eqIdx >= 0 ? assignmentPrefix[..eqIdx] : assignmentPrefix).Trim();
        var lastColon = keyPart.LastIndexOf(':');
        var lastSegment = lastColon >= 0 ? keyPart[(lastColon + 1)..] : keyPart;
        if (string.IsNullOrEmpty(lastSegment))
        {
            return false;
        }

        foreach (var suffix in SecretKeySuffixes)
        {
            if (lastSegment.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
