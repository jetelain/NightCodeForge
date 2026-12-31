namespace NightCodeForge.Core.Security;

/// <summary>
/// Central constants for sandbox environment variable validation, OS keyring coordinates,
/// reserved variable denylist, and read-only reference mount path constraints.
/// </summary>
public static class SandboxCustomizationConstants
{
    public const string DefaultKeyringService = "sandbox-env";
    public const string GlobalAccountPrefix = "global:";
    public const string WorkspaceAccountPrefix = "ws:";

    public const int MaxNameLength = 128;
    public const int MaxAliasLength = 64;
    public const int MaxDescriptionLength = 512;
    public const int MaxHostDirectoryPathLength = 2048;
    public const int MaxPlainValueLength = 16384;

    public const string TaskWorktreeAliasPrefix = "task-";
    public const string PnpmStoreEnvVarName = "npm_config_store_dir";
    public const string VsTestArtifactsBaseDirectoryEnvVar = "VSTEST_ARTIFACTS_BASE_DIRECTORY";

    /// <summary>
    /// Canonical list of all 25 reserved environment variable names blocked from sandbox customization overrides.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedEnvironmentVariableList =
    [
        "PATH",
        "HOME",
        "DOTNET_ROOT",
        "DOTNET_ROLL_FORWARD",
        "NUGET_PACKAGES",
        "CARGO_HOME",
        "RUSTUP_HOME",
        "npm_config_cache",
        PnpmStoreEnvVarName,
        "npm_config_offline",
        "NPM_CONFIG_OFFLINE",
        "UV_CACHE_DIR",
        "MAVEN_OPTS",
        "PLAYWRIGHT_BROWSERS_PATH",
        VsTestArtifactsBaseDirectoryEnvVar,
        "LANG",
        "LC_ALL",
        "LANGUAGE",
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "DOCKER_HOST",
        "OPENAI_API_KEY",
        "OLLAMA_API_KEY",
        "GITHUB_TOKEN",
        "GH_TOKEN"
    ];

    /// <summary>
    /// Case-insensitive lookup set for reserved environment variable names.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedEnvironmentVariables =
        new HashSet<string>(ReservedEnvironmentVariableList, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Canonical list of reserved <c>/workspace/*</c> subpaths disallowed as reference mount aliases.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedWorkspaceSubpaths =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clone",
            "attachments",
            "memory",
            "skills",
            "tmp",
            "refs"
        };

    public static string BuildGlobalSecretAccountKey(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return $"{GlobalAccountPrefix}{name}";
    }

    public static string BuildWorkspaceSecretAccountKey(Guid workspaceUid, string name)
    {
        if (workspaceUid == Guid.Empty)
        {
            throw new ArgumentException("Workspace Uid must not be empty.", nameof(workspaceUid));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return $"{WorkspaceAccountPrefix}{workspaceUid:N}:{name}";
    }
}
