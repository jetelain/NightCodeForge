using NightCodeForge.Core.Showcase;
using NightCodeForge.Showcase.Cli.Cli;

namespace NightCodeForge.Showcase.Cli.Models;

/// <summary>
/// Declarative curation recipe (<c>showcase-recipe.json</c>) governing workspace/task selection,
/// lifecycle state pinning, anonymization, timestamp anchoring, and overlay defaults.
/// </summary>
public sealed record ShowcaseRecipe
{
    public ShowcaseWorkspaceSelection WorkspaceSelection { get; init; } = new();
    public ShowcaseTaskSelection TaskSelection { get; init; } = new();
    public ShowcaseRolePins RolePins { get; init; } = new();
    public DateTime? ReferenceNowUtc { get; init; }
    public int ReferenceNowBufferMinutes { get; init; } = ShowcaseCliConstants.DefaultReferenceNowBufferMinutes;
    public ShowcaseAnonymizationOptions Anonymization { get; init; } = new();
    public bool CaptureGitDiffs { get; init; } = true;
    public ShowcaseGatewayOverlay? Gateway { get; init; }
    public ShowcaseWorkerOverlay? Worker { get; init; }
    public ShowcaseModelPreloadOverlay? LatestModelPreload { get; init; }
}

public sealed record ShowcaseWorkspaceSelection
{
    public IReadOnlyList<int> WorkspaceIds { get; init; } = [];
    public IReadOnlyList<string> WorkspaceNames { get; init; } = [];
    public int MaxWorkspaces { get; init; } = ShowcaseCliConstants.DefaultMaxWorkspaces;
    public int? PrimaryWorkspaceId { get; init; }
    public string? PrimaryWorkspaceName { get; init; }
}

public sealed record ShowcaseTaskSelection
{
    public IReadOnlyList<int> TaskIds { get; init; } = [];
    public int MaxTasksPerWorkspace { get; init; } = ShowcaseCliConstants.DefaultMaxTasksPerWorkspace;
    public bool AutoFillRichTasks { get; init; } = true;
}

public sealed record ShowcaseRolePins
{
    public IReadOnlyList<int> SuggestedTaskIds { get; init; } = [];
    public IReadOnlyList<int> OpenTaskIds { get; init; } = [];
    public int? DagParentTaskId { get; init; }
    public int? DagChildTaskId { get; init; }
    public int? RunningTaskId { get; init; }
    public int? WaitingForHumanTaskId { get; init; }
    public int? ReadyTaskId { get; init; }
    public IReadOnlyList<int> ClosedTaskIds { get; init; } = [];
    public int? FailedTaskId { get; init; }
    public int? IdeationConversationId { get; init; }
}

public sealed record ShowcaseAnonymizationOptions
{
    public IReadOnlyList<WorkspaceRewriteRule> WorkspaceRewrites { get; init; } = [];
    public IReadOnlyList<StringReplacementRule> StringReplacements { get; init; } = [];
    public bool NormalizeHostPaths { get; init; } = true;
}

public sealed record WorkspaceRewriteRule
{
    public int? WorkspaceId { get; init; }
    public string? MatchName { get; init; }
    public string? Name { get; init; }
    public string? Emoji { get; init; }
    public string? ColorCode { get; init; }
    public string? RepositoryPath { get; init; }
    public string? GitHubOwner { get; init; }
    public string? GitHubRepo { get; init; }
    public string? GitHubClientId { get; init; }
}

public sealed record StringReplacementRule
{
    public string Pattern { get; init; } = string.Empty;
    public string Replacement { get; init; } = string.Empty;
    public bool IsRegex { get; init; }
    public bool IgnoreCase { get; init; }
}
