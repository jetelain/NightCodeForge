using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Manages global and optional per-workspace security settings (SAST &amp; Guardrails)
/// with thread-safe in-memory caching and database persistence.
/// </summary>
public interface ISecuritySettingsService
{
    event Action<int?, SecuritySettings>? OnSettingsChanged;

    SecuritySettings GetSettings(int? workspaceId = null);

    bool HasWorkspaceOverride(int workspaceId);

    SecuritySastOptions ResolveEffectiveSastOptions(
        int? workspaceId,
        WorkspaceProjectConfig? repoConfig = null,
        DeterministicStageConfig? stageConfig = null,
        PipelineDataBag? dataBag = null,
        string? constructorCommandOverride = null);

    Task<SecuritySettings> LoadSettingsAsync(CancellationToken cancellationToken = default);

    Task UpdateSettingsAsync(
        SecuritySettings settings,
        int? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task AddSastIgnoredRuleAsync(
        string ruleId,
        int? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task AddWellKnownDomainAsync(
        string domain,
        int? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task AddWellKnownPackageAsync(
        string packagePattern,
        int? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task ResetToDefaultsAsync(
        int? workspaceId = null,
        CancellationToken cancellationToken = default);
}
