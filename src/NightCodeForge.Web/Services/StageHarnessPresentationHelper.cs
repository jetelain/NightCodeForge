using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Resolves effective stage harness identifiers from executed conversations, stage execution records,
/// or configured agent profiles, and maps them to consistent badge labels and CSS classes.
/// </summary>
public static class StageHarnessPresentationHelper
{
    public const string DeterministicStepperBadgeLabel = "⚙️ CPU";
    public const string AgenticGpuStepperBadgeLabel = "⚡ GPU";
    public const string AntigravityAcpStepperBadgeLabel = "🔌 ACP";

    public const string StepperBadgeCpuClass = "badge-cpu";
    public const string StepperBadgeGpuClass = "badge-gpu";
    public const string StepperBadgeAcpClass = "badge-acp";

    public const string ComputeBadgeDeterministicClass = "badge-teal";
    public const string ComputeBadgeGpuClass = "badge-indigo";
    public const string ComputeBadgeAcpClass = "badge-purple";

    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static bool IsAcpHarness(string? harnessId) =>
        string.Equals(harnessId?.Trim(), StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase);

    public static string FormatStepperBadgeLabel(WorkflowStageKind stageKind, string? harnessId) =>
        stageKind == WorkflowStageKind.Deterministic
            ? DeterministicStepperBadgeLabel
            : (IsAcpHarness(harnessId) ? AntigravityAcpStepperBadgeLabel : AgenticGpuStepperBadgeLabel);

    public static string GetStepperBadgeCssClass(WorkflowStageKind stageKind, string? harnessId) =>
        stageKind == WorkflowStageKind.Deterministic
            ? StepperBadgeCpuClass
            : (IsAcpHarness(harnessId) ? StepperBadgeAcpClass : StepperBadgeGpuClass);

    public static string GetStageComputeBadgeCssClass(WorkflowStageKind stageKind, string? harnessId) =>
        stageKind == WorkflowStageKind.Deterministic
            ? ComputeBadgeDeterministicClass
            : (IsAcpHarness(harnessId) ? ComputeBadgeAcpClass : ComputeBadgeGpuClass);

    /// <summary>
    /// Resolves the effective harness ID for a stage with precedence:
    /// 1) latest executed conversation for the stage with a non-empty HarnessId,
    /// 2) latest StageExecutionRecord for the stage with a non-empty HarnessId,
    /// 3) configured harness lookup (from AgentProfile + task difficulty).
    /// </summary>
    public static string? ResolveStageHarnessId(
        string? stageId,
        IEnumerable<Conversation>? conversations,
        IEnumerable<StageExecutionRecord>? executionRecords = null,
        IReadOnlyDictionary<string, string>? configuredHarnessByStageId = null)
    {
        if (string.IsNullOrWhiteSpace(stageId))
        {
            return null;
        }

        var latestConvHarness = conversations?
            .Where(c => !string.IsNullOrWhiteSpace(c.StageId) &&
                        string.Equals(c.StageId, stageId, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(c.HarnessId))
            .OrderByDescending(c => c.AttemptIndex)
            .ThenByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .Select(c => c.HarnessId)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(latestConvHarness))
        {
            return latestConvHarness;
        }

        var latestRecordHarness = executionRecords?
            .Where(r => !string.IsNullOrWhiteSpace(r.StageId) &&
                        string.Equals(r.StageId, stageId, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(r.HarnessId))
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => r.HarnessId)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(latestRecordHarness))
        {
            return latestRecordHarness;
        }

        if (configuredHarnessByStageId != null &&
            configuredHarnessByStageId.TryGetValue(stageId, out var configured) &&
            !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return null;
    }

    /// <summary>
    /// Builds a stageId -> effective HarnessId map from workflow stages and agent profiles,
    /// honoring workspace-scoped profile overrides and task difficulty escalation.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildConfiguredHarnessMap(
        IEnumerable<StageDefinition>? workflowStages,
        IEnumerable<AgentProfile>? agentProfiles,
        int workspaceId,
        TaskDifficulty difficulty,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (workflowStages == null || agentProfiles == null)
        {
            return result;
        }

        var profileList = agentProfiles.ToList();
        if (profileList.Count == 0)
        {
            return result;
        }

        foreach (var stage in workflowStages)
        {
            if (stage.Kind == WorkflowStageKind.Deterministic || string.IsNullOrWhiteSpace(stage.StageId))
            {
                continue;
            }

            var configuredProfileId = TryExtractAgentProfileId(stage.StageId, stage.ConfigurationJson, logger);
            var matched = ResolveProfileForStage(profileList, stage.StageId, configuredProfileId, workspaceId);
            if (matched == null)
            {
                continue;
            }

            var effective = matched.ResolveForDifficulty(difficulty);
            if (!string.IsNullOrWhiteSpace(effective.HarnessId))
            {
                result[stage.StageId] = effective.HarnessId;
            }
        }

        return result;
    }

    public static async Task<IReadOnlyDictionary<string, string>> LoadConfiguredHarnessMapAsync(
        IWorkspaceRepository workspaceRepository,
        IEnumerable<StageDefinition>? workflowStages,
        int workspaceId,
        TaskDifficulty difficulty,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspaceRepository);
        ArgumentNullException.ThrowIfNull(logger);

        if (workflowStages == null)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var workspace = await workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        var globalProfiles = await workspaceRepository.GetGlobalAgentProfilesAsync(cancellationToken);

        var profiles = new List<AgentProfile>();
        if (workspace?.AgentProfiles != null)
        {
            profiles.AddRange(workspace.AgentProfiles);
        }
        profiles.AddRange(globalProfiles);

        return BuildConfiguredHarnessMap(workflowStages, profiles, workspaceId, difficulty, logger);
    }

    private static AgentProfile? ResolveProfileForStage(
        IReadOnlyList<AgentProfile> profiles,
        string stageId,
        string? configuredProfileId,
        int workspaceId)
    {
        if (!string.IsNullOrWhiteSpace(configuredProfileId))
        {
            var workspaceScopedId = AgentProfile.FormatWorkspaceProfileId(workspaceId, configuredProfileId);
            var wsExplicit = profiles.FirstOrDefault(p =>
                p.WorkspaceId == workspaceId &&
                (string.Equals(p.Id, workspaceScopedId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(p.Id, configuredProfileId, StringComparison.OrdinalIgnoreCase)));
            if (wsExplicit != null)
            {
                return wsExplicit;
            }

            var globalExplicit = profiles.FirstOrDefault(p =>
                p.WorkspaceId == null &&
                string.Equals(p.Id, configuredProfileId, StringComparison.OrdinalIgnoreCase));
            if (globalExplicit != null)
            {
                return globalExplicit;
            }
        }

        var wsMatch = profiles.FirstOrDefault(p =>
            p.WorkspaceId == workspaceId && p.MatchesStage(stageId, workspaceId));
        if (wsMatch != null)
        {
            return wsMatch;
        }

        return profiles.FirstOrDefault(p =>
            p.WorkspaceId == null && p.MatchesStage(stageId, workspaceId));
    }

    private static string? TryExtractAgentProfileId(string stageId, string? configurationJson, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
        {
            return null;
        }

        try
        {
            var config = JsonSerializer.Deserialize<AgenticStageConfig>(configurationJson, ConfigJsonOptions);
            return string.IsNullOrWhiteSpace(config?.AgentProfileId) ? null : config.AgentProfileId.Trim();
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Failed to parse AgenticStageConfig JSON for stage '{StageId}' while resolving configured harness.", stageId);
            return null;
        }
    }
}
