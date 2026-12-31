using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Persists <c>~/.nightcodeforge/mdfetch-safety.json</c> atomically and evaluates URLs against
/// always-active SSRF hard-deny rules, CIDR/private-IP guards, and opt-in whitelist patterns.
/// </summary>
public sealed class MarkdownFetchSafetyService : IMarkdownFetchSafetyService
{
    private const string LocalhostHost = "localhost";
    private const string LocalhostSuffix = ".localhost";
    private const string SchemeSeparator = "://";
    private const string WildcardToken = "*";
    private const string SubdomainWildcardPrefix = "*.";
    private const string TempFileExtension = ".tmp";
    private const string RuleSchemePrefix = "hard-deny:scheme:";
    private const string RuleUserinfo = "hard-deny:userinfo";
    private const string RulePathTraversal = "hard-deny:path-traversal";
    private const string RuleMetadataPrefix = "hard-deny:metadata:";
    private const string RulePrivateIp = "policy:block-private-ip";
    private const string RuleWhitelistMiss = "policy:whitelist-miss";

    private const int WriteBufferSize = 4096;
    private const int Ipv4MaxPrefixLength = 32;
    private const int Ipv6MaxPrefixLength = 128;
    private const int BitsPerByte = 8;
    private const int DefaultHttpPort = 80;
    private const int DefaultHttpsPort = 443;
    private const int MinPort = 1;
    private const int MaxPort = 65535;
    private const int HexBase = 16;
    private const int OctalBase = 8;
    private const int MaxEncodedDecodePasses = 2;

    private const string AlibabaMetadataIpv4 = "100.100.100.200";
    private const string AwsMetadataIpv6 = "fd00:ec2::254";

    private static readonly IPAddress CloudMetadataIpv4Address = IPAddress.Parse(MarkdownFetchSafetyConstants.CloudMetadataIpv4);
    private static readonly IPAddress AlibabaMetadataIpv4Address = IPAddress.Parse(AlibabaMetadataIpv4);
    private static readonly IPAddress AwsMetadataIpv6Address = IPAddress.Parse(AwsMetadataIpv6);
    private static readonly byte[] Nat64WellKnownPrefix = [0x00, 0x64, 0xff, 0x9b, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] SixToFourPrefix = [0x20, 0x02];

    private static readonly string[] ForbiddenEncodedPathTokens =
    [
        "%2e",
        "%2f",
        "%5c",
        "%25"
    ];

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _configFilePath;
    private readonly ILogger<MarkdownFetchSafetyService> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public MarkdownFetchSafetyService(ILogger<MarkdownFetchSafetyService> logger)
        : this(ResolveDefaultConfigFilePath(), logger)
    {
    }

    internal MarkdownFetchSafetyService(string configFilePath, ILogger<MarkdownFetchSafetyService> logger)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            throw new MarkdownFetchSafetyConfigurationException("mdfetch safety config file path cannot be empty.");
        }

        _configFilePath = Path.GetFullPath(configFilePath);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetSafetyConfigFilepath() => _configFilePath;

    public async Task<MarkdownFetchSafetyConfig> GetConfigAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadConfigUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveConfigAsync(MarkdownFetchSafetyConfig config, CancellationToken ct = default)
    {
        ValidateConfig(config);

        var normalized = NormalizeConfig(config);
        var json = JsonSerializer.Serialize(normalized, SerializerOptions);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{_configFilePath}.{Guid.NewGuid():N}{TempFileExtension}";
            try
            {
                await using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: WriteBufferSize,
                    useAsync: true))
                await using (var writer = new StreamWriter(stream))
                {
                    await writer.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _configFilePath, overwrite: true);
                _logger.LogInformation(
                    "Saved mdfetch safety configuration to '{ConfigPath}' (EnforceWhitelist={EnforceWhitelist}, PatternCount={PatternCount}).",
                    _configFilePath,
                    normalized.EnforceWhitelist,
                    normalized.AllowedUrlPatterns.Count);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsUrlAllowedAsync(string url, CancellationToken ct = default)
    {
        var result = await EvaluateUrlAsync(url, ct).ConfigureAwait(false);
        return result.IsAllowed;
    }

    /// <summary>
    /// Evaluates a URL against the persisted configuration using syntactic and literal-IP checks only.
    /// Does not perform DNS resolution; callers fetching URLs must validate resolved IPs and re-check on redirects
    /// to prevent DNS-rebinding and wildcard-DNS SSRF.
    /// </summary>
    public async Task<MarkdownFetchUrlEvaluationResult> EvaluateUrlAsync(string url, CancellationToken ct = default)
    {
        var config = await GetConfigAsync(ct).ConfigureAwait(false);
        return EvaluateUrl(url, config);
    }

    /// <summary>
    /// Evaluates a URL against <paramref name="config"/> using syntactic and literal-IP checks only.
    /// Does not perform DNS resolution; callers fetching URLs must validate resolved IPs and re-check on redirects
    /// to prevent DNS-rebinding and wildcard-DNS SSRF.
    /// </summary>
    public MarkdownFetchUrlEvaluationResult EvaluateUrl(string url, MarkdownFetchSafetyConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateConfig(config);

        if (string.IsNullOrWhiteSpace(url))
        {
            return new MarkdownFetchUrlEvaluationResult(false, "URL must not be empty.");
        }

        if (ContainsControlCharacters(url))
        {
            return new MarkdownFetchUrlEvaluationResult(false, "URL contains forbidden control characters.");
        }

        var trimmedUrl = url.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri))
        {
            return new MarkdownFetchUrlEvaluationResult(false, "URL is malformed or not absolute.");
        }

        if (!IsAllowedScheme(uri.Scheme))
        {
            return new MarkdownFetchUrlEvaluationResult(
                false,
                $"Scheme '{uri.Scheme}' is blocked. Only http and https URLs are permitted.",
                MatchedRule: $"{RuleSchemePrefix}{uri.Scheme.ToLowerInvariant()}");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new MarkdownFetchUrlEvaluationResult(
                false,
                "URLs containing embedded userinfo credentials are blocked to prevent host spoofing.",
                MatchedRule: RuleUserinfo);
        }

        if (HasSuspiciousPathTraversal(trimmedUrl, uri))
        {
            return new MarkdownFetchUrlEvaluationResult(
                false,
                "URL path contains forbidden traversal, backslash, duplicate-slash, or encoded-separator sequences.",
                MatchedRule: RulePathTraversal);
        }

        var host = NormalizeHost(uri.Host);
        if (string.IsNullOrEmpty(host))
        {
            return new MarkdownFetchUrlEvaluationResult(false, "URL host is empty.");
        }

        var hasParsedIp = TryParseIpAddress(host, out var parsedIp);
        if (hasParsedIp)
        {
            var normalizedIp = parsedIp!.IsIPv4MappedToIPv6 ? parsedIp.MapToIPv4() : parsedIp;

            if (TryGetCloudMetadataRule(normalizedIp, out var metadataRule, out var metadataLabel))
            {
                return new MarkdownFetchUrlEvaluationResult(
                    false,
                    $"Cloud metadata endpoint ({metadataLabel}) is permanently blocked.",
                    MatchedRule: metadataRule);
            }

            foreach (var rawCidr in config.BlockedCidrRanges)
            {
                var cidr = ParseCidr(rawCidr);
                if (cidr.Contains(normalizedIp))
                {
                    return new MarkdownFetchUrlEvaluationResult(
                        false,
                        $"Host IP '{normalizedIp}' is blocked by CIDR rule '{rawCidr.Trim()}'.",
                        MatchedRule: rawCidr.Trim());
                }
            }

            if (!config.AllowPrivateIpAccess && IsPrivateLoopbackOrUnspecifiedIp(normalizedIp))
            {
                return new MarkdownFetchUrlEvaluationResult(
                    false,
                    $"Private, loopback, link-local, or unspecified IP '{normalizedIp}' is blocked because AllowPrivateIpAccess is disabled.",
                    MatchedRule: RulePrivateIp);
            }
        }
        else if (!config.AllowPrivateIpAccess && IsLocalhostHostname(host))
        {
            return new MarkdownFetchUrlEvaluationResult(
                false,
                $"Localhost hostname '{host}' is blocked because AllowPrivateIpAccess is disabled.",
                MatchedRule: RulePrivateIp);
        }

        if (config.EnforceWhitelist)
        {
            foreach (var rawPattern in config.AllowedUrlPatterns)
            {
                var parsedPattern = ParseUrlPattern(rawPattern);
                if (parsedPattern.Matches(uri, host))
                {
                    return new MarkdownFetchUrlEvaluationResult(
                        true,
                        $"Allowed by whitelist pattern '{parsedPattern.RawPattern}'.",
                        MatchedRule: parsedPattern.RawPattern);
                }
            }

            return new MarkdownFetchUrlEvaluationResult(
                false,
                "URL does not match any allowed whitelist pattern.",
                MatchedRule: RuleWhitelistMiss);
        }

        return new MarkdownFetchUrlEvaluationResult(
            true,
            "Allowed by default policy (whitelist enforcement disabled).");
    }

    public void ValidateConfig(MarkdownFetchSafetyConfig config)
    {
        if (config is null)
        {
            throw new MarkdownFetchSafetyConfigurationException("mdfetch safety configuration cannot be null.");
        }

        if (config.MaxContentLengthBytes <= 0)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"MaxContentLengthBytes must be greater than zero (got {config.MaxContentLengthBytes}).");
        }

        if (config.AllowedUrlPatterns is null)
        {
            throw new MarkdownFetchSafetyConfigurationException("AllowedUrlPatterns cannot be null.");
        }

        foreach (var rawPattern in config.AllowedUrlPatterns)
        {
            _ = ParseUrlPattern(rawPattern);
        }

        if (config.BlockedCidrRanges is null)
        {
            throw new MarkdownFetchSafetyConfigurationException("BlockedCidrRanges cannot be null.");
        }

        foreach (var rawCidr in config.BlockedCidrRanges)
        {
            _ = ParseCidr(rawCidr);
        }
    }

    private async Task<MarkdownFetchSafetyConfig> ReadConfigUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_configFilePath))
        {
            return new MarkdownFetchSafetyConfig();
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(_configFilePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Failed to read mdfetch safety configuration file '{_configFilePath}': {ex.Message}",
                ex);
        }

        MarkdownFetchSafetyConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<MarkdownFetchSafetyConfig>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Malformed JSON in mdfetch safety configuration file '{_configFilePath}': {ex.Message}",
                ex);
        }

        if (config is null)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"mdfetch safety configuration file '{_configFilePath}' deserialized to null.");
        }

        ValidateConfig(config);
        return config;
    }

    private static MarkdownFetchSafetyConfig NormalizeConfig(MarkdownFetchSafetyConfig config) => config with
    {
        AllowedUrlPatterns = config.AllowedUrlPatterns
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(),
        BlockedCidrRanges = config.BlockedCidrRanges
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
    };

    private static string ResolveDefaultConfigFilePath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                "Unable to resolve user profile directory for mdfetch-safety.json.");
        }

        return Path.Combine(
            userProfile,
            MarkdownFetchSafetyConstants.ConfigDirectoryName,
            MarkdownFetchSafetyConstants.ConfigFileName);
    }

    private static bool IsAllowedScheme(string scheme) =>
        string.Equals(scheme, MarkdownFetchSafetyConstants.HttpScheme, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, MarkdownFetchSafetyConstants.HttpsScheme, StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalhostHostname(string normalizedHost) =>
        string.Equals(normalizedHost, LocalhostHost, StringComparison.OrdinalIgnoreCase) ||
        normalizedHost.EndsWith(LocalhostSuffix, StringComparison.OrdinalIgnoreCase);

    private static bool TryGetCloudMetadataRule(IPAddress normalizedIp, out string rule, out string label)
    {
        if (normalizedIp.Equals(CloudMetadataIpv4Address))
        {
            rule = MarkdownFetchSafetyConstants.CloudMetadataCidr;
            label = MarkdownFetchSafetyConstants.CloudMetadataIpv4;
            return true;
        }

        if (normalizedIp.Equals(AlibabaMetadataIpv4Address))
        {
            rule = $"{RuleMetadataPrefix}{AlibabaMetadataIpv4}";
            label = AlibabaMetadataIpv4;
            return true;
        }

        if (normalizedIp.Equals(AwsMetadataIpv6Address))
        {
            rule = $"{RuleMetadataPrefix}{AwsMetadataIpv6}";
            label = AwsMetadataIpv6;
            return true;
        }

        if (normalizedIp.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = normalizedIp.GetAddressBytes();
            if (HasPrefix(bytes, Nat64WellKnownPrefix))
            {
                var embeddedV4 = new IPAddress([bytes[12], bytes[13], bytes[14], bytes[15]]);
                if (TryGetCloudMetadataRule(embeddedV4, out _, out label))
                {
                    rule = $"{RuleMetadataPrefix}nat64:{label}";
                    return true;
                }
            }

            if (HasPrefix(bytes, SixToFourPrefix))
            {
                var embeddedV4 = new IPAddress([bytes[2], bytes[3], bytes[4], bytes[5]]);
                if (TryGetCloudMetadataRule(embeddedV4, out _, out label))
                {
                    rule = $"{RuleMetadataPrefix}6to4:{label}";
                    return true;
                }
            }
        }

        rule = string.Empty;
        label = string.Empty;
        return false;
    }

    private static bool HasPrefix(byte[] value, byte[] prefix)
    {
        if (value.Length < prefix.Length)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            if (value[i] != prefix[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSuspiciousPathTraversal(string rawUrl, Uri uri)
    {
        var rawPath = ExtractRawPathComponent(rawUrl);
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);

        if (ContainsSuspiciousPathToken(rawPath) || ContainsSuspiciousPathToken(escapedPath))
        {
            return true;
        }

        if (ContainsDotTraversalSegment(uri.AbsolutePath))
        {
            return true;
        }

        var decoded = rawPath;
        for (var pass = 0; pass < MaxEncodedDecodePasses; pass++)
        {
            string next;
            try
            {
                next = Uri.UnescapeDataString(decoded);
            }
            catch (UriFormatException)
            {
                return true;
            }

            if (ContainsSuspiciousPathToken(next) || ContainsDotTraversalSegment(next))
            {
                return true;
            }

            if (string.Equals(next, decoded, StringComparison.Ordinal))
            {
                break;
            }

            decoded = next;
        }

        return false;
    }

    private static string ExtractRawPathComponent(string rawUrl)
    {
        var schemeEnd = rawUrl.IndexOf(SchemeSeparator, StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return string.Empty;
        }

        var afterScheme = rawUrl[(schemeEnd + SchemeSeparator.Length)..];
        var pathStart = afterScheme.IndexOfAny(['/', '\\', '?', '#']);
        if (pathStart < 0)
        {
            return string.Empty;
        }

        if (afterScheme[pathStart] is '?' or '#')
        {
            return string.Empty;
        }

        var pathRemainder = afterScheme[pathStart..];
        var queryOrFragment = pathRemainder.IndexOfAny(['?', '#']);
        return queryOrFragment >= 0 ? pathRemainder[..queryOrFragment] : pathRemainder;
    }

    private static bool ContainsSuspiciousPathToken(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (path.Contains('\\', StringComparison.Ordinal) ||
            path.Contains("//", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var token in ForbiddenEncodedPathTokens)
        {
            if (path.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsDotTraversalSegment(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        foreach (var segment in path.Split(['/', '\\']))
        {
            if (segment is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrivateLoopbackOrUnspecifiedIp(IPAddress normalizedIp)
    {
        if (normalizedIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = normalizedIp.GetAddressBytes();
            // 0.0.0.0/8 ("this host on this network")
            if (bytes[0] == 0)
            {
                return true;
            }
        }
        else if (normalizedIp.AddressFamily == AddressFamily.InterNetworkV6 && normalizedIp.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (normalizedIp.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        return PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkHost(normalizedIp.ToString());
    }

    private static string NormalizeHost(string rawHost)
    {
        var normalized = rawHost.Trim().Trim('[', ']');
        var zoneIndex = normalized.IndexOf('%');
        if (zoneIndex >= 0)
        {
            normalized = normalized[..zoneIndex];
        }

        return normalized.TrimEnd('.');
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseIpAddress(string host, out IPAddress? ipAddress)
    {
        if (IPAddress.TryParse(host, out ipAddress))
        {
            return true;
        }

        // Handle alternate IPv4 encodings (decimal integer, hex, octal, or short dotted-quad forms).
        return TryParseAlternateIpv4(host, out ipAddress);
    }

    private static bool TryParseAlternateIpv4(string host, out IPAddress? ipAddress)
    {
        ipAddress = null;
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        var parts = host.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        var values = new ulong[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryParseIpv4Part(parts[i], out var partValue))
            {
                return false;
            }

            values[i] = partValue;
        }

        uint address;
        switch (parts.Length)
        {
            case 1:
                if (values[0] > uint.MaxValue) return false;
                address = (uint)values[0];
                break;
            case 2:
                if (values[0] > 0xFF || values[1] > 0xFFFFFF) return false;
                address = (uint)((values[0] << 24) | values[1]);
                break;
            case 3:
                if (values[0] > 0xFF || values[1] > 0xFF || values[2] > 0xFFFF) return false;
                address = (uint)((values[0] << 24) | (values[1] << 16) | values[2]);
                break;
            case 4:
                if (values[0] > 0xFF || values[1] > 0xFF || values[2] > 0xFF || values[3] > 0xFF) return false;
                address = (uint)((values[0] << 24) | (values[1] << 16) | (values[2] << 8) | values[3]);
                break;
            default:
                return false;
        }

        var bytes = new[]
        {
            (byte)((address >> 24) & 0xFF),
            (byte)((address >> 16) & 0xFF),
            (byte)((address >> 8) & 0xFF),
            (byte)(address & 0xFF)
        };
        ipAddress = new IPAddress(bytes);
        return true;
    }

    private static bool TryParseIpv4Part(string part, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(part))
        {
            return false;
        }

        if (part.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (part.Length == 2) return false;
            try
            {
                value = Convert.ToUInt64(part[2..], HexBase);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        if (part.Length > 1 && part[0] == '0')
        {
            foreach (var ch in part)
            {
                if (ch is < '0' or > '7')
                {
                    return false;
                }
            }

            try
            {
                value = Convert.ToUInt64(part, OctalBase);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        foreach (var ch in part)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return ulong.TryParse(part, out value);
    }

    private static CidrNetwork ParseCidr(string rawCidr)
    {
        if (string.IsNullOrWhiteSpace(rawCidr) || ContainsControlCharacters(rawCidr))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid CIDR range '{rawCidr}': value must not be empty or contain control characters.");
        }

        var trimmed = rawCidr.Trim();
        var slashIndex = trimmed.IndexOf('/');
        if (slashIndex <= 0 || slashIndex == trimmed.Length - 1 || trimmed.IndexOf('/', slashIndex + 1) >= 0)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid CIDR range '{trimmed}'. Expected format '<ip>/<prefixLength>'.");
        }

        var ipText = trimmed[..slashIndex].Trim();
        var prefixText = trimmed[(slashIndex + 1)..].Trim();

        if (!IPAddress.TryParse(ipText, out var networkAddress))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid IP address in CIDR range '{trimmed}'.");
        }

        if (networkAddress.IsIPv4MappedToIPv6)
        {
            networkAddress = networkAddress.MapToIPv4();
        }

        var maxPrefix = networkAddress.AddressFamily == AddressFamily.InterNetwork
            ? Ipv4MaxPrefixLength
            : Ipv6MaxPrefixLength;

        if (!int.TryParse(prefixText, out var prefixLength) || prefixLength < 0 || prefixLength > maxPrefix)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid prefix length in CIDR range '{trimmed}'. Expected 0..{maxPrefix}.");
        }

        return new CidrNetwork(networkAddress.GetAddressBytes(), networkAddress.AddressFamily, prefixLength);
    }

    private static ParsedUrlPattern ParseUrlPattern(string rawPattern)
    {
        if (string.IsNullOrWhiteSpace(rawPattern) || ContainsControlCharacters(rawPattern))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{rawPattern}': pattern must not be empty or contain control characters.");
        }

        var trimmed = rawPattern.Trim();
        if (trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': URL fragments ('#') are not permitted in whitelist patterns.");
        }

        var schemeEnd = trimmed.IndexOf(SchemeSeparator, StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': expected scheme separator '://'.");
        }

        var scheme = trimmed[..schemeEnd].ToLowerInvariant();
        if (!IsAllowedScheme(scheme))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': only http and https schemes are permitted.");
        }

        var remainder = trimmed[(schemeEnd + SchemeSeparator.Length)..];
        if (string.IsNullOrEmpty(remainder))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': missing host component.");
        }

        var pathStart = remainder.IndexOfAny(['/', '?']);
        var authority = pathStart >= 0 ? remainder[..pathStart] : remainder;
        var pathAndQuery = pathStart >= 0 ? remainder[pathStart..] : null;

        if (string.IsNullOrWhiteSpace(authority) || authority.Contains('@', StringComparison.Ordinal))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': authority must not be empty or contain userinfo.");
        }

        var (hostPattern, portPattern, matchAnyPort) = ParseAuthority(authority, trimmed);
        if (string.IsNullOrWhiteSpace(hostPattern))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': host component is empty.");
        }

        if (hostPattern != WildcardToken &&
            !hostPattern.StartsWith(SubdomainWildcardPrefix, StringComparison.Ordinal) &&
            hostPattern.Contains('*', StringComparison.Ordinal))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{trimmed}': host wildcard must be '*' or '*.<domain>'.");
        }

        string? subdomainSuffix = null;
        if (hostPattern.StartsWith(SubdomainWildcardPrefix, StringComparison.Ordinal))
        {
            var domain = hostPattern[SubdomainWildcardPrefix.Length..].TrimEnd('.');
            if (string.IsNullOrWhiteSpace(domain) || domain.Contains('*', StringComparison.Ordinal) || domain.StartsWith('.'))
            {
                throw new MarkdownFetchSafetyConfigurationException(
                    $"Invalid URL pattern '{trimmed}': subdomain wildcard must follow '*.<domain>'.");
            }

            subdomainSuffix = "." + domain;
        }

        var normalizedHostPattern = hostPattern == WildcardToken
            ? WildcardToken
            : hostPattern.TrimEnd('.');

        return new ParsedUrlPattern(
            trimmed,
            scheme,
            normalizedHostPattern,
            subdomainSuffix,
            portPattern,
            matchAnyPort,
            pathAndQuery);
    }

    private static (string HostPattern, int? Port, bool MatchAnyPort) ParseAuthority(string authority, string fullPattern)
    {
        if (authority.StartsWith('['))
        {
            var closeBracket = authority.IndexOf(']');
            if (closeBracket <= 1)
            {
                throw new MarkdownFetchSafetyConfigurationException(
                    $"Invalid URL pattern '{fullPattern}': unclosed IPv6 host bracket.");
            }

            var ipv6Host = authority[1..closeBracket];
            var afterBracket = authority[(closeBracket + 1)..];
            if (afterBracket.Length == 0)
            {
                return (ipv6Host, null, false);
            }

            if (!afterBracket.StartsWith(':') || !TryParsePort(afterBracket[1..], out var v6Port, out var v6AnyPort))
            {
                throw new MarkdownFetchSafetyConfigurationException(
                    $"Invalid URL pattern '{fullPattern}': invalid port specification.");
            }

            return (ipv6Host, v6Port, v6AnyPort);
        }

        var colonIndex = authority.LastIndexOf(':');
        if (colonIndex < 0)
        {
            return (authority, null, false);
        }

        var hostPart = authority[..colonIndex];
        var portPart = authority[(colonIndex + 1)..];
        if (!TryParsePort(portPart, out var port, out var matchAnyPort))
        {
            throw new MarkdownFetchSafetyConfigurationException(
                $"Invalid URL pattern '{fullPattern}': invalid port '{portPart}'.");
        }

        return (hostPart, port, matchAnyPort);
    }

    private static bool TryParsePort(string portText, out int? port, out bool matchAnyPort)
    {
        port = null;
        matchAnyPort = false;
        if (portText == WildcardToken)
        {
            matchAnyPort = true;
            return true;
        }

        if (int.TryParse(portText, out var parsed) && parsed is >= MinPort and <= MaxPort)
        {
            port = parsed;
            return true;
        }

        return false;
    }

    private static bool GlobMatch(string pattern, string input, StringComparison comparison)
    {
        var p = 0;
        var s = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (s < input.Length)
        {
            if (p < pattern.Length && string.Compare(pattern, p, input, s, 1, comparison) == 0)
            {
                p++;
                s++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIndex = p;
                matchIndex = s;
                p++;
            }
            else if (starIndex != -1)
            {
                p = starIndex + 1;
                matchIndex++;
                s = matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Failed to clean up temporary mdfetch safety config file '{TempPath}'.", tempPath);
        }
    }

    private sealed class CidrNetwork(byte[] networkBytes, AddressFamily addressFamily, int prefixLength)
    {
        public bool Contains(IPAddress address)
        {
            if (address.AddressFamily != addressFamily)
            {
                return false;
            }

            var candidateBytes = address.GetAddressBytes();
            var fullBytes = prefixLength / BitsPerByte;
            var remainingBits = prefixLength % BitsPerByte;

            for (var i = 0; i < fullBytes; i++)
            {
                if (candidateBytes[i] != networkBytes[i])
                {
                    return false;
                }
            }

            if (remainingBits > 0)
            {
                var mask = (byte)(0xFF << (BitsPerByte - remainingBits));
                if ((candidateBytes[fullBytes] & mask) != (networkBytes[fullBytes] & mask))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private sealed record ParsedUrlPattern(
        string RawPattern,
        string Scheme,
        string HostPattern,
        string? SubdomainSuffix,
        int? Port,
        bool MatchAnyPort,
        string? PathAndQueryPattern)
    {
        public bool Matches(Uri uri, string normalizedHost)
        {
            if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!MatchesHost(normalizedHost))
            {
                return false;
            }

            if (!MatchesPort(uri))
            {
                return false;
            }

            if (PathAndQueryPattern is null)
            {
                return HostPattern == WildcardToken || string.Equals(uri.PathAndQuery, "/", StringComparison.Ordinal);
            }

            return GlobMatch(PathAndQueryPattern, uri.PathAndQuery, StringComparison.Ordinal);
        }

        private bool MatchesHost(string normalizedHost)
        {
            if (HostPattern == WildcardToken)
            {
                return true;
            }

            if (SubdomainSuffix is not null)
            {
                return normalizedHost.Length > SubdomainSuffix.Length &&
                       normalizedHost.EndsWith(SubdomainSuffix, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(normalizedHost, HostPattern, StringComparison.OrdinalIgnoreCase);
        }

        private bool MatchesPort(Uri uri)
        {
            if (MatchAnyPort)
            {
                return true;
            }

            if (Port.HasValue)
            {
                return uri.Port == Port.Value;
            }

            if (HostPattern == WildcardToken)
            {
                return true;
            }

            var expectedDefault = string.Equals(Scheme, MarkdownFetchSafetyConstants.HttpsScheme, StringComparison.OrdinalIgnoreCase)
                ? DefaultHttpsPort
                : DefaultHttpPort;
            return uri.Port == expectedDefault;
        }
    }
}
