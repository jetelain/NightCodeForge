using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Manages agent-accessible sandbox environment variable secrets in the native OS keyring via <c>Pmad.KeySharp</c>.
/// Global secrets are keyed as <c>global:{Name}</c> and workspace secrets as <c>ws:{WorkspaceUid:N}:{Name}</c>
/// under a dedicated keyring service (<see cref="SandboxCustomizationConstants.DefaultKeyringService"/>).
/// Never logs or embeds raw secret values in exceptions.
/// </summary>
public interface ISandboxSecretStore
{
    bool IsKeyringAvailable();

    string? GetGlobalSecret(string name);

    bool HasGlobalSecret(string name);

    void SetGlobalSecret(string name, string secretValue);

    void DeleteGlobalSecret(string name);

    string? GetWorkspaceSecret(Guid workspaceUid, string name);

    bool HasWorkspaceSecret(Guid workspaceUid, string name);

    void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue);

    void DeleteWorkspaceSecret(Guid workspaceUid, string name);

    /// <summary>
    /// Returns an immutable snapshot of currently cached/resolved active sandbox secret values
    /// without enumerating the OS keyring synchronously. Intended for <see cref="ISecretRedactor"/>.
    /// </summary>
    IReadOnlyCollection<string> GetKnownActiveSecrets();

    /// <summary>
    /// Raised whenever a sandbox secret is stored, rotated, or deleted in the OS keyring.
    /// </summary>
    event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;
}
