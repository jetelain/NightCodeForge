using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Interfaces;

public enum AgentProfileReconciliationMode
{
    Startup = 0,
    GatewaySave = 1,
    SyncRecommendedModels = 2
}

public sealed record AgentProfileReconciliationRequest(
    LlmProviderOptions TargetOptions,
    AgentProfileReconciliationMode Mode,
    LlmProviderOptions? PreviousOptions = null,
    IReadOnlyList<AvailableModelInfo>? KnownAvailableModels = null);

public sealed record AgentProfileReconciliationResult(
    int ProfilesUpdatedCount,
    int DifficultyOverridesUpdatedCount,
    IReadOnlyList<string> UpdatedProfileIds);

/// <summary>
/// Reconciles stored global and workspace-scoped Crucible <c>AgentProfile</c> records
/// when LLM provider settings or synced model recommendations change.
/// </summary>
public interface IAgentProfileProviderReconciliationService
{
    Task<AgentProfileReconciliationResult> ReconcileAsync(
        AgentProfileReconciliationRequest request,
        CancellationToken cancellationToken = default);
}
