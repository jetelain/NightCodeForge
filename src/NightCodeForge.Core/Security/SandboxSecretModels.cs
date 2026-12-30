namespace NightCodeForge.Core.Security;

/// <summary>
/// Identifies the scoping tier of a sandbox secret stored in the OS keyring.
/// </summary>
public enum SandboxSecretScope
{
    Global = 0,
    Workspace = 1
}

/// <summary>
/// Event payload emitted when a sandbox secret is created, rotated, or deleted in <see cref="Interfaces.ISandboxSecretStore"/>.
/// Contains only scope coordinates and variable name — never raw secret material.
/// </summary>
public sealed record SandboxSecretChangedEventArgs(
    SandboxSecretScope Scope,
    Guid? WorkspaceUid,
    string Name);
