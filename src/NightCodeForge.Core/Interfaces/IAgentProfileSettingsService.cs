using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Manages persistence of global (<c>WorkspaceId == null</c>) and dedicated workspace-scoped
/// (<c>WorkspaceId == id</c>) agent profiles.
/// </summary>
public interface IAgentProfileSettingsService
{
    Task<IReadOnlyList<AgentProfile>> GetGlobalProfilesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentProfile>> ReplaceGlobalProfilesAsync(
        IReadOnlyList<AgentProfile> profiles,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentProfile>> GetWorkspaceProfilesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);

    Task<bool> HasWorkspaceOverridesAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentProfile>> ReplaceWorkspaceProfilesAsync(
        int workspaceId,
        IReadOnlyList<AgentProfile> profiles,
        CancellationToken cancellationToken = default);

    Task ResetWorkspaceProfilesToInheritAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);
}
