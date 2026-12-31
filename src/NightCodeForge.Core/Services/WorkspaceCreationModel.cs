using System.ComponentModel.DataAnnotations;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

public class WorkspaceCreationModel
{
    public const int MinNameLength = 2;
    public const int MaxNameLength = 100;
    public const int MinTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 1800;
    public const int DefaultTimeoutSeconds = 180;

    [Required(ErrorMessage = "Workspace name is required")]
    [StringLength(MaxNameLength, MinimumLength = MinNameLength, ErrorMessage = "Name must be between 2 and 100 characters")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Visual motif emoji icon representing the workspace (e.g. 🚀, 🛡️, 🎨).
    /// Defaults to 📦 if left unset.
    /// </summary>
    public string? Emoji { get; set; } = "📦";

    /// <summary>
    /// Hex color code accent representing the workspace branding.
    /// Defaults to #6366f1 if left unset.
    /// </summary>
    public string? ColorCode { get; set; } = "#6366f1";

    [Required(ErrorMessage = "Repository directory path is required")]
    public string RepositoryPath { get; set; } = string.Empty;

    [Required(ErrorMessage = "Default base branch is required")]
    public string DefaultBaseBranch { get; set; } = "main";

    public ExecutionMode ExecutionMode { get; set; } = ExecutionMode.ContainerSandbox;

    public string? ContainerImage { get; set; } = string.Empty;

    public bool IncludePlaywrightDeps { get; set; }

    public bool IncludeAndroidSdk { get; set; }

    public string DotnetWorkloadsText { get; set; } = string.Empty;

    public string? ContainerPlatform { get; set; }

    public bool HasContainerCapabilityOverrides { get; set; }

    public string? WslDistribution { get; set; }

    [Range(MinTimeoutSeconds, MaxTimeoutSeconds, ErrorMessage = "Build timeout must be between 30 and 1800 seconds")]
    public int BuildTimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    [Range(MinTimeoutSeconds, MaxTimeoutSeconds, ErrorMessage = "Test timeout must be between 30 and 1800 seconds")]
    public int TestTimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    /// <summary>
    /// If false (default), the workspace inherits global system agent profiles (WorkspaceId == null).
    /// If true, creates dedicated workspace-scoped profiles (WorkspaceId == workspace.Id).
    /// </summary>
    public bool UseDedicatedAgentProfiles { get; set; } = false;

    /// <summary>
    /// Custom model name override if UseDedicatedAgentProfiles is true.
    /// </summary>
    public string? DedicatedModelName { get; set; }

    /// <summary>
    /// When true, configures .editorconfig, .gitattributes (* text=auto eol=lf), .gitignore, and local core.autocrlf false.
    /// Defaults to false (explicit opt-in) to avoid unannounced mutations on the host repository.
    /// </summary>
    public bool ConfigureCrossPlatformHygiene { get; set; } = false;

    /// <summary>
    /// Optional GitHub integration metadata populated when onboarding from a remote forge repository.
    /// </summary>
    public GitHubIntegrationSettings? GitHubSettings { get; set; }
}
