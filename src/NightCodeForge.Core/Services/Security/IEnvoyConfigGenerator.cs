using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Validates egress domain patterns, resolves effective profile allowlists, evaluates hostnames,
/// and generates Envoy v3 YAML configurations for transparent and explicit-proxy egress filtering.
/// </summary>
public interface IEnvoyConfigGenerator
{
    IReadOnlyList<string> ResolveAllowedDomains(ContainerEgressOptions options);
    void ValidateDomainPattern(string pattern);
    void ValidateOptions(ContainerEgressOptions options);
    EgressDomainEvaluationResult EvaluateDomain(string domain, ContainerEgressOptions options);
    bool IsDomainAllowed(string domain, ContainerEgressOptions options);
    string GenerateEnvoyYaml(ContainerEgressOptions options);
}
