using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// A resolved environment variable entry ready for sandbox injection.
/// </summary>
public sealed record ResolvedSandboxEnvVar(
    string Name,
    string Value,
    bool IsSecret,
    bool FromGlobal,
    Guid DefinitionUid)
{
    public string? Description { get; init; }
}

/// <summary>
/// Diagnostic record indicating an active secret variable whose value is absent from <see cref="ISandboxSecretStore"/>.
/// </summary>
public sealed record MissingSandboxSecret(
    string Name,
    SandboxSecretScope Scope,
    Guid DefinitionUid,
    Guid? WorkspaceUid,
    string? Description);

/// <summary>
/// A resolved strictly read-only <c>/workspace/refs/&lt;alias&gt;:ro</c> reference mount entry.
/// </summary>
public sealed record ResolvedSandboxReferenceMount(
    Guid MountUid,
    string Alias,
    string VirtualMountPath,
    SandboxReferenceSourceKind SourceKind,
    string HostDirectoryPath,
    string WslTargetDirectoryPath,
    bool FromGlobal,
    Guid? TargetWorkspaceUid,
    bool UsedMachineBindingOverride,
    string? Description);

/// <summary>
/// Effective sandbox customization snapshot for a given <see cref="SandboxScopeDescriptor"/>.
/// <see cref="EnvironmentFingerprintSha256"/> is a lowercase 64-char SHA-256 hex digest over canonically
/// sorted <c>(Name, Value)</c> pairs, or <see cref="string.Empty"/> when no environment variables resolve.
/// </summary>
public sealed record ResolvedSandboxCustomization(
    IReadOnlyList<ResolvedSandboxEnvVar> EnvironmentVariables,
    IReadOnlyList<ResolvedSandboxReferenceMount> ReferenceMounts,
    IReadOnlyList<MissingSandboxSecret> MissingSecrets,
    string EnvironmentFingerprintSha256,
    bool IsDisabledForScope)
{
    public static ResolvedSandboxCustomization Empty { get; } = new(
        Array.Empty<ResolvedSandboxEnvVar>(),
        Array.Empty<ResolvedSandboxReferenceMount>(),
        Array.Empty<MissingSandboxSecret>(),
        string.Empty,
        IsDisabledForScope: false);

    public static ResolvedSandboxCustomization Disabled { get; } = new(
        Array.Empty<ResolvedSandboxEnvVar>(),
        Array.Empty<ResolvedSandboxReferenceMount>(),
        Array.Empty<MissingSandboxSecret>(),
        string.Empty,
        IsDisabledForScope: true);
}

/// <summary>
/// Resolves effective two-tier sandbox environment variables, keyring secrets, strictly read-only
/// reference mounts, security-tier filtering, and deterministic SHA-256 environment fingerprinting.
/// </summary>
public interface ISandboxCustomizationResolver
{
    Task<ResolvedSandboxCustomization> ResolveAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default);
}
