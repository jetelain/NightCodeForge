namespace NightCodeForge.Core.Domain;

/// <summary>
/// Shared constants for GitHub REST and Device Flow API headers and endpoints.
/// </summary>
public static class GitHubApiConstants
{
    public const string AcceptHeader = "application/vnd.github+json";
    public const string ApiVersionHeader = "X-GitHub-Api-Version";
    public const string ApiVersion = "2022-11-28";
    public const string DefaultVerificationUri = "https://github.com/login/device";
}
