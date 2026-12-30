using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Stateless Envoy v3 configuration generator, domain pattern validator, and hostname evaluator
/// supporting opt-in transparent (<c>iptables</c>) and explicit HTTP_PROXY container egress filtering.
/// </summary>
public sealed partial class EnvoyConfigGenerator : IEnvoyConfigGenerator
{
    private const int MaxHostnameLength = 253;
    private const string WildcardToken = "*";
    private const string SubdomainWildcardPrefix = "*.";
    private const string SchemeSeparator = "://";
    private const int HttpBlockedStatusCode = 403;
    private const string OriginalDstClusterName = "original_dst_cluster";
    private const string DynamicForwardProxyClusterName = "dynamic_forward_proxy_cluster";
    private const string DynamicForwardProxyDnsCacheName = "egress_dns_cache";
    private const string DynamicForwardProxyDnsLookupFamily = "V4_ONLY";
    private const string BlackholeClusterName = "blackhole_cluster";
    private const string TransparentHttpListenerName = "transparent_http_egress";
    private const string TransparentHttpsListenerName = "transparent_https_egress";
    private const string ExplicitProxyListenerName = "explicit_proxy_egress";
    private const string EnvoyAnyAddress = "0.0.0.0";
    private const string OriginalDstConnectTimeout = "5s";
    private const string BlackholeConnectTimeout = "1s";
    private const string BlockedResponseDetailsCel = "response.code_details == 'direct_response' || response.code_details == 'route_not_found'";
    private const string AllowedResponseDetailsCel = "response.code_details != 'direct_response' && response.code_details != 'route_not_found'";

    [GeneratedRegex(@"^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$")]
    private static partial Regex DnsLabelRegex();

    public IReadOnlyList<string> ResolveAllowedDomains(ContainerEgressOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        IEnumerable<string> rawDomains = options.Profile switch
        {
            EgressProfile.Unrestricted => [],
            EgressProfile.StrictAirGapped => [],
            EgressProfile.PackageRegistriesOnly => ContainerEgressConstants.DefaultPackageRegistryDomains,
            EgressProfile.EnterpriseIntranetOnly => options.EnterpriseIntranetDomains.Count > 0
                ? options.EnterpriseIntranetDomains
                : ContainerEgressConstants.DefaultEnterpriseIntranetDomains,
            EgressProfile.Custom => options.AllowedDomains,
            _ => throw new ContainerEgressConfigurationException($"Unsupported egress profile '{options.Profile}'.")
        };

        return rawDomains
            .Select(NormalizePattern)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void ValidateDomainPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ContainerEgressConfigurationException("Egress domain pattern cannot be empty or whitespace.");
        }

        if (ContainsControlCharacters(pattern))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{pattern}': control characters are not permitted.");
        }

        var trimmed = pattern.Trim();
        if (ContainsControlOrWhitespace(trimmed))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{pattern}': whitespace is not permitted inside domain patterns.");
        }
        if (trimmed.Contains(SchemeSeparator, StringComparison.Ordinal))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{trimmed}': scheme prefixes (e.g. 'https://') are not permitted.");
        }

        if (trimmed.IndexOfAny(['/', '\\', '?', '#', '@']) >= 0)
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{trimmed}': paths, queries, fragments, and userinfo are not permitted.");
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{trimmed}': port numbers are not permitted.");
        }

        if (string.Equals(trimmed, WildcardToken, StringComparison.Ordinal))
        {
            throw new ContainerEgressConfigurationException(
                "Invalid egress domain pattern '*': bare wildcard patterns are not permitted. Use Unrestricted profile instead.");
        }

        string hostPart;
        if (trimmed.StartsWith(SubdomainWildcardPrefix, StringComparison.Ordinal))
        {
            hostPart = trimmed[SubdomainWildcardPrefix.Length..];
            if (string.IsNullOrEmpty(hostPart))
            {
                throw new ContainerEgressConfigurationException(
                    $"Invalid egress domain pattern '{trimmed}': wildcard prefix must be followed by a domain suffix.");
            }
        }
        else
        {
            hostPart = trimmed;
        }

        if (hostPart.Contains('*', StringComparison.Ordinal))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{trimmed}': wildcards are only allowed as a single leading '*.' prefix.");
        }

        if (hostPart.EndsWith('.') && !hostPart.EndsWith("..", StringComparison.Ordinal))
        {
            hostPart = hostPart[..^1];
        }

        ValidateHostnameSyntax(hostPart, trimmed);
    }

    public void ValidateOptions(ContainerEgressOptions options)
    {
        if (options is null)
        {
            throw new ContainerEgressConfigurationException("Container egress options cannot be null.");
        }

        if (!Enum.IsDefined(options.Profile))
        {
            throw new ContainerEgressConfigurationException($"Invalid egress profile value '{(int)options.Profile}'.");
        }

        if (!Enum.IsDefined(options.RedirectionMode))
        {
            throw new ContainerEgressConfigurationException($"Invalid egress redirection mode value '{(int)options.RedirectionMode}'.");
        }

        if (string.IsNullOrWhiteSpace(options.EnvoyImage) || ContainsControlOrWhitespace(options.EnvoyImage))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid Envoy image reference '{options.EnvoyImage}'.");
        }

        if (options.IptablesInitImage is not null)
        {
            if (string.IsNullOrWhiteSpace(options.IptablesInitImage) ||
                ContainsControlCharacters(options.IptablesInitImage) ||
                ContainsControlOrWhitespace(options.IptablesInitImage.Trim()))
            {
                throw new ContainerEgressConfigurationException(
                    $"Invalid iptables init image reference '{options.IptablesInitImage}'.");
            }
        }

        if (options.AllowedDomains is null)
        {
            throw new ContainerEgressConfigurationException("AllowedDomains cannot be null.");
        }

        foreach (var pattern in options.AllowedDomains)
        {
            ValidateDomainPattern(pattern);
        }

        if (options.EnterpriseIntranetDomains is null)
        {
            throw new ContainerEgressConfigurationException("EnterpriseIntranetDomains cannot be null.");
        }

        foreach (var pattern in options.EnterpriseIntranetDomains)
        {
            ValidateDomainPattern(pattern);
        }
    }

    public EgressDomainEvaluationResult EvaluateDomain(string domain, ContainerEgressOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (!options.IsFilteringActive)
        {
            return new EgressDomainEvaluationResult(
                true,
                "Allowed because container egress filtering is disabled (Unrestricted default — broad network access).");
        }

        if (string.IsNullOrWhiteSpace(domain))
        {
            return new EgressDomainEvaluationResult(false, "Domain must not be empty.");
        }

        if (ContainsControlOrWhitespace(domain))
        {
            return new EgressDomainEvaluationResult(false, "Domain contains invalid whitespace or control characters.");
        }

        var normalized = domain.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.Contains(SchemeSeparator, StringComparison.Ordinal) ||
            normalized.IndexOfAny(['/', '\\', '?', '#', '@', ':', '*']) >= 0)
        {
            return new EgressDomainEvaluationResult(
                false,
                $"Invalid hostname '{domain}'. Provide a bare FQDN without scheme, port, path, or wildcard.");
        }

        if (!IsValidHostnameSyntax(normalized))
        {
            return new EgressDomainEvaluationResult(false, $"Hostname '{domain}' is not a valid DNS domain name.");
        }

        if (options.Profile == EgressProfile.StrictAirGapped)
        {
            return new EgressDomainEvaluationResult(
                false,
                $"Blocked '{normalized}': StrictAirGapped profile permits zero outbound domains.");
        }

        var allowedPatterns = ResolveAllowedDomains(options);
        foreach (var pattern in allowedPatterns)
        {
            if (MatchesPattern(normalized, pattern))
            {
                return new EgressDomainEvaluationResult(
                    true,
                    $"Allowed by egress whitelist pattern '{pattern}'.",
                    MatchedPattern: pattern);
            }
        }

        return new EgressDomainEvaluationResult(
            false,
            $"Blocked '{normalized}': domain is not in the allowed egress whitelist for profile '{options.Profile}'.");
    }

    public bool IsDomainAllowed(string domain, ContainerEgressOptions options) =>
        EvaluateDomain(domain, options).IsAllowed;

    public string GenerateEnvoyYaml(ContainerEgressOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (!options.IsFilteringActive)
        {
            throw new ContainerEgressConfigurationException(
                "Cannot generate Envoy egress configuration when egress filtering is disabled or profile is Unrestricted.");
        }

        var allowedDomains = ResolveAllowedDomains(options);
        var sb = new StringBuilder();

        sb.AppendLine("static_resources:");
        sb.AppendLine("  listeners:");

        AppendTransparentHttpListener(sb, allowedDomains);
        AppendTransparentHttpsListener(sb, allowedDomains);
        AppendExplicitProxyListener(sb, allowedDomains);

        sb.AppendLine("  clusters:");
        sb.AppendLine($"    - name: {OriginalDstClusterName}");
        sb.AppendLine($"      connect_timeout: {OriginalDstConnectTimeout}");
        sb.AppendLine("      type: ORIGINAL_DST");
        sb.AppendLine("      lb_policy: CLUSTER_PROVIDED");
        sb.AppendLine($"    - name: {DynamicForwardProxyClusterName}");
        sb.AppendLine($"      connect_timeout: {OriginalDstConnectTimeout}");
        sb.AppendLine("      lb_policy: CLUSTER_PROVIDED");
        sb.AppendLine("      cluster_type:");
        sb.AppendLine("        name: envoy.clusters.dynamic_forward_proxy");
        sb.AppendLine("        typed_config:");
        sb.AppendLine("          \"@type\": type.googleapis.com/envoy.extensions.clusters.dynamic_forward_proxy.v3.ClusterConfig");
        sb.AppendLine("          dns_cache_config:");
        sb.AppendLine($"            name: {DynamicForwardProxyDnsCacheName}");
        sb.AppendLine($"            dns_lookup_family: {DynamicForwardProxyDnsLookupFamily}");
        sb.AppendLine($"    - name: {BlackholeClusterName}");
        sb.AppendLine($"      connect_timeout: {BlackholeConnectTimeout}");
        sb.AppendLine("      type: STATIC");
        sb.AppendLine("      load_assignment:");
        sb.AppendLine($"        cluster_name: {BlackholeClusterName}");
        sb.AppendLine("        endpoints: []");

        return sb.ToString();
    }

    private static void AppendTransparentHttpListener(StringBuilder sb, IReadOnlyList<string> allowedDomains)
    {
        sb.AppendLine($"    - name: {TransparentHttpListenerName}");
        sb.AppendLine("      address:");
        sb.AppendLine("        socket_address:");
        sb.AppendLine($"          address: {EnvoyAnyAddress}");
        sb.AppendLine($"          port_value: {ContainerEgressConstants.TransparentHttpPort}");
        sb.AppendLine("      listener_filters:");
        sb.AppendLine("        - name: envoy.filters.listener.original_dst");
        sb.AppendLine("          typed_config:");
        sb.AppendLine("            \"@type\": type.googleapis.com/envoy.extensions.filters.listener.original_dst.v3.OriginalDst");
        sb.AppendLine("        - name: envoy.filters.listener.http_inspector");
        sb.AppendLine("          typed_config:");
        sb.AppendLine("            \"@type\": type.googleapis.com/envoy.extensions.filters.listener.http_inspector.v3.HttpInspector");
        sb.AppendLine("      filter_chains:");
        sb.AppendLine("        - filters:");
        sb.AppendLine("            - name: envoy.filters.network.http_connection_manager");
        sb.AppendLine("              typed_config:");
        sb.AppendLine("                \"@type\": type.googleapis.com/envoy.extensions.filters.network.http_connection_manager.v3.HttpConnectionManager");
        sb.AppendLine("                stat_prefix: transparent_http");
        AppendHttpAccessLogs(sb, indent: "                ");
        sb.AppendLine("                route_config:");
        sb.AppendLine("                  name: transparent_http_routes");
        sb.AppendLine("                  ignore_port_in_host_matching: true");
        sb.AppendLine("                  virtual_hosts:");
        if (allowedDomains.Count > 0)
        {
            sb.AppendLine("                    - name: allowed_http_domains");
            sb.AppendLine("                      domains:");
            foreach (var domain in allowedDomains)
            {
                sb.AppendLine($"                        - {FormatYamlSingleQuoted(domain)}");
            }
            sb.AppendLine("                      routes:");
            sb.AppendLine("                        - match:");
            sb.AppendLine("                            prefix: \"/\"");
            sb.AppendLine("                          route:");
            sb.AppendLine($"                            cluster: {OriginalDstClusterName}");
        }
        sb.AppendLine("                    - name: blocked_http_domains");
        sb.AppendLine("                      domains:");
        sb.AppendLine("                        - \"*\"");
        sb.AppendLine("                      routes:");
        sb.AppendLine("                        - match:");
        sb.AppendLine("                            prefix: \"/\"");
        sb.AppendLine("                          direct_response:");
        sb.AppendLine($"                            status: {HttpBlockedStatusCode}");
        sb.AppendLine("                            body:");
        sb.AppendLine($"                              inline_string: {FormatYamlSingleQuoted(ContainerEgressConstants.BlockedResponseBody)}");
        sb.AppendLine("                http_filters:");
        sb.AppendLine("                  - name: envoy.filters.http.router");
        sb.AppendLine("                    typed_config:");
        sb.AppendLine("                      \"@type\": type.googleapis.com/envoy.extensions.filters.http.router.v3.Router");
    }

    private static void AppendTransparentHttpsListener(StringBuilder sb, IReadOnlyList<string> allowedDomains)
    {
        sb.AppendLine($"    - name: {TransparentHttpsListenerName}");
        sb.AppendLine("      address:");
        sb.AppendLine("        socket_address:");
        sb.AppendLine($"          address: {EnvoyAnyAddress}");
        sb.AppendLine($"          port_value: {ContainerEgressConstants.TransparentHttpsPort}");
        sb.AppendLine("      listener_filters:");
        sb.AppendLine("        - name: envoy.filters.listener.original_dst");
        sb.AppendLine("          typed_config:");
        sb.AppendLine("            \"@type\": type.googleapis.com/envoy.extensions.filters.listener.original_dst.v3.OriginalDst");
        sb.AppendLine("        - name: envoy.filters.listener.tls_inspector");
        sb.AppendLine("          typed_config:");
        sb.AppendLine("            \"@type\": type.googleapis.com/envoy.extensions.filters.listener.tls_inspector.v3.TlsInspector");
        sb.AppendLine("      filter_chains:");
        if (allowedDomains.Count > 0)
        {
            sb.AppendLine("        - filter_chain_match:");
            sb.AppendLine("            server_names:");
            foreach (var domain in allowedDomains)
            {
                sb.AppendLine($"              - {FormatYamlSingleQuoted(domain)}");
            }
            sb.AppendLine("          filters:");
            sb.AppendLine("            - name: envoy.filters.network.tcp_proxy");
            sb.AppendLine("              typed_config:");
            sb.AppendLine("                \"@type\": type.googleapis.com/envoy.extensions.filters.network.tcp_proxy.v3.TcpProxy");
            sb.AppendLine("                stat_prefix: allowed_tls");
            sb.AppendLine($"                cluster: {OriginalDstClusterName}");
            AppendTlsAccessLog(sb, ContainerEgressConstants.ActionAllowed, "%UPSTREAM_HOST%", indent: "                ");
        }
        sb.AppendLine("        - filters:");
        sb.AppendLine("            - name: envoy.filters.network.tcp_proxy");
        sb.AppendLine("              typed_config:");
        sb.AppendLine("                \"@type\": type.googleapis.com/envoy.extensions.filters.network.tcp_proxy.v3.TcpProxy");
        sb.AppendLine("                stat_prefix: blocked_tls");
        sb.AppendLine($"                cluster: {BlackholeClusterName}");
        AppendTlsAccessLog(sb, ContainerEgressConstants.ActionBlocked, "%DOWNSTREAM_LOCAL_ADDRESS%", indent: "                ");
    }

    private static void AppendExplicitProxyListener(StringBuilder sb, IReadOnlyList<string> allowedDomains)
    {
        sb.AppendLine($"    - name: {ExplicitProxyListenerName}");
        sb.AppendLine("      address:");
        sb.AppendLine("        socket_address:");
        sb.AppendLine($"          address: {EnvoyAnyAddress}");
        sb.AppendLine($"          port_value: {ContainerEgressConstants.ExplicitProxyPort}");
        sb.AppendLine("      filter_chains:");
        sb.AppendLine("        - filters:");
        sb.AppendLine("            - name: envoy.filters.network.http_connection_manager");
        sb.AppendLine("              typed_config:");
        sb.AppendLine("                \"@type\": type.googleapis.com/envoy.extensions.filters.network.http_connection_manager.v3.HttpConnectionManager");
        sb.AppendLine("                stat_prefix: explicit_proxy");
        sb.AppendLine("                http_protocol_options:");
        sb.AppendLine("                  allow_connect: true");
        sb.AppendLine("                upgrade_configs:");
        sb.AppendLine("                  - upgrade_type: CONNECT");
        AppendHttpAccessLogs(sb, indent: "                ");
        sb.AppendLine("                route_config:");
        sb.AppendLine("                  name: explicit_proxy_routes");
        sb.AppendLine("                  ignore_port_in_host_matching: true");
        sb.AppendLine("                  virtual_hosts:");
        if (allowedDomains.Count > 0)
        {
            sb.AppendLine("                    - name: allowed_explicit_domains");
            sb.AppendLine("                      domains:");
            foreach (var domain in allowedDomains)
            {
                sb.AppendLine($"                        - {FormatYamlSingleQuoted(domain)}");
            }
            sb.AppendLine("                      routes:");
            sb.AppendLine("                        - match:");
            sb.AppendLine("                            connect_matcher: {}");
            sb.AppendLine("                          route:");
            sb.AppendLine($"                            cluster: {DynamicForwardProxyClusterName}");
            sb.AppendLine("                            upgrade_configs:");
            sb.AppendLine("                              - upgrade_type: CONNECT");
            sb.AppendLine("                                connect_config:");
            sb.AppendLine("                                  allow_post: false");
            sb.AppendLine("                        - match:");
            sb.AppendLine("                            prefix: \"/\"");
            sb.AppendLine("                          route:");
            sb.AppendLine($"                            cluster: {DynamicForwardProxyClusterName}");
        }
        sb.AppendLine("                    - name: blocked_explicit_domains");
        sb.AppendLine("                      domains:");
        sb.AppendLine("                        - \"*\"");
        sb.AppendLine("                      routes:");
        sb.AppendLine("                        - match:");
        sb.AppendLine("                            connect_matcher: {}");
        sb.AppendLine("                          direct_response:");
        sb.AppendLine($"                            status: {HttpBlockedStatusCode}");
        sb.AppendLine("                            body:");
        sb.AppendLine($"                              inline_string: {FormatYamlSingleQuoted(ContainerEgressConstants.BlockedResponseBody)}");
        sb.AppendLine("                        - match:");
        sb.AppendLine("                            prefix: \"/\"");
        sb.AppendLine("                          direct_response:");
        sb.AppendLine($"                            status: {HttpBlockedStatusCode}");
        sb.AppendLine("                            body:");
        sb.AppendLine($"                              inline_string: {FormatYamlSingleQuoted(ContainerEgressConstants.BlockedResponseBody)}");
        sb.AppendLine("                http_filters:");
        sb.AppendLine("                  - name: envoy.filters.http.dynamic_forward_proxy");
        sb.AppendLine("                    typed_config:");
        sb.AppendLine("                      \"@type\": type.googleapis.com/envoy.extensions.filters.http.dynamic_forward_proxy.v3.FilterConfig");
        sb.AppendLine("                      dns_cache_config:");
        sb.AppendLine($"                        name: {DynamicForwardProxyDnsCacheName}");
        sb.AppendLine($"                        dns_lookup_family: {DynamicForwardProxyDnsLookupFamily}");
        sb.AppendLine("                  - name: envoy.filters.http.router");
        sb.AppendLine("                    typed_config:");
        sb.AppendLine("                      \"@type\": type.googleapis.com/envoy.extensions.filters.http.router.v3.Router");
    }

    private static void AppendTlsAccessLog(StringBuilder sb, string action, string destinationToken, string indent)
    {
        sb.AppendLine($"{indent}access_log:");
        sb.AppendLine($"{indent}  - name: envoy.access_loggers.stdout");
        sb.AppendLine($"{indent}    typed_config:");
        sb.AppendLine($"{indent}      \"@type\": type.googleapis.com/envoy.extensions.access_loggers.stream.v3.StdoutAccessLog");
        sb.AppendLine($"{indent}      log_format:");
        sb.AppendLine($"{indent}        json_format:");
        sb.AppendLine($"{indent}          timestamp: \"%START_TIME%\"");
        sb.AppendLine($"{indent}          protocol: \"{ContainerEgressConstants.ProtocolTls}\"");
        sb.AppendLine($"{indent}          sni: \"%REQUESTED_SERVER_NAME%\"");
        sb.AppendLine($"{indent}          destination: \"{destinationToken}\"");
        sb.AppendLine($"{indent}          action: \"{action}\"");
    }

    private static void AppendHttpAccessLogs(StringBuilder sb, string indent)
    {
        sb.AppendLine($"{indent}access_log:");
        AppendFilteredHttpAccessLog(sb, ContainerEgressConstants.ActionAllowed, "%UPSTREAM_HOST%", AllowedResponseDetailsCel, indent + "  ");
        AppendFilteredHttpAccessLog(sb, ContainerEgressConstants.ActionBlocked, "%DOWNSTREAM_LOCAL_ADDRESS%", BlockedResponseDetailsCel, indent + "  ");
    }

    private static void AppendFilteredHttpAccessLog(
        StringBuilder sb,
        string action,
        string destinationToken,
        string celExpression,
        string indent)
    {
        sb.AppendLine($"{indent}- name: envoy.access_loggers.stdout");
        sb.AppendLine($"{indent}  filter:");
        sb.AppendLine($"{indent}    extension_filter:");
        sb.AppendLine($"{indent}      name: envoy.access_loggers.extension_filters.cel");
        sb.AppendLine($"{indent}      typed_config:");
        sb.AppendLine($"{indent}        \"@type\": type.googleapis.com/envoy.extensions.access_loggers.filters.cel.v3.ExpressionFilter");
        sb.AppendLine($"{indent}        expression: \"{celExpression}\"");
        sb.AppendLine($"{indent}  typed_config:");
        sb.AppendLine($"{indent}    \"@type\": type.googleapis.com/envoy.extensions.access_loggers.stream.v3.StdoutAccessLog");
        sb.AppendLine($"{indent}    log_format:");
        sb.AppendLine($"{indent}      json_format:");
        sb.AppendLine($"{indent}        timestamp: \"%START_TIME%\"");
        sb.AppendLine($"{indent}        protocol: \"{ContainerEgressConstants.ProtocolHttp}\"");
        sb.AppendLine($"{indent}        sni: \"%REQ(:AUTHORITY)%\"");
        sb.AppendLine($"{indent}        destination: \"{destinationToken}\"");
        sb.AppendLine($"{indent}        action: \"{action}\"");
    }

    private static bool MatchesPattern(string normalizedDomain, string normalizedPattern)
    {
        if (normalizedPattern.StartsWith(SubdomainWildcardPrefix, StringComparison.Ordinal))
        {
            var suffix = normalizedPattern[1..]; // retains leading '.'
            return normalizedDomain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                   normalizedDomain.Length > suffix.Length;
        }

        return string.Equals(normalizedDomain, normalizedPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePattern(string pattern) => pattern.Trim().TrimEnd('.').ToLowerInvariant();

    private static void ValidateHostnameSyntax(string hostPart, string originalPattern)
    {
        if (!IsValidHostnameSyntax(hostPart))
        {
            throw new ContainerEgressConfigurationException(
                $"Invalid egress domain pattern '{originalPattern}': '{hostPart}' is not a valid DNS hostname.");
        }
    }

    private static bool IsValidHostnameSyntax(string host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > MaxHostnameLength)
        {
            return false;
        }

        if (host.StartsWith('.') || host.EndsWith('.') || host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (!DnsLabelRegex().IsMatch(label))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsControlOrWhitespace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatYamlSingleQuoted(string value)
    {
        if (ContainsControlCharacters(value))
        {
            throw new ContainerEgressConfigurationException(
                $"Cannot safely YAML-encode value containing control characters: '{value}'.");
        }

        return $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
    }
}
