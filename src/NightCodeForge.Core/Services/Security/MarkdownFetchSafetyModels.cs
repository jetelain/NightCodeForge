namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Constants governing <c>mdfetch</c> safety configuration persistence, container mounting, and baseline SSRF protections.
/// </summary>
public static class MarkdownFetchSafetyConstants
{
    public const string ConfigDirectoryName = ".nightcodeforge";
    public const string ConfigFileName = "mdfetch-safety.json";
    public const string ContainerConfigPath = "/etc/nightcodeforge/mdfetch-safety.json";
    public const string SafetyConfigEnvVarName = "MDFETCH_SAFETY_CONFIG";
    public const string SafetyConfigCliOption = "--safety-config";
    public const string ToolCommand = "mdfetch";

    public const string CloudMetadataIpv4 = "169.254.169.254";
    public const string CloudMetadataCidr = "169.254.169.254/32";
    public const string LoopbackCidr = "127.0.0.0/8";

    public const string HttpScheme = "http";
    public const string HttpsScheme = "https";
    public const long DefaultMaxContentLengthBytes = 2 * 1024 * 1024;
    public const long BytesPerKilobyte = 1024;

    public static readonly IReadOnlyList<string> AllowedSchemes = [HttpScheme, HttpsScheme];
    public static readonly IReadOnlyList<string> DeniedSchemeExamples = ["file", "gopher", "ftp", "javascript", "data"];
    public static readonly IReadOnlyList<string> DefaultBlockedCidrRanges = [CloudMetadataCidr, LoopbackCidr];
}

/// <summary>
/// Persisted safety configuration controlling opt-in URL whitelist enforcement and baseline SSRF defenses for <c>mdfetch</c>.
/// </summary>
public record MarkdownFetchSafetyConfig
{
    public bool EnforceWhitelist { get; init; } = false;
    public List<string> AllowedUrlPatterns { get; init; } = [];
    public List<string> BlockedCidrRanges { get; init; } = [.. MarkdownFetchSafetyConstants.DefaultBlockedCidrRanges];
    public bool AllowPrivateIpAccess { get; init; } = false;
    public bool SanitizeMarkdown { get; init; } = true;
    public long MaxContentLengthBytes { get; init; } = MarkdownFetchSafetyConstants.DefaultMaxContentLengthBytes;
}

/// <summary>
/// Detailed outcome of evaluating a URL against <see cref="MarkdownFetchSafetyConfig"/> and always-active SSRF deny rules.
/// </summary>
public sealed record MarkdownFetchUrlEvaluationResult(
    bool IsAllowed,
    string Reason,
    string? MatchedRule = null);
