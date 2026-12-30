using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Offline <see cref="ISandboxSecretStore"/> for showcase mode that never accesses the host OS keyring
/// and blocks sandbox secret writes or deletions.
/// </summary>
public sealed class ShowcaseSandboxSecretStore : ISandboxSecretStore
{
    private readonly ILogger<ShowcaseSandboxSecretStore> _logger;

    public ShowcaseSandboxSecretStore(ILogger<ShowcaseSandboxSecretStore> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

#pragma warning disable CS0067 // Event required by ISandboxSecretStore; showcase secrets are immutable.
    public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;
#pragma warning restore CS0067

    public bool IsKeyringAvailable() => false;

    public string? GetGlobalSecret(string name) => null;

    public bool HasGlobalSecret(string name) => false;

    public void SetGlobalSecret(string name, string secretValue)
    {
        _logger.LogWarning("Blocked SetGlobalSecret for '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Saving sandbox secrets to the OS keyring is disabled in showcase mode.");
    }

    public void DeleteGlobalSecret(string name)
    {
        _logger.LogWarning("Blocked DeleteGlobalSecret for '{Name}' in showcase mode.", name);
        throw new ShowcaseReadOnlyOperationException("Deleting sandbox secrets from the OS keyring is disabled in showcase mode.");
    }

    public string? GetWorkspaceSecret(Guid workspaceUid, string name) => null;

    public bool HasWorkspaceSecret(Guid workspaceUid, string name) => false;

    public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue)
    {
        _logger.LogWarning("Blocked SetWorkspaceSecret for '{WorkspaceUid}/{Name}' in showcase mode.", workspaceUid, name);
        throw new ShowcaseReadOnlyOperationException("Saving sandbox secrets to the OS keyring is disabled in showcase mode.");
    }

    public void DeleteWorkspaceSecret(Guid workspaceUid, string name)
    {
        _logger.LogWarning("Blocked DeleteWorkspaceSecret for '{WorkspaceUid}/{Name}' in showcase mode.", workspaceUid, name);
        throw new ShowcaseReadOnlyOperationException("Deleting sandbox secrets from the OS keyring is disabled in showcase mode.");
    }

    public IReadOnlyCollection<string> GetKnownActiveSecrets() => Array.Empty<string>();
}
