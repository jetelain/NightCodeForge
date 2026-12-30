using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Reports a sandbox secret definition present in SQLite metadata whose value is missing from the local OS keyring.
/// </summary>
public sealed record MissingSandboxSecretReadinessItem(
    Guid DefinitionUid,
    string Name,
    SandboxSecretScope Scope,
    Guid? WorkspaceUid,
    string? WorkspaceName,
    string? Description);

/// <summary>
/// Reports a <c>HostDirectory</c> sandbox reference mount whose effective host path is missing or does not exist on this machine.
/// </summary>
public sealed record UnboundHostReferenceMountReadinessItem(
    Guid MountUid,
    string Alias,
    SandboxSecretScope Scope,
    Guid? WorkspaceUid,
    string? WorkspaceName,
    string? ConfiguredHostDirectoryPath,
    string? MachineBindingOverridePath,
    string Reason);

/// <summary>
/// Target-machine readiness report for sandbox customizations evaluated against the live database
/// or a staged <c>.ncf-handoff</c> SQLite snapshot.
/// </summary>
public sealed record SandboxCustomizationHandoffReadinessReport(
    IReadOnlyList<MissingSandboxSecretReadinessItem> MissingSecrets,
    IReadOnlyList<UnboundHostReferenceMountReadinessItem> UnboundHostReferenceMounts)
{
    public bool IsReady => MissingSecrets.Count == 0 && UnboundHostReferenceMounts.Count == 0;
}

/// <summary>
/// Evaluates sandbox customization readiness for Handoff import/target machines:
/// (a) secret keys missing in the target machine's OS keyring, and
/// (b) <c>HostDirectory</c> reference mounts whose paths do not exist locally and need binding in <c>machine-bindings.json</c>.
/// </summary>
public interface ISandboxCustomizationHandoffReadinessService
{
    Task<SandboxCustomizationHandoffReadinessReport> EvaluateCurrentDatabaseAsync(
        CancellationToken cancellationToken = default);

    Task<SandboxCustomizationHandoffReadinessReport> EvaluateSnapshotAsync(
        string sqliteSnapshotPath,
        CancellationToken cancellationToken = default);
}
