namespace NightCodeForge.Installer.Core.Serialization;

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NightCodeForge.Installer.Core.Models;

public sealed record GitHubReleaseDto(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("assets")] List<GitHubReleaseAssetDto>? Assets,
    [property: JsonPropertyName("prerelease")] bool Prerelease = false,
    [property: JsonPropertyName("draft")] bool Draft = false);

public sealed record GitHubReleaseAssetDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size);

public sealed record RouterInfoProbeDto(
    [property: JsonPropertyName("isRouter")] bool IsRouter);

public sealed record RouterRecommendationsDto(
    [property: JsonPropertyName("generatedAt")] DateTimeOffset? GeneratedAt,
    [property: JsonPropertyName("roles")] Dictionary<string, RouterRoleRecommendationDto>? Roles);

public sealed record RouterRoleRecommendationDto(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("recommendedContextWindow")] int RecommendedContextWindow,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("nodes")] List<RouterNodeRoleProfileDto>? Nodes);

public sealed record RouterNodeRoleProfileDto(
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("contextCeiling")] int ContextCeiling,
    [property: JsonPropertyName("baselineContext")] int? BaselineContext,
    [property: JsonPropertyName("tokensPerSecond")] double TokensPerSecond,
    [property: JsonPropertyName("vramMB")] int? VramMb);

public sealed record HandoffStateDto(
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("handedOffAtUtc")] DateTimeOffset? HandedOffAtUtc,
    [property: JsonPropertyName("bundleId")] Guid? BundleId,
    [property: JsonPropertyName("targetPeerLabel")] string? TargetPeerLabel,
    [property: JsonPropertyName("sourceMachineName")] string? SourceMachineName);

public sealed record HandoffHealthProbeDto(
    [property: JsonPropertyName("ready")] bool Ready,
    [property: JsonPropertyName("ownershipState")] string? OwnershipState,
    [property: JsonPropertyName("bootId")] string? BootId);

public sealed record CreateCompanionOtpRequestDto(
    [property: JsonPropertyName("returnUrl")] string? ReturnUrl,
    [property: JsonPropertyName("keyNamePrefix")] string? KeyNamePrefix);

public sealed record CreateCompanionOtpResponseDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("exchangePath")] string ExchangePath);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(List<GitHubReleaseDto>))]
[JsonSerializable(typeof(UninstallManifest))]
[JsonSerializable(typeof(RouterInfoProbeDto))]
[JsonSerializable(typeof(RouterRecommendationsDto))]
[JsonSerializable(typeof(HandoffStateDto))]
[JsonSerializable(typeof(HandoffHealthProbeDto))]
[JsonSerializable(typeof(CreateCompanionOtpRequestDto))]
[JsonSerializable(typeof(CreateCompanionOtpResponseDto))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
public partial class InstallerJsonContext : JsonSerializerContext
{
}
