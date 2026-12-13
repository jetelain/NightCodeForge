using System.Diagnostics.CodeAnalysis;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Redacts high-confidence credential patterns (Bearer tokens, JWTs, API keys, GitHub PATs,
/// AWS access keys, PEM private keys, connection-string passwords, and <c>.env</c>/user-secrets assignments)
/// as well as active runtime secrets from <see cref="Interfaces.IApiKeySecretStore"/> and
/// <see cref="Interfaces.IGitHubTokenStore"/> with a deterministic placeholder.
/// </summary>
public interface ISecretRedactor
{
    /// <summary>
    /// Returns a copy of <paramref name="input"/> with all detected secret values replaced by <c>[REDACTED]</c>.
    /// Preserves <see langword="null"/> and empty strings.
    /// </summary>
    [return: NotNullIfNotNull(nameof(input))]
    string? Redact(string? input);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="input"/> contains one or more redactable secrets.
    /// </summary>
    bool ContainsSecret(string? input);

    /// <summary>
    /// Returns the current snapshot of active runtime secrets (from connected secret stores) used for literal matching.
    /// </summary>
    IReadOnlyList<string> GetActiveSecretsSnapshot();
}
