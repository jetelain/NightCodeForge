using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Execution;

/// <summary>
/// No-op <see cref="ISandboxCustomizationResolver"/> used by DB-free hosts (such as <c>ncf-bench</c>)
/// where workspace customization tables and OS keyring secrets are not configured.
/// </summary>
public sealed class NoOpSandboxCustomizationResolver : ISandboxCustomizationResolver
{
    public static NoOpSandboxCustomizationResolver Instance { get; } = new();

    public Task<ResolvedSandboxCustomization> ResolveAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Task.FromResult(ResolvedSandboxCustomization.Disabled);
    }
}
