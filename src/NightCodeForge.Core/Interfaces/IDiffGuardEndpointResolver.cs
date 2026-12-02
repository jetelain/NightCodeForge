using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

public sealed record DiffGuardEndpointResolutionRequest(
    SecurityGuardrailOptions Options,
    int TaskId,
    bool UseWsl,
    string? WslDistribution,
    string? ImplementationModelId = null);

public sealed record DiffGuardEndpointResolution(
    bool UseLlmJudge,
    string? LlmProvider,
    string? LlmModel,
    string? LlmEndpoint,
    string? ApiKey,
    bool JudgeModelUnavailable,
    string? ImplementationModelId,
    string? ModelFamilyWarningNotice);

/// <summary>
/// Resolves inference provider flags, credentials, cross-model judge candidates,
/// and WSL2 host gateway endpoint translations for <c>diffguard</c>.
/// </summary>
public interface IDiffGuardEndpointResolver
{
    Task<DiffGuardEndpointResolution> ResolveAsync(
        DiffGuardEndpointResolutionRequest request,
        CancellationToken cancellationToken = default);
}
